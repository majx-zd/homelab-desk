using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace ProxmoxDesk.Vnc;

/// <summary>
/// Small RFB 3.8 (VNC) client: VNC/None auth, 32-bit BGRX true colour; Tight (with JPEG), ZRLE, Raw, CopyRect and DesktopSize encodings.
/// Works over any Stream; for Proxmox it runs over the vncwebsocket.
/// </summary>
public sealed class RfbClient : IAsyncDisposable
{
    private const int EncRaw = 0, EncCopyRect = 1, EncTight = 7, EncZrle = 16, EncDesktopSize = -223, EncCursorPseudo = -239, EncExtDesktopSize = -308;
    private const int EncJpegQuality6 = -32 + 6, EncCompressLevel6 = -256 + 6;

    private readonly ZlibFeed _zrle = new();
    private readonly ZlibFeed[] _tight = { new(), new(), new(), new() };

    /// <summary>Bytes received from the server since connecting (for the status line).</summary>
    public long BytesReceived { get; private set; }
    public RfbEncodingMode Mode { get; private set; }

    private readonly Stream _stream;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private Task? _loop;

    /// <summary>True once the server has said it supports ExtendedDesktopSize, i.e. the guest display can be resized from here
    /// (QEMU with a VirtIO-GPU / QXL display and a guest driver that follows it).</summary>
    public bool CanResize { get; private set; }
    /// <summary>Raised when the server answers a resize request: null = accepted, otherwise the reason it was refused.</summary>
    public event Action<string?>? ResizeResult;
    /// <summary>Raised once, from the network thread, when the server first reports ExtendedDesktopSize.</summary>
    public event Action? ResizeSupported;
    private uint _screenId, _screenFlags;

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
        => await ConnectAsync(stream, password, RfbEncodingMode.Auto, ct);

    public static async Task<RfbClient> ConnectAsync(Stream stream, string? password, RfbEncodingMode mode, CancellationToken ct = default)
    {
        var c = new RfbClient(stream) { Mode = mode };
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

        int[] encodings = Mode switch
        {
            RfbEncodingMode.Auto => new[] { EncTight, EncZrle, EncCopyRect, EncRaw, EncExtDesktopSize, EncDesktopSize, EncJpegQuality6, EncCompressLevel6 },
            RfbEncodingMode.Lossless => new[] { EncZrle, EncCopyRect, EncRaw, EncExtDesktopSize, EncDesktopSize },
            _ => new[] { EncCopyRect, EncRaw, EncExtDesktopSize, EncDesktopSize },
        };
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
                        BytesReceived += size;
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
                case EncZrle:
                {
                    var len = (int)await ReadU32(ct);
                    _zrle.Add(await ReadBytes(len, ct));
                    lock (FramebufferLock) DecodeZrle(x, y, w, h);
                    break;
                }
                case EncTight:
                    await DecodeTight(x, y, w, h, ct);
                    break;
                case EncDesktopSize:
                    lock (FramebufferLock)
                    {
                        Width = w;
                        Height = h;
                        Framebuffer = new byte[w * h * 4];
                    }
                    Resized?.Invoke();
                    break;
                case EncExtDesktopSize:
                {
                    // x = reason (0 server, 1 this client, 2 another client), y = status for client requests
                    var count = await ReadU8(ct);
                    await ReadBytes(3, ct);
                    for (int sc = 0; sc < count; sc++)
                    {
                        var id = await ReadU32(ct);
                        await ReadBytes(8, ct);
                        var flags = await ReadU32(ct);
                        if (sc == 0) { _screenId = id; _screenFlags = flags; }
                    }
                    if (!CanResize) { CanResize = true; ResizeSupported?.Invoke(); }
                    if (x == 1)
                        ResizeResult?.Invoke(y switch
                        {
                            0 => null,
                            1 => "resizing isn't allowed for this VM",
                            2 => "out of resources",
                            3 => "the guest display doesn't support that size",
                            _ => $"refused (status {y})",
                        });
                    if (w > 0 && h > 0 && (w != Width || h != Height))
                    {
                        lock (FramebufferLock)
                        {
                            Width = w;
                            Height = h;
                            Framebuffer = new byte[w * h * 4];
                        }
                        Resized?.Invoke();
                    }
                    break;
                }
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

    // ------------------------------------------------------------ ZRLE

    /// <summary>CPIXEL for 32bpp depth 24 little endian is 3 bytes in memory order: B, G, R.</summary>
    private void Put(int px, int py, byte b, byte g, byte r)
    {
        if ((uint)px >= (uint)Width || (uint)py >= (uint)Height) return;
        var o = (py * Width + px) * 4;
        Framebuffer[o] = b; Framebuffer[o + 1] = g; Framebuffer[o + 2] = r; Framebuffer[o + 3] = 255;
    }

    private void FillRect(int x, int y, int w, int h, byte b, byte g, byte r)
    {
        for (int j = 0; j < h; j++)
            for (int i = 0; i < w; i++) Put(x + i, y + j, b, g, r);
    }

    private void DecodeZrle(int x, int y, int w, int h)
    {
        var z = _zrle;
        Span<byte> pal = stackalloc byte[128 * 3];
        for (int ty = y; ty < y + h; ty += 64)
        {
            var th = Math.Min(64, y + h - ty);
            for (int tx = x; tx < x + w; tx += 64)
            {
                var tw = Math.Min(64, x + w - tx);
                int sub = z.ReadByte();
                if (sub == 0)
                {
                    var raw = z.Read(tw * th * 3);
                    for (int j = 0, k = 0; j < th; j++)
                        for (int i = 0; i < tw; i++, k += 3) Put(tx + i, ty + j, raw[k], raw[k + 1], raw[k + 2]);
                }
                else if (sub == 1)
                {
                    var c = z.Read(3);
                    FillRect(tx, ty, tw, th, c[0], c[1], c[2]);
                }
                else if (sub <= 16)
                {
                    z.Read(pal[..(sub * 3)]);
                    int bits = sub == 2 ? 1 : sub <= 4 ? 2 : 4;
                    int rowBytes = (tw * bits + 7) / 8;
                    var data = z.Read(rowBytes * th);
                    for (int j = 0; j < th; j++)
                        for (int i = 0; i < tw; i++)
                        {
                            int bit = i * bits;
                            int v = (data[j * rowBytes + bit / 8] >> (8 - bits - bit % 8)) & ((1 << bits) - 1);
                            Put(tx + i, ty + j, pal[v * 3], pal[v * 3 + 1], pal[v * 3 + 2]);
                        }
                }
                else if (sub == 128 || sub >= 130)
                {
                    int palSize = sub - 128;
                    if (palSize > 0) z.Read(pal[..(palSize * 3)]);
                    int n = 0, total = tw * th;
                    while (n < total)
                    {
                        byte cb, cg, cr; int run = 1;
                        if (palSize == 0)
                        {
                            cb = z.ReadByte(); cg = z.ReadByte(); cr = z.ReadByte();
                            run = RunLength(z);
                        }
                        else
                        {
                            int idx = z.ReadByte();
                            if ((idx & 128) != 0) run = RunLength(z);
                            idx &= 127;
                            cb = pal[idx * 3]; cg = pal[idx * 3 + 1]; cr = pal[idx * 3 + 2];
                        }
                        for (int k = 0; k < run && n < total; k++, n++) Put(tx + n % tw, ty + n / tw, cb, cg, cr);
                    }
                }
                else throw new InvalidDataException($"Bad ZRLE subencoding {sub}.");
            }
        }
    }

    private static int RunLength(ZlibFeed z)
    {
        int len = 1, b;
        do { b = z.ReadByte(); len += b; } while (b == 255);
        return len;
    }

    // ------------------------------------------------------------ Tight

    private async Task<int> ReadCompactLength(CancellationToken ct)
    {
        int b = await ReadU8(ct), len = b & 0x7F;
        if ((b & 0x80) != 0)
        {
            b = await ReadU8(ct); len |= (b & 0x7F) << 7;
            if ((b & 0x80) != 0) { b = await ReadU8(ct); len |= b << 14; }
        }
        return len;
    }

    private async Task DecodeTight(int x, int y, int w, int h, CancellationToken ct)
    {
        int cc = await ReadU8(ct);
        for (int i = 0; i < 4; i++) if ((cc & (1 << i)) != 0) _tight[i].Reset();
        int comp = cc >> 4;
        if (comp == 8)
        {
            var c = await ReadBytes(3, ct);   // TPIXEL: R, G, B
            lock (FramebufferLock) FillRect(x, y, w, h, c[2], c[1], c[0]);
            return;
        }
        if (comp == 9)
        {
            var jpeg = await ReadBytes(await ReadCompactLength(ct), ct);
            DrawJpeg(x, y, w, h, jpeg);
            return;
        }
        if (comp > 9) throw new InvalidDataException($"Unsupported Tight compression {comp}.");

        int stream = comp & 3, filter = (comp & 4) != 0 ? await ReadU8(ct) : 0;
        byte[]? palette = null;
        int dataSize;
        if (filter == 1)
        {
            int n = await ReadU8(ct) + 1;
            palette = await ReadBytes(n * 3, ct);
            dataSize = (n == 2 ? (w + 7) / 8 : w) * h;
        }
        else dataSize = w * h * 3;

        byte[] data;
        if (dataSize < 12) data = await ReadBytes(dataSize, ct);
        else
        {
            var compressed = await ReadBytes(await ReadCompactLength(ct), ct);
            _tight[stream].Add(compressed);
            data = _tight[stream].Read(dataSize);
        }

        lock (FramebufferLock)
        {
            if (palette is not null)
            {
                int n = palette.Length / 3;
                for (int j = 0; j < h; j++)
                    for (int i = 0; i < w; i++)
                    {
                        int idx = n == 2 ? (data[j * ((w + 7) / 8) + i / 8] >> (7 - i % 8)) & 1 : data[j * w + i];
                        if (idx >= n) idx = 0;
                        Put(x + i, y + j, palette[idx * 3 + 2], palette[idx * 3 + 1], palette[idx * 3]);
                    }
            }
            else if (filter == 2)
            {
                // gradient: each component predicted from left + above - above-left
                var prev = new int[w * 3];
                var cur = new int[w * 3];
                for (int j = 0; j < h; j++)
                {
                    for (int i = 0; i < w; i++)
                        for (int c = 0; c < 3; c++)
                        {
                            int left = i > 0 ? cur[(i - 1) * 3 + c] : 0;
                            int up = prev[i * 3 + c];
                            int upLeft = i > 0 ? prev[(i - 1) * 3 + c] : 0;
                            int p = Math.Clamp(left + up - upLeft, 0, 255);
                            cur[i * 3 + c] = (p + data[(j * w + i) * 3 + c]) & 0xFF;
                        }
                    for (int i = 0; i < w; i++) Put(x + i, y + j, (byte)cur[i * 3 + 2], (byte)cur[i * 3 + 1], (byte)cur[i * 3]);
                    (prev, cur) = (cur, prev);
                }
            }
            else
            {
                for (int j = 0, k = 0; j < h; j++)
                    for (int i = 0; i < w; i++, k += 3) Put(x + i, y + j, data[k + 2], data[k + 1], data[k]);
            }
        }
    }

    private void DrawJpeg(int x, int y, int w, int h, byte[] jpeg)
    {
        using var bmp = SkiaSharp.SKBitmap.Decode(jpeg);
        if (bmp is null) return;
        using var bgra = bmp.ColorType == SkiaSharp.SKColorType.Bgra8888 ? null : bmp.Copy(SkiaSharp.SKColorType.Bgra8888);
        var src = bgra ?? bmp;
        var px = src.GetPixelSpan();
        int cw = Math.Min(w, src.Width), ch = Math.Min(h, src.Height);
        lock (FramebufferLock)
        {
            for (int j = 0; j < ch; j++)
            {
                if (y + j >= Height) break;
                var n = Math.Min(cw, Width - x);
                if (n <= 0) break;
                px.Slice(j * src.RowBytes, n * 4).CopyTo(Framebuffer.AsSpan(((y + j) * Width + x) * 4));
            }
        }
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

    /// <summary>Asks the guest to change its display resolution (SetDesktopSize). Only works when <see cref="CanResize"/>.</summary>
    public Task RequestDesktopSizeAsync(int width, int height)
    {
        var msg = new byte[8 + 16];
        msg[0] = 251;
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(2), (ushort)Math.Clamp(width, 320, 8192));
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(4), (ushort)Math.Clamp(height, 200, 8192));
        msg[6] = 1; // one screen
        BinaryPrimitives.WriteUInt32BigEndian(msg.AsSpan(8), _screenId);
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(16), (ushort)Math.Clamp(width, 320, 8192));
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(18), (ushort)Math.Clamp(height, 200, 8192));
        BinaryPrimitives.WriteUInt32BigEndian(msg.AsSpan(20), _screenFlags);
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
        BytesReceived += n;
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
