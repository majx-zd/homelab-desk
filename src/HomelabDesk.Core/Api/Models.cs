using System.Text.Json;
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
    [JsonPropertyName("boot-info")] public BootInfo? BootInfo { get; set; }
    [JsonPropertyName("current-kernel")] public JsonElement CurrentKernel { get; set; }
}

public sealed class CpuInfo
{
    [JsonPropertyName("model")] public string? Model { get; set; }
    [JsonPropertyName("cpus")] public int Cpus { get; set; }
    [JsonPropertyName("sockets")] public int Sockets { get; set; }
    [JsonPropertyName("cores")] public int Cores { get; set; }
    /// <summary>Clock in MHz as text, e.g. "3600.000" (the nominal/last-read clock, not live per core).</summary>
    [JsonPropertyName("mhz")] public string? Mhz { get; set; }
}

public sealed class BootInfo
{
    [JsonPropertyName("mode")] public string? Mode { get; set; }
    [JsonPropertyName("secureboot")] public int? SecureBoot { get; set; }
}

/// <summary>A physical disk from nodes/{node}/disks/list.</summary>
public sealed class NodeDisk
{
    [JsonPropertyName("devpath")] public string DevPath { get; set; } = "";
    [JsonPropertyName("model")] public string? Model { get; set; }
    [JsonPropertyName("vendor")] public string? Vendor { get; set; }
    [JsonPropertyName("serial")] public string? Serial { get; set; }
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("health")] public string? Health { get; set; }
    [JsonPropertyName("wearout")] public JsonElement Wearout { get; set; }
    [JsonPropertyName("rpm")] public JsonElement Rpm { get; set; }
    [JsonPropertyName("used")] public string? Used { get; set; }

    /// <summary>Life left in percent (Proxmox "wearout"), null when unknown.</summary>
    public int? LifeLeft => Wearout.ValueKind == JsonValueKind.Number ? Wearout.GetInt32()
        : Wearout.ValueKind == JsonValueKind.String && int.TryParse(Wearout.GetString(), out var w) ? w : null;
    public int? RpmValue => Rpm.ValueKind == JsonValueKind.Number ? Rpm.GetInt32() : null;
    public string Name => DevPath.Replace("/dev/", "");
}

/// <summary>A PCI device from nodes/{node}/hardware/pci.</summary>
public sealed class PciDevice
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("class")] public string? Class { get; set; }
    [JsonPropertyName("vendor_name")] public string? VendorName { get; set; }
    [JsonPropertyName("device_name")] public string? DeviceName { get; set; }
    [JsonPropertyName("subsystem_device_name")] public string? SubsystemName { get; set; }

    /// <summary>GPU, NIC, Storage, USB … from the PCI class code.</summary>
    public string Kind => (Class ?? "").Replace("0x", "") switch
    {
        var c when c.StartsWith("03") => "GPU",
        var c when c.StartsWith("02") => "Network",
        var c when c.StartsWith("01") => "Storage",
        var c when c.StartsWith("0c03") => "USB",
        var c when c.StartsWith("04") => "Audio",
        _ => "Other",
    };
    public string Text => $"{ShortVendor(VendorName)} {DeviceName}".Trim();

    private static string ShortVendor(string? v) => System.Text.RegularExpressions.Regex.Replace(v ?? "",
        @"\s*(,?\s*Inc\.?|Corporation|Corp\.?|Co\.?,? Ltd\.?|Technologies|Technology|Electronics|Semiconductor|Limited|\[AMD/ATI\]|\[AMD\])", "").Trim();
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

public sealed class NodeStorage
{
    [JsonPropertyName("storage")] public string Storage { get; set; } = "";
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("content")] public string? Content { get; set; }
    [JsonPropertyName("avail")] public long Avail { get; set; }
    [JsonPropertyName("total")] public long Total { get; set; }
    [JsonPropertyName("shared")] public int Shared { get; set; }
    [JsonPropertyName("active")] public int Active { get; set; } = 1;
    public string Display => Total > 0 ? $"{Storage}  ({ViewModels.Format.Bytes(Avail)} free)" : Storage;
    public override string ToString() => Display;
}

/// <summary>An ISO, container template or backup on a storage.</summary>
public sealed class StorageItem
{
    [JsonPropertyName("volid")] public string VolId { get; set; } = "";
    [JsonPropertyName("format")] public string? Format { get; set; }
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("ctime")] public long CTime { get; set; }
    [JsonPropertyName("vmid")] public int? VmId { get; set; }
    [JsonPropertyName("notes")] public string? Notes { get; set; }
    [JsonPropertyName("subtype")] public string? Subtype { get; set; }
    [JsonPropertyName("protected")] public int Protected { get; set; }
    public string Storage { get; set; } = "";

    public string FileName => VolId.Contains('/') ? VolId[(VolId.LastIndexOf('/') + 1)..] : VolId.Split(':').Last();
    /// <summary>"qemu" or "lxc" for backups.</summary>
    public string GuestType => Subtype is "qemu" or "lxc" ? Subtype : VolId.Contains("vzdump-lxc") ? "lxc" : "qemu";
    public string TimeText => CTime > 0 ? DateTimeOffset.FromUnixTimeSeconds(CTime).LocalDateTime.ToString("yyyy-MM-dd HH:mm") : "";
    public string SizeText => ViewModels.Format.Bytes(Size);
    public string KindText => GuestType == "lxc" ? "CT" : "VM";
    public string Display => $"{FileName}  ({SizeText})";
    public override string ToString() => FileName;
}

public sealed class FirewallRule
{
    [JsonPropertyName("pos")] public int Pos { get; set; }
    [JsonPropertyName("type")] public string Type { get; set; } = "in";
    [JsonPropertyName("action")] public string Action { get; set; } = "ACCEPT";
    [JsonPropertyName("enable")] public int? Enable { get; set; }
    [JsonPropertyName("macro")] public string? Macro { get; set; }
    [JsonPropertyName("iface")] public string? Iface { get; set; }
    [JsonPropertyName("source")] public string? Source { get; set; }
    [JsonPropertyName("dest")] public string? Dest { get; set; }
    [JsonPropertyName("proto")] public string? Proto { get; set; }
    [JsonPropertyName("dport")] public string? DPort { get; set; }
    [JsonPropertyName("sport")] public string? SPort { get; set; }
    [JsonPropertyName("log")] public string? Log { get; set; }
    [JsonPropertyName("comment")] public string? Comment { get; set; }

    public bool IsEnabled => Enable == 1;
    public string EnabledText => IsEnabled ? "on" : "off";
    public string TypeText => Type.ToUpperInvariant();
    public string What => Type == "group" ? "security group" : string.Join(" ", new[] { Macro, Proto, string.IsNullOrEmpty(DPort) ? null : "port " + DPort }.Where(s => !string.IsNullOrEmpty(s)));
    public string FromTo => $"{(string.IsNullOrEmpty(Source) ? "any" : Source)} → {(string.IsNullOrEmpty(Dest) ? "any" : Dest)}";
}

public sealed class HaResource
{
    [JsonPropertyName("sid")] public string Sid { get; set; } = "";
    [JsonPropertyName("state")] public string? State { get; set; }
    [JsonPropertyName("group")] public string? Group { get; set; }
    [JsonPropertyName("max_restart")] public int? MaxRestart { get; set; }
    [JsonPropertyName("max_relocate")] public int? MaxRelocate { get; set; }
    [JsonPropertyName("comment")] public string? Comment { get; set; }
    // filled from status/current
    public string? Node { get; set; }
    public string? CrmState { get; set; }
    public string? GuestName { get; set; }
    public string Title => GuestName is null ? Sid : $"{Sid}  ({GuestName})";
    public string Limits => $"restart {MaxRestart ?? 1} · relocate {MaxRelocate ?? 1}";
}

public sealed class HaStatusEntry
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("sid")] public string? Sid { get; set; }
    [JsonPropertyName("node")] public string? Node { get; set; }
    [JsonPropertyName("state")] public string? State { get; set; }
    [JsonPropertyName("crm_state")] public string? CrmState { get; set; }
    [JsonPropertyName("status")] public string? Status { get; set; }
    [JsonPropertyName("quorate")] public int? Quorate { get; set; }
}

public sealed class ReplicationJob
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("guest")] public int Guest { get; set; }
    [JsonPropertyName("target")] public string Target { get; set; } = "";
    [JsonPropertyName("schedule")] public string? Schedule { get; set; }
    [JsonPropertyName("rate")] public double? Rate { get; set; }
    [JsonPropertyName("comment")] public string? Comment { get; set; }
    [JsonPropertyName("disable")] public int? Disable { get; set; }
    [JsonPropertyName("source")] public string? Source { get; set; }
    // filled from the node's status
    public string? Node { get; set; }
    public string? GuestName { get; set; }
    public string? LastSync { get; set; }
    public string? NextSync { get; set; }
    public string? Duration { get; set; }
    public string? State { get; set; }
    public string? Error { get; set; }
    public bool IsDisabled => Disable == 1;
    public bool HasError => !string.IsNullOrEmpty(Error);
    public string ScheduleText => string.IsNullOrEmpty(Schedule) ? "*/15" : Schedule;
    public string GuestText => GuestName is null ? Guest.ToString() : $"{Guest} ({GuestName})";
    public string StatusText => IsDisabled ? "disabled" : HasError ? "error: " + Error : State ?? "OK";
    public string RateText => Rate is > 0 ? $"{Rate} MB/s" : "unlimited";
}

public sealed class ReplicationStatus
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("last_sync")] public long? LastSync { get; set; }
    [JsonPropertyName("next_sync")] public long? NextSync { get; set; }
    [JsonPropertyName("duration")] public double? Duration { get; set; }
    [JsonPropertyName("fail_count")] public int? FailCount { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
    [JsonPropertyName("state")] public string? State { get; set; }
}

public sealed class CephPool
{
    [JsonPropertyName("pool_name")] public string Name { get; set; } = "";
    [JsonPropertyName("size")] public int Size { get; set; }
    [JsonPropertyName("min_size")] public int MinSize { get; set; }
    [JsonPropertyName("pg_num")] public int PgNum { get; set; }
    [JsonPropertyName("bytes_used")] public long BytesUsed { get; set; }
    [JsonPropertyName("percent_used")] public double PercentUsed { get; set; }
    [JsonPropertyName("crush_rule_name")] public string? CrushRule { get; set; }
    public string UsedText => $"{ViewModels.Format.Bytes(BytesUsed)} ({PercentUsed * 100:0.#}%)";
    public double PercentValue => PercentUsed * 100;
    public string Replicas => $"{Size}/{MinSize}";
}

public sealed class CephMon
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("host")] public string? Host { get; set; }
    [JsonPropertyName("addr")] public string? Addr { get; set; }
    [JsonPropertyName("quorum")] public int? Quorum { get; set; }
    [JsonPropertyName("ceph_version")] public string? Version { get; set; }
    public string QuorumText => Quorum == 1 ? "in quorum" : "out of quorum";
}
