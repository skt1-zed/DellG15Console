using System.Management;

namespace DellG15Console.Services;

/// <summary>
/// 散热模式的"立即生效"通道。
///
/// 背景（G15 5511 / BIOS 1.29.0 实测）：只写 DCIM 的 BIOS 属性 <c>ThermalManagement</c>，
/// 属性值确实会变、也能回读，但**不驱动 EC**——风扇曲线不动，表现为"点了没反应"。
/// 真正让 EC 立刻换档的是 AWCC 的 ACPI-WMI 方法：
///
///   Thermal_Control(arg = (thermalMode &lt;&lt; 8) | 1)  返回 0 = 成功
///
/// 本机实测（返回 0 且 BIOS 属性同步变化）的映射：
///   静音 Quiet            -> 163  (USTT_Quiet)
///   均衡 Optimized        -> 160  (USTT_Balanced)
///   冷却 Cool             -> 162  (USTT_Cool)
///   G 模式 UltraPerformance -> 171 (G_Mode)
/// 另外 150/151/152（非 USTT 的旧枚举）在本机一律返回 0xFFFFFFFF，不能用。
/// </summary>
internal sealed class DellThermalControl : IDisposable
{
    private const string Namespace = @"root\WMI";
    private const string DeviceQuery = "SELECT * FROM AWCCWmiMethodFunction";
    private const uint OpApplyThermalMode = 1;

    private readonly object _gate = new();
    private readonly Dictionary<string, int> _modeCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Quiet"] = 163,
        ["Optimized"] = 160,
        ["Cool"] = 162,
        ["UltraPerformance"] = 171
    };

    private ManagementObject? _device;
    private DateTime _nextConnectUtc = DateTime.MinValue;
    private string _status = "AWCC 散热控制未探测";

    public string Status
    {
        get { lock (_gate) return _status; }
    }

    /// <summary>本机是否认这套编码（探测过一次就缓存）。</summary>
    public bool IsSupported
    {
        get { lock (_gate) return _device is not null; }
    }

    /// <summary>切换散热模式；返回 false 时调用方应退回写 BIOS 属性。</summary>
    public (bool Ok, string Message) Apply(string biosValue)
    {
        if (!_modeCodes.TryGetValue(biosValue ?? "", out var mode))
        {
            return (false, $"未知的散热模式 {biosValue}");
        }

        lock (_gate)
        {
            if (!EnsureDevice(out var error))
            {
                return (false, error);
            }

            var argc = InvokeThermalControl(((uint)mode << 8) | OpApplyThermalMode);

            if (argc == 0)
            {
                _status = $"已通过 AWCC 切换（模式号 {mode}）";
                return (true, "已生效（EC 已切换，风扇曲线立即变化）");
            }

            var detail = argc == 0xFFFFFFFEu
                ? "该模式号未被本机接受"
                : $"返回 0x{argc:X8}";

            _status = $"AWCC 切换失败：{detail}";
            return (false, $"EC 拒绝切换（{detail}）");
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            try
            {
                _device?.Dispose();
            }
            catch
            {
                // 释放失败不影响重连
            }

            _device = null;
            _nextConnectUtc = DateTime.MinValue;
            _status = "AWCC 散热控制待重新探测";
        }
    }

    /// <summary>退出时释放长期持有的 WMI 设备句柄，避免 COM/RCW 残留。</summary>
    public void Dispose() => Reset();

    private bool EnsureDevice(out string error)
    {
        error = "";

        if (_device is not null) return true;

        if (DateTime.UtcNow < _nextConnectUtc)
        {
            error = _status;
            return false;
        }

        try
        {
            var scope = new ManagementScope(Namespace);
            scope.Connect();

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
                            // 取不到路径就看下一个实例
                        }
                    }

                    break;
                }
            }

            if (targetPath is null)
            {
                _status = "本机没有 AWCC 接口，只能写 BIOS 属性";
                _nextConnectUtc = DateTime.UtcNow.AddSeconds(30);
                error = _status;
                return false;
            }

            var device = new ManagementObject(scope, targetPath, null);

            try
            {
                device.Get();
            }
            catch
            {
                // 读属性失败不影响调用方法
            }

            _device = device;
            _status = "AWCC 散热控制已连接";
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            _status = "AWCC 散热控制需要管理员权限";
            _nextConnectUtc = DateTime.UtcNow.AddSeconds(30);
            error = _status;
            return false;
        }
        catch (Exception ex)
        {
            _status = "AWCC 散热控制打不开：" + ex.Message.Trim();
            _nextConnectUtc = DateTime.UtcNow.AddSeconds(30);
            error = _status;
            return false;
        }
    }

    private uint InvokeThermalControl(uint arg)
    {
        if (_device is null) return 0xFFFFFFFFu;

        try
        {
            using var inParams = _device.GetMethodParameters("Thermal_Control");
            inParams["arg2"] = arg;

            using var outParams = _device.InvokeMethod("Thermal_Control", inParams, null);

            var raw = outParams?["argr"];
            return raw is null ? 0xFFFFFFFFu : Convert.ToUInt32(raw);
        }
        catch
        {
            return 0xFFFFFFFFu;
        }
    }
}