using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Principal;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using DellG15Console.Models;
using DellG15Console.Services;
using DellG15Console.Views;

namespace DellG15Console.ViewModels;

public sealed class NavItem
{
    public NavItem(string key, string title, string caption)
    {
        Key = key;
        Title = title;
        Caption = caption;
    }

    public string Key { get; }
    public string Title { get; }
    public string Caption { get; }
}

/// <summary>
/// 应用主模型：负责能力探测、分页装配、1 Hz 采样、诊断导出。
/// 采样在后台线程跑，结果回到 UI 线程一次性写进 SensorHub，界面不碰任何 WMI/LHM 调用。
/// </summary>
public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly BiosAttributeService _bios = new();
    private readonly HardwareMonitorService _monitor = new();
    private readonly DellThermalControl _thermal = new();
    private readonly GKeyHotkey _hotkey = new();
    private readonly ScreenRecorderService _recorder = new();
    private RecorderViewModel? _recorderVm;
    private FloatingRecorderWindow? _floatWindow;
    private Action? _hotkeyStatusChanged;
    private readonly Dictionary<string, object> _pages = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _thermalWatch;
    private readonly DispatcherTimer _toastTimer;

    private List<MemoryModuleInfo> _memory = new();
    private List<BiosControlViewModel>? _switches;
    private BatteryInfo _battery = new();
    private List<InventoryItem> _inventory = new();
    private bool _sampling;
    private bool _disposed;
    private object? _currentPage;
    private NavItem? _currentNav;
    private string _statusLine = "正在初始化…";
    private MachineProfile _machine = new();
    private string _modeLabel = "--";
    private string _toast = "";
    private string _lastFirmwareThermal = "";
    private string _observedFirmware = "";
    private string? _thermalCandidate;
    private int _thermalCandidateTicks;
    private bool _thermalWatchBusy;
    private bool _isBackground;
    private string _gKeyFollowText = "待启用";
    private bool _gKeyBusy;
    private double _lastSampleMs;
    private DateTime _lastSampleLogUtc = DateTime.MinValue;
    private readonly Queue<double> _sampleMsHistory = new();

    // 后台看门狗：单次 WMI/LHM 调用若挂起不返回，busy 标志会一直卡住，
    // 导致后续采样/跟随被静默跳过。超过阈值即复位标志，让下一拍重新进入。
    private static readonly TimeSpan BusyStuckThreshold = TimeSpan.FromSeconds(20);
    private DateTime _samplingStartedUtc = DateTime.MinValue;
    private DateTime _thermalWatchStartedUtc = DateTime.MinValue;

    public MainViewModel()
    {
        IsAdministrator = CheckAdministrator();

        // 尽早在后台拉起 LHM 硬件层建树 + 首轮枚举，与下面的 BIOS/机型/内存/电池同步读取并行，
        // 缩短概览首拍传感器读数等待（WarmUp 内部幂等，重复调用不会重复开层）。
        _monitor.WarmUp();

        // BIOS 属性枚举（dcim 三次 WMI）移到后台线程，与机型/内存探测并行；完成后回填各控制项。
        _ = LoadBiosAsync();
        Device = DeviceDetector.Detect();
        _memory = MemoryInfoProvider.Read();
        // 电池与系统清单（10+ 次 WMI）移到后台线程读取，避免串行阻塞首屏；完成后回 UI 线程回填。
        _ = LoadInventoryAsync();

        Sensors = new SensorHub();

        NavItems = new ObservableCollection<NavItem>
        {
            new("overview", "概览", "温度 · 风扇 · 功耗"),
            new("performance", "性能", "热策略 · 显卡模式"),
            new("recorder", "录屏", "画面录制 · H.264"),
            new("battery", "电池", "充电策略 · 健康度"),
            new("devices", "外设", "背光 · 设备开关"),
            new("system", "系统信息", "硬件清单"),
            new("settings", "设置", "采样 · 诊断")
        };

        // ---- BIOS 控制项 ----
        Thermal = new BiosControlViewModel(
            _bios,
            "性能模式",
            "通过 AWCC 的 ACPI-WMI 通道直接命令 EC 换档，风扇曲线与性能限制立即变化",
            "四档都走 EC 直通，切换后风扇转速在几秒内就能听出变化；只写 BIOS 属性只是存值、要重启才生效，所以本程序不再用那条路。接电源时才有意义，用电池时会明显掉续航。",
            new[] { "ThermalManagement", "ThermalMode", "ThermalModeType" },
            new (string, string, string)[]
            {
                ("Quiet", "静音", "风扇最低转速，功耗限制最严"),
                ("Optimized", "均衡", "出厂默认，性能与噪音平衡"),
                ("Cool", "冷却", "风扇提前提速，温度优先"),
                ("UltraPerformance", "G 模式", "解除性能限制 + 风扇全速曲线")
            },
            liveApply: value =>
            {
                // 本程序自己切的档位：先把基准值同步好，
                // 否则跟随线程下一次发现固件变了，会误当成"机身 G 键"再补一刀。
                var applied = _thermal.Apply(value);

                if (applied.Ok)
                {
                    _lastFirmwareThermal = value;
                }

                return applied;
            });

        Graphics = new BiosControlViewModel(
            _bios,
            "显卡输出模式",
            "BIOS 属性 HybridGraphics：混合输出走核显转发，关闭后为独显直连",
            "切换需重启一次才生效，重启后外接显示器通常也由独显直出；独显直连更耗电、续航变短，日常办公建议混合输出。个别机型首次进系统闪屏一次属正常。",
            new[] { "HybridGraphics", "GpuSwitching" },
            new (string, string, string)[]
            {
                ("Enabled", "混合输出", "核显负责输出，省电、续航更长，适合日常办公"),
                ("Disabled", "独显直连", "独显直接驱动屏幕，降低延迟、游戏帧率更稳；切换后需重启生效")
            },
            requiresRebootByDesign: true);

        Cores = new BiosControlViewModel(
            _bios,
            "可用核心数",
            "BIOS 属性 CpuCore：限制参与调度的物理核心数量",
            "限制参与调度的物理核心数。减少核心能降温、降功耗，但多线程性能同步下降，日常使用保持全部核心即可。",
            new[] { "CpuCore", "CpuCores" },
            new (string, string, string)[]
            {
                ("CoresAll", "全部核心", "不做限制"),
                ("5", "5 核", "保留 5 个物理核心"),
                ("4", "4 核", "保留 4 个物理核心"),
                ("3", "3 核", "保留 3 个物理核心"),
                ("2", "2 核", "保留 2 个物理核心"),
                ("1", "1 核", "仅 1 核，极端省电")
            });

        SpeedShift = new BiosControlViewModel(
            _bios,
            "Speed Shift",
            "BIOS 属性 SpeedShift：让 CPU 自己快速切换频率与电压",
            "让 CPU 硬件自己快速切换频率与电压。关闭后改由系统调度，负载变化时响应变慢、能效变差，建议保持开启。",
            new[] { "SpeedShift", "SpeedShiftEnable" },
            new (string, string, string)[]
            {
                ("Enabled", "开启", "硬件自主调频，响应最快"),
                ("Disabled", "关闭", "交给系统调频")
            });

        Charge = new BiosControlViewModel(
            _bios,
            "充电策略",
            "BIOS 属性 PrimaryBattChargeCfg",
            "长期插电使用时选“主要交流电”或自定义区间，把电量维持在较低水平，能明显延缓容量衰减。",
            new[] { "PrimaryBattChargeCfg", "BatteryChargeConfig" },
            new (string, string, string)[]
            {
                ("Adaptive", "自适应", "按使用习惯自动调整上限"),
                ("Standard", "标准", "充到 100%，续航优先"),
                ("Express", "快速充电", "ExpressCharge，最快充满"),
                ("PrimAcUse", "主要交流电", "长期插电，降低满充压力"),
                ("Custom", "自定义", "使用下方自定义区间")
            });

        Advanced = new BiosControlViewModel(
            _bios,
            "高级充电配置",
            "BIOS 属性 AdvBatteryChargeCfg：自定义区间的总开关",
            "要让下面的自定义区间生效，需要先把它设为“开启”。",
            new[] { "AdvBatteryChargeCfg" },
            new (string, string, string)[]
            {
                ("Disabled", "关闭", "使用上面的预设策略"),
                ("Enabled", "开启", "启用自定义起止电量")
            });

        Range = new BiosRangeViewModel(
            _bios,
            "自定义充电区间",
            "对应 CustomChargeStart / CustomChargeStop 两个整数属性",
            new[] { "CustomChargeStart" },
            new[] { "CustomChargeStop" });

        BatterySet = new BatteryAttributeSet { Charge = Charge, Advanced = Advanced, Range = Range };

        Keyboard = new BiosControlViewModel(
            _bios,
            "键盘背光",
            "BIOS 属性 KeyboardIllumination：开机阶段的背光亮度",
            "亮度需处于微亮/明亮，超时熄灭后才会随按键重新点亮；关闭档会永久熄灭背光，按键也不会重新点亮。",
            new[] { "KeyboardIllumination", "KeyboardBacklight", "KbdIllumination", "KeyboardLightingLevel" },
            new (string, string, string)[]
            {
                ("Disabled", "关闭", "永久熄灭，按键不点亮"),
                ("Dim", "微亮", "按键时低亮度点亮"),
                ("Bright", "明亮", "按键时满亮度点亮")
            });

        TimeoutAc = new BiosControlViewModel(
            _bios,
            "插电时背光超时",
            "BIOS 属性 KbdBacklightTimeoutAc",
            "无操作多久后自动熄灭背光；亮度处于微亮/明亮时，熄灭后才会随按键重新点亮。",
            new[] { "KbdBacklightTimeoutAc" },
            TimeoutOptions());

        TimeoutBatt = new BiosControlViewModel(
            _bios,
            "用电池时背光超时",
            "BIOS 属性 KbdBacklightTimeoutBatt",
            "电池模式可设得更短省电；关闭档下熄灭后不会随按键自动唤醒。",
            new[] { "KbdBacklightTimeoutBatt" },
            TimeoutOptions());

        _switches = new List<BiosControlViewModel>
        {
            BuildSwitch("摄像头", "BIOS 属性 Camera", new[] { "Camera" }, "关闭后系统里看不到摄像头，隐私场景很实用。"),
            BuildSwitch("麦克风", "BIOS 属性 Microphone", new[] { "Microphone" }, "硬件级禁用内置麦克风。"),
            BuildSwitch("无线网卡", "BIOS 属性 WirelessLan", new[] { "WirelessLan" }, "关闭后 Wi-Fi 设备在系统中消失，需要重启恢复。"),
            BuildSwitch("蓝牙", "BIOS 属性 BluetoothDevice", new[] { "BluetoothDevice" }, "关闭蓝牙模块。"),
            BuildSwitch("内置扬声器", "BIOS 属性 InternalSpeaker", new[] { "InternalSpeaker" }, "关闭后只能用耳机或外接音箱。")
        };

        // 性能 / 外设 / 电池 / 系统页的 ViewModel 推迟到首次导航再构造（BuildPage），首屏只装配概览页。
        Lighting = new KeyboardLightingViewModel(_bios);

        Settings = new SettingsViewModel();

        // 开机套用灯光方案：开关打开且保存过同名方案时，载入并直接写硬件
        if (AppSettings.Current.LightingApplyOnStart &&
            !string.IsNullOrEmpty(AppSettings.Current.LightingAutoProfile))
        {
            var profiles = AppSettings.Current.LightingProfiles ?? new List<LightingProfile>();
            var startup = profiles.FirstOrDefault(p => p.Name == AppSettings.Current.LightingAutoProfile);
            if (startup is not null) _ = Lighting.ApplySavedAsync(startup);
        }

        // ---- 机身 G 键 ----
        Settings.SyncFirmwareCommand = new AsyncRelayCommand(_ => SyncFromFirmwareAsync());
        Settings.LearnGKeyCommand = new RelayCommand(_ => _hotkey.BeginLearn());
        Settings.ClearGKeyCommand = new RelayCommand(_ => _hotkey.Clear());
        Settings.GKeyStatus = _hotkey.Status;
        _hotkeyStatusChanged = () =>
        {
            Settings.GKeyStatus = _hotkey.Status;

            // G 键的绑定状态是"能力探测"的一行，状态一变就重算，界面不会停在旧结论上
            Machine = BuildMachineProfile();
        };
        _hotkey.StatusChanged += _hotkeyStatusChanged;
        _hotkey.Pressed += OnGKeyPressed;
        _hotkey.Start();
        Settings.IntervalChanged += (_, _) => RestartTimer();
        Settings.TopmostChanged += (_, _) => TopmostChanged?.Invoke(this, EventArgs.Empty);
        Settings.CloseBehaviorChanged += (_, _) => CloseBehaviorChanged?.Invoke(this, EventArgs.Empty);
        Settings.Notify += message => Toast = message;

        // 机型识别要在 G 键启动之后算：能力矩阵里有一行是 G 键状态
        Machine = BuildMachineProfile();

        _pages["overview"] = new OverviewViewModel(Sensors, Device, _memory, Thermal);
        _recorderVm = new RecorderViewModel(_recorder, Sensors);
        _pages["recorder"] = _recorderVm;
        _pages["settings"] = Settings;

        // 启动默认落在概览页（不再恢复上次停留的页面）；命令行 --page 会在构造后再跳转到指定页
        var startNav = NavItems.FirstOrDefault(n =>
            string.Equals(n.Key, "overview", StringComparison.OrdinalIgnoreCase)) ?? NavItems[0];
        CurrentNav = startNav;

        NavigateCommand = new RelayCommand(p =>
        {
            if (p is NavItem item)
            {
                CurrentNav = item;
                return;
            }

            // Ctrl+1~7 快捷键：参数是页面 key
            if (p is string key)
            {
                var target = NavItems.FirstOrDefault(n => string.Equals(n.Key, key, StringComparison.OrdinalIgnoreCase));
                if (target is not null) CurrentNav = target;
            }
        });

        RefreshCommand = new RelayCommand(_ => Reload());
        CopyDiagnosticsCommand = new RelayCommand(_ => CopyDiagnostics());
        ExportDiagnosticsCommand = new RelayCommand(_ => ExportDiagnostics());
        RunHealthCheckCommand = new RelayCommand(_ => RunHealthCheck());
        Settings.CopyCommand = CopyDiagnosticsCommand;
        Settings.RefreshCommand = RefreshCommand;
        Settings.ExportCommand = ExportDiagnosticsCommand;
        Settings.RunHealthCheckCommand = RunHealthCheckCommand;

        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(Settings.IntervalMs) };
        _timer.Tick += OnTick;

        // G 键 / AWCC 改动散热档位后固件属性会变，3 秒扫一次；有变化就顺手把 EC 也切过去
        _thermalWatch = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(3) };
        _thermalWatch.Tick += OnThermalWatchTick;

        // 状态栏提示 6 秒后自动消失，避免留一句过时的话
        _toastTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(6) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            Toast = "";
        };

        Thermal.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(BiosControlViewModel.CurrentLabel))
            {
                ModeLabel = Thermal.CurrentLabel;
                RefreshTraySummary();
            }
        };
        ModeLabel = Thermal.CurrentLabel;
        RefreshTraySummary();

        // 诊断文本/能力清单只在设置页复制、导出诊断时按需构建。启动同步拼会撞上后台硬件层建树的
        // _gate 锁等待（秒级），白白阻塞首屏；这里不预构建，首拍采样照常启动。
        StartSampling();

        // 录制开始弹出悬浮小窗，结束后自动关闭；主窗口收进托盘后悬浮窗仍置顶可见。
        _recorder.PropertyChanged += OnRecorderPropertyChanged;
    }

    private void OnRecorderPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ScreenRecorderService.IsRecording)) return;

        if (_recorder.IsRecording) ShowFloatingWindow();
        else CloseFloatingWindow();
    }

    private void ShowFloatingWindow()
    {
        if (_floatWindow is { IsLoaded: true })
        {
            if (!_floatWindow.IsVisible) _floatWindow.Show();
            return;
        }

        _floatWindow = new FloatingRecorderWindow { DataContext = _recorder };
        _floatWindow.Closed += (_, _) => _floatWindow = null;
        _floatWindow.Show();
    }

    private void CloseFloatingWindow()
    {
        _floatWindow?.CloseFloating();
        _floatWindow = null;
    }

    // ---------------- 对外属性 ----------------

    public DeviceProfile Device { get; }
    public SensorHub Sensors { get; }

    /// <summary>机型 + 配置自动识别的结果；"重新检测"和 G 键状态变化时重算。</summary>
    public MachineProfile Machine
    {
        get => _machine;
        private set
        {
            _machine = value;
            OnPropertyChanged(nameof(Machine));
            OnPropertyChanged(nameof(MachineHeadline));
            OnPropertyChanged(nameof(MachineShortSpec));
            OnPropertyChanged(nameof(MachineBadge));
            OnPropertyChanged(nameof(MachineIsTarget));

            if (_pages.TryGetValue("system", out var page) && page is SystemViewModel system)
            {
                system.Machine = value;
            }
        }
    }

    public string MachineHeadline => Machine.Headline;
    public string MachineShortSpec => Machine.ShortSpec;
    public string MachineBadge => Machine.Badge;
    public bool MachineIsTarget => Machine.IsTargetMachine;
    public List<InventoryItem> Inventory
    {
        get => _inventory;
        private set
        {
            _inventory = value;
            OnPropertyChanged();
        }
    }
    public BatteryInfo Battery
    {
        get => _battery;
        private set
        {
            _battery = value;
            OnPropertyChanged();
        }
    }
    public BatteryAttributeSet BatterySet { get; }

    public BiosControlViewModel Thermal { get; }
    public BiosControlViewModel Graphics { get; }
    public BiosControlViewModel Cores { get; }
    public BiosControlViewModel SpeedShift { get; }
    public BiosControlViewModel Charge { get; }
    public BiosControlViewModel Advanced { get; }
    public BiosRangeViewModel Range { get; }
    public BiosControlViewModel Keyboard { get; }
    public BiosControlViewModel TimeoutAc { get; }
    public BiosControlViewModel TimeoutBatt { get; }

    /// <summary>键盘灯光（自动识别单色/多区彩色）。</summary>
    public KeyboardLightingViewModel Lighting { get; private set; } = null!;

    public SettingsViewModel Settings { get; }

    public ObservableCollection<NavItem> NavItems { get; }
    public ICommand NavigateCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand CopyDiagnosticsCommand { get; }
    public ICommand ExportDiagnosticsCommand { get; }
    public ICommand RunHealthCheckCommand { get; }

    public bool IsAdministrator { get; }

    public string DeviceTitle => Device.Summary;

    public string DeviceSubtitle =>
        string.IsNullOrWhiteSpace(Device.BiosVersion)
            ? Device.VendorText
            : $"{Device.VendorText} · BIOS {Device.BiosVersion}";

    public string ServiceTagText => string.IsNullOrWhiteSpace(Device.ServiceTag) ? "" : "SN " + Device.ServiceTag;

    // 版本号跟随程序集，避免界面再硬编码旧版本号
    public string AppVersionText => $"v{UpdateService.CurrentVersion} · 本地运行 · 仅更新时联网";

    public string CapabilityText => _bios.IsReady
        ? $"BIOS 控制可用 · {_bios.AttributeCount} 项属性"
        : "BIOS 控制不可用 · 仅监视";

    public bool BiosReady => _bios.IsReady;

    public string ModeLabel
    {
        get => _modeLabel;
        private set => Set(ref _modeLabel, value);
    }

    private string _traySummary = "GConsole";

    /// <summary>托盘悬浮提示：当前模式 + CPU/GPU 温度。</summary>
    public string TraySummaryText
    {
        get => _traySummary;
        private set
        {
            if (Set(ref _traySummary, value)) TraySummaryChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>摘要更新后，窗口那边刷新托盘提示文本。</summary>
    public event EventHandler? TraySummaryChanged;

    public string StatusLine
    {
        get => _statusLine;
        private set => Set(ref _statusLine, value);
    }

    public string Toast
    {
        get => _toast;
        private set
        {
            if (!Set(ref _toast, value)) return;

            _toastTimer.Stop();

            if (!string.IsNullOrEmpty(value))
            {
                _toastTimer.Start();
            }
        }
    }

    public event EventHandler? TopmostChanged;

    /// <summary>「关闭即收进托盘」开关变了，窗口用它来建/撤托盘图标。</summary>
    public event EventHandler? CloseBehaviorChanged;

    public NavItem? CurrentNav
    {
        get => _currentNav;
        set
        {
            if (!Set(ref _currentNav, value) || value is null) return;

            if (!_pages.TryGetValue(value.Key, out var page))
            {
                page = BuildPage(value.Key);
                if (page is not null) _pages[value.Key] = page;
            }
            if (page is not null) CurrentPage = page;
            OnPropertyChanged(nameof(CurrentNavTitle));
            OnPropertyChanged(nameof(CurrentNavCaption));

            // 录屏页预览/电平仅在页面可见且窗口前台时激活；后台状态下不拉起抓屏与音频回路
            if (value.Key == "recorder") ActivateRecorder();
            else DeactivateRecorder();

            // 诊断文本按需构建：首屏不预拼；首次进入设置页时硬件层早已就绪，现拼一次避免诊断框空白。
            if (value.Key == "settings" && string.IsNullOrEmpty(Settings.Diagnostics))
                BuildDiagnostics();

            // 记住上次停留的页面，下次启动直接回到这里
            AppSettings.Current.LastNavKey = value.Key;
            AppSettings.Current.Save();
        }
    }

    /// <summary>按页面 key 跳转（Ctrl+1~6 和 --page 参数都走这里）。</summary>
    public void NavigateTo(string key)
    {
        var target = NavItems.FirstOrDefault(n => string.Equals(n.Key, key, StringComparison.OrdinalIgnoreCase));
        if (target is not null) CurrentNav = target;
    }

    /// <summary>首次进入非首屏分页时才构造对应 ViewModel，构造结果缓存在 <see cref="_pages"/>。</summary>
    private object? BuildPage(string key)
    {
        switch (key)
        {
            case "performance":
                return new PerformanceViewModel(Sensors, Thermal, Graphics, Cores, SpeedShift,
                    "机身 G 键改的是固件里的档位，程序每 3 秒对一次固件，连读两次确认真变了才把 EC 一起切过去——按 G 键等于点一次 G 模式。");
            case "battery":
                return new BatteryViewModel(BatterySet, Sensors);
            case "devices":
                return new DevicesViewModel(Keyboard, TimeoutAc, TimeoutBatt, Lighting, _switches!,
                    "背光档位与超时都由 BIOS 保存，重装系统也不会丢。");
            case "system":
                return new SystemViewModel(Inventory, Machine);
            default:
                return null;
        }
    }

    /// <summary>后台线程读取电池与系统清单，完成后回 UI 线程回填；失败用空占位，不阻塞首屏。</summary>
    private async Task LoadInventoryAsync()
    {
        try
        {
            var (bat, inv) = await Task.Run(() =>
            {
                var b = BatteryInfoProvider.Read();
                var i = SystemInventoryProvider.Read(Device, b, _memory);
                return (b, i);
            }).ConfigureAwait(true);

            if (_disposed) return;
            Battery = bat;
            Inventory = inv;
            // 清单 / 电池到位后重算机型识别卡（配置摘要、电池行），并回写已构造的系统页。
            Machine = BuildMachineProfile();

            if (_pages.TryGetValue("system", out var sp) && sp is SystemViewModel sys)
                sys.Items = inv;
        }
        catch (Exception ex)
        {
            LogWriter.Append("error.log", $"[启动] 后台读取电池/清单失败：{ex.Message}\n");
            if (_disposed) return;
            Battery = new BatteryInfo();
            Inventory = new List<InventoryItem>();
        }
    }

    /// <summary>后台枚举 BIOS 属性（dcim WMI），完成后回 UI 线程回填各控制项与机型卡。</summary>
    private async Task LoadBiosAsync()
    {
        try
        {
            await Task.Run(() => _bios.Refresh()).ConfigureAwait(true);
            if (_disposed) return;
            ReloadBiosControls();
            Machine = BuildMachineProfile();
            OnPropertyChanged(nameof(CapabilityText));
            OnPropertyChanged(nameof(BiosReady));
        }
        catch (Exception ex)
        {
            LogWriter.Append("error.log", $"[启动] 后台枚举 BIOS 属性失败：{ex.Message}\n");
        }
    }

    /// <summary>BIOS 表就绪后，重新拉一遍各枚举/区间/背光控制项的当前值与可用态。</summary>
    private void ReloadBiosControls()
    {
        Thermal.Reload();
        Graphics.Reload();
        Cores.Reload();
        SpeedShift.Reload();
        Charge.Reload();
        Advanced.Reload();
        Range.Reload();
        Keyboard.Reload();
        TimeoutAc.Reload();
        TimeoutBatt.Reload();
        if (_switches is not null)
        {
            foreach (var item in _switches) item.Reload();
        }
        Lighting.Refresh();
    }

    public string CurrentNavTitle => CurrentNav?.Title ?? "";
    public string CurrentNavCaption => CurrentNav?.Caption ?? "";

    public object? CurrentPage
    {
        get => _currentPage;
        private set => Set(ref _currentPage, value);
    }

    // ---------------- 采样 ----------------

    private void StartSampling()
    {
        if (_disposed) return;
        _timer.Start();

        // 立刻先采一次，界面不用空白一秒
        _ = SampleAsync();

        _lastFirmwareThermal = _bios.Find(new[] { "ThermalManagement", "ThermalMode", "ThermalModeType" })?.Value ?? "";
        _thermalWatch.Start();
    }

    // 窗口藏到托盘 / 最小化时拉长轮询间隔，降低后台 CPU 占用；回前台恢复用户设定值。
    private static readonly TimeSpan BackgroundSampleInterval = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan BackgroundThermalInterval = TimeSpan.FromSeconds(10);

    /// <summary>激活录屏页预览与电平监听（仅前台时）。</summary>
    private void ActivateRecorder()
    {
        if (_isBackground) return;
        _recorder.Activate();
        _recorderVm?.Activate();
    }

    /// <summary>停用录屏页预览与电平监听，回收抓屏线程与 WASAPI 回路。</summary>
    private void DeactivateRecorder()
    {
        _recorder.Deactivate();
        _recorderVm?.Deactivate();
    }

    /// <summary>窗口进入后台（最小化 / 收托盘 / 隐藏）或回到前台时切换采样节奏与录屏资源。</summary>
    public void SetBackground(bool background)
    {
        if (_disposed) return;
        _isBackground = background;

        if (background)
        {
            DeactivateRecorder();
            _timer.Interval = BackgroundSampleInterval;
            _thermalWatch.Interval = BackgroundThermalInterval;
        }
        else
        {
            if (CurrentNav?.Key == "recorder") ActivateRecorder();
            _timer.Interval = TimeSpan.FromMilliseconds(Settings.IntervalMs);
            _thermalWatch.Interval = TimeSpan.FromSeconds(3);
        }
    }

    private void RestartTimer()
    {
        _timer.Interval = _isBackground
            ? BackgroundSampleInterval
            : TimeSpan.FromMilliseconds(Settings.IntervalMs);
    }

    private void RefreshTraySummary()
    {
        TraySummaryText = $"{ModeLabel} · CPU {Sensors.CpuTempText} · GPU {Sensors.GpuTempText}";
    }

    private async void OnTick(object? sender, EventArgs e) => await SampleAsync();

    // ---------------- 机身 G 键跟随 ----------------

    /// <summary>
    /// 机身 G 键、AWCC、BIOS 自己改散热档位时，只会动固件里的 ThermalManagement。
    /// 在老机型上这一步同样不驱动 EC（和程序早期踩的坑一样），所以这里发现变化后
    /// 再补一刀 AWCC 的 Thermal_Control，让"按 G 键"真正生效，界面也跟着变。
    /// </summary>
    private async void OnThermalWatchTick(object? sender, EventArgs e)
    {
        // 看门狗：上一轮跟随疑似挂起超时，先复位标志，避免后台跟随被永久跳过
        if (_thermalWatchBusy && DateTime.UtcNow - _thermalWatchStartedUtc > BusyStuckThreshold)
        {
            App.RecordError("ThermalWatchdog", new InvalidOperationException("上一轮散热跟随超时未返回，已复位并重试"));
            _thermalWatchBusy = false;
        }

        if (_disposed || _thermalWatchBusy || !_bios.IsReady) return;

        _thermalWatchBusy = true;
        _thermalWatchStartedUtc = DateTime.UtcNow;

        try
        {
            var live = await Task.Run(() => _bios.ReadLive("ThermalManagement", "ThermalMode", "ThermalModeType")).ConfigureAwait(true);

            if (_disposed) return;

            if (string.IsNullOrEmpty(live))
            {
                _gKeyFollowText = "固件未提供热策略属性，无法跟随";
                return;
            }

            Settings.FirmwareThermalText = $"固件档位：{ThermalLabel(live)}（{live}）";

            if (!Settings.FollowExternal)
            {
                _observedFirmware = live;
                _thermalCandidate = null;
                _thermalCandidateTicks = 0;
                _gKeyFollowText = "跟随已关闭（以程序内选择为准）";
                return;
            }

            // 只有"固件值发生了新的跳变、且这个值不是我们自己刚写的"才算外部改档。
            // 写完 EC 后固件属性往往还停在旧值，这种"旧值不动"不算事件，
            // 否则会把用户刚选的档位又顶回去。
            if (!string.Equals(live, _observedFirmware, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(live, _lastFirmwareThermal, StringComparison.OrdinalIgnoreCase))
            {
                _thermalCandidate = live;
                _thermalCandidateTicks = 1;
            }
            else if (_thermalCandidate is not null &&
                     string.Equals(live, _thermalCandidate, StringComparison.OrdinalIgnoreCase))
            {
                _thermalCandidateTicks++;
            }
            else
            {
                _thermalCandidate = null;
                _thermalCandidateTicks = 0;
            }

            _observedFirmware = live;

            // 连读两次（约 6 秒）都停在同一个新值上，才动手
            if (_thermalCandidate is null || _thermalCandidateTicks < 2)
            {
                _gKeyFollowText = $"固件档位 {live}，等待确认";
                return;
            }

            _thermalCandidate = null;
            _thermalCandidateTicks = 0;
            _lastFirmwareThermal = live;

            var applied = await Task.Run(() => _thermal.Apply(live)).ConfigureAwait(true);
            if (_disposed) return;

            var label = ThermalLabel(live);

            if (applied.Ok)
            {
                _gKeyFollowText = $"已跟随固件切到 {label}，EC 同步完成";
                Thermal.SetFromFirmware(live, $"检测到机身 G 键切到{label}，已同步到 EC");
                ModeLabel = label;

                Toast = $"机身 G 键 → {label}，已同步到 EC";
            }
            else
            {
                _gKeyFollowText = $"检测到固件切到 {label}，但 EC 同步失败：{applied.Message}";
                Thermal.SetFromFirmware(live, $"固件已切到{label}，EC 未同步：{applied.Message}");
                Toast = "检测到 G 键切换，但 EC 同步失败";
            }
        }
        catch (Exception ex)
        {
            // 跟随线程失败不弹窗，下一轮继续；记入 error.log 便于事后定位
            App.RecordError("ThermalWatch", ex);
        }
        finally
        {
            _thermalWatchBusy = false;
        }
    }

    /// <summary>手动把固件里的档位同步到 EC（跟随时关闭时的兜底手段）。</summary>
    private async Task SyncFromFirmwareAsync()
    {
        if (_disposed) return;

        var live = await Task.Run(() => _bios.ReadLive("ThermalManagement", "ThermalMode", "ThermalModeType")).ConfigureAwait(true);

        if (string.IsNullOrEmpty(live))
        {
            Toast = "读不到固件档位，无法同步";
            return;
        }

        var applied = await Task.Run(() => _thermal.Apply(live)).ConfigureAwait(true);
        if (_disposed) return;

        var label = ThermalLabel(live);

        if (!applied.Ok)
        {
            Toast = "同步失败：" + applied.Message;
            return;
        }

        _lastFirmwareThermal = live;
        Thermal.SetFromFirmware(live, $"已按固件档位同步到{label}（EC 直通）");
        ModeLabel = label;
        Toast = "已同步固件档位：" + label;
    }

    /// <summary>按一下机身 G 键：G 模式 ↔ 均衡，直接命令 EC。</summary>
    private async void OnGKeyPressed()
    {
        if (_disposed || _gKeyBusy) return;
        _gKeyBusy = true;

        try
        {
            // 以固件实时值为准：内存缓存可能是切换前的快照，会导致切换方向反掉
            var current = await Task.Run(() => _bios.ReadLive("ThermalManagement", "ThermalMode", "ThermalModeType")).ConfigureAwait(true);
            if (string.IsNullOrEmpty(current))
            {
                current = _lastFirmwareThermal;
            }

            if (_disposed) return;

            var target = string.Equals(current, "UltraPerformance", StringComparison.OrdinalIgnoreCase)
                ? "Optimized"
                : "UltraPerformance";

            var applied = await Task.Run(() => _thermal.Apply(target)).ConfigureAwait(true);
            if (_disposed) return;

            var label = ThermalLabel(target);

            if (!applied.Ok)
            {
                Toast = "G 键切换失败：" + applied.Message;
                return;
            }

            _lastFirmwareThermal = target;
            _gKeyFollowText = $"G 键切到 {label}，EC 同步完成";
            Thermal.SetFromFirmware(target, $"G 键切换到{label}（EC 直通）");
            ModeLabel = label;
            Toast = "G 键 → " + label;
        }
        catch (Exception ex)
        {
            // 单次失败不弹窗，用户可以再按；异常记入 error.log
            App.RecordError("GKey", ex);
        }
        finally
        {
            _gKeyBusy = false;
        }
    }

    private static string ThermalLabel(string firmwareValue) => firmwareValue switch
    {
        "Quiet" => "静音",
        "Optimized" => "均衡",
        "Cool" => "冷却",
        "UltraPerformance" => "G 模式",
        _ => firmwareValue
    };

    private async Task SampleAsync()
    {
        // 看门狗：上一轮采样疑似挂起超时，先复位标志，避免后台采样被永久跳过
        if (_sampling && DateTime.UtcNow - _samplingStartedUtc > BusyStuckThreshold)
        {
            App.RecordError("SampleWatchdog", new InvalidOperationException("上一轮采样超时未返回，已复位并重试"));
            _sampling = false;
        }

        if (_sampling || _disposed) return;
        _sampling = true;
        _samplingStartedUtc = DateTime.UtcNow;

        try
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var snapshot = await Task.Run(() => _monitor.Sample()).ConfigureAwait(true);
            watch.Stop();
            _lastSampleMs = watch.Elapsed.TotalMilliseconds;

            // 首次采样含硬件枚举（LHM 建树/通道），秒级数字挂在状态栏会让人误以为程序很重。
            // 状态栏显示最近 5 次的中位数，首次尖峰自然被摊平。
            _sampleMsHistory.Enqueue(_lastSampleMs);
            while (_sampleMsHistory.Count > 5) _sampleMsHistory.Dequeue();
            var displayMs = _sampleMsHistory.OrderBy(v => v).ElementAt(_sampleMsHistory.Count / 2);

            if (_disposed) return;

            Sensors.Apply(snapshot, _lastSampleMs);
            RefreshTraySummary();

            if (_monitor.IsHardwareLayerReady)
            {
                Sensors.MarkReady();
                var status = $"采样 {displayMs:0.0} ms · 更新 {snapshot.Timestamp:HH:mm:ss} · {CapabilityText}";
                // 未提权时 LHM 内核驱动未加载，CPU 温度/功耗/实时时钟通道可能为空；
                // 这里明确标注原因，避免界面只留下 "--" 被误判为读数故障。
                if (!IsAdministrator)
                    status += " · 未以管理员身份运行，CPU 温度/封装功耗可能暂不可用";
                StatusLine = status;
            }
            else
            {
                Sensors.MarkUnavailable("传感器层未就绪：需要管理员权限；若已被杀软拦截，请放行后重启程序");
                StatusLine = "传感器层未就绪 · 请以管理员身份运行";
            }
        }
        catch (Exception ex)
        {
            StatusLine = "采样异常：" + ex.Message;
            // 采样异常可能持续多拍，10 秒内只记一次，避免 error.log 被刷爆
            if (DateTime.UtcNow - _lastSampleLogUtc > TimeSpan.FromSeconds(10))
            {
                _lastSampleLogUtc = DateTime.UtcNow;
                App.RecordError("Sample", ex);
            }
        }
        finally
        {
            _sampling = false;
        }
    }

    // ---------------- 重新检测 ----------------

    public void Reload()
    {
        _bios.Refresh();

        // 风扇号缓存也要重探：换散热档位/休眠唤醒后 AWCC 句柄可能失效
        _monitor.ResetFanProbe();
        _thermal.Reset();

        Thermal.Reload();
        Graphics.Reload();
        Cores.Reload();
        SpeedShift.Reload();
        Charge.Reload();
        Advanced.Reload();
        Range.Reload();
        Keyboard.Reload();
        TimeoutAc.Reload();
        TimeoutBatt.Reload();
        Lighting.Refresh();

        var devicesPage = FindDevicesPage();
        if (devicesPage is not null)
        {
            foreach (var item in devicesPage.Switches) item.Reload();
        }

        ModeLabel = Thermal.CurrentLabel;
        OnPropertyChanged(nameof(CapabilityText));
        OnPropertyChanged(nameof(BiosReady));

        // 重新检测顺带把机型/配置再识别一遍（换坞站、改内存后点一下就能看到新配置）
        Machine = BuildMachineProfile();

        BuildDiagnostics();
        Toast = _bios.IsReady ? $"已重新检测：{_bios.AttributeCount} 项 BIOS 属性" : "未找到 BIOS 属性接口，仅监视可用";
    }

    private DevicesViewModel? FindDevicesPage() =>
        _pages.TryGetValue("devices", out var page) ? page as DevicesViewModel : null;

    // ---------------- 机型识别 ----------------

    /// <summary>
    /// 把已经读到的机型 / 清单 / 各通道探测结果拼成一张"机型识别"卡。
    /// 不额外查 WMI，所以随时重算都不心疼。
    /// </summary>
    private MachineProfile BuildMachineProfile()
    {
        var awcc = ProbeAwccChannel();

        return MachineProfileService.Build(
            Device,
            Inventory,
            _bios.AttributeCount,
            fanChannel: awcc,
            thermalChannel: awcc,
            gKeyStatus: _hotkey.Status,
            hasBattery: Battery.HasBattery);
    }

    /// <summary>AWCC 的 ACPI-WMI 方法类在不在。风扇转速和 EC 换档都走这一个通道。</summary>
    private static bool ProbeAwccChannel()
    {
        try
        {
            return Wmi.Query("SELECT * FROM AWCCWmiMethodFunction", @"root\WMI").Count > 0;
        }
        catch
        {
            return false;
        }
    }

    // ---------------- 诊断 ----------------

    /// <summary>把当前只读状态打包成自检快照；自检与诊断包导出共用。</summary>
    private HealthSnapshot BuildHealthSnapshot()
    {
        _recorder.EnsureBuilt();
        return new()
        {
            IsAdministrator = IsAdministrator,
            CpuTempC = Sensors.CpuTempValue,
            CpuLost = Sensors.CpuTempLost,
            GpuTempC = Sensors.GpuTempValue,
            GpuLost = Sensors.GpuTempLost,
            FanSource = Sensors.FanSource,
            BiosAttributeCount = _bios.AttributeCount,
            IsDellGSeries = Device.IsDellGSeries,
            IsTargetMachine = Machine.IsTargetMachine,
            Badge = Machine.Badge,
            HasBattery = Battery.HasBattery,
            BatteryHealthPercent = Battery.HealthPercent,
            MemoryModuleCount = _memory.Count,
            DisplayCount = _recorder.DisplayOptions.Count,
            SystemDeviceCount = _recorder.SystemDevices.Count,
            MicDeviceCount = _recorder.MicDevices.Count,
            CodecCount = _recorder.Codecs.Count,
            EventCount = Sensors.Events.Count,
            OutputDir = _recorder.OutputDirText
        };
    }

    private void RunHealthCheck()
    {
        try
        {
            Settings.HealthReport = HealthCheckService.Evaluate(BuildHealthSnapshot());
            Toast = "自检完成：" + Settings.HealthReport.SummaryText;
        }
        catch (Exception ex)
        {
            Toast = "自检失败：" + ex.Message;
        }
    }

    private void CopyDiagnostics()
    {
        try
        {
            // 诊断必须取当前时刻的真实状态：启动时构建的那份还没有传感器读数
            BuildDiagnostics();
            Clipboard.SetText(Settings.Diagnostics);
            Toast = "诊断信息已复制到剪贴板";
        }
        catch (Exception ex)
        {
            Toast = "复制失败：" + ex.Message;
        }
    }

    private void ExportDiagnostics()
    {
        string zipPath = "";
        try
        {
            BuildDiagnostics();

            // 导出前补跑一次自检：诊断包里始终带一份最新结论，即使用户没点过「运行自检」。
            Settings.HealthReport ??= HealthCheckService.Evaluate(BuildHealthSnapshot());

            var dataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DellG15Console");
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            zipPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Desktop), $"G系列诊断_{stamp}.zip");

            using var fs = new FileStream(zipPath, FileMode.Create, FileAccess.Write);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Create);

            var textEntry = zip.CreateEntry("诊断信息.txt");
            using (var writer = new StreamWriter(textEntry.Open())) writer.Write(Settings.Diagnostics);

            var healthEntry = zip.CreateEntry("自检结论.txt");
            using (var writer = new StreamWriter(healthEntry.Open())) writer.Write(Settings.HealthReport!.BuildText());

            foreach (var log in new[]
            {
                "startup.log", "update.log", "error.log", "cleanup.log",
                "audio-debug.log", "level-debug.log", "settings.json", "gkey.json"
            })
            {
                var logPath = Path.Combine(dataDir, log);
                if (File.Exists(logPath)) zip.CreateEntryFromFile(logPath, log);
            }

            Toast = "诊断包已导出到桌面：" + Path.GetFileName(zipPath);
        }
        catch (Exception ex)
        {
            // 导出中断时删掉写到一半的 zip，避免桌面留下一个打不开的残包
            try { if (zipPath.Length > 0 && File.Exists(zipPath)) File.Delete(zipPath); } catch { }
            Toast = "导出失败：" + ex.Message;
        }
    }

    private void BuildDiagnostics()
    {
        var sb = new StringBuilder();
        sb.AppendLine("GConsole 诊断信息");
        sb.AppendLine("版本：v" + UpdateService.CurrentVersion);
        sb.AppendLine("时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        sb.AppendLine("机型：" + Device.Model + " / " + Device.ProductName);
        sb.AppendLine("系列：" + Device.DisplaySeries + "（G 系列：" + Device.IsDellGSeries + "）");
        sb.AppendLine("识别结果：" + Machine.Badge + " / 型号代码 " + Device.ModelNumber);
        sb.AppendLine("配置摘要：" + Machine.SpecStrip);
        sb.AppendLine("识别依据：" + Machine.Evidence);
        sb.AppendLine("主板：" + Device.Board + " / SKU " + Device.SystemSku + " / " + Device.Chassis);
        sb.AppendLine("BIOS：" + Device.BiosVersion + " " + Device.BiosDate);
        sb.AppendLine("服务编号：" + Device.ServiceTag);
        sb.AppendLine("管理员：" + IsAdministrator);
        sb.AppendLine("BIOS 后端：" + _bios.Backend);
        sb.AppendLine("属性数量：" + _bios.AttributeCount);
        sb.AppendLine();
        sb.AppendLine("[关键属性]");

        foreach (var pair in new (string Label, string[] Aliases)[]
                 {
                     ("热策略", new[] { "ThermalManagement", "ThermalMode", "ThermalModeType" }),
                     ("显卡模式", new[] { "HybridGraphics", "GpuSwitching" }),
                     ("充电策略", new[] { "PrimaryBattChargeCfg", "BatteryChargeConfig" }),
                     ("自定义区间开关", new[] { "AdvBatteryChargeCfg" }),
                     ("自定义起", new[] { "CustomChargeStart" }),
                     ("自定义止", new[] { "CustomChargeStop" }),
                     ("键盘背光", new[] { "KeyboardIllumination", "KeyboardBacklight", "KbdIllumination", "KeyboardLightingLevel" })
                 })
        {
            var info = _bios.Find(pair.Aliases);
            sb.AppendLine($"  {pair.Label}: " + (info is null ? "未提供" : $"{info.Name} = {info.Value}"));
        }

        sb.AppendLine();
        sb.AppendLine("[传感器]");
        sb.AppendLine($"  CPU: {Sensors.CpuNameText} 温度 {Sensors.CpuTempText} 功耗 {Sensors.CpuPowerText} 风扇 {Sensors.CpuFanText}");
        sb.AppendLine($"  GPU: {Sensors.GpuNameText} 温度 {Sensors.GpuTempText} 功耗 {Sensors.GpuPowerText} 风扇 {Sensors.GpuFanText}");
        sb.AppendLine("  风扇来源：" + Sensors.FanSource);
        sb.AppendLine("  散热直通：" + _thermal.Status);
        sb.AppendLine($"  G 键跟随：{_gKeyFollowText}（固件当前 {_lastFirmwareThermal}）");
        sb.AppendLine("  G 键热键：" + _hotkey.Status);
        sb.AppendLine("  开机自启：" + (string.IsNullOrEmpty(Settings.StartupStatusText) ? "未探测" : Settings.StartupStatusText));
        sb.AppendLine("  关闭按钮：" + (Settings.MinimizeOnClose ? "收进托盘" : "退出程序"));

        // 转速已经读到时就不要再重复一遍同样的句子，只在失败时补一条探测结论
        if (!Sensors.FanSource.Contains("AWCC", StringComparison.Ordinal))
        {
            sb.AppendLine("  AWCC 探测：" + _monitor.AwccFanStatus);
        }
        sb.AppendLine("  硬件层就绪：" + _monitor.IsHardwareLayerReady);
        if (!IsAdministrator)
            sb.AppendLine("  权限提示：未以管理员身份运行，CPU 温度/封装功耗可能无读数；频率/占用由系统性能计数器估算");
        sb.AppendLine("  分项耗时：" + _monitor.TimingText);
        sb.AppendLine("  曲线缺拍：" + Sensors.TempDropText);
        sb.AppendLine("  越限 / 降频事件：");
        sb.AppendLine(Sensors.EventText);

        sb.AppendLine();
        sb.AppendLine("[偏好与能力]");
        sb.AppendLine("  采样间隔：" + Settings.IntervalLabel);
        sb.AppendLine("  窗口置顶：" + (Settings.IsTopmost ? "开" : "关"));
        sb.AppendLine("  跟随固件档位：" + (Settings.FollowExternal ? "开" : "关"));
        sb.AppendLine("  上次导航页：" + (string.IsNullOrEmpty(AppSettings.Current.LastNavKey) ? "概览" : AppSettings.Current.LastNavKey));
        var geo = AppSettings.Current;
        sb.AppendLine($"  窗口几何：位置 {geo.WindowLeft:0.0}, {geo.WindowTop:0.0} · 尺寸 {geo.WindowWidth:0.0}×{geo.WindowHeight:0.0} · {(geo.WindowMaximized ? "最大化" : "还原")}");
        sb.AppendLine("  高温阈值：" + SensorHub.ThresholdSummary);
        sb.AppendLine("  能力兼容：");
        foreach (var check in Machine.Checks)
        {
            sb.AppendLine($"    {check.Name}: {check.State}（{(check.Ok ? "可用" : "未探测或不可用")}）");
        }

        sb.AppendLine();
        sb.AppendLine("[通道可行性探测]");
        sb.AppendLine("  AWCC 方法：仅 Thermal_Information（温度/转速/占空比读取）与 Thermal_Control（四档换档）");
        sb.AppendLine("  自定义风扇曲线 / 占空比直写：未发现对应写入接口");
        sb.AppendLine("  EC 寄存器直写：未开放访问通道");

        sb.AppendLine();
        sb.AppendLine("[传感器清单]");
        sb.Append(_monitor.DumpSensors());

        sb.AppendLine();
        sb.AppendLine("[内存]");
        foreach (var module in _memory)
        {
            sb.AppendLine($"  {module.Slot}: {module.Title} {module.CapacityText} {module.SpeedText} {module.MemoryType}");
        }

        sb.AppendLine();
        sb.AppendLine("[全部属性]");
        foreach (var pair in _bios.Attributes.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            sb.AppendLine($"  {pair.Key} = {pair.Value.Value}");
        }

        Settings.Diagnostics = sb.ToString();

        Settings.Capabilities.Clear();
        foreach (var pair in _bios.Attributes.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            Settings.Capabilities.Add(pair.Value);
        }
    }

    // ---------------- 工具 ----------------

    private BiosControlViewModel BuildSwitch(string title, string subtitle, string[] aliases, string note) =>
        new(_bios, title, subtitle, note, aliases, new (string, string, string)[]
        {
            ("Disabled", "已关闭", "硬件级禁用"),
            ("Enabled", "已开启", "正常工作")
        });

    private static IReadOnlyList<(string Value, string Label, string Description)> TimeoutOptions() =>
        new (string, string, string)[]
        {
            ("5s", "5 秒", ""),
            ("10s", "10 秒", ""),
            ("15s", "15 秒", ""),
            ("30s", "30 秒", ""),
            ("1m", "1 分钟", ""),
            ("5m", "5 分钟", ""),
            ("15m", "15 分钟", ""),
            ("Never", "常亮", "")
        };

    private static bool CheckAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 崩溃 / 卸载清理时把散热回落出厂默认（Optimized），避免机器停在激进档位没人管。
    /// 正常退出不调用：用户主动选的档位由 BIOS/EC 持久保留，符合预期。
    /// 可在非 UI 线程调用，全部吞异常。
    /// </summary>
    public void RestoreThermalDefault()
    {
        if (_disposed) return;
        try { _thermal.Apply("Optimized"); } catch { }
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Stop();
        _timer.Tick -= OnTick;
        _thermalWatch.Stop();
        _thermalWatch.Tick -= OnThermalWatchTick;
        _toastTimer.Stop();
        _hotkey.Pressed -= OnGKeyPressed;
        if (_hotkeyStatusChanged is not null) _hotkey.StatusChanged -= _hotkeyStatusChanged;
        _recorder.PropertyChanged -= OnRecorderPropertyChanged;
        CloseFloatingWindow();
        _hotkey.Dispose();
        _monitor.Dispose();
        _thermal.Dispose();
        _recorder.Dispose();
        _recorderVm?.Dispose();
    }
}