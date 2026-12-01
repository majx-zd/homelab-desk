namespace ProxmoxDesk.Services.Homelab;

public enum ServiceType { Synology, Jellyfin, MikroTik, Tailscale, WindowsWmi, ServerExporter, Http, Ping, Tcp, Proxmox }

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

    // ---- tile layout (Customize tile)
    /// <summary>"small", "normal", "wide", "xwide"; empty = from <see cref="Wide"/>.</summary>
    public string Size { get; set; } = "";
    public bool ShowValue { get; set; } = true;
    public bool ShowSubtitle { get; set; } = true;
    public bool ShowBar { get; set; } = true;
    public bool ShowGraph { get; set; } = true;
    public bool LargeGraph { get; set; }
    public bool ShowFooter { get; set; } = true;
    /// <summary>Sections in display order with visibility. Sections not listed are shown after these.</summary>
    public List<RowPref> RowLayout { get; set; } = new();
    /// <summary>Position on the Overview (pixels from the top-left). Null = placed automatically.</summary>
    public double? X { get; set; }
    public double? Y { get; set; }

    public string EffectiveSize => Size.Length > 0 ? Size : Wide ? "wide" : "normal";

    public void CopyLayoutFrom(ServiceConfig o)
    {
        Size = o.Size; ShowValue = o.ShowValue; ShowSubtitle = o.ShowSubtitle; ShowBar = o.ShowBar; ShowGraph = o.ShowGraph;
        LargeGraph = o.LargeGraph; ShowFooter = o.ShowFooter; RowLayout = o.RowLayout.Select(r => new RowPref { Group = r.Group, Visible = r.Visible }).ToList();
    }
    /// <summary>Show a Remote Desktop button on Windows server tiles.</summary>
    public bool EnableRdp { get; set; } = true;
    public int RdpPort { get; set; } = 3389;
    /// <summary>Open Remote Desktop full screen (true) or in a maximized, resizable window (false).</summary>
    public bool RdpFullScreen { get; set; } = true;

    /// <summary>
    /// An exporter/WMI/HTTP tile pointed at port 8006 is a Proxmox server added with the wrong type:
    /// turn it into a Proxmox VE tile that uses the Proxmox tab's login. Returns true if it changed.
    /// </summary>
    public bool FixProxmoxType()
    {
        if (Type is not (ServiceType.ServerExporter or ServiceType.WindowsWmi or ServiceType.Http)) return false;
        var addr = Type == ServiceType.WindowsWmi ? $"{Host}:{Port}" : Url;
        if (!System.Text.RegularExpressions.Regex.IsMatch(addr, @":8006(\b|/|$)")) return false;
        Type = ServiceType.Proxmox;
        if (Url.Length == 0) Url = $"https://{Host}:8006";
        Username = ""; ProtectedSecret = null;   // those were Windows credentials
        AllowSelfSigned = true;
        RowLayout.Clear();
        return true;
    }

    public static string TypeName(ServiceType t) => t switch
    {
        ServiceType.Proxmox => "Proxmox VE",
        ServiceType.Synology => "Synology NAS",
        ServiceType.Jellyfin => "Jellyfin",
        ServiceType.MikroTik => "MikroTik router",
        ServiceType.Tailscale => "Tailscale",
        ServiceType.ServerExporter => "Windows / Linux server (exporter)",
        ServiceType.WindowsWmi => "Windows server (user + password)",
        ServiceType.Http => "Website / HTTP",
        ServiceType.Ping => "Ping",
        _ => "TCP port",
    };
}

/// <summary>One section of a homelab tile (e.g. "Drives") and whether it's shown.</summary>
public sealed class RowPref
{
    public string Group { get; set; } = "";
    public bool Visible { get; set; } = true;
}
