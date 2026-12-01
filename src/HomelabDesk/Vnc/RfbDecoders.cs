using System.IO.Compression;

namespace ProxmoxDesk.Vnc;

/// <summary>How the console asks the server to send screen updates.</summary>
public enum RfbEncodingMode
{
    /// <summary>Tight with JPEG for photos, ZRLE fallback: smallest over slow links.</summary>
    Auto,
    /// <summary>ZRLE (zlib, lossless): sharp text, still much smaller than raw.</summary>
    Lossless,
    /// <summary>Raw pixels: no CPU cost, best on a fast LAN.</summary>
    Raw,
}

/// <summary>A persistent zlib stream fed with chunks as they arrive (ZRLE uses one, Tight uses four).</summary>
internal sealed class ZlibFeed
{
    private sealed class Feed : Stream
    {
        private readonly Queue<byte[]> _q = new();
        private byte[]? _cur;
        private int _pos;
        public void Add(byte[] b) { if (b.Length > 0) _q.Enqueue(b); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_cur is null || _pos >= _cur.Length)
            {
                if (_q.Count == 0) return 0;
                _cur = _q.Dequeue(); _pos = 0;
            }
            var n = Math.Min(count, _cur.Length - _pos);
            Buffer.BlockCopy(_cur, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private Feed _feed = new();
    private Stream _out;

    public ZlibFeed() => _out = Create(_feed);
    private static Stream Create(Feed f) => new BufferedStream(new ZLibStream(f, CompressionMode.Decompress), 16384);

    public void Reset() { _out.Dispose(); _feed = new Feed(); _out = Create(_feed); }
    public void Add(byte[] compressed) => _feed.Add(compressed);

    public void Read(Span<byte> dst) => _out.ReadExactly(dst);
    public byte ReadByte()
    {
        var b = _out.ReadByte();
        if (b < 0) throw new InvalidDataException("zlib data ended early.");
        return (byte)b;
    }
    public byte[] Read(int n) { var b = new byte[n]; _out.ReadExactly(b); return b; }
}
