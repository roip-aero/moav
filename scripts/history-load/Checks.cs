using Moav.Application.History.Models;
using Moav.Application.History.Restoration;
using Moav.Application.Live;
using Moav.Contracts.Identity;
using Moav.Contracts.Quality;
using Moav.Infrastructure.Sqlite;

internal static partial class Program
{
    private static void Require(bool ok, string message)
    {
        if (!ok) { throw new InvalidDataException(message); }
    }

    private static async Task CheckRestart(string path, LiveState live, StoragePosition end)
    {
        using var reopened = new SqliteHistoryStore(path);
        Require(await reopened.GetPositionAsync(default) == end, "boundary changed");
        var seen = new HashSet<StoragePosition>();

        int present = 0, absent = 0;
        StoragePosition? after = null;
        while (after != end)
        {
            var next = await reopened.RecoverAsync(new(after, end, 1), default);
            var item = next.Items.Single();
            Require(seen.Add(item.Position) && item.Occurrence.Report.IngestionSequence == seen.Count, "position order");
            after = item.Position;
            var occurrence = item.Occurrence;
            var report = occurrence.Report;
            foreach (var s in occurrence.Signals)
            {
                Require(s.ObservationRef == report.ObservationRef && s.ProviderId == report.ProviderId, "parent");
                if (s.Availability == Availability.Present)
                {
                    present++;
                    var descriptor = Catalog.TryGetSignal(s.ProviderId, s.SignalId, out var plan) ? plan.Descriptor : throw new InvalidDataException("unknown stream");
                    Require(report.Data.GetProperty(descriptor.ValuePath[1..]).GetInt32() == s.Value!.Value.GetInt32(), "mismatched child value");
                }
                if (s.Availability == Availability.Absent) { Require(s.Value is null && s.ProviderId == "lab.b", "invalid absence"); absent++; }
            }
        }
        Require(seen.Count == 900 && present == 22500 && absent == 7500, "retained children");
        var restored = await CurrentStateRestoration.RestoreAsync(reopened, Catalog, TimeProvider.System, new(), "restart", default);
        var keys = Catalog.Manifest.Signals.Reverse().Select(s => new StreamKey(s.ProviderId, null, s.Id)).ToArray();
        var before = live.Query(keys);
        var now = restored.Query(keys);
        for (int i = 0; i < keys.Length; i++)
        {
            var a = before[i].Latest!;
            var b = now[i].Latest!;
            Require(a.ProviderId == keys[i].ProviderId && a.SignalId == keys[i].Id &&
                b.ProviderId == a.ProviderId && b.SignalId == a.SignalId, "snapshot order");
            Require(a.ObservationRef == b.ObservationRef && a.Availability == b.Availability &&
                a.Value?.GetRawText() == b.Value?.GetRawText() && a.CatalogRevision == b.CatalogRevision &&
                a.ReceivedTimestamp == b.ReceivedTimestamp, "restored occurrence");
            Require(b.IngestionSequence == 0 && b.RestoredFrom?.GatewaySessionId == a.GatewaySessionId &&
                b.RestoredFrom.IngestionSequence == a.IngestionSequence, "restored provenance");

            var last = before[i].LastValid!;
            var recovered = now[i].LastValid!;
            Require(last.ObservationRef == recovered.ObservationRef &&
                last.Value!.Value.GetInt32() == recovered.Value!.Value.GetInt32(), "last valid value");
            Require((last.Value!.Value.GetInt32() >= 10000) == (keys[i].ProviderId == "lab.b"), "source isolation");
        }
    }
}
