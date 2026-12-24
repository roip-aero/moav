using System.Buffers.Binary;
using Microsoft.Data.Sqlite;

internal static partial class Program
{
    // The bundled SQLite lacks dbstat. Count reachable B-tree pages after checkpoint.
    // Fixture index keys are short enough that no overflow pages are needed.
    private static long IndexSize(SqliteConnection db, string path)
    {
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
        Require((long)command.ExecuteScalar()! == 0, "checkpoint busy");
        command.CommandText = "PRAGMA page_size";
        int size = checked((int)(long)command.ExecuteScalar()!);
        command.CommandText = "SELECT rootpage FROM sqlite_schema WHERE type='index' AND rootpage>0";
        using var roots = command.ExecuteReader();
        var pages = new Stack<int>();
        while (roots.Read()) { pages.Push(roots.GetInt32(0)); }
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        byte[] buffer = new byte[size];
        long total = 0;
        int Short(int offset) => BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(offset));
        int Child(int offset) => BinaryPrimitives.ReadInt32BigEndian(buffer.AsSpan(offset));
        while (pages.TryPop(out int page))
        {
            total += size;
            file.Position = (page - 1L) * size;
            file.ReadExactly(buffer);
            if (buffer[0] == 10) { continue; }
            Require(buffer[0] == 2, "unexpected index page");
            pages.Push(Child(8));
            for (int i = 0; i < Short(3); i++) { pages.Push(Child(Short(12 + 2 * i))); }
        }
        return total;
    }
}
