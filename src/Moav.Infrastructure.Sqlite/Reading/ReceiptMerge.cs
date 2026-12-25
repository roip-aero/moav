using Microsoft.Data.Sqlite;
using Moav.Application.History.Models;

namespace Moav.Infrastructure.Sqlite;

public sealed partial class SqliteHistoryStore
{
    private static RawPage<TKey, T> MergeReceived<TKey, T>(RawQuery<TKey> query, StoragePosition boundary,
        Func<TKey, (string Provider, string? Entity, string Id)> key, Func<SqliteDataReader, T> decode,
        Func<TKey, SqliteCommand?> build, CancellationToken token) where TKey : notnull
    {
        var comparer = Comparer<(long Time, long Order, string Id)>.Create((a, b) =>
        {
            int result = a.Time.CompareTo(b.Time);
            if (result == 0)
            {
                result = a.Order.CompareTo(b.Order);
            }
            return result == 0 ? StringComparer.Ordinal.Compare(a.Id, b.Id) : result;
        });
        var queue = new PriorityQueue<int, (long Time, long Order, string Id)>(comparer);
        // A stream with no recorded parent has no cursor.
        var cursors = new SqliteDataReader?[query.Streams.Length];
        var commands = new List<SqliteCommand>();
        var items = query.Streams.Select(_ => new List<HistoryItem<T>>()).ToArray();

        void Advance(int index)
        {
            token.ThrowIfCancellationRequested();
            var row = cursors[index]!;
            if (row.Read())
            {
                queue.Enqueue(index, (row.GetInt64(row.FieldCount - 2), row.GetInt64(0), key(query.Streams[index]).Id));
            }
        }

        try
        {
            for (int i = 0; i < query.Streams.Length; i++)
            {
                if (build(query.Streams[i]) is { } command)
                {
                    commands.Add(command);
                    cursors[i] = command.ExecuteReader();
                    Advance(i);
                }
            }
            for (int n = 0; n < query.Limit && queue.TryDequeue(out int index, out var head); n++)
            {
                items[index].Add(new(decode(cursors[index]!), Position(boundary.Lineage, head.Order), Time(head.Time), false));
                Advance(index);
            }
            return new(PositionStatus.Available, boundary,
                [.. query.Streams.Select((stream, i) => new HistorySeries<TKey, T>(stream, [.. items[i]], null))], queue.Count > 0, 0);
        }
        finally
        {
            foreach (var cursor in cursors)
            {
                cursor?.Dispose();
            }
            foreach (var command in commands)
            {
                command.Dispose();
            }
        }
    }
}
