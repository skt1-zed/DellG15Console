using DellG15Console.Models;

namespace DellG15Console.ViewModels;

/// <summary>
/// 实时读数中心：采样线程算完把快照写进来，界面各处（顶栏、概览、性能页）只订阅它。
/// 数字格式化全部在这里做完，XAML 只负责显示，避免每帧跑绑定转换器。
/// </summary>
/// <summary>温度告警分级：正常 / 偏高（黄）/ 过热（红）。</summary>
public enum TempLevel { Normal, Warn, Hot }

public sealed class SensorHub : ObservableObject
{
    private const int SeriesLength = 90;

    // 高温阈值：CPU 85°C 偏高、90°C 过热；GPU 80°C 偏高、85°C 过热。
    private const double CpuWarnAt = 85, CpuHotAt = 90;
    private const double GpuWarnAt = 80, GpuHotAt = 85;

    private readonly Queue<double> _cpuTemp = new();
    private readonly Queue<double> _gpuTemp = new();

    private double[] _cpuSeries = Array.Empty<double>();
    private double[] _gpuSeries = Array.Empty<double>();

    // 曲线上"上一拍的真实值"和"缺读数次数"：
    // 温度读不到时不能往曲线里塞 0（那会画出一条假的下坠），只能沿用上一拍并在诊断里计数。
    private double _cpuLastValid = double.NaN;
    private double _gpuLastValid = double.NaN;
    private int _cpuTempDropped;
    private int _gpuTempDropped;

    // 连续缺读拍数：短时抖动（≤ 容错拍数）沿用旧值，超过则把曲线推成断线（NaN），不再残留旧水平线。
    private int _cpuLostStreak;
    private int _gpuLostStreak;
    private bool _cpuTempLost;
    private bool _gpuTempLost;

    private string _cpuTempText = "--";
    private string _cpuPowerText = "--";
    private string _cpuLoadText = "--";
    private string _cpuFanText = "--";
    private string _cpuClockText = "--";

    private string _gpuTempText = "--";
    private string _gpuPowerText = "--";
    private string _gpuLoadText = "--";
    private string _gpuFanText = "--";
    private string _gpuClockText = "--";

    private string _cpuNameText = "处理器";
    private string _gpuNameText = "显卡";
    private string _fanSource = "";
    private string _sampleCostText = "";
    private string _updatedText = "";
    private bool _hardwareReady;
    private double _cpuTempValue;
    private double _gpuTempValue;
    private TempLevel _cpuLevel = TempLevel.Normal;
    private TempLevel _gpuLevel = TempLevel.Normal;

    public string CpuTempText { get => _cpuTempText; private set => Set(ref _cpuTempText, value); }
    public string CpuPowerText { get => _cpuPowerText; private set => Set(ref _cpuPowerText, value); }
    public string CpuLoadText { get => _cpuLoadText; private set => Set(ref _cpuLoadText, value); }
    public string CpuFanText { get => _cpuFanText; private set => Set(ref _cpuFanText, value); }
    public string CpuClockText { get => _cpuClockText; private set => Set(ref _cpuClockText, value); }

    public string GpuTempText { get => _gpuTempText; private set => Set(ref _gpuTempText, value); }
    public string GpuPowerText { get => _gpuPowerText; private set => Set(ref _gpuPowerText, value); }
    public string GpuLoadText { get => _gpuLoadText; private set => Set(ref _gpuLoadText, value); }
    public string GpuFanText { get => _gpuFanText; private set => Set(ref _gpuFanText, value); }
    public string GpuClockText { get => _gpuClockText; private set => Set(ref _gpuClockText, value); }

    public string CpuNameText { get => _cpuNameText; set => Set(ref _cpuNameText, value); }
    public string GpuNameText { get => _gpuNameText; set => Set(ref _gpuNameText, value); }

    public string FanSource { get => _fanSource; private set => Set(ref _fanSource, value); }
    public string SampleCostText { get => _sampleCostText; private set => Set(ref _sampleCostText, value); }
    public string UpdatedText { get => _updatedText; private set => Set(ref _updatedText, value); }
    public bool HardwareReady { get => _hardwareReady; private set => Set(ref _hardwareReady, value); }

    /// <summary>温度值本身，供曲线和告警使用。</summary>
    public double CpuTempValue { get => _cpuTempValue; private set => Set(ref _cpuTempValue, value); }
    public double GpuTempValue { get => _gpuTempValue; private set => Set(ref _gpuTempValue, value); }

    /// <summary>高温阈值口径，供诊断快照展示。</summary>
    public static string ThresholdSummary =>
        $"CPU ≥{CpuWarnAt:0}°C 偏高 / ≥{CpuHotAt:0}°C 过热；GPU ≥{GpuWarnAt:0}°C 偏高 / ≥{GpuHotAt:0}°C 过热";

    /// <summary>温度告警分级，供概览数字变色与角标使用。</summary>
    public TempLevel CpuLevel { get => _cpuLevel; private set => Set(ref _cpuLevel, value); }
    public TempLevel GpuLevel { get => _gpuLevel; private set => Set(ref _gpuLevel, value); }

    public bool CpuAlertVisible => CpuLevel != TempLevel.Normal;
    public bool GpuAlertVisible => GpuLevel != TempLevel.Normal;

    public string CpuAlertText => CpuLevel switch
    {
        TempLevel.Hot => "过热",
        TempLevel.Warn => "温度偏高",
        _ => ""
    };

    public string GpuAlertText => GpuLevel switch
    {
        TempLevel.Hot => "过热",
        TempLevel.Warn => "温度偏高",
        _ => ""
    };

    /// <summary>当前一拍温度是否读不到（断流/无读数），用于界面标注。</summary>
    public bool CpuTempLost { get => _cpuTempLost; private set => Set(ref _cpuTempLost, value); }
    public bool GpuTempLost { get => _gpuTempLost; private set => Set(ref _gpuTempLost, value); }

    public double[] CpuSeries { get => _cpuSeries; private set => Set(ref _cpuSeries, value); }
    public double[] GpuSeries { get => _gpuSeries; private set => Set(ref _gpuSeries, value); }

    public void Apply(SensorSnapshot snapshot, double sampleMs)
    {
        CpuTempText = WithUnit(snapshot.CpuTempC, "0", "°C");
        CpuPowerText = WithUnit(snapshot.CpuPowerW, "0.0", " W");
        CpuLoadText = WithUnit(snapshot.CpuLoadPct, "0", " %", allowZero: true);
        CpuFanText = FormatFan(snapshot.CpuFanRpm);
        CpuClockText = Format(snapshot.CpuClockGhz, "0.00");

        GpuTempText = WithUnit(snapshot.GpuTempC, "0", "°C");
        GpuPowerText = WithUnit(snapshot.GpuPowerW, "0.0", " W");
        GpuLoadText = WithUnit(snapshot.GpuLoadPct, "0", " %", allowZero: true);
        GpuFanText = FormatFan(snapshot.GpuFanRpm);
        GpuClockText = FormatNumber(snapshot.GpuClockMhz, "0");

        CpuNameText = ShortName(snapshot.CpuName, "处理器");
        GpuNameText = ShortName(snapshot.GpuName, "显卡");

        var cpuTempOk = IsUsable(snapshot.CpuTempC);
        var gpuTempOk = IsUsable(snapshot.GpuTempC);
        CpuTempLost = !cpuTempOk;
        GpuTempLost = !gpuTempOk;

        // 读不到时告警/状态层拿不到旧温度：Value 置 NaN，界面温度数字走 "--"。
        CpuTempValue = cpuTempOk ? snapshot.CpuTempC : double.NaN;
        GpuTempValue = gpuTempOk ? snapshot.GpuTempC : double.NaN;

        CpuLevel = Classify(CpuTempValue, CpuWarnAt, CpuHotAt);
        GpuLevel = Classify(GpuTempValue, GpuWarnAt, GpuHotAt);
        OnPropertyChanged(nameof(CpuAlertVisible));
        OnPropertyChanged(nameof(GpuAlertVisible));
        OnPropertyChanged(nameof(CpuAlertText));
        OnPropertyChanged(nameof(GpuAlertText));

        PushTemperature(_cpuTemp, snapshot.CpuTempC, ref _cpuLastValid, ref _cpuTempDropped, ref _cpuLostStreak);
        PushTemperature(_gpuTemp, snapshot.GpuTempC, ref _gpuLastValid, ref _gpuTempDropped, ref _gpuLostStreak);
        CpuSeries = _cpuTemp.ToArray();
        GpuSeries = _gpuTemp.ToArray();

        FanSource = snapshot.FanSource;
        SampleCostText = $"{sampleMs:0.0} ms";
        UpdatedText = snapshot.Timestamp.ToString("HH:mm:ss");
    }

    public void MarkUnavailable(string reason)
    {
        HardwareReady = false;
        // 注意：这里不能覆盖 FanSource —— 风扇走的是 AWCC 通道，硬件层挂了它照样能读到，
        // 覆盖掉会把"风扇来源"变成一条无关的硬件层报错。
        UnavailableReason = reason;
    }

    /// <summary>硬件层不可用的原因，只用于状态栏/诊断，不挤占风扇来源那一行。</summary>
    public string UnavailableReason { get; private set; } = "";

    public void MarkReady() => HardwareReady = true;

    /// <summary>连续缺读超过该拍数后，曲线推成断线（NaN），不再沿旧值画水平线。</summary>
    private const int LostTolerance = 2;

    private static bool IsUsable(double value) => !double.IsNaN(value) && value > 0;

    /// <summary>按阈值分级；读不到（NaN / ≤0）视为正常，不弹高温误报。</summary>
    private static TempLevel Classify(double value, double warnAt, double hotAt)
    {
        if (!IsUsable(value)) return TempLevel.Normal;
        if (value >= hotAt) return TempLevel.Hot;
        if (value >= warnAt) return TempLevel.Warn;
        return TempLevel.Normal;
    }

    private static void PushTemperature(Queue<double> queue, double value, ref double lastValid, ref int dropped, ref int streak)
    {
        if (IsUsable(value))
        {
            lastValid = value;
            streak = 0;
            queue.Enqueue(value);
        }
        else
        {
            dropped++;
            streak++;
            // 短时抖动沿用旧值避免断线闪烁；超过容错后推入 NaN，由曲线控件抬笔断线。
            if (streak <= LostTolerance && IsUsable(lastValid)) queue.Enqueue(lastValid);
            else queue.Enqueue(double.NaN);
        }

        while (queue.Count > SeriesLength) queue.Dequeue();
    }

    /// <summary>诊断用：CPU / GPU 温度缺读数的拍数。</summary>
    public string TempDropText =>
        $"CPU {_cpuTempDropped} 拍 / GPU {_gpuTempDropped} 拍（缺读数时曲线沿用上一拍，不画 0）";

    private static string Format(double value, string format) =>
        double.IsNaN(value) || value <= 0 ? "--" : value.ToString(format, System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>带单位的读数：没读到时只显示 --，不能留下"-- %"这种半截字符串。</summary>
    private static string WithUnit(double value, string format, string unit, bool allowZero = false) =>
        double.IsNaN(value) || (!allowZero && value <= 0)
            ? "--"
            : value.ToString(format, System.Globalization.CultureInfo.InvariantCulture) + unit;

    /// <summary>转速/频率这类大数字只输出数值，单位放标签里，避免长串挤爆四栏布局。</summary>
    /// <summary>风扇 0 转是真实状态（低温时 EC 会主动停扇），不能当成"读不到"。</summary>
    private static string FormatFan(double value) =>
        double.IsNaN(value) ? "--" : value.ToString("0", System.Globalization.CultureInfo.InvariantCulture);

    private static string FormatNumber(double value, string format) =>
        double.IsNaN(value) || value <= 0 ? "--" : value.ToString(format, System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>LibreHardwareMonitor 的名字很长（"11th Gen Intel Core i5-11260H"），顶栏只留关键部分。</summary>
    private static string ShortName(string name, string fallback)
    {
        if (string.IsNullOrWhiteSpace(name)) return fallback;

        var cleaned = name
            .Replace("Intel(R) ", "")
            .Replace("NVIDIA ", "")
            .Replace("(R)", "")
            .Replace("(TM)", "")
            .Replace("Core(TM) ", "")
            .Trim();

        return cleaned.Length > 34 ? cleaned.Substring(0, 34) : cleaned;
    }
}