namespace ProxmoxDesk.Services;

/// <summary>What a Remote Desktop launch needs, independent of the client that opens it.</summary>
public sealed record RdpRequest(string Name, string Host, int Port, string User, string? Password, bool FullScreen);

/// <summary>
/// Things that differ between the desktop app and the Android app. The desktop app keeps the defaults
/// (mstsc / Windows Terminal / DPAPI); the Android app sets these hooks at start-up.
/// </summary>
public static class Platform
{
    /// <summary>True on phones and tablets (Android): single-view UI, touch, no child processes.</summary>
    public static bool IsMobile { get; set; }

    /// <summary>Opens a Remote Desktop session in another app. Returns null on success, else an error to show. Null hook = desktop launcher.</summary>
    public static Func<RdpRequest, string?>? LaunchRdp { get; set; }

    /// <summary>Opens an SSH session (user, host, port) in another app. Returns null on success, else an error. Null hook = desktop launcher.</summary>
    public static Func<string, string, int, string?>? LaunchSsh { get; set; }

    /// <summary>Encrypts saved secrets (Android keystore). Null = DPAPI on Windows, base64 elsewhere.</summary>
    public static Func<byte[], byte[]>? ProtectBytes { get; set; }
    public static Func<byte[], byte[]>? UnprotectBytes { get; set; }

    /// <summary>Phone: hides (true) or shows the status and navigation bars, for the full-screen console.</summary>
    public static Action<bool>? SetImmersive { get; set; }

    /// <summary>Where settings are kept (Android: the app's private files folder). Null = %APPDATA% / ~/.config.</summary>
    public static string? DataDirectory { get; set; }

    /// <summary>"this phone" or "this PC", for messages.</summary>
    public static string ThisDevice => IsMobile ? "this phone" : "this PC";

    /// <summary>Where SSH sessions open, for buttons and hints.</summary>
    public static string SshTarget => IsMobile ? "your SSH app (Termius, JuiceSSH, ConnectBot…)" : OperatingSystem.IsWindows() ? "Windows Terminal" : "a terminal";
}
