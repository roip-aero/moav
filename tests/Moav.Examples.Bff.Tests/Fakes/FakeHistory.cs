using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text.Json;
using Moav.Client;
using Moav.Contracts.Catalog;
using Moav.Contracts.Errors;
using Moav.Contracts.History;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;

namespace Moav.Examples.Bff.Tests.Fakes;

/// <summary>Committed history behind the public client surface, under the test's control. Other members throw.</summary>
public class FakeHistory : DispatchProxy
{
    public static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public ICommunicationClient Client { get; private set; } = null!;

    public string Lineage { get; set; } = "lineage-1";

    /// <summary>Positions up to here were removed by retention.</summary>
    public int ExpiredThrough { get; set; }

    public int Committed { get; set; }

    public bool Uncertain { get; set; }

    public int PageSize { get; set; } = 2;

    public List<HistoryGap> Gaps { get; } = [];

    public static FakeHistory Create()
    {
        var client = Create<ICommunicationClient, FakeHistory>();
        var fake = (FakeHistory)(object)client;
        fake.Client = client;
        return fake;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        ArgumentNullException.ThrowIfNull(args);
        return targetMethod.Name switch
        {
            nameof(ICommunicationClient.GetCatalogAsync) => Task.FromResult(Catalog()),
            nameof(ICommunicationClient.GetHistoryAvailabilityAsync) => Task.FromResult(Availability((string?)args[0], (string?)args[1])),
            nameof(ICommunicationClient.QueryRecoveryAsync) => Recover((RecoveryQuery)args[0]!),
            _ => throw new NotSupportedException(targetMethod.Name),
        };
    }

    private HistoryPosition Position(int order) => new(Lineage, order.ToString(CultureInfo.InvariantCulture));

    private HistoryAvailability Availability(string? from, string? to)
    {
        var range = new ReceiptRange(Start, Start.AddHours(1));
        var requested = from is null ? range : new ReceiptRange(DateTimeOffset.Parse(from, CultureInfo.InvariantCulture),
            DateTimeOffset.Parse(to!, CultureInfo.InvariantCulture));
        var gaps = Gaps.Where(g => g.Interval.From < requested.To && g.Interval.To > requested.From).ToArray();
        var status = Uncertain ? Continuity.Unknown : gaps.Length == 0 ? Continuity.Complete : Continuity.Partial;
        return new(Position(Committed), 0, false, range, new(requested, status, gaps, []));
    }

    private Task<RecoveryResult> Recover(RecoveryQuery query)
    {
        var after = int.Parse(query.After.Token, CultureInfo.InvariantCulture);
        var code = query.After.Lineage != Lineage ? HistoryErrors.ForeignCheckpoint
            : after < ExpiredThrough ? HistoryErrors.ExpiredCheckpoint
            : null;
        if (code is not null)
        {
            return Task.FromException<RecoveryResult>(new MoavApiException(HttpStatusCode.Gone, code, "Unusable checkpoint.", null, null, null, null));
        }

        var items = Enumerable.Range(after + 1, Math.Max(0, Math.Min(PageSize, Committed - after))).Select(Occurrence).ToArray();
        return Task.FromResult(new RecoveryResult(Position(Committed), items, after + items.Length < Committed));
    }

    internal HistoryOccurrence Occurrence(int order)
    {
        var time = Start.AddSeconds(order);
        var reference = $"{Lineage}-ref-{order}";
        var report = new ReportObservation("src", "one", "rep", "r1", 1, null, null, "session", order, reference,
            time, time, JsonElement.Parse("{}"), Validity.Valid, ObservationFlags.None);
        var signal = new SignalObservation("src", "one", "sig", "rep", reference, "r1", "session", order, time, time, time,
            JsonElement.Parse(order.ToString(CultureInfo.InvariantCulture)), Contracts.Quality.Availability.Present, Validity.Valid, ObservationFlags.None);
        return new(Position(order), report, [signal]);
    }

    internal static CatalogManifest Catalog() => new("1.0", "r1", "adapter", [], [], [],
        [new("src", "sig", "rep", "/value", LogicalValueType.Int32, "Invented", "count", null, null, null, null, null, [], [])], []);
}
