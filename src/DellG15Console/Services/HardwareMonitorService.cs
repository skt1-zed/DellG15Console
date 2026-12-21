using DellG15Console.Models;
using LibreHardwareMonitor.Hardware;

namespace DellG15Console.Services;

/// <summary>
/// 传感器读取层：CPU/GPU 温度、功耗、占用率走 LibreHardwareMonitor（内核驱动，
/// 精度和兼容性最好）；风扇转速先用传感器库，拿不到再走戴尔 AWCC 的 ACPI-WMI 接口
/// （戴尔机器上转速只在这里，EC 层是空的）；温度全不可读时退化为 ACPI 热区。
/// 只报能拿到的真实值，不编造数据。
/// </summary>
public sealed class HardwareMonitorService : IDisposable
{
    private readonly object _gate = new();
    private readonly DellAwccFan _awccFan = new();
    private Computer? _computer;
    private bool _openAttempted;
    private string _fanSource = "正在探测风扇接口";
    private string _cpuName = "";
    private string _gpuName = "";

    // 采样节流：主板/EC 的读取最贵，风扇转速变化又慢，没必要每次全刷
    private int _tick;
    private bool _boardFanProbeDone;
    private string _timingText = "";

    // NVIDIA 的 NVAPI 单次更新要 600 ms 上下，是整轮采样的大头。
    // 显卡温度/功耗/频率变化慢，按固定间隔刷新，其余时间复用上次读数。
    private const double GpuRefreshSeconds = 2.0;
    private DateTime _lastGpuRefresh = DateTime.MinValue;
    private double _gpuTemp = double.NaN;
    private double _gpuPower = double.NaN;
    private double _gpuLoad = double.NaN;
    private double _gpuClock = double.NaN;

    // 风扇走 WMI，一次两路约 40 ms，同样按间隔刷新，其余时间复用读数。
    private const double FanRefreshSeconds = 2.0;
    private DateTime _lastFanRefresh = DateTime.MinValue;
    private double _awccFanFirst = double.NaN;
    private double _awccFanSecond = double.NaN;

    // 非提权兜底：LHM 内核驱动未加载时，CPU 频率/占用走 WMI 格式化性能类（用户态可读）。
    // 温度/封装功耗在非提权下没有公开通道，保持无读数，不编数字。
    private const double FallbackRefreshSeconds = 2.0;
    private DateTime _lastFallbackUtc = DateTime.MinValue;
    private double _fallbackLoad = double.NaN;
    private double _fallbackClockGhz = double.NaN;

    /// <summary>最近一次采样的分项耗时，供诊断输出。</summary>
    public string TimingText
    {
        get { lock (_gate) return _timingText; }
    }

    public string CpuName
    {
        get { lock (_gate) return _cpuName; }
    }

    public string GpuName
    {
        get { lock (_gate) return _gpuName; }
    }

    public string FanSource
    {
        get { lock (_gate) return _fanSource; }
    }

    /// <summary>AWCC 风扇接口的独立状态，诊断里单列一行。</summary>
    public string AwccFanStatus => _awccFan.Status;

    /// <summary>重新检测时清掉风扇号缓存，让下一次采样重新探测。</summary>
    public void ResetFanProbe()
    {
        lock (_gate)
        {
            _awccFan.Reset();
            _lastFanRefresh = DateTime.MinValue;
            _awccFanFirst = double.NaN;
            _awccFanSecond = double.NaN;
        }
    }

    /// <summary>LibreHardwareMonitor 是否成功挂上（缺驱动/无管理员权限时会失败）。</summary>
    public bool IsHardwareLayerReady
    {
        get { lock (_gate) return _computer is not null; }
    }

    /// <summary>
    /// 后台提前打开硬件层并做首次枚举（建树 + 首轮 Update）。
    /// 首拍采样等到这棵现成的树即可，不用在界面已经上屏后再等一次冷启动。
    /// </summary>
    public void WarmUp()
    {
        lock (_gate)
        {
            if (_openAttempted) return;
        }

        _ = System.Threading.Tasks.Task.Run(() =>
        {
            lock (_gate) EnsureOpen();
        });
    }

    private void EnsureOpen()
    {
        if (_openAttempted) return;
        _openAttempted = true;

        try
        {
            _computer = new Computer
            {
                IsCpuEnabled = true,
                IsGpuEnabled = true,
                IsMotherboardEnabled = true,
                // 以下保持关闭，减少轮询开销（内存信息走 WMI）
                IsMemoryEnabled = false,
                IsStorageEnabled = false,
                IsNetworkEnabled = false,
                IsControllerEnabled = false
            };

            _computer.Open();

            foreach (var hardware in _computer.Hardware)
            {
                hardware.Update();
                if (hardware.HardwareType == HardwareType.Cpu) _cpuName = hardware.Name;
                if (IsGpu(hardware.HardwareType)) _gpuName = hardware.Name;
            }
        }
        catch
        {
            _computer = null;
        }
    }

    private static bool IsGpu(HardwareType type) =>
        type is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel;

    public SensorSnapshot Sample()
    {
        lock (_gate)
        {
            EnsureOpen();

            if (_computer is null)
            {
                // 硬件层没起来（缺驱动/没提权）也要把风扇试一遍：转速本来就不依赖 LHM
                var (fallbackCpuFan, fallbackGpuFan) = ResolveFans(null, null, null);
                var (fallbackLoad, fallbackClock) = ReadCpuFallback();

                return new SensorSnapshot
                {
                    CpuTempC = ReadAcpiCpuTemp(),
                    CpuLoadPct = fallbackLoad,
                    CpuClockGhz = fallbackClock,
                    CpuFanRpm = fallbackCpuFan,
                    GpuFanRpm = fallbackGpuFan,
                    CpuName = _cpuName,
                    GpuName = _gpuName,
                    FanSource = _fanSource
                };
            }

            IHardware? cpu = null;
            IHardware? gpu = null;
            IHardware? board = null;
            var gpus = new List<IHardware>();

            _tick++;
            var timings = new List<string>();

            var gpuDue = (DateTime.UtcNow - _lastGpuRefresh).TotalSeconds >= GpuRefreshSeconds;

            foreach (var hardware in _computer.Hardware)
            {
                var isBoard = hardware.HardwareType == HardwareType.Motherboard;
                var isGpuHardware = IsGpu(hardware.HardwareType);

                if (isGpuHardware || (isBoard && _boardFanProbeDone && _tick % 4 != 0))
                {
                    if (isBoard) board = hardware;
                    if (isGpuHardware) gpus.Add(hardware);

                    // 显卡未到刷新时间 / 主板这拍不刷，直接复用上次读数
                    if (!isGpuHardware) continue;
                    if (!gpuDue)
                    {
                        timings.Add($"{hardware.HardwareType} 跳过");
                        continue;
                    }
                }

                var watch = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    hardware.Update();

                    foreach (var sub in hardware.SubHardware)
                    {
                        sub.Update();
                    }
                }
                catch
                {
                    // 单个硬件的驱动异常不影响其它硬件
                }
                watch.Stop();

                timings.Add($"{hardware.HardwareType} {watch.Elapsed.TotalMilliseconds:0}ms");

                if (isGpuHardware) _lastGpuRefresh = DateTime.UtcNow;

                if (hardware.HardwareType == HardwareType.Cpu) cpu = hardware;
                else if (isGpuHardware) { if (!gpus.Contains(hardware)) gpus.Add(hardware); }
                else if (isBoard) board = hardware;
            }

            _timingText = string.Join(" · ", timings);

            // 核显 + 独显都在时优先显示独显，这才是游戏负载关心的那一路
            gpu = gpus.FirstOrDefault(g => g.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd)
                  ?? gpus.FirstOrDefault();

            var cpuTemp = PickCpuTemperature(cpu);
            // LHM 挂上但温度通道未出值（常见于未提权、内核驱动未加载）时，再退化一次 ACPI 热区；
            // 与 _computer=null 分支同源，避免"硬件树在但温度空"的机型彻底拿不到温度。
            if (double.IsNaN(cpuTemp)) cpuTemp = ReadAcpiCpuTemp();
            var cpuPower = PickPower(cpu);
            var cpuLoad = PickLoad(cpu, "CPU Total");
            var cpuClock = PickCpuClockGhz(cpu);

            // LHM 的内核驱动通道（频率/封装功耗）在未提权时为空；频率/占用用 WMI 用户态兜底补齐。
            var (fbLoad, fbClock) = ReadCpuFallback();
            if (double.IsNaN(cpuLoad)) cpuLoad = fbLoad;
            if (double.IsNaN(cpuClock)) cpuClock = fbClock;

            // 显卡读数：轮到刷新才重算，否则沿用上次（NVAPI 一次 600 ms，不能每秒都做）
            if (gpuDue)
            {
                _gpuTemp = PickSensor(gpu, SensorType.Temperature, "GPU Core", "GPU Hot Spot", "GPU");
                _gpuPower = PickPower(gpu);
                _gpuLoad = PickGpuLoad(gpu);
                _gpuClock = PickSensor(gpu, SensorType.Clock, "GPU Core", "GPU");

                if (double.IsNaN(_gpuTemp))
                {
                    var igpu = gpus.FirstOrDefault(g => g.HardwareType == HardwareType.GpuIntel);
                    _gpuTemp = PickSensor(igpu, SensorType.Temperature, "GPU Core", "GPU");
                }
            }

            var gpuTemp = _gpuTemp;
            var gpuPower = _gpuPower;
            var gpuLoad = _gpuLoad;
            var gpuClock = _gpuClock;

            var (cpuFan, gpuFan) = ResolveFans(board, gpu, cpu);
            _boardFanProbeDone = true;

            if (cpu is not null && !string.IsNullOrEmpty(cpu.Name)) _cpuName = cpu.Name;
            if (gpu is not null && !string.IsNullOrEmpty(gpu.Name)) _gpuName = gpu.Name;

            return new SensorSnapshot
            {
                CpuTempC = cpuTemp,
                CpuPowerW = cpuPower,
                CpuLoadPct = cpuLoad,
                CpuFanRpm = cpuFan,
                CpuClockGhz = cpuClock,
                GpuTempC = gpuTemp,
                GpuPowerW = gpuPower,
                GpuLoadPct = gpuLoad,
                GpuFanRpm = gpuFan,
                GpuClockMhz = gpuClock,
                CpuName = _cpuName,
                GpuName = _gpuName,
                FanSource = _fanSource
            };
        }
    }

    // ---------- 取值策略 ----------

    private static double PickCpuTemperature(IHardware? cpu)
    {
        var value = PickSensor(cpu, SensorType.Temperature,
            "Core (Tctl/Tdie)", "CPU Package", "Package", "Core Max", "Core Average");

        if (!double.IsNaN(value)) return value;

        // 兜底：取该硬件所有温度传感器中的最高值
        var temps = ReadSensors(cpu, SensorType.Temperature).ToList();
        return temps.Count == 0 ? double.NaN : temps.Max();
    }

    private static double PickPower(IHardware? hardware)
    {
        var value = PickSensor(hardware, SensorType.Power,
            "Package", "GPU Package", "GPU Power", "CPU Package", "Total");

        if (!double.IsNaN(value)) return value;

        var powers = ReadSensors(hardware, SensorType.Power).ToList();
        return powers.Count == 0 ? double.NaN : powers.Max();
    }

    private static double PickLoad(IHardware? hardware, string preferred)
    {
        var value = PickSensor(hardware, SensorType.Load, preferred);
        if (!double.IsNaN(value)) return value;

        var loads = ReadSensors(hardware, SensorType.Load).ToList();
        return loads.Count == 0 ? double.NaN : loads.Max();
    }

    /// <summary>GPU 占用率：优先 GPU Core，其次任何非显存类的负载项。</summary>
    private static double PickGpuLoad(IHardware? gpu)
    {
        var direct = PickSensor(gpu, SensorType.Load, "GPU Core");
        if (!double.IsNaN(direct)) return direct;

        if (gpu is null) return double.NaN;

        var candidates = EnumerateSensors(gpu)
            .Where(s => s.SensorType == SensorType.Load && s.Value.HasValue)
            .Where(s => !s.Name.Contains("Memory", StringComparison.OrdinalIgnoreCase) &&
                        !s.Name.Contains("Bus", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (candidates.Count == 0) return double.NaN;
        return candidates.Max(s => (double)s.Value!.Value);
    }

    /// <summary>CPU 频率：取各物理核心时钟的平均值（MHz → GHz），拿不到就当未知。</summary>
    private static double PickCpuClockGhz(IHardware? cpu)
    {
        if (cpu is null) return double.NaN;

        var clocks = EnumerateSensors(cpu)
            .Where(s => s.SensorType == SensorType.Clock && s.Value.HasValue && s.Value.Value > 0)
            .ToList();

        if (clocks.Count == 0) return double.NaN;

        var cores = clocks
            .Where(s => s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var use = cores.Count > 0 ? cores : clocks;
        return use.Average(s => (double)s.Value!.Value) / 1000d;
    }

    /// <summary>按优先级名字匹配单个传感器，含子硬件（核显/独显挂在同一棵树里）。</summary>
    private static double PickSensor(IHardware? hardware, SensorType type, params string[] preferredNames)
    {
        if (hardware is null) return double.NaN;

        var sensors = EnumerateSensors(hardware)
            .Where(s => s.SensorType == type && s.Value.HasValue)
            .ToList();

        foreach (var name in preferredNames)
        {
            var hit = sensors.FirstOrDefault(s =>
                s.Name.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                s.Name.Contains(name, StringComparison.OrdinalIgnoreCase));

            if (hit is not null) return hit.Value!.Value;
        }

        return double.NaN;
    }

    private static IEnumerable<double> ReadSensors(IHardware? hardware, SensorType type)
    {
        if (hardware is null) return Enumerable.Empty<double>();

        return EnumerateSensors(hardware)
            .Where(s => s.SensorType == type && s.Value.HasValue)
            .Select(s => (double)s.Value!.Value);
    }

    private static IEnumerable<ISensor> EnumerateSensors(IHardware hardware)
    {
        foreach (var sensor in hardware.Sensors)
        {
            yield return sensor;
        }

        foreach (var sub in hardware.SubHardware)
        {
            foreach (var sensor in sub.Sensors)
            {
                yield return sensor;
            }
        }
    }

    /// <summary>
    /// 风扇转速：先用传感器库带名字的 CPU/GPU 风扇；传感器库里一个 Fan 都没有时
    /// （戴尔 G15 就是这种，EC 不上报），改走 AWCC 的 ACPI-WMI 接口。
    /// 两条路都拿不到就返回 NaN，界面显示 --，绝不编数字。
    /// </summary>
    private (double Cpu, double Gpu) ResolveFans(IHardware? board, IHardware? gpu, IHardware? cpu)
    {
        var readings = new List<(string Name, double Rpm)>();

        foreach (var host in new[] { board, cpu, gpu })
        {
            if (host is null) continue;

            foreach (var sensor in EnumerateSensors(host))
            {
                if (sensor.SensorType != SensorType.Fan || !sensor.Value.HasValue) continue;

                var rpm = sensor.Value.Value;
                // 百分比转速（0-100）不能当 RPM 用
                if (rpm < 100) continue;

                readings.Add(($"{(host == gpu ? "GPU " : "")}{sensor.Name}", rpm));
            }
        }

        if (readings.Count == 0)
        {
            return ReadFansFromAwcc();
        }

        var cpuFan = readings.FirstOrDefault(r => r.Name.Contains("CPU", StringComparison.OrdinalIgnoreCase));
        var gpuFan = readings.FirstOrDefault(r => r.Name.Contains("GPU", StringComparison.OrdinalIgnoreCase));

        double cpuRpm;
        double gpuRpm;

        if (cpuFan.Rpm > 0 && gpuFan.Rpm > 0)
        {
            cpuRpm = cpuFan.Rpm;
            gpuRpm = gpuFan.Rpm;
            _fanSource = $"独立读数 · {readings.Count} 路风扇";
        }
        else if (readings.Count >= 2)
        {
            var ordered = readings.OrderByDescending(r => r.Rpm).ToList();
            cpuRpm = ordered[0].Rpm;
            gpuRpm = ordered[1].Rpm;
            _fanSource = "双风扇自动映射（按序号）";
        }
        else
        {
            cpuRpm = readings[0].Rpm;
            gpuRpm = readings[0].Rpm;
            _fanSource = "共享读数（EC 只上报单路转速）";
        }

        return (cpuRpm, gpuRpm);
    }

    /// <summary>AWCC 通道：按 FanRefreshSeconds 限频，两次之间复用上次读数。</summary>
    private (double Cpu, double Gpu) ReadFansFromAwcc()
    {
        if ((DateTime.UtcNow - _lastFanRefresh).TotalSeconds >= FanRefreshSeconds)
        {
            _lastFanRefresh = DateTime.UtcNow;

            if (_awccFan.TryRead(out var first, out var second))
            {
                _awccFanFirst = first;
                _awccFanSecond = double.IsNaN(second) ? first : second;
            }
            else
            {
                _awccFanFirst = double.NaN;
                _awccFanSecond = double.NaN;
            }
        }

        _fanSource = _awccFan.Status;

        return double.IsNaN(_awccFanFirst)
            ? (double.NaN, double.NaN)
            : (_awccFanFirst, _awccFanSecond);
    }

    /// <summary>
    /// 非提权用户态兜底：占用取 WMI 处理器性能时间；频率按「基频 × 处理器性能百分比」估算。
    /// 基频不查 Win32_Processor（该 WMI 类单次约 1 秒，冷/热都慢），改读注册表
    /// HKLM\HARDWARE\DESCRIPTION\System\CentralProcessor\0!~MHz，用户态亚毫秒返回。
    /// 任一通道失败返回 NaN。
    /// </summary>
    private (double Load, double ClockGhz) ReadCpuFallback()
    {
        lock (_gate)
        {
            if ((DateTime.UtcNow - _lastFallbackUtc).TotalSeconds < FallbackRefreshSeconds)
                return (_fallbackLoad, _fallbackClockGhz);

            _lastFallbackUtc = DateTime.UtcNow;

            double load = double.NaN;
            double clockGhz = double.NaN;
            double baseClockMhz = ReadBaseClockMhz();
            double perfPct = double.NaN;

            try
            {
                var perf = Wmi.Query(
                    "SELECT PercentProcessorPerformance, PercentProcessorTime FROM Win32_PerfFormattedData_Counters_ProcessorInformation WHERE Name='_Total'");
                if (perf.Count > 0)
                {
                    perfPct = perf[0].GetDouble("PercentProcessorPerformance");
                    var perfTime = perf[0].GetDouble("PercentProcessorTime");
                    if (!double.IsNaN(perfTime) && perfTime > 0) load = perfTime;
                }
            }
            catch
            {
                // 兜底通道异常时保留 NaN，不影响其它读数
            }

            if (!double.IsNaN(load)) load = Math.Clamp(load, 0, 100);

            if (!double.IsNaN(baseClockMhz) && baseClockMhz > 0)
            {
                var clockMhz = !double.IsNaN(perfPct) && perfPct > 0
                    ? baseClockMhz * perfPct / 100d
                    : baseClockMhz;
                clockGhz = clockMhz / 1000d;
            }

            _fallbackLoad = load;
            _fallbackClockGhz = clockGhz;
            return (_fallbackLoad, _fallbackClockGhz);
        }
    }

    /// <summary>读注册表标称基频（MHz）；读不到返回 NaN。</summary>
    private static double ReadBaseClockMhz()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            var raw = key?.GetValue("~MHz");
            return raw switch
            {
                int mhz when mhz > 0 => mhz,
                long l when l > 0 => l,
                _ => double.NaN
            };
        }
        catch
        {
            return double.NaN;
        }
    }

    /// <summary>LHM 不可用时的温度兜底：ACPI 热区（单位为 0.1K）。</summary>
    private static double ReadAcpiCpuTemp()
    {
        foreach (var row in Wmi.Query("SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature", @"root\wmi"))
        {
            var raw = row.GetDouble("CurrentTemperature");
            if (double.IsNaN(raw) || raw <= 0) continue;

            var celsius = raw / 10d - 273.15d;
            if (celsius > 1 && celsius < 130) return celsius;
        }

        return double.NaN;
    }

    /// <summary>把所有硬件与传感器原样倒出来，用于诊断"为什么某一项没有读数"。</summary>
    public string DumpSensors()
    {
        lock (_gate)
        {
            if (_computer is null) return "  （硬件层未开启：需要管理员权限）";

            var sb = new System.Text.StringBuilder();

            foreach (var hardware in _computer.Hardware)
            {
                sb.AppendLine($"  [{hardware.HardwareType}] {hardware.Name}");

                foreach (var sensor in hardware.Sensors)
                {
                    if (sensor.Value is null) continue;
                    sb.AppendLine($"    {sensor.SensorType,-12} {sensor.Name} = {sensor.Value.Value:0.###}");
                }

                foreach (var sub in hardware.SubHardware)
                {
                    sb.AppendLine($"    └ [{sub.HardwareType}] {sub.Name}");

                    foreach (var sensor in sub.Sensors)
                    {
                        if (sensor.Value is null) continue;
                        sb.AppendLine($"      {sensor.SensorType,-12} {sensor.Name} = {sensor.Value.Value:0.###}");
                    }
                }
            }

            return sb.Length == 0 ? "  （没有可读传感器）" : sb.ToString();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            try
            {
                _computer?.Close();
            }
            catch
            {
                // 关闭失败无需处理
            }

            _computer = null;

            _awccFan.Dispose();
        }
    }
}