using System.Management;

namespace DellG15Console.Services;

/// <summary>
/// 戴尔 AWCC（Alienware Command Center）ACPI-WMI 接口，命名空间 root\WMI、类 AWCCWmiMethodFunction。
///
/// 这条通道是戴尔机器上唯一能拿到真实风扇转速的地方：标准传感器库（EC / SuperIO）
/// 在 G15 这类机器上完全不暴露 Fan 传感器，而 BIOS 把转速做进了 ACPI-WMI 方法里。
/// 参数是打包整数，低位是子命令、高位是对象编号：
///   arg = (传感器号 &lt;&lt; 8) | 4   传感器温度（℃）
///   arg = (风扇号   &lt;&lt; 8) | 5   风扇转速（RPM）
///   arg = (风扇号   &lt;&lt; 8) | 6   风扇占空比（%）
/// 失败返回 0xFFFFFFFF，参数不支持返回 0xFFFFFFFE。
///
/// 风扇号按机型不同（G15 5511 实测是 50 / 51），所以这里不写死，首次读取时探测一次。
/// 调用一次约 20 ms，交由上层限频，不能每一帧都调。
/// </summary>
internal sealed class DellAwccFan : IDisposable
{
    private const string Namespace = @"root\WMI";
    private const string DeviceQuery = "SELECT * FROM AWCCWmiMethodFunction";

    /// <summary>戴尔约定的风扇号区间：FanID.First=49，FanID.Last=99。</summary>
    private const int FanIdFirst = 49;
    private const int FanIdLast = 99;

    /// <summary>G15 系列最常见的两个风扇号，优先试，命中就省掉整段扫描。</summary>
    private static readonly int[] PreferredFanIds = { 50, 51 };

    private const uint OpFanRpm = 5;

    private readonly object _gate = new();

    private ManagementObject? _device;
    private DateTime _nextConnectUtc = DateTime.MinValue;
    private int[] _fanIds = Array.Empty<int>();
    private int _rebuildCount;
    private string _status = "AWCC 风扇接口未探测";

    /// <summary>给诊断用的一句话状态，同时充当界面上的"风扇来源"。</summary>
    public string Status
    {
        get { lock (_gate) return _status; }
    }

    /// <summary>读两路转速；风扇号只探到一个时两路给同一个值。</summary>
    public bool TryRead(out double first, out double second)
    {
        first = double.NaN;
        second = double.NaN;

        lock (_gate)
        {
            if (!EnsureDevice()) return false;

            if (_fanIds.Length == 0 && !Discover())
            {
                return false;
            }

            var a = ReadFanRpm(_fanIds[0]);

            // 只有一个风扇号时，两路共用这一路读数（EC 只报单路的机型）
            var b = _fanIds.Length > 1 ? ReadFanRpm(_fanIds[1]) : a;

            if (double.IsNaN(a) || double.IsNaN(b))
            {
                // 读数中断（休眠唤醒、BIOS 换档后接口句柄失效）：清掉缓存让它下次重探，
                // 但限制次数，避免坏机型上每帧都全量扫描。
                if (_rebuildCount < 3)
                {
                    _rebuildCount++;
                    _fanIds = Array.Empty<int>();
                    ResetDevice();
                    _status = "AWCC 接口读取中断，正在重新探测";
                }
                else
                {
                    _status = "AWCC 接口存在但读不到转速（本机 BIOS 可能未启用风扇上报）";
                }

                return false;
            }

            first = a;
            second = b;
            _rebuildCount = 0;
            _status = $"AWCC 接口 · 风扇号 {string.Join("/", _fanIds)}（ACPI-WMI 实测转速）";
            return true;
        }
    }

    /// <summary>重新检测时整体重置，下次读取重新连接设备并探测风扇号。</summary>
    public void Reset()
    {
        lock (_gate)
        {
            ResetDevice();
            _fanIds = Array.Empty<int>();
            _rebuildCount = 0;
            _status = "AWCC 风扇接口待重新探测";
        }
    }

    /// <summary>退出时释放长期持有的 WMI 设备句柄，避免 COM/RCW 残留。</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            ResetDevice();
        }
    }

    private void ResetDevice()
    {
        try
        {
            _device?.Dispose();
        }
        catch
        {
            // 释放失败不影响后续重连
        }

        _device = null;
        _nextConnectUtc = DateTime.MinValue;
    }

    private bool EnsureDevice()
    {
        if (_device is not null) return true;

        // 连接失败后冷却 30 秒再试，避免每 2 秒往 WMI 里砸一次失败的连接
        if (DateTime.UtcNow < _nextConnectUtc) return false;

        try
        {
            var scope = new ManagementScope(Namespace);
            scope.Connect();

            // 只从查询结果里取对象路径，然后另建一个长期持有的 ManagementObject：
            // 直接留着 searcher 返回的实例，集合释放后句柄可能失效。
            ManagementPath? targetPath = null;

            using (var searcher = new ManagementObjectSearcher(scope, new ObjectQuery(DeviceQuery)))
            using (var results = searcher.Get())
            {
                foreach (ManagementObject item in results)
                {
                    using (item)
                    {
                        try
                        {
                            targetPath = new ManagementPath(item.Path.Path);
                        }
                        catch
                        {
                            // 路径取不到就继续看下一个实例
                        }
                    }

                    break;
                }
            }

            if (targetPath is null)
            {
                _status = "本机 BIOS 未提供 AWCC 接口（root\\WMI 里没有 AWCCWmiMethodFunction）";
                _nextConnectUtc = DateTime.UtcNow.AddSeconds(30);
                return false;
            }

            var device = new ManagementObject(scope, targetPath, null);

            try
            {
                device.Get();
            }
            catch
            {
                // 取属性失败不影响调用方法，继续
            }

            _device = device;
            _status = "AWCC 接口已连接，正在探测风扇号";
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            _status = "AWCC 接口需要管理员权限（当前进程未提权）";
            _nextConnectUtc = DateTime.UtcNow.AddSeconds(30);
            return false;
        }
        catch (Exception ex)
        {
            _status = "AWCC 接口打不开：" + ex.Message.Trim();
            _nextConnectUtc = DateTime.UtcNow.AddSeconds(30);
            return false;
        }
    }

    /// <summary>
    /// 探测风扇号：先试 G15 常见号，再扫 49~99 全区间，取前两个能返回合理转速的编号。
    /// 只做一次，成功结果缓存。
    /// </summary>
    private bool Discover()
    {
        var candidates = new List<int>(PreferredFanIds);
        for (var id = FanIdFirst; id <= FanIdLast; id++)
        {
            if (!candidates.Contains(id)) candidates.Add(id);
        }

        var found = new List<int>();

        foreach (var id in candidates)
        {
            var rpm = ReadFanRpm(id);
            if (rpm >= 100 && rpm <= 9000) found.Add(id);
            if (found.Count >= 2) break;
        }

        if (found.Count == 0)
        {
            _status = "AWCC 接口在，但 49~99 号都没有风扇转速（BIOS 未启用上报）";
            return false;
        }

        _fanIds = found.ToArray();
        return true;
    }

    private double ReadFanRpm(int fanId)
    {
        var argc = InvokeThermalInformation(((uint)fanId << 8) | OpFanRpm);

        // 0xFFFFFFFF = 调用失败，0xFFFFFFFE = 该编号不支持；都当"没有读数"
        if (argc >= 0xFFFFFFF0u) return double.NaN;

        // 转速量程保护：大于 9000 的返回值说明取错了对象，宁可不用
        return argc <= 9000u ? argc : double.NaN;
    }

    private uint InvokeThermalInformation(uint arg)
    {
        if (_device is null) return 0xFFFFFFFFu;

        try
        {
            using var inParams = _device.GetMethodParameters("Thermal_Information");
            inParams["arg2"] = arg;

            using var outParams = _device.InvokeMethod("Thermal_Information", inParams, null);

            var raw = outParams?["argr"];
            return raw is null ? 0xFFFFFFFFu : Convert.ToUInt32(raw);
        }
        catch
        {
            return 0xFFFFFFFFu;
        }
    }
}