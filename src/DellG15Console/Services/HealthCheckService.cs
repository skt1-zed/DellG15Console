using System.IO;
using DellG15Console.Models;

namespace DellG15Console.Services;

/// <summary>
/// 稳定性自检：对当前只读快照逐项判定 通过 / 警告 / 异常，不做任何硬件写入。
/// 录屏依赖的路径解析与 <see cref="ScreenRecorderService"/> 保持一致（开发平铺 / 便携两级层级）。
/// </summary>
public static class HealthCheckService
{
    /// <summary>温度偏高阈值（°C），与界面告警口径对齐。</summary>
    private const double TempWarnAt = 85;

    public static HealthReport Evaluate(HealthSnapshot s)
    {
        var report = new HealthReport();

        // 1. 管理员权限
        report.Items.Add(s.IsAdministrator
            ? new HealthCheckItem { Name = "运行权限", Status = HealthStatus.Pass, Detail = "已以管理员身份运行" }
            : new HealthCheckItem
            {
                Name = "运行权限",
                Status = HealthStatus.Warn,
                Detail = "未提权运行，CPU 温度 / 封装功耗可能无读数",
                Suggestion = "右键程序 → 以管理员身份运行，监控数据才完整"
            });

        // 2. CPU 温度读数
        report.Items.Add(CheckTemperature("CPU 温度", s.CpuTempC, s.CpuLost));

        // 3. GPU 温度读数
        report.Items.Add(CheckTemperature("GPU 温度", s.GpuTempC, s.GpuLost));

        // 4. 风扇通道
        report.Items.Add(s.FanSource.Contains("AWCC", System.StringComparison.Ordinal)
            ? new HealthCheckItem { Name = "风扇通道", Status = HealthStatus.Pass, Detail = "AWCC 通道可用，转速可读" }
            : new HealthCheckItem
            {
                Name = "风扇通道",
                Status = HealthStatus.Warn,
                Detail = "未接入 AWCC，风扇转速读数受限",
                Suggestion = "确认 Dell AWCC / 热控组件正常；部分机型仅能读到转速、不可换档"
            });

        // 5. BIOS 属性后端
        report.Items.Add(s.BiosAttributeCount > 0
            ? new HealthCheckItem { Name = "BIOS 属性", Status = HealthStatus.Pass, Detail = $"读到 {s.BiosAttributeCount} 项 BIOS 属性" }
            : new HealthCheckItem
            {
                Name = "BIOS 属性",
                Status = HealthStatus.Warn,
                Detail = "未读到 BIOS 属性，BIOS 开关可能不可用",
                Suggestion = "确认以管理员身份运行；部分属性需在 BIOS 开放后才可读写"
            });

        // 6. 机型识别
        report.Items.Add(s.IsTargetMachine
            ? new HealthCheckItem { Name = "机型识别", Status = HealthStatus.Pass, Detail = s.Badge }
            : new HealthCheckItem
            {
                Name = "机型识别",
                Status = HealthStatus.Warn,
                Detail = s.IsDellGSeries ? "已识别为 G 系列，但不在实测适配集合内" : "非戴尔机型，按通用模式仅监视",
                Suggestion = "非目标机型的硬件控制项可能置灰，属正常限制"
            });

        // 7. 电池
        if (!s.HasBattery)
        {
            report.Items.Add(new HealthCheckItem
            {
                Name = "电池",
                Status = HealthStatus.Warn,
                Detail = "未检测到电池（台式机或电池未被识别）",
                Suggestion = "笔记本机型出现该项时，检查电池驱动与连接"
            });
        }
        else
        {
            var healthy = !double.IsNaN(s.BatteryHealthPercent) && s.BatteryHealthPercent >= 60;
            report.Items.Add(healthy
                ? new HealthCheckItem { Name = "电池健康", Status = HealthStatus.Pass, Detail = $"电池健康度 {s.BatteryHealthPercent:0.#}%" }
                : new HealthCheckItem
                {
                    Name = "电池健康",
                    Status = HealthStatus.Warn,
                    Detail = double.IsNaN(s.BatteryHealthPercent) ? "电池未上报设计容量" : $"电池健康度 {s.BatteryHealthPercent:0.#}%，衰减明显",
                    Suggestion = "容量低于 60% 可考虑更换电池"
                });
        }

        // 8. 内存
        report.Items.Add(s.MemoryModuleCount > 0
            ? new HealthCheckItem { Name = "内存", Status = HealthStatus.Pass, Detail = $"读到 {s.MemoryModuleCount} 条内存" }
            : new HealthCheckItem
            {
                Name = "内存",
                Status = HealthStatus.Warn,
                Detail = "未读到内存模块信息",
                Suggestion = "固件 / SMBIOS 未上报内存信息，不影响其余功能"
            });

        // 9. 显示器
        report.Items.Add(s.DisplayCount > 0
            ? new HealthCheckItem { Name = "显示器", Status = HealthStatus.Pass, Detail = $"枚举到 {s.DisplayCount} 台显示器" }
            : new HealthCheckItem { Name = "显示器", Status = HealthStatus.Fail, Detail = "未枚举到显示器，录屏采集不可用" });

        // 10. 音频设备
        report.Items.Add(s.SystemDeviceCount + s.MicDeviceCount > 0
            ? new HealthCheckItem
            {
                Name = "音频设备",
                Status = HealthStatus.Pass,
                Detail = $"桌面声 {s.SystemDeviceCount} 台 · 麦克风 {s.MicDeviceCount} 台"
            }
            : new HealthCheckItem
            {
                Name = "音频设备",
                Status = HealthStatus.Warn,
                Detail = "未枚举到音频设备，录制将无声音轨",
                Suggestion = "检查音频驱动是否正常安装"
            });

        // 11. 编码候选
        report.Items.Add(s.CodecCount > 0
            ? new HealthCheckItem { Name = "编码候选", Status = HealthStatus.Pass, Detail = $"可用编码方案 {s.CodecCount} 种" }
            : new HealthCheckItem { Name = "编码候选", Status = HealthStatus.Warn, Detail = "无可用硬件编码器（NVENC/AMF/QSV），录屏将不可用" });

        // 12. 录屏依赖文件
        var (depOk, depDetail, missing) = ProbeRecorderDependencies();
        report.Items.Add(depOk
            ? new HealthCheckItem { Name = "录屏依赖", Status = HealthStatus.Pass, Detail = depDetail }
            : new HealthCheckItem
            {
                Name = "录屏依赖",
                Status = HealthStatus.Fail,
                Detail = depDetail,
                Suggestion = "依赖文件缺失，请重新安装 / 解压整包，勿单独挪动 exe"
            });

        // 13. 输出目录可写
        var (dirOk, dirDetail) = ProbeOutputDir(s.OutputDir);
        report.Items.Add(dirOk
            ? new HealthCheckItem { Name = "录制输出目录", Status = HealthStatus.Pass, Detail = dirDetail }
            : new HealthCheckItem
            {
                Name = "录制输出目录",
                Status = HealthStatus.Warn,
                Detail = dirDetail,
                Suggestion = "更换一个有权限的保存目录（如「此电脑 / 视频」）"
            });

        // 14. 历史越限事件
        report.Items.Add(s.EventCount > 0
            ? new HealthCheckItem
            {
                Name = "历史事件",
                Status = HealthStatus.Warn,
                Detail = $"记录到 {s.EventCount} 条越限 / 降频事件",
                Suggestion = "在概览 / 性能页回看历史曲线与事件明细，确认是否散热或撞墙"
            }
            : new HealthCheckItem { Name = "历史事件", Status = HealthStatus.Pass, Detail = "无越限 / 降频记录" });

        return report;
    }

    private static HealthCheckItem CheckTemperature(string name, double tempC, bool lost)
    {
        if (lost || double.IsNaN(tempC))
            return new HealthCheckItem
            {
                Name = name,
                Status = HealthStatus.Fail,
                Detail = "温度读数缺失（断流或无读数）",
                Suggestion = "确认提权运行；读数持续缺失时检查监控组件是否被安全软件拦截"
            };

        return tempC >= TempWarnAt
            ? new HealthCheckItem { Name = name, Status = HealthStatus.Warn, Detail = $"当前 {tempC:0}°C，温度偏高" }
            : new HealthCheckItem { Name = name, Status = HealthStatus.Pass, Detail = $"当前 {tempC:0}°C，温度正常" };
    }

    /// <summary>定位 libobs bundle 根目录；与 ScreenRecorderService 的两级层级解析对齐。</summary>
    private static string? ResolveBundleRoot()
    {
        var baseDir = AppContext.BaseDirectory;

        var dev = Path.Combine(baseDir, "tools", "obs");
        if (File.Exists(Path.Combine(dev, "bin", "64bit", "obs.dll")))
            return dev;

        var root = Path.GetFullPath(Path.Combine(baseDir, "..", ".."));
        if (File.Exists(Path.Combine(root, "data", "libobs", "default.effect")))
            return root;

        return null;
    }

    /// <summary>核对录屏所需的内核 / 插件 / 效果 / 回退 ffmpeg 是否就位。</summary>
    private static (bool Ok, string Detail, List<string> Missing) ProbeRecorderDependencies()
    {
        var missing = new List<string>();
        var root = ResolveBundleRoot();

        if (root == null)
            return (false, "未定位到 libobs bundle（obs.dll / default.effect 缺失）", new List<string> { "obs.dll", "default.effect" });

        void Require(string relative)
        {
            if (!File.Exists(Path.Combine(root, relative))) missing.Add(relative);
        }

        Require(Path.Combine("bin", "64bit", "obs.dll"));
        Require(Path.Combine("data", "libobs", "default.effect"));

        var pluginDir = Path.Combine(root, "obs-plugins", "64bit");
        var pluginCount = Directory.Exists(pluginDir)
            ? Directory.GetFiles(pluginDir, "*.dll").Length
            : 0;
        if (pluginCount == 0) missing.Add("obs-plugins/64bit/*.dll");

        Require(Path.Combine("tools", "ffmpeg", "ffmpeg.exe"));

        var ok = missing.Count == 0;
        var detail = ok
            ? $"obs 内核 · {pluginCount} 个插件 · 回退 ffmpeg 均就位"
            : "缺失：" + string.Join("、", missing);
        return (ok, detail, missing);
    }

    /// <summary>检查输出目录存在且可创建临时文件；失败时回落检查默认视频目录。</summary>
    private static (bool Ok, string Detail) ProbeOutputDir(string outputDir)
    {
        var dir = string.IsNullOrWhiteSpace(outputDir)
            ? Environment.GetFolderPath(Environment.SpecialFolder.MyVideos)
            : outputDir;

        try
        {
            Directory.CreateDirectory(dir);
            var probe = Path.Combine(dir, ".gconsole-write-probe.tmp");
            File.WriteAllText(probe, "probe");
            File.Delete(probe);
            return (true, dir);
        }
        catch (Exception ex)
        {
            return (false, $"目录不可写：{dir}（{ex.Message}）");
        }
    }
}
