namespace DellG15Console.Models;

/// <summary>机型信息，开机时自动检测。</summary>
public sealed class DeviceProfile
{
    public string Manufacturer { get; init; } = "";
    public string Model { get; init; } = "";
    public string ProductName { get; init; } = "";
    public string BiosVersion { get; init; } = "";
    public string BiosDate { get; init; } = "";
    public string ServiceTag { get; init; } = "";
    public string Board { get; init; } = "";

    /// <summary>归一化后的系列名，如 "G15 5511"。识别不出时退化为原始机型串。</summary>
    public string DisplaySeries { get; init; } = "";

    /// <summary>是否认定为戴尔 G 系列（G3 / G5 / G7 / G15 / G16）。</summary>
    public bool IsDellGSeries { get; init; }

    /// <summary>Win32_ComputerSystemProduct.SKUNumber，同一型号不同配置靠它区分。</summary>
    public string SystemSku { get; init; } = "";

    /// <summary>Win32_ComputerSystemProduct.Version，戴尔常写 "1.0" 之类，仅作参考。</summary>
    public string ProductVersion { get; init; } = "";

    /// <summary>机箱类型（SMBIOS ChassisTypes 翻译成人话）。</summary>
    public string Chassis { get; init; } = "";

    /// <summary>系列名里的四位数字，如 "G15 5511" 的 "5511"。</summary>
    public string ModelNumber { get; init; } = "";

    public string Summary => string.IsNullOrWhiteSpace(DisplaySeries) ? Model : DisplaySeries;

    public string VendorText => string.IsNullOrWhiteSpace(Manufacturer) ? "未知厂商" : Manufacturer;
}

/// <summary>一条能力探测结果：界面上显示成小徽标。</summary>
public sealed class MachineCheck
{
    public string Name { get; init; } = "";
    public string State { get; init; } = "";
    public bool Ok { get; init; }
}

/// <summary>
/// 机型与硬件配置的自动识别结果。
/// 身份信息来自 SMBIOS / WMI，配置摘要来自已经读好的系统清单（不重复查询）。
/// </summary>
public sealed class MachineProfile
{
    /// <summary>识别出来的整机名，如 "Dell G15 5511"。</summary>
    public string Headline { get; init; } = "";

    /// <summary>厂商 · 年份 · 平台 · 尺寸，如 "Dell Inc. · 2021 款 · 第 11 代酷睿 · 15.6 英寸"。</summary>
    public string Subline { get; init; } = "";

    /// <summary>只含年份 / 代际 / 尺寸的平台描述，厂商与机型类型在清单里已有单独一行。</summary>
    public string PlatformLine { get; init; } = "";

    /// <summary>徽标，如 "已识别 · 专用适配"。</summary>
    public string Badge { get; init; } = "";

    /// <summary>是不是已在真机逐项验证过的机型（实测适配集合内）。</summary>
    public bool IsTargetMachine { get; init; }

    /// <summary>侧栏一行规格："i5-11260H · RTX 3050 · 16 GB"。</summary>
    public string ShortSpec { get; init; } = "";

    /// <summary>配置条："i5-11260H · RTX 3050 Laptop · 16 GB DDR4-3200 · 512 GB NVMe · 1920×1080 120 Hz"。</summary>
    public string SpecStrip { get; init; } = "";

    /// <summary>识别依据，写清楚每条信息是从哪个 SMBIOS 字段来的。</summary>
    public string Evidence { get; init; } = "";

    /// <summary>能力探测结果。</summary>
    public List<MachineCheck> Checks { get; init; } = new();
}

/// <summary>一条 BIOS 属性的只读快照。</summary>
public sealed class BiosAttributeInfo
{
    public string Name { get; init; } = "";
    public string Value { get; init; } = "";
    public IReadOnlyList<string> PossibleValues { get; init; } = Array.Empty<string>();
    public bool IsReadOnly { get; init; }

    /// <summary>Enum / Integer / String 三种来源类。</summary>
    public string Kind { get; init; } = "Enum";

    public int IntValue { get; init; }
    public int MinValue { get; init; }
    public int MaxValue { get; init; }
}

/// <summary>一次可观察到的越限 / 降频迹象事件，写入诊断包供回看。</summary>
public sealed class SensorEvent
{
    public DateTime Time { get; init; } = DateTime.Now;

    /// <summary>设备：CPU / GPU。</summary>
    public string Device { get; init; } = "";

    /// <summary>类型：高温 / 过热 / 降频迹象。</summary>
    public string Kind { get; init; } = "";

    /// <summary>触发时的读数描述，如 "92.4 °C"。</summary>
    public string Detail { get; init; } = "";

    public string TimeText => Time.ToString("HH:mm:ss");
}

/// <summary>单条内存信息（来自 Win32_PhysicalMemory）。</summary>
public sealed class MemoryModuleInfo
{
    public string Slot { get; init; } = "";
    public string Manufacturer { get; init; } = "";
    public string PartNumber { get; init; } = "";
    public double CapacityGb { get; init; }
    public int RatedMhz { get; init; }
    public int ConfiguredMhz { get; init; }
    public string FormFactor { get; init; } = "";
    public string MemoryType { get; init; } = "";

    public string CapacityText => CapacityGb >= 1 ? $"{CapacityGb:0.#} GB" : $"{CapacityGb * 1024:0} MB";
    public string SpeedText => ConfiguredMhz > 0 ? $"{ConfiguredMhz} MT/s" : $"{RatedMhz} MT/s";

    /// <summary>内存类型 + 封装形式，例如 “DDR4 SODIMM”。SMBIOS 没给就不编。</summary>
    public string TypeText
    {
        get
        {
            var parts = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(MemoryType)) parts.Add(MemoryType.Trim());
            if (!string.IsNullOrWhiteSpace(FormFactor)) parts.Add(FormFactor.Trim());
            return parts.Count == 0 ? "" : string.Join(" ", parts);
        }
    }

    /// <summary>概览卡片里那条内存的第二行：厂商 + 频率（类型已经在卡片上半部单独写了，这里不重复）。</summary>
    public string VendorSpeedText
    {
        get
        {
            var vendor = VendorText;
            return vendor.Length == 0 ? SpeedDetailText : $"{vendor} · {SpeedDetailText}";
        }
    }

    /// <summary>额定频率与当前实际频率不同时，两个都写出来（例如 3200 MT/s（标称 2933 MT/s））。</summary>
    public string SpeedDetailText
    {
        get
        {
            if (RatedMhz > 0 && ConfiguredMhz > 0 && RatedMhz != ConfiguredMhz && ConfiguredMhz != RatedMhz)
                return $"{ConfiguredMhz} MT/s（标称 {RatedMhz} MT/s）";
            return SpeedText;
        }
    }
    public string Title => string.IsNullOrWhiteSpace(PartNumber) ? "未知型号" : PartNumber.Trim();

    /// <summary>厂商名在 SMBIOS 里常是厂商 ID 的十六进制串，能省就不显示。</summary>
    public string VendorText
    {
        get
        {
            var vendor = (Manufacturer ?? "").Trim();
            if (vendor.Length == 0) return "";
            if (vendor.All(c => Uri.IsHexDigit(c))) return "";
            return vendor;
        }
    }
}

/// <summary>一次采样得到的全部传感器读数。</summary>
public sealed class SensorSnapshot
{
    public DateTime Timestamp { get; init; } = DateTime.Now;

    public double CpuTempC { get; init; } = double.NaN;
    public double CpuPowerW { get; init; } = double.NaN;
    public double CpuLoadPct { get; init; } = double.NaN;
    public double CpuFanRpm { get; init; } = double.NaN;
    public double CpuClockGhz { get; init; } = double.NaN;

    public double GpuTempC { get; init; } = double.NaN;
    public double GpuPowerW { get; init; } = double.NaN;
    public double GpuLoadPct { get; init; } = double.NaN;
    public double GpuFanRpm { get; init; } = double.NaN;
    public double GpuClockMhz { get; init; } = double.NaN;

    public string CpuName { get; init; } = "";
    public string GpuName { get; init; } = "";
    public string FanSource { get; init; } = "";

    public bool HasFanReading => !double.IsNaN(CpuFanRpm) || !double.IsNaN(GpuFanRpm);
}

/// <summary>电池概况（root\wmi 电池类 + Win32_Battery）。</summary>
public sealed class BatteryInfo
{
    public int ChargePercent { get; init; } = -1;
    public int DesignCapacityMwh { get; init; }
    public int FullChargeCapacityMwh { get; init; }
    public int CycleCount { get; init; } = -1;
    public int VoltageMv { get; init; }
    public string Chemistry { get; init; } = "";
    public bool IsCharging { get; init; }
    public bool HasBattery { get; init; }

    /// <summary>满充容量相对设计容量的正常容差（新电池可略超设计，留 5% 余量）。</summary>
    private const double HealthUpperTolerance = 105;

    /// <summary>设计容量与满充容量都有有效读数，才具备计算健康度的前提。</summary>
    public bool HasValidCapacity => DesignCapacityMwh > 0 && FullChargeCapacityMwh > 0;

    /// <summary>
    /// 健康度 = 满充容量 / 设计容量 × 100。
    /// 容量为 0 或负值（未上报）时不给假值；比值钳到 [0, 105]，避免瞬时波动画出 >100% 或负健康度。
    /// </summary>
    public double HealthPercent
    {
        get
        {
            if (!HasValidCapacity) return double.NaN;
            var ratio = FullChargeCapacityMwh * 100d / DesignCapacityMwh;
            return Math.Round(Math.Clamp(ratio, 0, HealthUpperTolerance), 1);
        }
    }

    /// <summary>满充容量超设计容量 5% 以上：读数可能异常（容量未上报全/提供程序错位），不宜当成真“超新”。</summary>
    public bool HealthSuspicious =>
        HasValidCapacity && FullChargeCapacityMwh * 100d / DesignCapacityMwh > HealthUpperTolerance;

    public string HealthText => double.IsNaN(HealthPercent) ? "--" : $"{HealthPercent:0.#}%";
    public string DesignText => DesignCapacityMwh > 0 ? $"{DesignCapacityMwh / 1000d:0.0} Wh" : "--";
    public string FullText => FullChargeCapacityMwh > 0 ? $"{FullChargeCapacityMwh / 1000d:0.0} Wh" : "--";
    public string CycleText => CycleCount >= 0 ? $"{CycleCount} 次" : "--";
    public string ChargeText => ChargePercent >= 0 ? $"{ChargePercent}%" : "--";
}

/// <summary>系统信息页的一行。</summary>
public sealed class InventoryItem
{
    public string Group { get; init; } = "";
    public string Label { get; init; } = "";
    public string Value { get; init; } = "";

    /// <summary>次要说明（驱动版本、容量、固件等），显示在值下方的小字。</summary>
    public string Detail { get; init; } = "";
}

/// <summary>单项自检结论的分级。</summary>
public enum HealthStatus
{
    /// <summary>正常通过。</summary>
    Pass,
    /// <summary>可用但有隐患 / 受限，建议关注。</summary>
    Warn,
    /// <summary>异常或缺失，影响功能。</summary>
    Fail
}

/// <summary>一条稳定性自检结果。</summary>
public sealed class HealthCheckItem
{
    public string Name { get; init; } = "";
    public HealthStatus Status { get; init; }
    public string Detail { get; init; } = "";
    public string Suggestion { get; init; } = "";

    public string StatusText => Status switch
    {
        HealthStatus.Pass => "通过",
        HealthStatus.Warn => "警告",
        _ => "异常"
    };

    /// <summary>供界面配色用的状态类别：ok / warn / error，对齐 StatusText 样式。</summary>
    public string StatusKind => Status switch
    {
        HealthStatus.Pass => "ok",
        HealthStatus.Warn => "warn",
        _ => "error"
    };

    /// <summary>是否带建议（界面据此隐藏空建议行）。</summary>
    public bool HasSuggestion => !string.IsNullOrWhiteSpace(Suggestion);
}

/// <summary>自检时采集的只读快照；由主模型在触发自检时一次性打包，避免自检层回读 UI / WMI。</summary>
public sealed class HealthSnapshot
{
    public bool IsAdministrator { get; init; }

    public double CpuTempC { get; init; }
    public bool CpuLost { get; init; }
    public double GpuTempC { get; init; }
    public bool GpuLost { get; init; }

    public string FanSource { get; init; } = "";
    public int BiosAttributeCount { get; init; }
    public bool IsDellGSeries { get; init; }
    public bool IsTargetMachine { get; init; }
    public string Badge { get; init; } = "";

    public bool HasBattery { get; init; }
    public double BatteryHealthPercent { get; init; }

    public int MemoryModuleCount { get; init; }
    public int DisplayCount { get; init; }
    public int SystemDeviceCount { get; init; }
    public int MicDeviceCount { get; init; }
    public int CodecCount { get; init; }
    public int EventCount { get; init; }

    public string OutputDir { get; init; } = "";
}

/// <summary>一次自检的汇总结果。</summary>
public sealed class HealthReport
{
    public List<HealthCheckItem> Items { get; } = new();

    public int PassCount => Items.Count(i => i.Status == HealthStatus.Pass);
    public int WarnCount => Items.Count(i => i.Status == HealthStatus.Warn);
    public int FailCount => Items.Count(i => i.Status == HealthStatus.Fail);

    /// <summary>总体结论：存在失败项 / 存在警告 / 全部通过。</summary>
    public string OverallText =>
        FailCount > 0 ? "存在异常项" : WarnCount > 0 ? "存在警告项" : "全部通过";

    public string SummaryText =>
        $"通过 {PassCount} · 警告 {WarnCount} · 异常 {FailCount}";

    /// <summary>导出诊断包用的纯文本明细。</summary>
    public string BuildText()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("稳定性自检结论");
        sb.AppendLine("时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        sb.AppendLine($"总体：{OverallText}（{SummaryText}）");
        sb.AppendLine();
        foreach (var item in Items)
        {
            sb.AppendLine($"[{item.StatusText}] {item.Name}：{item.Detail}");
            if (!string.IsNullOrWhiteSpace(item.Suggestion))
                sb.AppendLine("        建议：" + item.Suggestion);
        }
        return sb.ToString();
    }
}