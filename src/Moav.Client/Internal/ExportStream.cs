using System.IO.Compression;
using System.Text.Json;
using Moav.Contracts.History;

namespace Moav.Client.Internal;

// Forward writes without owning the destination. For ZIP, expose the retained suffix at its
// original offsets so ZipArchive can read the directory and final manifest even on a pipe.
internal sealed class ExportStream : Stream
{
    private readonly Stream destination;
    private readonly byte[] tail;
    private long length;
    private bool quoted;
    private int fields = 1;
    private bool newline;

    private ExportStream(Stream destination, ExportFormat format)
    {
        this.destination = destination;
        tail = format == ExportFormat.Zip ? new byte[4 * 1024 * 1024] : [];
    }

    internal static async Task CopyCheckedAsync(HttpContent content, Stream destination, ExportFormat format, CancellationToken token)
    {
        var expected = format == ExportFormat.Zip ? "application/zip" : "text/csv";
        if (!string.Equals(content.Headers.ContentType?.MediaType, expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new MoavConnectionException($"Expected {expected} export.");
        }

        using var output = new ExportStream(destination, format);
        await content.CopyToAsync(output, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (content.Headers.ContentEncoding.Count == 0 && content.Headers.ContentLength is long size && size != output.length)
        {
            throw new MoavConnectionException("Incomplete export body.");
        }
        if (format == ExportFormat.Zip)
        {
            try
            {
                await output.ValidateBundleAsync(token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException or NotSupportedException or ArgumentException)
            {
                throw new MoavConnectionException("Invalid or incomplete ZIP export.", ex);
            }
        }
        else if (!output.newline)
        {
            throw new MoavConnectionException("Incomplete CSV export.");
        }
    }

    private async Task ValidateBundleAsync(CancellationToken token)
    {
        if (length < 22) { throw new InvalidDataException(); }
        using var archive = new ZipArchive(this, ZipArchiveMode.Read, leaveOpen: true);
        if (archive.Entries.LastOrDefault() is not { FullName: "manifest.json", Length: > 0 and <= 16 * 1024 * 1024 } manifest ||
            archive.GetEntry("catalog.json") == null || archive.GetEntry("signals.ndjson") == null || archive.GetEntry("reports.ndjson") == null)
        {
            throw new InvalidDataException();
        }
        using var input = manifest.Open();
        var bytes = new byte[manifest.Length];
        await input.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        using var json = JsonDocument.Parse(bytes);
        if (json.RootElement.ValueKind != JsonValueKind.Object ||
            !json.RootElement.TryGetProperty("complete", out var complete) || complete.ValueKind != JsonValueKind.True)
        {
            throw new InvalidDataException();
        }
    }

    private void Track(ReadOnlySpan<byte> bytes)
    {
        length += bytes.Length;
        if (tail.Length != 0)
        {
            bytes = bytes[^Math.Min(bytes.Length, tail.Length)..];
            int offset = (int)((length - bytes.Length) % tail.Length);
            int first = Math.Min(bytes.Length, tail.Length - offset);
            bytes[..first].CopyTo(tail.AsSpan(offset));
            bytes[first..].CopyTo(tail);
            return;
        }

        foreach (byte value in bytes)
        {
            if (value == '"') { quoted = !quoted; }
            newline = !quoted && value == '\n';
            if (!quoted && value == ',') { fields++; }
            if (newline)
            {
                if (fields != 17) { throw new MoavConnectionException("Invalid CSV export row."); }
                fields = 1;
            }
        }
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        Track(buffer.AsSpan(offset, count));
        destination.Write(buffer, offset, count);
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Track(buffer.Span);
        return destination.WriteAsync(buffer, cancellationToken);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (Position < length - tail.Length || Position < 0 || Position > length || tail.Length == 0)
        {
            throw new InvalidDataException("ZIP directory or manifest exceeds the retained suffix.");
        }
        int start = (int)(Position % tail.Length);
        int size = (int)Math.Min(length - Position, Math.Min(count, tail.Length - start));
        tail.AsSpan(start, size).CopyTo(buffer.AsSpan(offset));
        Position += size;
        return size;
    }

    public override long Seek(long offset, SeekOrigin origin) =>
        Position = offset + (origin == SeekOrigin.End ? length : origin == SeekOrigin.Current ? Position : 0);

    public override long Position { get; set; }
    public override long Length => length;
    public override bool CanRead => tail.Length != 0;
    public override bool CanSeek => CanRead;
    public override bool CanWrite => true;
    public override void Flush() => destination.Flush();
    public override void SetLength(long value) => throw new NotSupportedException();
}
