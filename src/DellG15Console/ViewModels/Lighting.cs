using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Media;
using DellG15Console.Services;

namespace DellG15Console.ViewModels;

/// <summary>一个可点的色块。</summary>
public sealed class LightingSwatch : ObservableObject
{
    private bool _isSelected;

    public LightingSwatch(string hex, Action<LightingSwatch> select)
    {
        Hex = hex;
        Brush = ToBrush(hex);
        SelectCommand = new RelayCommand(_ => select(this));
    }

    public string Hex { get; }
    public Brush Brush { get; }
    public ICommand SelectCommand { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
    }

    internal static SolidColorBrush ToBrush(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}

/// <summary>一个物理分区：一排色块里选一个颜色。</summary>
public sealed class LightingZone : ObservableObject
{
    private LightingSwatch _current;
    private string _customHex = "";

    public LightingZone(string name, IReadOnlyList<string> palette, string? initialHex = null)
    {
        Name = name;
        Swatches = new ObservableCollection<LightingSwatch>();

        foreach (var hex in palette) Swatches.Add(new LightingSwatch(hex, Pick));

        _current = Swatches.FirstOrDefault(s => string.Equals(s.Hex, initialHex, StringComparison.OrdinalIgnoreCase))
                   ?? Swatches[0];
        _current.IsSelected = true;

        ApplyCustomCommand = new RelayCommand(_ => ApplyCustom());
    }

    public string Name { get; }
    public ObservableCollection<LightingSwatch> Swatches { get; }

    public Brush CurrentBrush => _current.Brush;
    public string CurrentHex => _current.Hex;

    /// <summary>手动输入的自定义颜色（#RRGGBB 或 RRGGBB）。</summary>
    public string CustomHex
    {
        get => _customHex;
        set => Set(ref _customHex, value);
    }

    public ICommand ApplyCustomCommand { get; }

    /// <summary>把输入的颜色规范化后加入色板并选中；非法输入不改动当前颜色。</summary>
    private void ApplyCustom()
    {
        if (!LightingColor.TryNormalize(_customHex, out var hex)) return;

        var existing = Swatches.FirstOrDefault(s =>
            string.Equals(s.Hex, hex, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            existing = new LightingSwatch(hex, Pick);
            Swatches.Add(existing);
        }

        Pick(existing);
        CustomHex = "";
    }

    /// <summary>把本分区统一到指定颜色（色板没有就补一个），用于"全部分区同色"。</summary>
    public void SyncColor(string hex)
    {
        var existing = Swatches.FirstOrDefault(s =>
            string.Equals(s.Hex, hex, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            existing = new LightingSwatch(hex, Pick);
            Swatches.Add(existing);
        }

        Pick(existing);
    }

    private void Pick(LightingSwatch swatch)
    {
        foreach (var item in Swatches) item.IsSelected = ReferenceEquals(item, swatch);
        _current = swatch;
        OnPropertyChanged(nameof(CurrentBrush));
        OnPropertyChanged(nameof(CurrentHex));
    }
}

/// <summary>灯效模式（常亮 / 呼吸 / 波浪）。</summary>
public sealed class LightingMode : ObservableObject
{
    private bool _isSelected;

    public LightingMode(string key, string label, string description, Action<LightingMode> select)
    {
        Key = key;
        Label = label;
        Description = description;
        SelectCommand = new RelayCommand(_ => select(this));
    }

    public string Key { get; }
    public string Label { get; }
    public string Description { get; }
    public ICommand SelectCommand { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
    }
}

/// <summary>
/// 键盘灯光：先探测本机是单色还是多区彩色，再决定界面给什么。
/// 单色机型只显示判定结果，彩色机型才展开分区与灯效。
/// </summary>
public sealed class KeyboardLightingViewModel : ObservableObject
{
    /// <summary>分区取色用的固定色板，够用又不至于让人挑花眼。</summary>
    private static readonly string[] Palette =
    {
        "#FF3B30", "#FF9F0A", "#FFD60A", "#30D158",
        "#32D7E3", "#0A84FF", "#BF5AF2", "#F2F5F9"
    };

    private readonly BiosAttributeService _bios;
    private KeyboardLightingProfile _profile;
    private LightingMode _mode;
    private double _speed = 50;
    private string _statusText = "";
    private string _statusKind = "muted";
    private bool _isBusy;
    private string _profileName = "";
    private bool _applyOnStart;

    public KeyboardLightingViewModel(BiosAttributeService bios)
    {
        _bios = bios;
        _profile = KeyboardLightingProbe.Probe(bios);

        Modes.Add(new LightingMode("steady", "常亮", "所有分区固定显示当前颜色", SelectMode));
        Modes.Add(new LightingMode("breath", "呼吸", "亮度缓慢起伏后回升，循环往复", SelectMode));
        Modes.Add(new LightingMode("wave", "波浪", "颜色从一侧向另一侧依次流动", SelectMode));
        Modes.Add(new LightingMode("ripple", "流光", "光带沿键盘方向快速扫过", SelectMode));
        Modes.Add(new LightingMode("rainbow", "彩虹", "颜色在色谱中循环渐变", SelectMode));
        Modes.Add(new LightingMode("strobe", "频闪", "按节奏明暗闪烁", SelectMode));
        Modes.Add(new LightingMode("heat", "随温变色", "颜色随温度由冷转暖，需控制器支持", SelectMode));

        _mode = Modes[0];
        _mode.IsSelected = true;

        ApplyCommand = new AsyncRelayCommand(_ => ApplyAsync());
        SaveProfileCommand = new RelayCommand(_ => SaveProfile());
        LoadProfileCommand = new RelayCommand(p => LoadProfile(p as LightingProfile));
        DeleteProfileCommand = new RelayCommand(p => DeleteProfile(p as LightingProfile));
        SyncZonesCommand = new RelayCommand(_ => SyncZones());

        foreach (var profile in (AppSettings.Current.LightingProfiles ?? new List<LightingProfile>())) SavedProfiles.Add(profile);
        _applyOnStart = AppSettings.Current.LightingApplyOnStart;
        _profileName = AppSettings.Current.LightingAutoProfile;

        BuildZones();
        ResetStatus();
    }

    public ObservableCollection<LightingZone> Zones { get; } = new();
    public ObservableCollection<LightingMode> Modes { get; } = new();

    public ICommand ApplyCommand { get; }
    public ICommand SaveProfileCommand { get; }
    public ICommand LoadProfileCommand { get; }
    public ICommand DeleteProfileCommand { get; }
    public ICommand SyncZonesCommand { get; }

    /// <summary>把所有分区统一到第一分区的颜色。</summary>
    private void SyncZones()
    {
        if (Zones.Count == 0) return;

        var hex = Zones[0].CurrentHex;
        foreach (var zone in Zones.Skip(1)) zone.SyncColor(hex);

        SetStatus("已将全部分区统一为当前颜色。", "ok");
    }

    public ObservableCollection<LightingProfile> SavedProfiles { get; } = new();

    /// <summary>保存方案时输入的名字。</summary>
    public string ProfileName
    {
        get => _profileName;
        set => Set(ref _profileName, value);
    }

    /// <summary>启动时自动套用上次保存/载入的方案。</summary>
    public bool ApplyOnStart
    {
        get => _applyOnStart;
        set
        {
            if (!Set(ref _applyOnStart, value)) return;
            AppSettings.Current.LightingApplyOnStart = value;
            AppSettings.Current.Save();
        }
    }

    public string TypeText => _profile.TypeText;
    public string DetailText => _profile.Detail;

    /// <summary>多区彩色机型才展开分区面板。</summary>
    public bool IsMultiColor => _profile.Kind == KeyboardLightingKind.MultiColor;

    public bool IsMonochrome => _profile.Kind == KeyboardLightingKind.Monochrome;

    public bool CanWriteZones => _profile.CanWriteZones;

    /// <summary>没有可写通道时，应用按钮置灰，避免点了没反应。</summary>
    public bool CanApply => IsMultiColor && CanWriteZones;

    public double Speed
    {
        get => _speed;
        set
        {
            // 坏配置可能把速度写成 NaN：Math.Clamp 遇 NaN 会原样返回，界面就显示成 "NaN%"，先兜底回落默认值再钳区间
            var normalized = double.IsNaN(value) ? 50 : value;
            var clamped = Math.Clamp(normalized, 0, 100);
            if (Set(ref _speed, clamped)) OnPropertyChanged(nameof(SpeedText));
        }
    }

    public string SpeedText => $"{_speed:0}%";

    public string ModeText => _mode.Label;

    public string StatusText
    {
        get => _statusText;
        private set => Set(ref _statusText, value);
    }

    public string StatusKind
    {
        get => _statusKind;
        private set => Set(ref _statusKind, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set => Set(ref _isBusy, value);
    }

    /// <summary>重新检测后重算形态；已经选好的颜色尽量保留。</summary>
    public void Refresh()
    {
        _profile = KeyboardLightingProbe.Probe(_bios);

        BuildZones();

        OnPropertyChanged(nameof(TypeText));
        OnPropertyChanged(nameof(DetailText));
        OnPropertyChanged(nameof(IsMultiColor));
        OnPropertyChanged(nameof(IsMonochrome));
        OnPropertyChanged(nameof(CanWriteZones));
        OnPropertyChanged(nameof(CanApply));

        ResetStatus();
    }

    private void BuildZones()
    {
        var colors = Zones.Select(z => z.CurrentHex).ToList();

        Zones.Clear();

        var count = Math.Max(1, _profile.Zones);

        for (var i = 0; i < count; i++)
        {
            var initial = i < colors.Count ? colors[i] : Palette[7];
            Zones.Add(new LightingZone(ZoneName(i, count), Palette, initial));
        }
    }

    private static string ZoneName(int index, int count) => count switch
    {
        1 => "整块键盘",
        2 => index == 0 ? "左半区" : "右半区",
        3 => index switch { 0 => "左区", 1 => "中区", _ => "右区" },
        4 => index switch { 0 => "左区", 1 => "中左区", 2 => "中右区", _ => "右区" },
        _ => $"分区 {index + 1}"
    };

    private void SelectMode(LightingMode mode)
    {
        foreach (var item in Modes) item.IsSelected = ReferenceEquals(item, mode);
        _mode = mode;
        OnPropertyChanged(nameof(ModeText));
    }

    private void ResetStatus()
    {
        switch (_profile.Kind)
        {
            case KeyboardLightingKind.MultiColor when !_profile.CanWriteZones:
                SetStatus("已识别多区彩灯，但系统里没有暴露可写的灯效通道。", "warn");
                break;
            case KeyboardLightingKind.MultiColor:
                SetStatus("当前：未应用", "muted");
                break;
            case KeyboardLightingKind.Monochrome:
                SetStatus("当前：单色背光，档位由上面的键盘背光控制", "muted");
                break;
            default:
                SetStatus("当前：未识别到灯光控制通道", "muted");
                break;
        }
    }

    private async Task ApplyAsync()
    {
        if (IsBusy) return;

        if (_profile.Kind != KeyboardLightingKind.MultiColor)
        {
            SetStatus("本机是单色背光，只能用上面的三档亮度。", "warn");
            return;
        }

        if (!_profile.CanWriteZones)
        {
            SetStatus("已识别多区彩灯，但没有可写入的灯效通道；装上厂商灯光驱动后才生效。", "error");
            return;
        }

        IsBusy = true;

        try
        {
            var failures = new List<string>();

            for (var i = 0; i < Zones.Count && i < _profile.ZoneAttributes.Count; i++)
            {
                var attribute = _profile.ZoneAttributes[i];
                var zone = Zones[i];
                var hex = zone.CurrentHex.TrimStart('#');

                // WMI 写入走后台线程，避免多分区逐区枚举 BIOS 属性时卡住界面
                var result = await Task.Run(() => _bios.Set(attribute, hex)).ConfigureAwait(true);

                // 部分机型的颜色值是带 # 的字符串，退一步再试一次
                if (!result.Ok) result = await Task.Run(() => _bios.Set(attribute, "#" + hex)).ConfigureAwait(true);

                if (!result.Ok)
                {
                    var reason = result.Message.Length > 0 ? result.Message : "写入被拒";
                    failures.Add($"{zone.Name}：{reason}");
                }

                await Task.Delay(60);
            }

            if (failures.Count == 0)
            {
                var modeNote = _mode.Key == "steady"
                    ? ""
                    : $"，{_mode.Label}由控制器执行，本机通道只落静态颜色";
                SetStatus($"当前：已应用 · {_mode.Label}{modeNote}", "ok");
            }
            else
            {
                SetStatus("部分分区写入失败 → " + string.Join("；", failures), "error");
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ---------------- 命名方案 ----------------

    private void SaveProfile()
    {
        var name = (ProfileName ?? "").Trim();
        if (name.Length == 0)
        {
            SetStatus("先给方案起个名字再保存。", "warn");
            return;
        }

        var profile = new LightingProfile
        {
            Name = name,
            Mode = _mode.Key,
            Speed = _speed,
            Colors = Zones.Select(z => z.CurrentHex).ToList()
        };

        var existing = SavedProfiles.FirstOrDefault(p => p.Name == name);
        if (existing != null) SavedProfiles.Remove(existing);
        SavedProfiles.Add(profile);

        AppSettings.Current.LightingProfiles = SavedProfiles.ToList();
        AppSettings.Current.LightingAutoProfile = name;
        AppSettings.Current.Save();

        SetStatus($"已保存方案「{name}」。", "ok");
    }

    private void LoadProfile(LightingProfile? profile)
    {
        if (profile is null) return;

        var colors = profile.Colors ?? new List<string>();
        Zones.Clear();
        var count = Math.Max(1, _profile.Zones);
        for (var i = 0; i < count; i++)
        {
            var initial = i < colors.Count ? colors[i] : Palette[7];
            Zones.Add(new LightingZone(ZoneName(i, count), Palette, initial));
        }

        var mode = Modes.FirstOrDefault(m => m.Key == profile.Mode) ?? Modes[0];
        SelectMode(mode);
        Speed = profile.Speed;

        ProfileName = profile.Name;
        AppSettings.Current.LightingAutoProfile = profile.Name;
        AppSettings.Current.Save();

        SetStatus($"已载入方案「{profile.Name}」，点「应用灯光」写入硬件。", "ok");
    }

    private void DeleteProfile(LightingProfile? profile)
    {
        if (profile is null) return;

        SavedProfiles.Remove(profile);
        AppSettings.Current.LightingProfiles = SavedProfiles.ToList();
        if (AppSettings.Current.LightingAutoProfile == profile.Name)
        {
            AppSettings.Current.LightingAutoProfile = "";
        }
        AppSettings.Current.Save();

        SetStatus($"已删除方案「{profile.Name}」。", "muted");
    }

    /// <summary>开机套用：载入指定方案并直接写硬件（静默，失败只记状态）。</summary>
    public async Task ApplySavedAsync(LightingProfile profile)
    {
        try
        {
            LoadProfile(profile);
            await ApplyAsync();
        }
        catch
        {
            // 开机阶段套用失败不影响本次启动，状态留在当前档位
        }
    }

    private void SetStatus(string text, string kind)
    {
        StatusText = text;
        StatusKind = kind;
    }
}