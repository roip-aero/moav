using System.Collections;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using Moav.Application.History.Models;
using Moav.Application.Tests.Recovery;
using Moav.Contracts.Catalog;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Infrastructure.Sqlite;

/// <summary>
/// The .NET runtime calls this before Main in a process started with DOTNET_STARTUP_HOOKS set to this assembly. In such a
/// child it runs one storage operation up to a named point, reports it on stdout and blocks until the parent kills it.
/// </summary>
#pragma warning disable CA1050 // The runtime requires the hook type to have no namespace.
internal static class StartupHook
#pragma warning restore CA1050
{
    public static void Initialize()
    {
        if (Environment.GetEnvironmentVariable(CrashChild.PointVariable) is { } point)
        {
            CrashChild.Run(point, Environment.GetEnvironmentVariable(CrashChild.DatabaseVariable)!);
        }
    }
}

namespace Moav.Application.Tests.Recovery
{
    internal static class CrashChild
    {
        public const string PointVariable = "MOAV_TEST_CRASH_POINT";
        public const string DatabaseVariable = "MOAV_TEST_CRASH_DATABASE";
        public const string Reached = "REACHED";

        /// <summary>Far above the recorder's batch of 100, so a partial commit would be unmistakable.</summary>
        public const int CrashedReports = 3000;
        public const int CommittedReports = 5;
        public const int ExpiredReports = 2000;
        public const string Session = "gateway-crashed";
        private static readonly string[] SignalIds = ["x", "y"];

        public static DateTimeOffset Start { get; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        /// <summary>Starts a child, waits for it to report the point, then kills it.</summary>
        public static async Task KillAtAsync(string point, string database, CancellationToken token)
        {
            var info = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
            info.ArgumentList.Add(typeof(CrashChild).Assembly.Location);
            info.Environment["DOTNET_STARTUP_HOOKS"] = typeof(CrashChild).Assembly.Location;
            info.Environment[PointVariable] = point;
            info.Environment[DatabaseVariable] = database;
            using var child = Process.Start(info)!;
            try
            {
                var errors = child.StandardError.ReadToEndAsync(token);
                // The timeout only stops a broken child from hanging the suite; the kill follows the signal.
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(TimeSpan.FromMinutes(2));
                var line = await child.StandardOutput.ReadLineAsync(limit.Token);
                if (line != Reached)
                {
                    child.Kill(true);
                    Assert.Fail($"The child did not reach {point}: {line} {await errors}");
                }

                Assert.False(child.HasExited);
            }
            finally
            {
                child.Kill(true);
                await child.WaitForExitAsync(CancellationToken.None);
            }
        }

        public static CatalogManifest Catalog(string revision) => new("1.0", revision, "test.adapter",
            [new("lab", "Lab", revision, [])], [],
            [new("lab", "packet", "Packet", "schema", 1, false, null, [], [])],
            [.. SignalIds.Select(id => new SignalDescriptor("lab", id, "packet", "/" + id, LogicalValueType.UInt64,
                id, null, null, null, null, null, null, [], []))],
            [new("schema", 1, JsonElement.Parse("""{"type":"object"}"""))]);

        public static ImmutableArray<AcceptedOccurrence> Rows(string prefix, int count, DateTimeOffset from) =>
            [.. Enumerable.Range(1, count).Select(i =>
            {
                var id = $"{prefix}-{i}";
                var time = from.AddMilliseconds(i);
                var report = new ReportObservation("lab", null, "packet", "rev-1", 1, null, "source", id, i, id, null, time,
                    JsonElement.Parse("""{"x":"1","y":null}"""), Validity.Valid, ObservationFlags.SourceTimeUnavailable);
                return new AcceptedOccurrence(report, report.Data.EnumerateObject().Select(p => new SignalObservation("lab", null,
                    p.Name, "packet", id, "rev-1", id, i, null, time, time, p.Value,
                    p.Name == "x" ? Availability.Present : Availability.Null, report.Validity, report.Flags)));
            })];

        public static void Run(string point, string database)
        {
            RunAsync(point, database).GetAwaiter().GetResult();
            // Only an operation that finished without reaching its point gets here.
            Environment.Exit(3);
        }

        private static void Block()
        {
            Console.Out.WriteLine(Reached);
            Console.Out.Flush();
            Thread.Sleep(Timeout.Infinite);
        }

        private static async Task RunAsync(string point, string database)
        {
            var token = CancellationToken.None;
            var writes = 0;
            var armed = false;
            using var store = new SqliteHistoryStore(database)
            {
                OnWriting = stage =>
                {
                    // Parent and Child fire once per row: stop near the end of the batch, with most of it written.
                    if (armed && point == "write-" + stage
                        && (stage == WritePoint.Boundary || ++writes == (stage == WritePoint.Parent ? CrashedReports : 2 * CrashedReports)))
                    {
                        Block();
                    }
                },
                OnRetaining = () =>
                {
                    if (point == "retention")
                    {
                        Block();
                    }
                },
            };

            switch (point)
            {
                case "catalog-first":
                    await store.SaveCatalogAsync(Blocking(Catalog("rev-1")), token);
                    break;
                case "catalog-change":
                    await store.SaveCatalogAsync(Blocking(Catalog("rev-2")), token);
                    break;
                case "retention":
                    await store.ApplyRetentionAsync(new(Start), token);
                    break;
                default:
                    await store.SaveCatalogAsync(Catalog("rev-1"), token);
                    await store.RecordLifecycleAsync(new(Session, RecorderEvent.Started, Start), token);
                    await store.WriteBatchAsync(Rows("committed", CommittedReports, Start), token);
                    await store.RecordLifecycleAsync(new(Session, RecorderEvent.Checkpoint, Start.AddSeconds(1)), token);
                    armed = true;
                    await store.WriteBatchAsync(Rows("crashed", CrashedReports, Start.AddSeconds(1)), token);
                    if (point == "write-committed")
                    {
                        Block();
                    }

                    break;
            }
        }

        /// <summary>
        /// A catalog whose serialization stops the child. SaveCatalogAsync serializes inside its transaction, after it has
        /// already activated the revision, so the kill lands between the two writes of catalog initialization.
        /// </summary>
        private static CatalogManifest Blocking(CatalogManifest catalog) => catalog with { Sources = new BlockingList() };

        private sealed class BlockingList : IReadOnlyList<SourceDescriptor>
        {
            public int Count => 1;

            public SourceDescriptor this[int index] => throw new NotSupportedException();

            public IEnumerator<SourceDescriptor> GetEnumerator()
            {
                Block();
                throw new InvalidOperationException();
            }

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }
    }
}
