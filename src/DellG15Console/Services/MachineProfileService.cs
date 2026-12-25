using System.Text.RegularExpressions;
using DellG15Console.Models;

namespace DellG15Console.Services;

/// <summary>
/// 机型 + 硬件配置自动识别。
///
/// 身份信息走 SMBIOS（Win32_ComputerSystem / Win32_ComputerSystemProduct / Win32_BIOS / Win32_BaseBoard），
/// 配置摘要直接复用系统信息页已经读好的清单，不再重复查一遍 WMI——启动开销基本为零。
/// 型号代码（5511 / 5520 …）后两位代表平台代际，前两位代表尺寸，据此推出"年份 + 平台 + 尺寸"。
/// </summary>
public static class MachineProfileService
{
    /// <summary>四位型号代码 → 平台代际。只写确定知道的，查不到就留空、不编。</summary>
    private static readonly Dictionary<string, string> PlatformBySuffix = new(StringComparer.Ordinal)
    {
        ["11"] = "第 11 代酷睿",
        ["15"] = "锐龙 5000",
        ["20"] = "第 12 代酷睿",
        ["25"] = "锐龙 6000",
        ["30"] = "第 13 代酷睿",
        ["35"] = "锐龙 7000",
        ["40"] = "第 14 代酷睿",
        ["45"] = "锐龙 8000"
    };

    private static readonly Dictionary<string, string> YearBySuffix = new(StringComparer.Ordinal)
    {
        ["11"] = "2021 款",
        ["15"] = "2021 款",
        ["20"] = "2022 款",
        ["25"] = "2022 款",
        ["30"] = "2023 款",
        ["35"] = "2023 款",
        ["40"] = "2024 款",
        ["45"] = "2024 款"
    };

    /// <summary>
    /// 已在真机上逐项验证过的机型代码。其余戴尔 G 系列走通用适配：能力以本机实测探测为准，
    /// 探测不到的控制项在界面上如实置灰，不冒充专用机型。
    /// </summary>
    private static readonly HashSet<string> VerifiedModelNumbers = new(StringComparer.Ordinal) { "5511" };

    public static MachineProfile Build(
        DeviceProfile device,
        IReadOnlyList<InventoryItem> inventory,
        int biosAttributeCount,
        bool fanChannel,
        bool thermalChannel,
        string gKeyStatus,
        bool hasBattery)
    {
        var modelNumber = device.ModelNumber;
        var suffix = modelNumber.Length == 4 ? modelNumber.Substring(2) : "";
        var sizeCode = modelNumber.Length == 4 ? modelNumber.Substring(0, 2) : "";

        var cpuFull = Find(inventory, "处理器", "型号");
        var gpuFull = Find(inventory, "图形", "独显");
        if (gpuFull.Length == 0) gpuFull = Find(inventory, "图形", "核显");

        var memoryTotal = Find(inventory, "内存", "总容量");
        var memoryType = Find(inventory, "内存", "内存类型");
        var memorySpeed = Find(inventory, "内存", "频率");
        var disk = Find(inventory, "存储", "硬盘");
        var diskDetail = FindDetail(inventory, "存储", "硬盘");
        var resolution = Find(inventory, "显示", "分辨率");
        var refresh = Find(inventory, "显示", "刷新率");

        var cpu = ShortCpu(cpuFull);
        var gpu = ShortGpu(gpuFull);
        var memoryBrief = BuildMemoryBrief(memoryTotal, memoryType, memorySpeed);
        var diskBrief = BuildDiskBrief(disk, diskDetail);

        var headline = BuildHeadline(device);
        var platform = PlatformBySuffix.GetValueOrDefault(suffix, "");
        var year = YearBySuffix.GetValueOrDefault(suffix, "");
        var size = sizeCode switch
        {
            "50" or "55" or "75" => "15.6 英寸",
            "56" or "66" or "76" => "16 英寸",
            "77" => "17.3 英寸",
            _ => ""
        };

        var subline = JoinDot(new[]
        {
            device.VendorText,
            year,
            platform,
            size,
            device.Chassis
        });

        var isVerified = VerifiedModelNumbers.Contains(modelNumber) && device.IsDellGSeries;

        var badge = isVerified
            ? "已识别 · 实测适配"
            : device.IsDellGSeries
                ? "已识别 · G 系列适配"
                : device.Chassis == "笔记本"
                    ? "未识别机型 · 通用模式"
                    : "非笔记本 · 仅监视";

        var strip = JoinDot(new[]
        {
            cpu,
            gpu,
            memoryBrief,
            diskBrief,
            JoinSpace(resolution, refresh)
        });

        var evidence = JoinDot(new[]
        {
            modelNumber.Length > 0 ? $"SMBIOS 机型代码 {modelNumber}" : "SMBIOS 未给出机型代码",
            device.Board.Length > 0 ? $"主板 {device.Board}" : "",
            device.SystemSku.Length > 0 ? $"SKU {device.SystemSku}" : "",
            device.BiosVersion.Length > 0 ? $"BIOS {device.BiosVersion}" : ""
        });

        var checks = new List<MachineCheck>
        {
            new() { Name = "风扇转速", State = fanChannel ? "AWCC 可用" : "不可用", Ok = fanChannel },
            new() { Name = "性能档位", State = thermalChannel ? "EC 直通" : "仅 BIOS 属性", Ok = thermalChannel },
            new() { Name = "BIOS 属性", State = biosAttributeCount > 0 ? $"{biosAttributeCount} 项" : "不可用", Ok = biosAttributeCount > 0 },
            new() { Name = "机身 G 键", State = string.IsNullOrWhiteSpace(gKeyStatus) ? "未探测" : gKeyStatus, Ok = gKeyStatus.Contains("已绑定", StringComparison.Ordinal) },
            new() { Name = "电池", State = hasBattery ? "已识别" : "未检测到", Ok = hasBattery },
            // 以下三项在本机探测到的 AWCC / BIOS 通道里均无对应写入接口，如实标注未开放，不提供假控制。
            new() { Name = "自定义风扇曲线", State = "通道未开放", Ok = false },
            new() { Name = "功耗墙 / TDP", State = "通道未开放", Ok = false },
            new() { Name = "EC 寄存器直写", State = "通道未开放", Ok = false }
        };

        return new MachineProfile
        {
            Headline = headline,
            Subline = subline,
            PlatformLine = JoinDot(new[] { year, platform, size }),
            Badge = badge,
            IsTargetMachine = isVerified,
            ShortSpec = JoinDot(new[] { cpu, gpu, ShortCapacity(memoryTotal) }),
            SpecStrip = strip,
            Evidence = evidence,
            Checks = checks
        };
    }

    private static string BuildHeadline(DeviceProfile device)
    {
        if (!string.IsNullOrWhiteSpace(device.DisplaySeries)) return device.DisplaySeries;
        if (!string.IsNullOrWhiteSpace(device.Model)) return device.Model;
        return "未知机型";
    }

    private static string Find(IReadOnlyList<InventoryItem> inventory, string group, string label)
    {
        foreach (var item in inventory)
        {
            if (!string.Equals(item.Group, group, StringComparison.Ordinal)) continue;
            if (!string.Equals(item.Label, label, StringComparison.Ordinal)) continue;
            return item.Value ?? "";
        }

        return "";
    }

    private static string FindDetail(IReadOnlyList<InventoryItem> inventory, string group, string label)
    {
        foreach (var item in inventory)
        {
            if (!string.Equals(item.Group, group, StringComparison.Ordinal)) continue;
            if (!string.Equals(item.Label, label, StringComparison.Ordinal)) continue;
            return item.Detail ?? "";
        }

        return "";
    }

    /// <summary>"11th Gen Intel Core i5-11260H" → "i5-11260H"；"Core Ultra 7 155H" → "Ultra 7 155H"；"Ryzen 7 7840HS" → "Ryzen 7 7840HS"。认不出就原样返回。</summary>
    private static string ShortCpu(string full)
    {
        if (string.IsNullOrWhiteSpace(full)) return "";

        var match = Regex.Match(full,
            @"(i[3579]-[0-9]{4,5}[A-Z]{0,3}|Ultra\s+[3579]\s?[0-9]{3,5}[A-Z]{0,3}|Ryzen\s+[3579]\s+[0-9]{4,5}[A-Z]{0,3})",
            RegexOptions.IgnoreCase);

        return match.Success ? match.Value.Replace("  ", " ").Trim() : full;
    }

    /// <summary>"NVIDIA GeForce RTX 3050 Laptop GPU" → "RTX 3050"；"Intel Arc A730M" → "Arc 730M"。</summary>
    private static string ShortGpu(string full)
    {
        if (string.IsNullOrWhiteSpace(full)) return "";

        var match = Regex.Match(full, @"(RTX|GTX|MX|RX|Arc)\s?A?[0-9]{3,4}[A-Z]{0,2}(\s?Ti)?", RegexOptions.IgnoreCase);
        if (match.Success)
        {
            return Regex.Replace(match.Value, @"\s+", " ").ToUpperInvariant().Replace("TI", " Ti");
        }

        return Regex.Replace(full, @"^(NVIDIA|AMD|Intel)\s+", "", RegexOptions.IgnoreCase).Trim();
    }

    /// <summary>"16 GB · 2 条 / 共 2 槽" + "DDR4 SODIMM" + "3200 MT/s" → "16 GB DDR4-3200"。</summary>
    private static string BuildMemoryBrief(string total, string type, string speed)
    {
        var capacity = ShortCapacity(total);
        if (capacity.Length == 0) return "";

        var generation = Regex.Match(type ?? "", @"DDR[0-9]").Value;
        var rate = Regex.Match(speed ?? "", @"([0-9]{4})\s*MT/s").Groups[1].Value;

        var memory = generation.Length > 0 && rate.Length > 0
            ? $"{capacity} {generation}-{rate}"
            : generation.Length > 0
                ? $"{capacity} {generation}"
                : capacity;

        return memory;
    }

    /// <summary>"16 GB · 2 条 / 共 2 槽" → "16 GB"。</summary>
    private static string ShortCapacity(string total)
    {
        if (string.IsNullOrWhiteSpace(total)) return "";

        var match = Regex.Match(total, @"([0-9]+(?:\.[0-9]+)?)\s*(GB|TB)");
        return match.Success ? $"{match.Groups[1].Value} {match.Groups[2].Value}" : total;
    }

    /// <summary>
    /// 硬盘摘要："512 GB NVMe"。
    /// 容量优先从清单 Detail 里取；Detail 没写（型号串自带 512GB 时会被去重）就从型号串里挖。
    /// </summary>
    private static string BuildDiskBrief(string model, string detail)
    {
        var parts = new List<string>(3);

        var capacity = Regex.Match(detail ?? "", @"([0-9]+)\s*GB");
        if (!capacity.Success) capacity = Regex.Match(model ?? "", @"([0-9]+)\s?GB", RegexOptions.IgnoreCase);
        if (capacity.Success) parts.Add($"{capacity.Groups[1].Value} GB");

        if ((detail ?? "").Contains("NVMe", StringComparison.OrdinalIgnoreCase)) parts.Add("NVMe");
        else if ((detail ?? "").Contains("SATA", StringComparison.OrdinalIgnoreCase)) parts.Add("SATA");
        else if ((detail ?? "").Contains("SSD", StringComparison.OrdinalIgnoreCase)) parts.Add("SSD");

        return string.Join(" ", parts);
    }

    private static string JoinDot(IEnumerable<string> parts) =>
        string.Join(" · ", parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()));

    private static string JoinSpace(string a, string b)
    {
        if (string.IsNullOrWhiteSpace(a)) return b ?? "";
        return string.IsNullOrWhiteSpace(b) ? a : $"{a} {b}";
    }
}