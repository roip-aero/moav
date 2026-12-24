using Microsoft.Data.Sqlite;

namespace Moav.Gateway.Tests;

/// <summary>A temporary directory for one test host's databases, so no two hosts contend for a file.</summary>
internal sealed class HostFiles : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("moav-host-").FullName;

    /// <summary>Configuration that points the ledger and history at this directory; later sources may override it.</summary>
    public Dictionary<string, string?> Settings() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["Requests:Path"] = Path.Combine(root, "requests.db"),
        ["History:Path"] = Path.Combine(root, "history.sqlite"),
    };

    /// <summary>
    /// Deletes the directory. A host that abandoned work at its shutdown deadline can still hold a file for a moment, so
    /// deletion is retried; a directory that stays locked is left in the temporary folder rather than failing the test.
    /// </summary>
    public void Dispose()
    {
        for (var attempt = 0; attempt < 20 && Directory.Exists(root); attempt++)
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // Pooled history connections keep the file open on Windows.
                SqliteConnection.ClearAllPools();
                Thread.Sleep(100);
            }
        }
    }
}
