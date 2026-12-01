// Checks the VNC console's touch gestures without a phone: a fake VNC server records what a tap, long press,
// drag, two-finger swipe and pinch send. Run: dotnet run --project tools/touch-test

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using ProxmoxDesk.Controls;
using ProxmoxDesk.Vnc;

// Fake RFB server: no auth, 1000x500, records PointerEvent / KeyEvent messages.
var events = new ConcurrentQueue<string>();
var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
var port = ((IPEndPoint)listener.LocalEndpoint).Port;
_ = Task.Run(async () =>
{
    using var c = await listener.AcceptTcpClientAsync();
    var s = c.GetStream();
    async Task<byte[]> Read(int n) { var b = new byte[n]; await s.ReadExactlyAsync(b); return b; }
    await s.WriteAsync("RFB 003.008\n"u8.ToArray()); await Read(12);
    await s.WriteAsync(new byte[] { 1, 1 }); await Read(1);
    await s.WriteAsync(new byte[4]); await Read(1);
    var init = new byte[24 + 4];
    BinaryPrimitives.WriteUInt16BigEndian(init, 1000); BinaryPrimitives.WriteUInt16BigEndian(init.AsSpan(2), 500);
    init[4] = 32; init[5] = 24; init[7] = 1; BinaryPrimitives.WriteUInt16BigEndian(init.AsSpan(8), 255); BinaryPrimitives.WriteUInt16BigEndian(init.AsSpan(10), 255); BinaryPrimitives.WriteUInt16BigEndian(init.AsSpan(12), 255); init[14] = 16; init[15] = 8; init[16] = 0;
    BinaryPrimitives.WriteUInt32BigEndian(init.AsSpan(20), 4); "test"u8.CopyTo(init.AsSpan(24));
    await s.WriteAsync(init);
    while (true)
    {
        var t = (await Read(1))[0];
        switch (t)
        {
            case 0: await Read(19); break;
            case 2: { var h = await Read(3); int n = BinaryPrimitives.ReadUInt16BigEndian(h.AsSpan(1)); await Read(4 * n); break; }
            case 3: await Read(9); break;
            case 4: { var b = await Read(7); events.Enqueue($"key {(b[0] == 1 ? "down" : "up")} 0x{BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(3)):x}"); break; }
            case 5: { var b = await Read(5); events.Enqueue($"ptr {BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(1))},{BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(3))} btn={b[0]}"); break; }
            case 6: { var b = await Read(7); await Read((int)BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(3))); break; }
            case 251: { var b = await Read(7); await Read(16 * b[5]); break; }
            case 150: await Read(9); break;
            case 248: { await Read(3); break; }
            default: events.Enqueue($"unknown {t}"); return;
        }
    }
});

Console.WriteLine("setup"); AppBuilder.Configure<Application>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
var tcp = new TcpClient(); tcp.Connect(IPAddress.Loopback, port);
var client = Task.Run(() => RfbClient.ConnectAsync(tcp.GetStream(), null)).GetAwaiter().GetResult();
Console.WriteLine($"connected {client.Width}x{client.Height}");

var view = new VncView { Client = client };
var win = new Window { Width = 500, Height = 250, Content = view };   // fit: scale 0.5, picture fills 500x250
win.Show();
Dispatcher.UIThread.RunJobs(); win.UpdateLayout(); Dispatcher.UIThread.RunJobs();

ulong ts = 0;
void Down(IPointer p, double x, double y) => view.RaiseEvent(new PointerPressedEventArgs(view, p, win, new Point(x, y), ts++, new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None));
void Move(IPointer p, double x, double y) => view.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, view, p, win, new Point(x, y), ts++, new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other), KeyModifiers.None));
void Up(IPointer p, double x, double y) => view.RaiseEvent(new PointerReleasedEventArgs(view, p, win, new Point(x, y), ts++, new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, MouseButton.Left));
void Settle(int ms = 200) { var end = DateTime.Now.AddMilliseconds(ms); while (DateTime.Now < end) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(10); } }
void Dump(string title) { Console.WriteLine($"--- {title}"); while (events.TryDequeue(out var e)) Console.WriteLine("  " + e); }
Settle(); Dump("connect");

var f1 = new Pointer(Pointer.GetNextFreeId(), PointerType.Touch, true);
var f2 = new Pointer(Pointer.GetNextFreeId(), PointerType.Touch, false);

Down(f1, 100, 50); Settle(80); Up(f1, 100, 50); Settle(); Dump("tap at 100,50 (expect click at 200,100 btn 1)");
Down(f1, 250, 125); Settle(800); Up(f1, 250, 125); Settle(); Dump("long press at 250,125 (expect right click btn 4 at 500,250)");
Down(f1, 50, 50); Settle(50); Move(f1, 80, 60); Move(f1, 120, 80); Up(f1, 120, 80); Settle(); Dump("drag 50,50 -> 120,80 (expect btn1 from 100,100 to 240,160 then release)");
Down(f1, 200, 100); Down(f2, 300, 100); for (int i = 1; i <= 5; i++) { Move(f1, 200, 100 + i * 15); Move(f2, 300, 100 + i * 15); } Up(f1, 200, 175); Up(f2, 300, 175); Settle(); Dump("two-finger swipe down (expect wheel btn 8 pulses, no clicks)");
Down(f1, 200, 125); Down(f2, 300, 125); for (int i = 1; i <= 5; i++) { Move(f1, 200 - i * 20, 125); Move(f2, 300 + i * 20, 125); } Up(f1, 100, 125); Up(f2, 400, 125); Settle(); Dump("pinch out around 250,125 (expect no pointer events; zoom in)");
Down(f1, 250, 125); Settle(50); Up(f1, 250, 125); Settle(); Dump("tap at centre after zoom (expect click still at ~500,250, the zoom centre)");
Down(f1, 0, 0); Settle(50); Up(f1, 0, 0); Settle(); Dump("tap top-left after zoom x3 (expect ~ 333,166)");
view.SendText("Hi", KeyModifiers.None); view.SendKey(Key.Enter, KeyModifiers.None); view.SendText("c", KeyModifiers.Control); Settle(300); Dump("keys: Hi, Enter, Ctrl+C");
