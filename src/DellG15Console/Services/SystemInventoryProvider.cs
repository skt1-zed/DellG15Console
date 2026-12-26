using System.Text.RegularExpressions;
using DellG15Console.Models;

namespace DellG15Console.Services;

/// <summary>
/// 系统信息清单：整机 / 处理器 / 图形 / 显示 / 内存 / 存储 / 网络 / 音频 / 电池 / 系统。
/// 启动时读一次，切换页面不重复查询；任何一项读不到就跳过，不编数值。
/// </summary>
public static class SystemInventoryProvider
{
    public static List<InventoryItem> Read(DeviceProfile profile, BatteryInfo? battery = null, List<MemoryModuleInfo>? memory = null)
    {
        var items = new List<InventoryItem>();

        // ---------------- 整机 ----------------
        items.Add(new InventoryItem { Group = "整机", Label = "机型", Value = profile.Summary });
        items.Add(new InventoryItem { Group = "整机", Label = "厂商", Value = profile.VendorText });
        items.Add(new InventoryItem { Group = "整机", Label = "主板", Value = profile.Board });
        items.Add(new InventoryItem { Group = "整机", Label = "服务编号", Value = profile.ServiceTag });
        items.Add(new InventoryItem { Group = "整机", Label = "BIOS 版本", Value = profile.BiosVersion });
        items.Add(new InventoryItem { Group = "整机", Label = "BIOS 日期", Value = profile.BiosDate });

        foreach (var row in Wmi.Query("SELECT Manufacturer, Model, SystemFamily, PCSystemType, TotalPhysicalMemory FROM Win32_ComputerSystem"))
        {
            var type = row.GetInt("PCSystemType") switch
            {
                1 => "台式机",
                2 => "笔记本",
                3 => "工作站",
                4 => "企业服务器",
                _ => ""
            };

            if (type.Length > 0)
                items.Add(new InventoryItem { Group = "整机", Label = "机型类型", Value = type });

            var family = row.GetString("SystemFamily");
            if (family.Length > 0 && !family.Contains("Default", StringComparison.OrdinalIgnoreCase))
                items.Add(new InventoryItem { Group = "整机", Label = "产品系列", Value = family });
        }

        // ---------------- 处理器（只列型号） ----------------
        // 型号读注册表，避开 Win32_Processor 这个单次约 1 秒的慢 WMI 类
        var cpuName = ReadCpuNameFromRegistry();
        if (cpuName.Length > 0)
        {
            items.Add(new InventoryItem { Group = "处理器", Label = "型号", Value = cpuName });
        }

        // ---------------- 图形 + 显示 ----------------
        var display = new List<string>();

        foreach (var row in Wmi.Query(
                     "SELECT Name, AdapterRAM, DriverVersion, VideoProcessor, CurrentHorizontalResolution, CurrentVerticalResolution, CurrentRefreshRate FROM Win32_VideoController"))
        {
            var name = row.GetString("Name");
            if (name.Length == 0) continue;

            var ramBytes = row.GetDouble("AdapterRAM");
            var ramText = double.IsNaN(ramBytes) || ramBytes <= 0
                ? ""
                : $" · {ramBytes / 1024d / 1024d / 1024d:0.#} GB";

            // 核显 / 独显 用中文短标签，显卡全名放右边，避免标签列被长名字撑成三行
            var role = IsDiscreteGpu(name) ? "独显" : "核显";

            var driver = row.GetString("DriverVersion");
            items.Add(new InventoryItem
            {
                Group = "图形",
                Label = role,
                Value = name,
                Detail = "驱动 " + (driver.Length > 0 ? driver : "--") + ramText
            });

            var width = row.GetInt("CurrentHorizontalResolution");
            var height = row.GetInt("CurrentVerticalResolution");
            var hz = row.GetInt("CurrentRefreshRate");

            if (width > 0 && height > 0 && display.Count == 0)
            {
                display.Add($"{width} × {height}");
                if (hz > 0) display.Add($"{hz} Hz");
            }
        }

        if (display.Count > 0)
        {
            items.Add(new InventoryItem
            {
                Group = "显示",
                Label = "分辨率",
                Value = display[0]
            });

            if (display.Count > 1)
                items.Add(new InventoryItem { Group = "显示", Label = "刷新率", Value = display[1] });
        }

        var monitors = Wmi.Query("SELECT Name FROM Win32_DesktopMonitor")
            .Select(r => r.GetString("Name"))
            .Where(n => n.Length > 0 && !n.Contains("默认", StringComparison.OrdinalIgnoreCase))
            .Distinct()
            .ToList();

        if (monitors.Count > 0)
            items.Add(new InventoryItem { Group = "显示", Label = "显示器", Value = string.Join(" / ", monitors) });

        // ---------------- 内存 ----------------
        memory ??= MemoryInfoProvider.Read();
        if (memory.Count > 0)
        {
            var total = memory.Sum(m => m.CapacityGb);
            var slots = MemoryInfoProvider.ReadSlotCount();

            items.Add(new InventoryItem
            {
                Group = "内存",
                Label = "总容量",
                Value = $"{total:0.#} GB · {memory.Count} 条 / 共 {slots} 槽"
            });

            var types = memory.Select(m => m.TypeText).Where(t => t.Length > 0).Distinct().ToList();
            items.Add(new InventoryItem
            {
                Group = "内存",
                Label = "内存类型",
                Value = types.Count == 0 ? "固件未提供" : string.Join(" / ", types)
            });

            items.Add(new InventoryItem
            {
                Group = "内存",
                Label = "频率",
                Value = string.Join(" / ", memory.Select(m => m.SpeedDetailText).Distinct())
            });

            items.Add(new InventoryItem
            {
                Group = "内存",
                Label = "已用插槽",
                Value = string.Join(" / ", memory.Select(m => m.Slot))
            });

            foreach (var module in memory)
            {
                // 类型和频率上面已经单独一行，这里只写容量和型号，避免同一个数值重复三遍
                var detail = new List<string> { module.CapacityText };
                if (module.Title != "未知型号") detail.Add(module.Title);
                if (module.VendorText.Length > 0) detail.Add(module.VendorText);

                items.Add(new InventoryItem
                {
                    Group = "内存",
                    Label = module.Slot,
                    Value = string.Join(" · ", detail)
                });
            }
        }
        else
        {
            items.Add(new InventoryItem { Group = "内存", Label = "内存类型", Value = "未读到内存信息" });
        }

        // ---------------- 存储 ----------------
        var physicalDisks = Wmi.Query(
            "SELECT FriendlyName, MediaType, BusType, FirmwareVersion FROM MSFT_PhysicalDisk",
            @"root\Microsoft\Windows\Storage");

        var diskIndex = 0;

        foreach (var row in Wmi.Query("SELECT Model, Size, InterfaceType, MediaType, FirmwareRevision, SerialNumber FROM Win32_DiskDrive"))
        {
            var model = row.GetString("Model");
            if (model.Length == 0) continue;

            var sizeBytes = row.GetDouble("Size");
            var sizeText = double.IsNaN(sizeBytes) ? "--" : $"{sizeBytes / 1000d / 1000d / 1000d:0} GB";

            // MediaType: "Fixed hard disk media" 之类，能看出是不是固态；NVMe 走 PNP 判断
            var media = row.GetString("MediaType");
            var parts = new List<string>();

            var matched = physicalDisks.FirstOrDefault(d =>
                d.GetString("FriendlyName").Length > 0 &&
                model.Contains(d.GetString("FriendlyName"), StringComparison.OrdinalIgnoreCase));

            if (matched is not null)
            {
                var bus = matched.GetInt("BusType") switch
                {
                    3 => "ATA",
                    7 => "USB",
                    8 => "RAID",
                    11 => "SATA",
                    17 => "NVMe",
                    _ => ""
                };

                var kind = matched.GetInt("MediaType") switch
                {
                    3 => "HDD",
                    4 => "SSD",
                    5 => "SCM",
                    _ => ""
                };

                if (kind.Length > 0) parts.Add(kind);
                if (bus.Length > 0) parts.Add(bus);
            }
            else
            {
                if (media.Contains("SSD", StringComparison.OrdinalIgnoreCase)) parts.Add("SSD");
                else if (media.Contains("hard disk", StringComparison.OrdinalIgnoreCase)) parts.Add("HDD");

                if (row.GetString("InterfaceType") is { Length: > 0 } itf) parts.Add(itf);
            }

            // 硬盘型号太长，放左边会把标签列撑成三行；型号走主行，容量/介质/接口走下方小字
            diskIndex++;
            var detailParts = new List<string>();

            // 型号里已经写了 512GB 这类容量时不再重复
            var modelPacked = model.Replace(" ", "", StringComparison.Ordinal);
            if (!double.IsNaN(sizeBytes) && !modelPacked.Contains($"{sizeBytes / 1000d / 1000d / 1000d:0}GB", StringComparison.OrdinalIgnoreCase))
                detailParts.Add(sizeText);

            detailParts.AddRange(parts);

            items.Add(new InventoryItem
            {
                Group = "存储",
                Label = diskIndex == 1 ? "硬盘" : $"硬盘 {diskIndex}",
                Value = model,
                Detail = string.Join(" · ", detailParts)
            });
        }

        // ---------------- 网络（只列网卡型号） ----------------
        var wirelessName = "";
        var wiredName = "";

        foreach (var row in Wmi.Query(
                     "SELECT Name, NetConnectionID, AdapterType FROM Win32_NetworkAdapter WHERE PhysicalAdapter = TRUE"))
        {
            var adapterName = row.GetString("Name");
            if (adapterName.Length == 0) continue;

            // 虚拟/隧道/蓝牙类适配器都不是"网卡型号"，跳过
            if (adapterName.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
                adapterName.Contains("TAP-", StringComparison.OrdinalIgnoreCase) ||
                adapterName.Contains("Loopback", StringComparison.OrdinalIgnoreCase) ||
                adapterName.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase) ||
                adapterName.Contains("WAN Miniport", StringComparison.OrdinalIgnoreCase))
                continue;

            var connection = row.GetString("NetConnectionID");
            var isWireless =
                adapterName.Contains("Wi-Fi", StringComparison.OrdinalIgnoreCase) ||
                adapterName.Contains("Wireless", StringComparison.OrdinalIgnoreCase) ||
                adapterName.Contains("WLAN", StringComparison.OrdinalIgnoreCase) ||
                connection.Contains("WLAN", StringComparison.OrdinalIgnoreCase) ||
                connection.Contains("无线", StringComparison.OrdinalIgnoreCase);

            if (isWireless)
            {
                if (wirelessName.Length == 0) wirelessName = adapterName;
            }
            else if (wiredName.Length == 0)
            {
                wiredName = adapterName;
            }
        }

        if (wiredName.Length > 0)
            items.Add(new InventoryItem { Group = "网络", Label = "有线网卡", Value = wiredName });

        if (wirelessName.Length > 0)
            items.Add(new InventoryItem { Group = "网络", Label = "无线网卡", Value = wirelessName });

        // ---------------- 音频 ----------------
        var soundDevices = Wmi.Query("SELECT Name FROM Win32_SoundDevice")
            .Select(r => r.GetString("Name"))
            .Where(n => n.Length > 0)
            // 过滤虚拟声卡与"智音技术"这类控制器条目，只留真实出声的硬件
            .Where(n => !n.Contains("Virtual Audio", StringComparison.OrdinalIgnoreCase)
                        && !n.Contains("智音", StringComparison.Ordinal)
                        && !n.Contains("Steam Streaming", StringComparison.OrdinalIgnoreCase)
                        && !n.Contains("NVIDIA Broadcast", StringComparison.OrdinalIgnoreCase))
            .Distinct()
            .ToList();

        for (var i = 0; i < soundDevices.Count; i++)
        {
            // 多块声卡按列排：标签对齐，一块一行
            items.Add(new InventoryItem
            {
                Group = "音频",
                Label = i == 0 ? "声卡" : $"声卡 {i + 1}",
                Value = soundDevices[i]
            });
        }

        // ---------------- 电池 ----------------
        if (battery is { HasBattery: true })
        {
            items.Add(new InventoryItem
            {
                Group = "电池",
                Label = "健康度",
                Value = $"{battery.HealthText}（满充 {battery.FullText} / 设计 {battery.DesignText}）"
            });

            if (battery.Chemistry.Length > 0)
                items.Add(new InventoryItem { Group = "电池", Label = "化学体系", Value = battery.Chemistry });

            if (battery.VoltageMv > 0)
                items.Add(new InventoryItem { Group = "电池", Label = "电压", Value = $"{battery.VoltageMv / 1000d:0.000} V" });
        }

        // ---------------- 系统 ----------------
        foreach (var row in Wmi.Query("SELECT Caption, Version, BuildNumber, OSArchitecture, InstallDate FROM Win32_OperatingSystem"))
        {
            items.Add(new InventoryItem { Group = "系统", Label = "操作系统", Value = row.GetString("Caption") });
            items.Add(new InventoryItem
            {
                Group = "系统",
                Label = "版本",
                Value = $"{row.GetString("Version")} (Build {row.GetString("BuildNumber")})"
            });
            items.Add(new InventoryItem { Group = "系统", Label = "架构", Value = row.GetString("OSArchitecture") });
        }

        return items;
    }

    /// <summary>判断是否独显：NVIDIA / Intel Arc / 不带 "Graphics" 的 AMD Radeon；带 Graphics 的 Radeon 与 Intel 集成显卡归核显。</summary>
    private static bool IsDiscreteGpu(string name)
    {
        if (name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.Contains("Arc", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.Contains("Radeon", StringComparison.OrdinalIgnoreCase))
            return !name.Contains("Graphics", StringComparison.OrdinalIgnoreCase);
        return false;
    }

    /// <summary>从注册表读处理器名称（去掉尾部 @GHz）；读不到返回空串。</summary>
    private static string ReadCpuNameFromRegistry()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            var name = (key?.GetValue("ProcessorNameString") as string)?.Trim();
            if (string.IsNullOrWhiteSpace(name)) return "";

            // 名称尾部的 "@ 2.60GHz" 多余，去掉
            return Regex.Replace(name, @"\s*@\s*[\d.]+\s*GHz", "", RegexOptions.IgnoreCase).Trim();
        }
        catch
        {
            return "";
        }
    }
}