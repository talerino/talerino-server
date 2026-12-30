using Ctrack.Core;

namespace Ctrack.Migrator;

/// <summary>
/// Opens stored documents to the end, with the key that came with them. A file that is there proves nothing: it may belong to another key, or be
/// damaged. Prints how many, never which.
/// </summary>
public static class FileCheck
{
    /// <param name="input">First line: the server's key for documents. Then one line for each: storage key, wrapped key as hex, size in bytes.</param>
    public static async Task<int> RunAsync(string folder, TextReader input, TextWriter output, TextWriter errors, CancellationToken ct = default)
    {
        var vault = new FileVault(new DiskFileStore(folder), await input.ReadLineAsync(ct));
        if (!vault.Ready) { errors.WriteLine("The key for documents is missing or is not a key."); return 1; }
        int good = 0, bad = 0;
        string? reason = null;
        while (await input.ReadLineAsync(ct) is { } line)
        {
            if (line.Length == 0) continue;
            var parts = line.Split(' ');
            var counted = new Counting();
            try
            {
                await vault.ReadAsync(Guid.Parse(parts[0]), Convert.FromHexString(parts[1]), counted, ct);
                if (counted.Bytes != long.Parse(parts[2])) throw new FileUnreadableException("The file has another size than the database says.");
                good++;
            }
            catch (Exception e) when (e is FileUnreadableException or IOException) { bad++; reason ??= e is FileUnreadableException ? e.Message : "The file can't be read."; }
        }
        output.WriteLine($"Documents opened: {good}");
        if (bad > 0) errors.WriteLine($"{bad} documents can't be opened. The first one: {reason}");
        return bad > 0 ? 1 : 0;
    }

    /// <summary>Takes what is written and only counts it: the contents are nobody's business here.</summary>
    private sealed class Counting : Stream
    {
        public long Bytes { get; private set; }
        public override void Write(byte[] buffer, int offset, int count) => Bytes += count;
        public override void Write(ReadOnlySpan<byte> buffer) => Bytes += buffer.Length;
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) { Bytes += buffer.Length; return default; }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) { Bytes += count; return Task.CompletedTask; }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => Bytes;
        public override long Position { get => Bytes; set => throw new NotSupportedException(); }
    }
}
