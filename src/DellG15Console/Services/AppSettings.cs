using System.IO;
using System.Text.Json;

namespace DellG15Console.Services;

/// <summary>
/// 本机偏好设置，落在 %LOCALAPPDATA%\DellG15Console\settings.json。
/// 只存程序自己的开关（开机自启的状态在系统里，不在这里重复记一份）。
/// </summary>
public sealed class AppSettings
{
    private static readonly string Directory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DellG15Console");

    private static readonly string FilePath = Path.Combine(Directory, "settings.json");

    private static AppSettings? _current;

    public static AppSettings Current => _current ??= Load();

    /// <summary>点关闭按钮时收进托盘，而不是退出程序。</summary>
    public bool MinimizeOnClose { get; set; }

    /// <summary>更新清单（JSON）的地址。为空表示没配置过，检查更新时提示先填。</summary>
    public string UpdateManifestUrl { get; set; } = "";

    /// <summary>启动时自动套用上次保存/载入的灯光方案。</summary>
    public bool LightingApplyOnStart { get; set; }

    /// <summary>启动时要套用的灯光方案名（保存/载入方案时更新）。</summary>
    public string LightingAutoProfile { get; set; } = "";

    /// <summary>用户保存的命名灯光方案。</summary>
    public List<LightingProfile> LightingProfiles { get; set; } = new();

    /// <summary>上次停留的导航页 key（overview/performance/…），为空回到概览。</summary>
    public string LastNavKey { get; set; } = "";

    /// <summary>传感器刷新间隔（毫秒）。</summary>
    public int IntervalMs { get; set; } = 1000;

    /// <summary>窗口是否置顶。</summary>
    public bool IsTopmost { get; set; }

    /// <summary>录屏：选中的分辨率档位 key（source/fhd/hd）。</summary>
    public string RecorderResolutionKey { get; set; } = "source";

    /// <summary>录屏：画面比例 key（source=跟随屏幕 / 16:9 / 16:10 / 4:3 / 1:1 / 9:16）。</summary>
    public string RecorderAspectKey { get; set; } = "source";

    /// <summary>录屏：帧率（fps）。</summary>
    public int RecorderFps { get; set; } = 30;

    /// <summary>录屏：编码质量档 key（high/balanced/low）。</summary>
    public string RecorderQuality { get; set; } = "balanced";

    /// <summary>录屏：编码格式 key（h264/hevc/av1）。</summary>
    public string RecorderCodecKey { get; set; } = "h264";

    /// <summary>录屏：采集范围模式（fullscreen/region）。</summary>
    public string RecorderMode { get; set; } = "fullscreen";

    /// <summary>录屏：区域矩形（物理像素，左上角坐标 + 宽高）。宽高为 0 表示未框选。</summary>
    public int RecorderRegionX { get; set; }
    public int RecorderRegionY { get; set; }
    public int RecorderRegionW { get; set; }
    public int RecorderRegionH { get; set; }

    /// <summary>录屏：输出目录（空表示此电脑\视频\GConsole）。</summary>
    public string RecorderOutputDir { get; set; } = "";

    /// <summary>录屏：音频来源（mute=静音 / system=仅系统声 / mic=仅麦克风 / systemmic=系统声+麦克风）。</summary>
    public string RecorderAudioMode { get; set; } = "systemmic";

    /// <summary>录屏：系统声音量（0-100）。</summary>
    public int RecorderSystemVol { get; set; } = 80;

    /// <summary>录屏：麦克风音量（0-100）。</summary>
    public int RecorderMicVol { get; set; } = 80;

    /// <summary>录屏：声音延后校准毫秒数。正值把声音推后（声音超前画面时调大），负值把声音提前（声音滞后画面时调小）。</summary>
    public int RecorderAudioDelayMs { get; set; } = 0;

    /// <summary>录屏：是否把鼠标指针画进画面（WGC DrawCursor）。</summary>
    public bool RecorderCaptureCursor { get; set; } = true;

    /// <summary>录屏：所选显示器标识（Display.Id）；空表示主屏/回落首个显示器。</summary>
    public string RecorderDisplayId { get; set; } = "";

    /// <summary>录屏：系统声（loopback）采集设备 ID；空表示系统默认回放设备。</summary>
    public string RecorderSystemDeviceId { get; set; } = "";

    /// <summary>录屏：麦克风采集设备 ID；空表示系统默认录音设备。</summary>
    public string RecorderMicDeviceId { get; set; } = "";

    /// <summary>是否自动跟随固件里的散热档位。</summary>
    public bool FollowExternal { get; set; }

    /// <summary>窗口几何（尺寸 / 位置 / 是否最大化），下次启动恢复。0 表示未保存过。</summary>
    public double WindowLeft { get; set; }
    public double WindowTop { get; set; }
    public double WindowWidth { get; set; }
    public double WindowHeight { get; set; }
    public bool WindowMaximized { get; set; }

    private static AppSettings Load()
    {
        AppSettings? loaded = null;
        try
        {
            if (File.Exists(FilePath))
            {
                var text = File.ReadAllText(FilePath);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    loaded = JsonSerializer.Deserialize<AppSettings>(text);
                }
            }
        }
        catch
        {
            // 配置读坏了就当没配过，不影响启动
        }

        loaded ??= new AppSettings();

        // 旧版本/被截断的配置里可能把集合或字符串写成 null，统一兜底，避免后续解引用空引用
        loaded.LightingProfiles ??= new();
        foreach (var profile in loaded.LightingProfiles)
        {
            profile.Colors ??= new();
            profile.Name = NormalizeText(profile.Name);
            profile.Mode = NormalizeText(profile.Mode);
            if (profile.Mode.Length == 0) profile.Mode = "steady";
        }
        loaded.LightingAutoProfile = NormalizeText(loaded.LightingAutoProfile);
        loaded.UpdateManifestUrl = NormalizeText(loaded.UpdateManifestUrl);
        loaded.LastNavKey = NormalizeText(loaded.LastNavKey);
        if (loaded.LastNavKey is not ("overview" or "performance" or "recorder" or "battery" or "devices" or "system" or "settings"))
            loaded.LastNavKey = "";

        loaded.RecorderResolutionKey = NormalizeText(loaded.RecorderResolutionKey);
        if (loaded.RecorderResolutionKey is not ("source" or "fhd" or "hd")) loaded.RecorderResolutionKey = "source";
        loaded.RecorderAspectKey = NormalizeText(loaded.RecorderAspectKey);
        if (loaded.RecorderAspectKey is not ("source" or "16:9" or "16:10" or "4:3" or "1:1" or "9:16")) loaded.RecorderAspectKey = "source";
        loaded.RecorderQuality = NormalizeText(loaded.RecorderQuality);
        if (loaded.RecorderQuality is not ("high" or "balanced" or "low")) loaded.RecorderQuality = "balanced";
        loaded.RecorderCodecKey = NormalizeText(loaded.RecorderCodecKey);
        if (loaded.RecorderCodecKey is not ("h264" or "hevc" or "av1")) loaded.RecorderCodecKey = "h264";
        loaded.RecorderMode = NormalizeText(loaded.RecorderMode);
        if (loaded.RecorderMode is not ("fullscreen" or "region")) loaded.RecorderMode = "fullscreen";
        loaded.RecorderOutputDir = NormalizeText(loaded.RecorderOutputDir);
        loaded.RecorderAudioMode = NormalizeText(loaded.RecorderAudioMode);
        if (loaded.RecorderAudioMode is not ("mute" or "system" or "mic" or "systemmic")) loaded.RecorderAudioMode = "systemmic";
        if (loaded.RecorderSystemVol is < 0 or > 100) loaded.RecorderSystemVol = 80;
        if (loaded.RecorderMicVol is < 0 or > 100) loaded.RecorderMicVol = 80;
        if (loaded.RecorderAudioDelayMs is < -500 or > 2000) loaded.RecorderAudioDelayMs = 0;
        if (loaded.RecorderRegionW is < 0 or > 7680) loaded.RecorderRegionW = 0;
        if (loaded.RecorderRegionH is < 0 or > 4320) loaded.RecorderRegionH = 0;
        if (loaded.RecorderRegionX < 0) loaded.RecorderRegionX = 0;
        if (loaded.RecorderRegionY < 0) loaded.RecorderRegionY = 0;
        // 合法帧率档位与录屏页 BuildFps 保持一致：24 / 30 / 60；其余值一律回落 30
        if (loaded.RecorderFps is not (24 or 30 or 60)) loaded.RecorderFps = 30;
        loaded.RecorderDisplayId = NormalizeText(loaded.RecorderDisplayId);
        loaded.RecorderSystemDeviceId = NormalizeText(loaded.RecorderSystemDeviceId);
        loaded.RecorderMicDeviceId = NormalizeText(loaded.RecorderMicDeviceId);

        // 间隔给了 0 / 负值或越界值时回落到默认 1 秒，避免定时器拿到非法间隔
        if (loaded.IntervalMs is < 200 or > 10000) loaded.IntervalMs = 1000;

        return loaded;
    }

    /// <summary>字符串归一：null / 纯空白回落空串，其余去首尾空格；路径与选项 key 共用同一规则。</summary>
    private static string NormalizeText(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "" : value.Trim();

    public void Save()
    {
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            // 先写同目录临时文件再原子替换，避免写到一半断电/崩溃留下截断的 settings.json
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch
        {
            // 写不进去（权限/磁盘）只影响记忆，不影响本次开关生效
            try { if (File.Exists(FilePath + ".tmp")) File.Delete(FilePath + ".tmp"); } catch { }
        }
    }
}

/// <summary>一个命名灯光方案：模式 + 速度 + 各分区颜色。</summary>
public sealed class LightingProfile
{
    public string Name { get; set; } = "";
    public string Mode { get; set; } = "steady";
    public double Speed { get; set; } = 50;
    public List<string> Colors { get; set; } = new();
}

/// <summary>灯光颜色（RRGGBB）的规范化与校验，界面输入与自检共用同一套规则。</summary>
public static class LightingColor
{
    /// <summary>接受 #RRGGBB 或 RRGGBB，统一输出带 # 的小写 6 位 hex；非法返回 false。</summary>
    public static bool TryNormalize(string? input, out string hex)
    {
        hex = "";
        if (string.IsNullOrWhiteSpace(input)) return false;

        var value = input.Trim().TrimStart('#');
        if (value.Length != 6) return false;
        if (!value.All(Uri.IsHexDigit)) return false;

        hex = "#" + value.ToLowerInvariant();
        return true;
    }
}