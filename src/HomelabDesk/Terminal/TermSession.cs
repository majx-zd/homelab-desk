using System.Net.WebSockets;
using System.Text;
using Avalonia.Threading;

namespace ProxmoxDesk.Terminal;

/// <summary>
/// A text console over Proxmox's termproxy (the protocol the web UI's xterm.js uses): authenticate with "user:ticket\n",
/// wait for "OK", then send input as "0:len:data", size as "1:cols:rows:" and a ping "2" every 30 s.
/// Output arrives as raw terminal bytes and is fed into a <see cref="VtScreen"/>.
/// </summary>
public sealed class TermSession : IAsyncDisposable
{
    private readonly ClientWebSocket _ws;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _send = new(1, 1);
    private Task? _loop, _ping;
    private bool _authenticated;
    private readonly List<byte> _early = new();

    public VtScreen Screen { get; }
    public string Title { get; }

    /// <summary>Raised on the UI thread when the screen changed.</summary>
    public event Action? Changed;
    /// <summary>Raised on the UI thread when the connection ends (null = closed normally).</summary>
    public event Action<string?>? Closed;

    private TermSession(ClientWebSocket ws, string title, int cols, int rows)
    {
        _ws = ws;
        Title = title;
        Screen = new VtScreen(cols, rows);
        Screen.Reply += r => _ = SendInputAsync(r);
    }

    public static async Task<TermSession> StartAsync(ClientWebSocket ws, string user, string ticket, string title, int cols = 100, int rows = 30)
    {
        var s = new TermSession(ws, title, cols, rows);
        await s.SendRawAsync(Encoding.UTF8.GetBytes($"{user}:{ticket}\n"));
        s._loop = Task.Run(s.ReceiveLoop);
        s._ping = Task.Run(s.PingLoop);
        await s.ResizeAsync(cols, rows);
        return s;
    }

    private async Task ReceiveLoop()
    {
        string? error = null;
        var buf = new byte[65536];
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var r = await _ws.ReceiveAsync(buf, _cts.Token);
                if (r.MessageType == WebSocketMessageType.Close) break;
                if (r.Count == 0) continue;
                byte[] data = buf[..r.Count];
                if (!_authenticated)
                {
                    // the first reply is "OK" (anything else is an error message)
                    _early.AddRange(data);
                    if (_early.Count < 2) continue;
                    if (_early[0] != 'O' || _early[1] != 'K')
                    {
                        error = "Terminal login failed: " + Encoding.UTF8.GetString(_early.ToArray()).Trim();
                        break;
                    }
                    _authenticated = true;
                    data = _early.Skip(2).ToArray();
                }
                lock (Screen) Screen.Feed(data);
                Dispatcher.UIThread.Post(() => Changed?.Invoke(), DispatcherPriority.Render);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { error = ex.Message; }
        var e = error;
        Dispatcher.UIThread.Post(() => Closed?.Invoke(e));
    }

    private async Task PingLoop()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), _cts.Token);
                await SendRawAsync("2"u8.ToArray());
            }
        }
        catch { }
    }

    private async Task SendRawAsync(byte[] data)
    {
        await _send.WaitAsync();
        try
        {
            if (_ws.State == WebSocketState.Open)
                await _ws.SendAsync(data, WebSocketMessageType.Binary, true, _cts.Token);
        }
        catch { /* reported by the receive loop */ }
        finally { _send.Release(); }
    }

    public Task SendInputAsync(string text)
    {
        if (string.IsNullOrEmpty(text)) return Task.CompletedTask;
        var bytes = Encoding.UTF8.GetBytes(text);
        var head = Encoding.ASCII.GetBytes($"0:{bytes.Length}:");
        return SendRawAsync(head.Concat(bytes).ToArray());
    }

    public Task ResizeAsync(int cols, int rows)
    {
        lock (Screen) Screen.Resize(cols, rows);
        return SendRawAsync(Encoding.ASCII.GetBytes($"1:{cols}:{rows}:"));
    }

    /// <summary>Pastes text: line endings become CR, wrapped in bracketed-paste markers when the program asked for them.</summary>
    public Task PasteAsync(string text)
    {
        text = text.Replace("\r\n", "\r").Replace('\n', '\r');
        return SendInputAsync(Screen.BracketedPaste ? $"\x1b[200~{text}\x1b[201~" : text);
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { if (_ws.State == WebSocketState.Open) await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        _ws.Dispose();
        if (_loop is not null) try { await _loop.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
    }
}
