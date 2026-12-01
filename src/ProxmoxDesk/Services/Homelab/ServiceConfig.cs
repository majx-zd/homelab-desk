namespace ProxmoxDesk.Services.Homelab;

public enum ServiceType { Synology, Jellyfin, WindowsWmi, ServerExporter, Http, Ping, Tcp }

public enum ServiceStatus { Unknown, Up, Warning, Down }

/// <summary>A homelab service to monitor, saved in settings.json.</summary>
public sealed class ServiceConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public ServiceType Type { get; set; } = ServiceType.Http;
    public string Name { get; set; } = "";
    /// <summary>Base URL for Synology / Jellyfin / HTTP, e.g. https://nas.lan:5001</summary>
    public string Url { get; set; } = "";
    /// <summary>Host name or IP for ping / TCP.</summary>
    public string Host { get; set; } = "";
    public int Port { get; set; }
    public string Username { get; set; } = "";
    /// <summary>Password (Synology) or API key (Jellyfin), protected like connection secrets.</summary>
    public string? ProtectedSecret { get; set; }
    public bool AllowSelfSigned { get; set; }
    /// <summary>Synology device token from a 2-step login, protected like the password.</summary>
    public string? ProtectedDeviceId { get; set; }
    /// <summary>HTTP check: text that must appear in the response (optional).</summary>
    public string Keyword { get; set; } = "";
    public int IntervalSeconds { get; set; } = 10;
    public bool Wide { get; set; }
    /// <summary>Show a Remote Desktop button on Windows server tiles.</summary>
    public bool EnableRdp { get; set; } = true;
    public int RdpPort { get; set; } = 3389;

    public static string TypeName(ServiceType t) => t switch
    {
        ServiceType.Synology => "Synology NAS",
        ServiceType.Jellyfin => "Jellyfin",
        ServiceType.ServerExporter => "Windows / Linux server (exporter)",
        ServiceType.WindowsWmi => "Windows server (user + password)",
        ServiceType.Http => "Website / HTTP",
        ServiceType.Ping => "Ping",
        _ => "TCP port",
    };
}
