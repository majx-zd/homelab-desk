using System.Text.Json.Serialization;

namespace ProxmoxDesk.Api;

/// <summary>One entry of GET /cluster/resources (node, qemu, lxc, storage, ...).</summary>
public sealed class ClusterResource
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("node")] public string? Node { get; set; }
    [JsonPropertyName("vmid")] public int? VmId { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("status")] public string? Status { get; set; }
    [JsonPropertyName("cpu")] public double Cpu { get; set; }
    [JsonPropertyName("maxcpu")] public double MaxCpu { get; set; }
    [JsonPropertyName("mem")] public long Mem { get; set; }
    [JsonPropertyName("maxmem")] public long MaxMem { get; set; }
    [JsonPropertyName("disk")] public long Disk { get; set; }
    [JsonPropertyName("maxdisk")] public long MaxDisk { get; set; }
    [JsonPropertyName("netin")] public long NetIn { get; set; }
    [JsonPropertyName("netout")] public long NetOut { get; set; }
    [JsonPropertyName("diskread")] public long DiskRead { get; set; }
    [JsonPropertyName("diskwrite")] public long DiskWrite { get; set; }
    [JsonPropertyName("uptime")] public long Uptime { get; set; }
    [JsonPropertyName("template")] public int Template { get; set; }
    [JsonPropertyName("storage")] public string? Storage { get; set; }
    [JsonPropertyName("plugintype")] public string? PluginType { get; set; }
    [JsonPropertyName("content")] public string? Content { get; set; }
    [JsonPropertyName("shared")] public int Shared { get; set; }
    [JsonPropertyName("hastate")] public string? HaState { get; set; }
    [JsonPropertyName("lock")] public string? Lock { get; set; }
    [JsonPropertyName("tags")] public string? Tags { get; set; }
    [JsonPropertyName("pool")] public string? Pool { get; set; }
}

public sealed class PveTask
{
    [JsonPropertyName("upid")] public string Upid { get; set; } = "";
    [JsonPropertyName("node")] public string Node { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("user")] public string? User { get; set; }
    [JsonPropertyName("status")] public string? Status { get; set; }
    [JsonPropertyName("starttime")] public long StartTime { get; set; }
    [JsonPropertyName("endtime")] public long? EndTime { get; set; }

    public string StartText => DateTimeOffset.FromUnixTimeSeconds(StartTime).LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss");
    public string Description => string.IsNullOrEmpty(Id) ? Type : $"{Type} {Id}";
    public bool IsRunning => EndTime is null && string.IsNullOrEmpty(Status);
    public bool IsError => !IsRunning && Status is not null && Status != "OK";
    public string StatusText => IsRunning ? "running…" : (Status ?? "");
}

public sealed class TaskLogLine
{
    [JsonPropertyName("n")] public int N { get; set; }
    [JsonPropertyName("t")] public string T { get; set; } = "";
}

public sealed class Snapshot
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("snaptime")] public long? SnapTime { get; set; }
    [JsonPropertyName("parent")] public string? Parent { get; set; }
    [JsonPropertyName("vmstate")] public int? VmState { get; set; }

    public bool IsCurrent => Name == "current";
    public string TimeText => SnapTime is long t ? DateTimeOffset.FromUnixTimeSeconds(t).LocalDateTime.ToString("yyyy-MM-dd HH:mm") : "";
    public string DisplayName => IsCurrent ? "NOW (current state)" : Name;
    public string RamText => VmState == 1 ? "incl. RAM" : "";
}

public sealed class NodeStatus
{
    [JsonPropertyName("cpuinfo")] public CpuInfo? CpuInfo { get; set; }
    [JsonPropertyName("loadavg")] public string[]? LoadAvg { get; set; }
    [JsonPropertyName("pveversion")] public string? PveVersion { get; set; }
    [JsonPropertyName("kversion")] public string? KernelVersion { get; set; }
    [JsonPropertyName("uptime")] public long Uptime { get; set; }
    [JsonPropertyName("memory")] public UsageInfo? Memory { get; set; }
    [JsonPropertyName("swap")] public UsageInfo? Swap { get; set; }
    [JsonPropertyName("rootfs")] public UsageInfo? RootFs { get; set; }
}

public sealed class CpuInfo
{
    [JsonPropertyName("model")] public string? Model { get; set; }
    [JsonPropertyName("cpus")] public int Cpus { get; set; }
    [JsonPropertyName("sockets")] public int Sockets { get; set; }
    [JsonPropertyName("cores")] public int Cores { get; set; }
}

public sealed class UsageInfo
{
    [JsonPropertyName("total")] public long Total { get; set; }
    [JsonPropertyName("used")] public long Used { get; set; }
    [JsonPropertyName("free")] public long Free { get; set; }
}

public sealed class VncProxyInfo
{
    [JsonPropertyName("port")] public int Port { get; set; }
    [JsonPropertyName("ticket")] public string Ticket { get; set; } = "";
    [JsonPropertyName("user")] public string? User { get; set; }
    [JsonPropertyName("upid")] public string? Upid { get; set; }
}

public sealed class KeyValueEntry
{
    public KeyValueEntry(string key, string value) { Key = key; Value = value; }
    public string Key { get; }
    public string Value { get; }
}
