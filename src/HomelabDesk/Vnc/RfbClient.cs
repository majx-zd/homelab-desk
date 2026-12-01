using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace ProxmoxDesk.Vnc;

/// <summary>
/// Small RFB 3.8 (VNC) client: VNC/None auth, 32-bit BGRX true colour, Raw + CopyRect + DesktopSize encodings.
/// Works over any Stream; for Proxmox it runs over the vncwebsocket.
/// </summary>
public sealed class RfbClient : IAsyncDisposable
{
    private const int EncRaw = 0, EncCopyRect = 1, EncDesktopSize = -223, EncCursorPseudo = -239;

    private readonly Stream _stream;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private Task? _loop;

    public int Width { get; private set; }
    public int Height { get; private set; }
    public string DesktopName { get; private set; } = "";

    /// <summary>BGRA framebuffer, Width*Height*4 bytes. Lock on <see cref="FramebufferLock"/> when reading.</summary>
    public byte[] Framebuffer { get; private set; } = Array.Empty<byte>();
    public object FramebufferLock { get; } = new();

    /// <summary>Raised from the network thread after each complete framebuffer update.</summary>
    public event Action? FramebufferUpdated;
    /// <summary>Raised from the network thread when the remote desktop size changes.</summary>
    public event Action? Resized;
    public event Action<string?>? Disconnected;
    public event Action<string>? ClipboardReceived;
    public event Action? Bell;

    private RfbClient(Stream stream) => _stream = stream;

    public static async Task<RfbClient> ConnectAsync(Stream stream, string? password, CancellationToken ct = default)
    {
        var c = new RfbClient(stream);
        await c.HandshakeAsync(password, ct);
        return c;
    }

    // ------------------------------------------------------------ handshake

    private async Task HandshakeAsync(string? password, CancellationToken ct)
    {
        var version = Encoding.ASCII.GetString(await ReadBytes(12, ct));
        if (!version.StartsWith("RFB ")) throw new InvalidDataException($"Not a VNC server (got '{version.Trim()}').");
        var minor = int.TryParse(version.AsSpan(8, 3), out var m) ? m : 3;
        var useMinor = minor >= 8 ? 8 : minor >= 7 ? 7 : 3;
        await Write(Encoding.ASCII.GetBytes($"RFB 003.00{useMinor}\n"), ct);

        int secType;
        if (useMinor >= 7)
        {
            var count = await ReadU8(ct);
            if (count == 0) throw new IOException("VNC server refused connection: " + await ReadString(ct));
            var types = await ReadBytes(count, ct);
            if (types.Contains((byte)2)) secType = 2;
            else if (types.Contains((byte)1)) secType = 1;
            else throw new NotSupportedException($"No supported VNC security type (server offers {string.Join(",", types)}).");
            await Write(new[] { (byte)secType }, ct);
        }
        else
        {
            secType = (int)await ReadU32(ct);
            if (secType == 0) throw new IOException("VNC server refused connection: " + await ReadString(ct));
        }

        if (secType == 2)
        {
            var challenge = await ReadBytes(16, ct);
            await Write(Des.VncAuthResponse(password ?? "", challenge), ct);
        }

        if (secType == 2 || useMinor >= 8)
        {
            var result = await ReadU32(ct);
            if (result != 0)
            {
                var reason = useMinor >= 8 ? await ReadString(ct) : "authentication failed";
                throw new UnauthorizedAccessException("VNC authentication failed: " + reason);
            }
        }

        await Write(new byte[] { 1 }, ct); // ClientInit: shared

        Width = await ReadU16(ct);
        Height = await ReadU16(ct);
        await ReadBytes(16, ct); // server pixel format, we override it
        DesktopName = await ReadString(ct);
        Framebuffer = new byte[Width * Height * 4];

        // SetPixelFormat: 32bpp, depth 24, little endian, true colour, R<<16 G<<8 B -> memory layout B,G,R,X
        var pf = new byte[20];
        pf[0] = 0;
        pf[4] = 32; pf[5] = 24; pf[6] = 0; pf[7] = 1;
        BinaryPrimitives.WriteUInt16BigEndian(pf.AsSpan(8), 255);
        BinaryPrimitives.WriteUInt16BigEndian(pf.AsSpan(10), 255);
        BinaryPrimitives.WriteUInt16BigEndian(pf.AsSpan(12), 255);
        pf[14] = 16; pf[15] = 8; pf[16] = 0;
        await Write(pf, ct);

        int[] encodings = { EncCopyRect, EncRaw, EncDesktopSize };
        var se = new byte[4 + 4 * encodings.Length];
        se[0] = 2;
        BinaryPrimitives.WriteUInt16BigEndian(se.AsSpan(2), (ushort)encodings.Length);
        for (int i = 0; i < encodings.Length; i++)
            BinaryPrimitives.WriteInt32BigEndian(se.AsSpan(4 + 4 * i), encodings[i]);
        await Write(se, ct);
    }

    // ------------------------------------------------------------ main loop

    public void Start()
    {
        _loop ??= Task.Run(async () =>
        {
            string? error = null;
            try
            {
                await RequestUpdate(false);
                while (!_cts.IsCancellationRequested)
                {
                    var type = await ReadU8(_cts.Token);
                    switch (type)
                    {
                        case 0: await HandleFramebufferUpdate(_cts.Token); break;
                        case 1: // SetColourMapEntries (unused with true colour)
                            await ReadBytes(3, _cts.Token);
                            var n = await ReadU16(_cts.Token);
                            await ReadBytes(n * 6, _cts.Token);
                            break;
                        case 2: Bell?.Invoke(); break;
                        case 3:
                            await ReadBytes(3, _cts.Token);
                            var len = (int)await ReadU32(_cts.Token);
                            var text = Encoding.Latin1.GetString(await ReadBytes(len, _cts.Token));
                            ClipboardReceived?.Invoke(text);
                            break;
                        default:
                            throw new InvalidDataException($"Unknown VNC server message {type}.");
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (EndOfStreamException) { error = "Connection closed by server."; }
            catch (Exception ex) { error = ex.Message; }
            Disconnected?.Invoke(error);
        });
    }

    private async Task HandleFramebufferUpdate(CancellationToken ct)
    {
        await ReadBytes(1, ct);
        var rects = await ReadU16(ct);
        for (int i = 0; i < rects; i++)
        {
            int x = await ReadU16(ct), y = await ReadU16(ct), w = await ReadU16(ct), h = await ReadU16(ct);
            var enc = (int)await ReadU32(ct);
            switch (enc)
            {
                case EncRaw:
                {
                    var size = w * h * 4;
                    var buf = ArrayPool<byte>.Shared.Rent(Math.Max(size, 1));
                    try
                    {
                        await _stream.ReadExactlyAsync(buf.AsMemory(0, size), ct);
                        lock (FramebufferLock)
                        {
                            for (int row = 0; row < h; row++)
                            {
                                if (y + row >= Height) break;
                                var cw = Math.Min(w, Width - x);
                                if (cw <= 0) break;
                                Buffer.BlockCopy(buf, row * w * 4, Framebuffer, ((y + row) * Width + x) * 4, cw * 4);
                            }
                        }
                    }
                    finally { ArrayPool<byte>.Shared.Return(buf); }
                    break;
                }
                case EncCopyRect:
                {
                    int sx = await ReadU16(ct), sy = await ReadU16(ct);
                    lock (FramebufferLock)
                    {
                        var tmp = new byte[w * h * 4];
                        for (int row = 0; row < h; row++)
                            Buffer.BlockCopy(Framebuffer, ((sy + row) * Width + sx) * 4, tmp, row * w * 4, w * 4);
                        for (int row = 0; row < h; row++)
                            Buffer.BlockCopy(tmp, row * w * 4, Framebuffer, ((y + row) * Width + x) * 4, w * 4);
                    }
                    break;
                }
                case EncDesktopSize:
                    lock (FramebufferLock)
                    {
                        Width = w;
                        Height = h;
                        Framebuffer = new byte[w * h * 4];
                    }
                    Resized?.Invoke();
                    break;
                case EncCursorPseudo:
                    await ReadBytes(w * h * 4 + ((w + 7) / 8) * h, ct);
                    break;
                default:
                    throw new NotSupportedException($"VNC server sent unsupported encoding {enc}.");
            }
        }
        FramebufferUpdated?.Invoke();
        await RequestUpdate(true);
    }

    private Task RequestUpdate(bool incremental)
    {
        var msg = new byte[10];
        msg[0] = 3;
        msg[1] = (byte)(incremental ? 1 : 0);
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(6), (ushort)Width);
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(8), (ushort)Height);
        return Write(msg, _cts.Token);
    }

    // ------------------------------------------------------------ input

    public Task SendKeyAsync(uint keysym, bool down)
    {
        var msg = new byte[8];
        msg[0] = 4;
        msg[1] = (byte)(down ? 1 : 0);
        BinaryPrimitives.WriteUInt32BigEndian(msg.AsSpan(4), keysym);
        return SafeWrite(msg);
    }

    /// <summary>buttons: bit0 left, bit1 middle, bit2 right, bit3/4 wheel up/down.</summary>
    public Task SendPointerAsync(int x, int y, byte buttons)
    {
        var msg = new byte[6];
        msg[0] = 5;
        msg[1] = buttons;
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(2), (ushort)Math.Clamp(x, 0, Math.Max(0, Width - 1)));
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(4), (ushort)Math.Clamp(y, 0, Math.Max(0, Height - 1)));
        return SafeWrite(msg);
    }

    public Task SendClipboardAsync(string text)
    {
        var bytes = Encoding.Latin1.GetBytes(text);
        var msg = new byte[8 + bytes.Length];
        msg[0] = 6;
        BinaryPrimitives.WriteUInt32BigEndian(msg.AsSpan(4), (uint)bytes.Length);
        bytes.CopyTo(msg, 8);
        return SafeWrite(msg);
    }

    public async Task SendKeyComboAsync(params uint[] keysyms)
    {
        foreach (var k in keysyms) await SendKeyAsync(k, true);
        foreach (var k in Enumerable.Reverse(keysyms)) await SendKeyAsync(k, false);
    }

    /// <summary>Types text by sending one key press per character (useful for pasting passwords into a login prompt).</summary>
    public async Task TypeTextAsync(string text)
    {
        foreach (var ch in text)
        {
            var sym = KeySyms.FromChar(ch == '\n' ? '\r' : ch);
            await SendKeyAsync(sym, true);
            await SendKeyAsync(sym, false);
        }
    }

    private async Task SafeWrite(byte[] msg)
    {
        try { await Write(msg, _cts.Token); }
        catch { /* disconnect is reported by the receive loop */ }
    }

    // ------------------------------------------------------------ io helpers

    private async Task Write(byte[] data, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await _stream.WriteAsync(data, ct);
            await _stream.FlushAsync(ct);
        }
        finally { _writeLock.Release(); }
    }

    private async Task<byte[]> ReadBytes(int n, CancellationToken ct)
    {
        var b = new byte[n];
        if (n > 0) await _stream.ReadExactlyAsync(b, ct);
        return b;
    }

    private async Task<byte> ReadU8(CancellationToken ct) => (await ReadBytes(1, ct))[0];
    private async Task<ushort> ReadU16(CancellationToken ct) => BinaryPrimitives.ReadUInt16BigEndian(await ReadBytes(2, ct));
    private async Task<uint> ReadU32(CancellationToken ct) => BinaryPrimitives.ReadUInt32BigEndian(await ReadBytes(4, ct));

    private async Task<string> ReadString(CancellationToken ct)
    {
        var len = (int)await ReadU32(ct);
        return Encoding.UTF8.GetString(await ReadBytes(len, ct));
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        await _stream.DisposeAsync();
        if (_loop is not null)
        {
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        }
        _cts.Dispose();
    }
}
