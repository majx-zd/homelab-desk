using System.Net.WebSockets;

namespace ProxmoxDesk.Vnc;

/// <summary>Exposes a binary WebSocket as a byte stream, so the RFB protocol can be read with ordinary Stream calls.</summary>
public sealed class WebSocketStream : Stream
{
    private readonly WebSocket _ws;
    private readonly byte[] _buffer = new byte[256 * 1024];
    private int _pos, _len;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public WebSocketStream(WebSocket ws) => _ws = ws;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct = default)
    {
        while (_pos >= _len)
        {
            if (_ws.State != WebSocketState.Open && _ws.State != WebSocketState.CloseSent) return 0;
            var r = await _ws.ReceiveAsync(_buffer.AsMemory(), ct);
            if (r.MessageType == WebSocketMessageType.Close) return 0;
            _pos = 0;
            _len = r.Count;
        }
        var n = Math.Min(destination.Length, _len - _pos);
        _buffer.AsMemory(_pos, n).CopyTo(destination);
        _pos += n;
        return n;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override int Read(byte[] buffer, int offset, int count)
        => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> source, CancellationToken ct = default)
    {
        await _sendLock.WaitAsync(ct);
        try { await _ws.SendAsync(source, WebSocketMessageType.Binary, true, ct); }
        finally { _sendLock.Release(); }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        => WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override void Write(byte[] buffer, int offset, int count)
        => WriteAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try
            {
                if (_ws.State == WebSocketState.Open)
                    _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).Wait(1000);
            }
            catch { /* ignore */ }
            _ws.Dispose();
        }
        base.Dispose(disposing);
    }
}
