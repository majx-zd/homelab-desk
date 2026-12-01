using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ProxmoxDesk.Services.Homelab;

/// <summary>
/// Opens a native Remote Desktop session to a Windows server tile.
/// On Windows: stores the credentials in Windows Credential Manager (TERMSRV/host, like mstsc's own "Remember me")
/// and starts mstsc with a generated .rdp file. Elsewhere: starts xfreerdp if installed.
/// </summary>
public static class RdpLauncher
{
    public static bool Supports(ServiceType t) => t is ServiceType.WindowsWmi or ServiceType.ServerExporter;

    /// <summary>Host to connect to: the WMI host, or the host part of the exporter URL.</summary>
    public static string Host(ServiceConfig c)
    {
        if (c.Type == ServiceType.WindowsWmi || string.IsNullOrWhiteSpace(c.Url)) return c.Host.Trim();
        return Uri.TryCreate(MonitorFactory.BaseUrl(c), UriKind.Absolute, out var u) ? u.Host : c.Url.Trim();
    }

    /// <returns>null on success, otherwise an error to show.</returns>
    public static string? Launch(ServiceConfig c, string? password)
    {
        var host = Host(c);
        if (host.Length == 0) return "No host configured.";
        var port = c.RdpPort > 0 ? c.RdpPort : 3389;
        var target = port == 3389 ? host : $"{host}:{port}";
        var user = c.Username.Trim();
        if (!WmiMonitor.PortOpen(host, port))
            return $"{host} doesn't answer on RDP port {port}.\n\n" +
                   (Platform.IsMobile ? "Check that Tailscale is connected on this phone. " : "") +
                   "On the server: turn on Remote Desktop (Settings › System › Remote Desktop, or sysdm.cpl › Remote), and allow it through the firewall for all networks. " +
                   "Over Tailscale the network usually counts as 'Public', and the built-in rule may only allow the local subnet. In an admin PowerShell on the server:\n\n" +
                   "Enable-NetFirewallRule -DisplayGroup 'Remote Desktop'\nSet-NetFirewallRule -DisplayGroup 'Remote Desktop' -RemoteAddress Any\n\n" +
                   "Also check that Tailscale is connected on both machines.";

        if (Platform.LaunchRdp is { } hook)
            return hook(new RdpRequest(c.Name, host, port, user, password, c.RdpFullScreen));

        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (user.Length > 0 && !string.IsNullOrEmpty(password))
                    SaveCredential($"TERMSRV/{host}", user, password);

                var dir = Path.Combine(Path.GetTempPath(), "HomelabDesk");
                Directory.CreateDirectory(dir);
                var safe = string.Concat(c.Name.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
                var file = Path.Combine(dir, $"{safe}.rdp");
                // Size the session to this PC's screen. Without explicit sizes mstsc picks a small default desktop and
                // its window can't grow past it (no maximize, no dragging bigger).
                int sw = GetSystemMetrics(0), sh = GetSystemMetrics(1);
                if (sw < 800 || sh < 600) { sw = 1920; sh = 1080; }
                var lines = new List<string>
                {
                    $"full address:s:{target}",
                    c.RdpFullScreen ? "screen mode id:i:2" : "screen mode id:i:1",
                    $"desktopwidth:i:{sw}",
                    $"desktopheight:i:{sh}",
                    // windowed: start maximized (show state 3); resizing then changes the remote resolution
                    $"winposstr:s:0,{(c.RdpFullScreen ? 1 : 3)},0,0,{sw},{sh}",
                    "dynamic resolution:i:1",
                    "smart sizing:i:0",
                    "displayconnectionbar:i:1",
                    "use multimon:i:0",
                    "redirectclipboard:i:1",
                    "authentication level:i:2",
                    "prompt for credentials:i:0",
                    "autoreconnection enabled:i:1",
                };
                if (user.Length > 0) lines.Add($"username:s:{user}");
                File.WriteAllLines(file, lines);
                Process.Start(new ProcessStartInfo("mstsc.exe") { ArgumentList = { file }, UseShellExecute = false });
                return null;
            }

            var psi = new ProcessStartInfo("xfreerdp") { UseShellExecute = false };
            psi.ArgumentList.Add($"/v:{target}");
            if (user.Length > 0) psi.ArgumentList.Add($"/u:{user}");
            if (!string.IsNullOrEmpty(password)) psi.ArgumentList.Add($"/p:{password}");
            psi.ArgumentList.Add(c.RdpFullScreen ? "/f" : "/dynamic-resolution");
            psi.ArgumentList.Add("+clipboard");
            Process.Start(psi);
            return null;
        }
        catch (Exception ex)
        {
            return OperatingSystem.IsWindows() ? $"Couldn't start Remote Desktop: {ex.Message}" : $"Couldn't start xfreerdp ({ex.Message}). Install FreeRDP to use Remote Desktop on this OS.";
        }
    }

    // ------------------------------------------------------------ Credential Manager

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CREDENTIAL
    {
        public uint Flags;
        public uint Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string UserName;
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite(ref CREDENTIAL credential, uint flags);

    private const uint CRED_TYPE_DOMAIN_PASSWORD = 2;
    private const uint CRED_PERSIST_LOCAL_MACHINE = 2;

    private static void SaveCredential(string target, string user, string password)
    {
        var blob = Marshal.StringToCoTaskMemUni(password);
        try
        {
            var cred = new CREDENTIAL
            {
                Type = CRED_TYPE_DOMAIN_PASSWORD,
                TargetName = target,
                UserName = user,
                CredentialBlob = blob,
                CredentialBlobSize = (uint)(password.Length * 2),
                Persist = CRED_PERSIST_LOCAL_MACHINE,
                Comment = "Saved by Homelab Desk for Remote Desktop",
            };
            if (!CredWrite(ref cred, 0))
                throw new InvalidOperationException($"CredWrite failed ({Marshal.GetLastWin32Error()})");
        }
        finally { Marshal.ZeroFreeCoTaskMemUnicode(blob); }
    }
}
