namespace DellG15Console.Services;

/// <summary>
/// 显示快捷通道：亮度走 root\WMI 的 WmiMonitorBrightness / WmiMonitorBrightnessMethods；
/// 刷新率与分辨率走 Win32_VideoController，本轮只做只读展示（切换刷新率需显示配置 API，
/// 不在本机通道内强制下发）。任何取不到的情况都退化为"无读数"，不编造。
/// </summary>
internal sealed class DisplayService
{
    /// <summary>当前亮度 0–100；取不到返回 -1。</summary>
    public int ReadBrightness()
    {
        var row = Wmi.Query("SELECT CurrentBrightness FROM WmiMonitorBrightness", @"root\wmi").FirstOrDefault();
        if (row is null) return -1;

        var value = row.GetInt("CurrentBrightness");
        return value < 0 ? -1 : Math.Clamp(value, 0, 100);
    }

    /// <summary>写入屏幕亮度；通道不可用时如实返回失败。</summary>
    public (bool Ok, string Message) ApplyBrightness(int level)
    {
        level = Math.Clamp(level, 0, 100);

        var ok = Wmi.TryWithObject(
            "SELECT * FROM WmiMonitorBrightnessMethods",
            @"root\wmi",
            item =>
            {
                using var parameters = item.GetMethodParameters("WmiSetBrightness");
                parameters["Timeout"] = (uint)0;
                parameters["Brightness"] = (uint)level;
                using var result = item.InvokeMethod("WmiSetBrightness", parameters, null);
                return true;
            });

        return ok ? (true, $"亮度已设为 {level}%") : (false, "本机未暴露亮度调节通道");
    }

    /// <summary>当前分辨率与刷新率只读文本，如 "1920×1080 · 120 Hz"。</summary>
    public string RefreshText()
    {
        var row = Wmi.Query("SELECT Name, CurrentRefreshRate, CurrentHorizontalResolution, CurrentVerticalResolution",
                @"root\cimv2")
            .FirstOrDefault(r => r.GetInt("CurrentHorizontalResolution") > 0);

        if (row is null) return "--";

        var horizontal = row.GetInt("CurrentHorizontalResolution");
        var vertical = row.GetInt("CurrentVerticalResolution");
        var hz = row.GetInt("CurrentRefreshRate");

        return hz > 0
            ? $"{horizontal}×{vertical} · {hz} Hz"
            : $"{horizontal}×{vertical}";
    }
}
