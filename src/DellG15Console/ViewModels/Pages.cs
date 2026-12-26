using System.Collections.ObjectModel;
using System.Threading.Tasks;
using System.Windows.Input;
using DellG15Console.Models;
using DellG15Console.Services;

namespace DellG15Console.ViewModels;

/// <summary>概览页：CPU / GPU 上下两张卡 + 内存 + 模式快切。</summary>
public sealed class OverviewViewModel : ObservableObject
{
    public OverviewViewModel(SensorHub hub, DeviceProfile device, List<MemoryModuleInfo> memory, BiosControlViewModel thermal)
    {
        Hub = hub;
        Device = device;
        Thermal = thermal;

        foreach (var module in memory) MemoryModules.Add(module);

        MemorySummary = memory.Count == 0
            ? "未读到内存信息"
            : $"{memory.Sum(m => m.CapacityGb):0.#} GB · {memory.Count} 条";

        MemoryTypeText = memory.Count == 0 || memory.All(m => m.TypeText.Length == 0)
            ? "固件未提供"
            : string.Join(" / ", memory.Select(m => m.TypeText).Distinct());

        MemorySpeedText = memory.Count == 0
            ? "--"
            : string.Join(" / ", memory.Select(m => m.SpeedDetailText).Distinct());

        var totalSlots = MemoryInfoProvider.ReadSlotCount();
        MemorySlotText = memory.Count == 0
            ? "--"
            : totalSlots > 0
                ? $"{string.Join(" · ", memory.Select(m => m.Slot))}（共 {totalSlots} 槽，已用 {memory.Count}）"
                : string.Join(" · ", memory.Select(m => m.Slot));

        MemoryBrief = memory.Count == 0
            ? "未读到内存信息"
            : MemoryTypeText == "固件未提供"
                ? $"{memory.Sum(m => m.CapacityGb):0.#} GB · {memory[0].SpeedText}"
                : $"{memory.Sum(m => m.CapacityGb):0.#} GB · {MemoryTypeText} · {memory[0].SpeedText}";
    }

    public SensorHub Hub { get; }
    public DeviceProfile Device { get; }
    public BiosControlViewModel Thermal { get; }
    public ObservableCollection<MemoryModuleInfo> MemoryModules { get; } = new();

    public string MemorySummary { get; }

    /// <summary>内存类型（DDR4 SODIMM 之类），两条不一致时用 / 连接。</summary>
    public string MemoryTypeText { get; }

    /// <summary>频率（当前运行频率，和标称不同时两个都写）。</summary>
    public string MemorySpeedText { get; }

    /// <summary>插槽占用：DIMM A · DIMM B（共 2 槽，已用 2）。</summary>
    public string MemorySlotText { get; }

    /// <summary>概览底部摘要用：16 GB · DDR4 SODIMM · 3200 MT/s。</summary>
    public string MemoryBrief { get; }
}

/// <summary>性能页：热策略 + 显卡模式 + 处理器选项。</summary>
public sealed class PerformanceViewModel : ObservableObject
{
    public PerformanceViewModel(
        SensorHub hub,
        BiosControlViewModel thermal,
        BiosControlViewModel graphics,
        BiosControlViewModel cores,
        BiosControlViewModel speedShift,
        string gModeHint)
    {
        Hub = hub;
        Thermal = thermal;
        Graphics = graphics;
        Cores = cores;
        SpeedShift = speedShift;
        GModeHint = gModeHint;
    }

    public SensorHub Hub { get; }
    public BiosControlViewModel Thermal { get; }
    public BiosControlViewModel Graphics { get; }
    public BiosControlViewModel Cores { get; }
    public BiosControlViewModel SpeedShift { get; }
    public string GModeHint { get; }
}

/// <summary>电池页：充电策略 + 自定义区间 + 电池健康。</summary>
public sealed class BatteryViewModel : ObservableObject
{
    private BatteryInfo _info;

    public BatteryViewModel(BatteryAttributeSet set, SensorHub hub)
    {
        Charge = set.Charge;
        Advanced = set.Advanced;
        Range = set.Range;
        _info = BatteryInfoProvider.Read();
        Hub = hub;
        RefreshCommand = new RelayCommand(_ => Refresh());
    }

    public BiosControlViewModel Charge { get; }
    public BiosControlViewModel Advanced { get; }
    public BiosRangeViewModel Range { get; }
    public SensorHub Hub { get; }
    public ICommand RefreshCommand { get; }

    public BatteryInfo Info
    {
        get => _info;
        private set
        {
            _info = value;
            OnPropertyChanged(nameof(Info));
            OnPropertyChanged(nameof(HasBattery));
            OnPropertyChanged(nameof(HealthHint));
        }
    }

    public bool HasBattery => Info.HasBattery;

    public string HealthHint
    {
        get
        {
            if (!Info.HasBattery) return "未检测到电池";
            if (double.IsNaN(Info.HealthPercent)) return "设计容量未上报，无法计算健康度（充满后再查看）";
            if (Info.HealthSuspicious) return "读数超出合理区间，容量数据可能未上报全，建议充满后复核";

            var byCycle = Info.CycleCount >= 0 ? $" · 已循环 {Info.CycleCount} 次" : "";
            return Info.HealthPercent switch
            {
                >= 90 => "状态良好，容量接近出厂水平" + byCycle,
                >= 75 => "正常衰减范围，日常使用无影响" + byCycle,
                >= 60 => "容量已明显下降，可考虑更换" + byCycle,
                _ => "容量衰减较大，建议更换电池" + byCycle
            };
        }
    }

    public void Refresh() => Info = BatteryInfoProvider.Read();
}

/// <summary>电池页需要的三个控制项打包，便于整体重建。</summary>
public sealed class BatteryAttributeSet
{
    public required BiosControlViewModel Charge { get; init; }
    public required BiosControlViewModel Advanced { get; init; }
    public required BiosRangeViewModel Range { get; init; }
}

/// <summary>外设页：键盘背光 + 设备开关。</summary>
public sealed class DevicesViewModel : ObservableObject
{
    public DevicesViewModel(
        BiosControlViewModel keyboard,
        BiosControlViewModel timeoutAc,
        BiosControlViewModel timeoutBatt,
        KeyboardLightingViewModel lighting,
        IReadOnlyList<BiosControlViewModel> switches,
        string keyboardHint)
    {
        Keyboard = keyboard;
        TimeoutAc = timeoutAc;
        TimeoutBatt = timeoutBatt;
        Lighting = lighting;
        KeyboardHint = keyboardHint;

        foreach (var item in switches) Switches.Add(item);
    }

    public BiosControlViewModel Keyboard { get; }
    public BiosControlViewModel TimeoutAc { get; }
    public BiosControlViewModel TimeoutBatt { get; }

    /// <summary>键盘灯光：自动识别单色/多区彩色，彩色机型才展开分区与灯效。</summary>
    public KeyboardLightingViewModel Lighting { get; }

    public string KeyboardHint { get; }
    public ObservableCollection<BiosControlViewModel> Switches { get; } = new();
}

public sealed class InventoryGroup
{
    public string Title { get; init; } = "";
    public List<InventoryItem> Items { get; init; } = new();

    /// <summary>把条目两两并排，卡片里一行放两组"标签 + 值"，左右两列严格对齐。</summary>
    public List<InventoryItemPair> Pairs { get; init; } = new();

    /// <summary>值较长（硬盘型号）或需要一条一行（多块声卡）的分组：整行只放一个字段。</summary>
    public bool SingleColumn { get; init; }
}

/// <summary>一行两组字段；右侧没有条目时用空条目占位，值列宽度不变。</summary>
public sealed class InventoryItemPair
{
    public static readonly InventoryItem Blank = new();

    public InventoryItem A { get; init; } = Blank;
    public InventoryItem B { get; init; } = Blank;
}

/// <summary>系统信息页：顶部机型识别卡 + 单列配置卡，卡片内部标签与值上下左右都对齐。</summary>
public sealed class SystemViewModel : ObservableObject
{
    private MachineProfile _machine;

    private List<InventoryItem> _items;

    public SystemViewModel(List<InventoryItem> items, MachineProfile machine)
    {
        _machine = machine;
        _items = items;
        Rebuild();
    }

    /// <summary>清单探测在后台回填后，重新注入整机清单并重建分组。</summary>
    public List<InventoryItem> Items
    {
        get => _items;
        set
        {
            _items = value;
            Rebuild();
        }
    }

    /// <summary>机型识别结果；只往「整机」清单里插几行，不额外占卡片。</summary>
    public MachineProfile Machine
    {
        get => _machine;
        set
        {
            _machine = value;
            OnPropertyChanged(nameof(Machine));
            Rebuild();
        }
    }

    /// <summary>把机型识别的结果并进整机清单：只在机型下面加一行配置摘要。</summary>
    private void Rebuild()
    {
        var list = new List<InventoryItem>(_items);
        var at = list.FindIndex(i => i.Group == "整机" && i.Label == "机型") + 1;
        if (at <= 0) at = 0;

        var rows = new List<InventoryItem>();

        if (_machine.SpecStrip.Length > 0)
            rows.Add(new InventoryItem { Group = "整机", Label = "配置摘要", Value = _machine.SpecStrip });

        list.InsertRange(at, rows);

        Groups.Clear();

        foreach (var group in list
                     .GroupBy(i => i.Group)
                     .Select(g => new InventoryGroup
                     {
                         Title = g.Key,
                         Items = g.ToList(),
                         Pairs = Pair(g.ToList()),
                         SingleColumn = g.Key is "音频" or "存储"
                     }))
            Groups.Add(group);

        OnPropertyChanged(nameof(Checks));
        OnPropertyChanged(nameof(CheckSummaryText));
    }

    /// <summary>本机实测探测到的能力项（可用 / 未探测 / 不可用）。</summary>
    public IReadOnlyList<MachineCheck> Checks => _machine.Checks;

    /// <summary>能力汇总：已识别几项可用、几项未探测或不可用。</summary>
    public string CheckSummaryText
    {
        get
        {
            var ok = _machine.Checks.Count(c => c.Ok);
            var miss = _machine.Checks.Count - ok;
            return $"本机已识别 {ok} 项可用 · {miss} 项未探测或不可用";
        }
    }

    /// <summary>兼容口径说明：以本机探测为准，未列出的能力不在本机提供控制。</summary>
    public string CompatibilityNote =>
        "以下能力以本机实测探测为准；标注不可用或未探测的项目，在本机不提供对应控制，不代表其他机型行为。";

    private static List<InventoryItemPair> Pair(List<InventoryItem> items)
    {
        var pairs = new List<InventoryItemPair>();

        for (var i = 0; i < items.Count; i += 2)
        {
            pairs.Add(new InventoryItemPair
            {
                A = items[i],
                B = i + 1 < items.Count ? items[i + 1] : InventoryItemPair.Blank
            });
        }

        return pairs;
    }

    public ObservableCollection<InventoryGroup> Groups { get; } = new();
}

/// <summary>采样间隔选项。</summary>
public sealed class IntervalOption : ObservableObject
{
    private bool _isSelected;

    public IntervalOption(int ms, string label, Action<IntervalOption> select)
    {
        Ms = ms;
        Label = label;
        SelectCommand = new RelayCommand(_ => select(this));
    }

    public int Ms { get; }
    public string Label { get; }
    public ICommand SelectCommand { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
    }
}

/// <summary>设置页：采样设置 + 能力矩阵 + 诊断。</summary>
public sealed class SettingsViewModel : ObservableObject
{
    private int _intervalMs = 1000;
    private bool _isTopmost;
    private bool _startWithWindows;
    private bool _startupBusy;
    private bool _minimizeOnClose;
    private string _startupStatusText = "";
    private string _diagnostics = "";
    private string _updateManifestUrl = "";
    private string _updateStatusText = "";
    private bool _updateAvailable;
    private bool _updateBusy;
    private UpdateManifest? _pendingUpdate;
    private string _manifestUrl = "";
    private string _cleanupStatusText = "会移除开机自启、把散热恢复出厂默认、收起托盘并退出；配置文件默认保留。";

    public SettingsViewModel()
    {
        var savedInterval = AppSettings.Current.IntervalMs;
        foreach (var (ms, label) in new[] { (500, "0.5 秒"), (1000, "1 秒"), (2000, "2 秒"), (5000, "5 秒") })
        {
            Intervals.Add(new IntervalOption(ms, label, option =>
            {
                IntervalMs = option.Ms;
                foreach (var item in Intervals) item.IsSelected = item.Ms == option.Ms;
            }));
        }

        // 读回上次保存的刷新间隔；找不到匹配项就回落 1 秒
        var matched = Intervals.FirstOrDefault(i => i.Ms == savedInterval) ?? Intervals[1];
        matched.IsSelected = true;
        _intervalMs = matched.Ms;

        // 自启的真实状态在系统里（计划任务 / 启动项），放到后台线程探测并回填，避免 schtasks 子进程阻塞首屏。
        _startupStatusText = "正在探测开机自启…";
        _ = LoadStartupAsync();
        _minimizeOnClose = AppSettings.Current.MinimizeOnClose;
        _isTopmost = AppSettings.Current.IsTopmost;
        _followExternal = AppSettings.Current.FollowExternal;

        _updateManifestUrl = AppSettings.Current.UpdateManifestUrl;
        _updateStatusText = $"当前版本 v{UpdateService.CurrentVersion}，尚未检查。";
        CheckUpdateCommand = new AsyncRelayCommand(_ => CheckUpdateAsync(), _ => !_updateBusy);
        InstallUpdateCommand = new AsyncRelayCommand(_ => InstallUpdateAsync(), _ => UpdateAvailable && !_updateBusy);
        CleanupCommand = new AsyncRelayCommand(_ => CleanupAsync());
    }

    public ObservableCollection<IntervalOption> Intervals { get; } = new();

    public ICommand? RefreshCommand { get; set; }
    public ICommand? CopyCommand { get; set; }
    public ICommand? ExportCommand { get; set; }
    public ICommand? RunHealthCheckCommand { get; set; }
    public ICommand? LearnGKeyCommand { get; set; }
    public ICommand? ClearGKeyCommand { get; set; }
    public ICommand? SyncFirmwareCommand { get; set; }

    private bool _followExternal = false;
    private string _firmwareThermalText = "固件档位：未读取";

    /// <summary>
    /// 是否让程序自动跟随固件里的 ThermalManagement。
    /// 默认关闭：这个属性在部分 BIOS 上不会随 EC 立即回写，开着会把刚点的档位又改回旧值。
    /// </summary>
    public bool FollowExternal
    {
        get => _followExternal;
        set
        {
            if (!Set(ref _followExternal, value)) return;
            AppSettings.Current.FollowExternal = value;
            AppSettings.Current.Save();
        }
    }

    public string FirmwareThermalText
    {
        get => _firmwareThermalText;
        set => Set(ref _firmwareThermalText, value);
    }

    private string _gKeyStatus = "未绑定";

    public string GKeyStatus
    {
        get => _gKeyStatus;
        set => Set(ref _gKeyStatus, value);
    }

    public int IntervalMs
    {
        get => _intervalMs;
        set
        {
            if (!Set(ref _intervalMs, value)) return;
            OnPropertyChanged(nameof(IntervalLabel));
            AppSettings.Current.IntervalMs = value;
            AppSettings.Current.Save();
            IntervalChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public string IntervalLabel => IntervalMs >= 1000 ? $"{IntervalMs / 1000.0:0.#} 秒" : $"{IntervalMs} 毫秒";

    public event EventHandler? IntervalChanged;

    public bool IsTopmost
    {
        get => _isTopmost;
        set
        {
            if (!Set(ref _isTopmost, value)) return;
            AppSettings.Current.IsTopmost = value;
            AppSettings.Current.Save();
            TopmostChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public event EventHandler? TopmostChanged;

    /// <summary>设置页要往状态栏打一句话（自启设置成功/失败）。</summary>
    public event Action<string>? Notify;

    /// <summary>「关闭即收进托盘」变了，窗口那边要跟着建/撤托盘图标。</summary>
    public event EventHandler? CloseBehaviorChanged;

    /// <summary>
    /// 开机自动启动。开关背后真的去动系统（计划任务优先，退而用启动项），
    /// 改完按实际探测结果回写，避免界面显示"已开"但系统里没有。
    /// </summary>
    public bool StartWithWindows
    {
        get => _startWithWindows;
        set
        {
            if (!Set(ref _startWithWindows, value)) return;
            if (_startupBusy) return;

            _ = ApplyStartupAsync(value);
        }
    }

    private async Task ApplyStartupAsync(bool enable)
    {
        _startupBusy = true;
        StartupStatusText = enable ? "正在写入开机自启…" : "正在移除开机自启…";

        try
        {
            // schtasks 子进程放到后台线程跑，避免最长数秒的等待卡住界面
            var result = await Task.Run(() => ApplyStartup(enable)).ConfigureAwait(true);

            if (!result.ok)
            {
                _startWithWindows = StartupService.IsEnabled;
                OnPropertyChanged(nameof(StartWithWindows));
            }

            StartupStatusText = StartupService.Describe(StartupService.Query());
            Notify?.Invoke(result.message);
        }
        catch (Exception ex)
        {
            StartupStatusText = "自启设置失败：" + ex.Message;
            _startWithWindows = StartupService.IsEnabled;
            OnPropertyChanged(nameof(StartWithWindows));
        }
        finally
        {
            _startupBusy = false;
        }
    }

    private static (bool ok, string message) ApplyStartup(bool enable)
    {
        if (!enable) return StartupService.Disable();

        var result = StartupService.Enable();
        return (result.ok, result.message);
    }

    /// <summary>后台探测自启真实状态并回填开关与说明；直接写字段，不触发写入命令。</summary>
    private async Task LoadStartupAsync()
    {
        try
        {
            var mode = await Task.Run(() => StartupService.Query()).ConfigureAwait(true);
            _startWithWindows = mode != StartupMode.Disabled;
            StartupStatusText = StartupService.Describe(mode);
            OnPropertyChanged(nameof(StartWithWindows));
        }
        catch
        {
            StartupStatusText = "开机自启状态探测失败";
        }
    }

    public string StartupStatusText
    {
        get => _startupStatusText;
        private set => Set(ref _startupStatusText, value);
    }

    /// <summary>点关闭按钮时收进托盘，而不是退出程序（写入 settings.json，下次启动还记得）。</summary>
    public bool MinimizeOnClose
    {
        get => _minimizeOnClose;
        set
        {
            if (!Set(ref _minimizeOnClose, value)) return;

            AppSettings.Current.MinimizeOnClose = value;
            AppSettings.Current.Save();

            CloseBehaviorChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    // ---------------- 卸载与清理 ----------------

    public ICommand CleanupCommand { get; }

    /// <summary>自启已移除：窗口那边要收托盘 + 散热回默认，然后真正退出。</summary>
    public event EventHandler? CleanupRequested;

    public string CleanupStatusText
    {
        get => _cleanupStatusText;
        private set => Set(ref _cleanupStatusText, value);
    }

    private async Task CleanupAsync()
    {
        var (ok, message) = await Task.Run(() => StartupService.Disable());
        if (!ok)
        {
            CleanupStatusText = $"清理失败：{message}。可改用同目录「卸载清理.ps1」。";
            return;
        }

        CleanupStatusText = "已移除开机自启，正在退出并把散热恢复出厂默认。";
        CleanupRequested?.Invoke(this, EventArgs.Empty);
    }

    // ---------------- 版本更新 ----------------

    public ICommand CheckUpdateCommand { get; }
    public ICommand InstallUpdateCommand { get; }

    /// <summary>下载校验都完成，脚本已启动：窗口那边要真正退出（绕过收托盘），让脚本完成替换。</summary>
    public event EventHandler? UpdateRestartRequested;

    /// <summary>更新清单地址（写入 settings.json，下次启动还记得）。</summary>
    public string UpdateManifestUrl
    {
        get => _updateManifestUrl;
        set
        {
            if (!Set(ref _updateManifestUrl, value)) return;
            AppSettings.Current.UpdateManifestUrl = value.Trim();
            AppSettings.Current.Save();
        }
    }

    public string UpdateStatusText
    {
        get => _updateStatusText;
        private set => Set(ref _updateStatusText, value);
    }

    /// <summary>检查到比本机新的版本才亮出「下载并安装」。</summary>
    public bool UpdateAvailable
    {
        get => _updateAvailable;
        private set => Set(ref _updateAvailable, value);
    }

    /// <summary>检查或下载进行中：两个更新按钮都禁用，避免重复触发。</summary>
    public bool IsUpdateBusy
    {
        get => _updateBusy;
        private set => Set(ref _updateBusy, value);
    }

    public string CurrentVersionText => "v" + UpdateService.CurrentVersion;

    private async Task CheckUpdateAsync()
    {
        IsUpdateBusy = true;
        UpdateAvailable = false;
        _pendingUpdate = null;
        _manifestUrl = "";

        var url = UpdateManifestUrl.Trim();
        if (url.Length == 0)
        {
            IsUpdateBusy = false;
            UpdateStatusText = "请先填写更新清单地址（一个 JSON 文件的 https 链接），再点检查。";
            return;
        }

        UpdateStatusText = "正在检查更新…";
        try
        {
            var manifest = await UpdateService.FetchManifestAsync(url);
            if (UpdateService.IsNewer(manifest.Version, UpdateService.CurrentVersion))
            {
                _pendingUpdate = manifest;
                _manifestUrl = url;
                UpdateAvailable = true;
                var size = manifest.Size > 0 ? $" · {manifest.Size / 1048576.0:0.0} MB" : "";
                var notes = string.IsNullOrWhiteSpace(manifest.Notes) ? "" : $"　{manifest.Notes}";
                UpdateStatusText = $"发现新版本 v{manifest.Version}（当前 v{UpdateService.CurrentVersion}）{size}{notes}";
            }
            else
            {
                UpdateStatusText = $"已是最新版本（清单 v{manifest.Version} ≤ 当前 v{UpdateService.CurrentVersion}）。";
            }
        }
        catch (Exception ex)
        {
            UpdateStatusText = "检查更新失败：" + UpdateService.DescribeFailure(ex);
        }
        finally
        {
            IsUpdateBusy = false;
        }
    }

    private async Task InstallUpdateAsync()
    {
        if (_pendingUpdate is null || _updateBusy) return;

        IsUpdateBusy = true;
        try
        {
            var progress = new Progress<string>(text => UpdateStatusText = text);
            var staged = await UpdateService.DownloadAsync(_pendingUpdate, progress);

            UpdateStatusText = "校验通过，正在解压更新并重启…";
            UpdateService.LaunchInstaller(staged, _manifestUrl);
            UpdateRestartRequested?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            UpdateService.CleanupStaging();
            UpdateStatusText = "更新失败：" + UpdateService.DescribeFailure(ex) + "（当前程序未受影响）";
        }
        finally
        {
            IsUpdateBusy = false;
        }
    }

    public string Diagnostics
    {
        get => _diagnostics;
        set => Set(ref _diagnostics, value);
    }

    private HealthReport? _healthReport;

    /// <summary>最近一次稳定性自检结果；未运行时为 null，界面据此隐藏明细。</summary>
    public HealthReport? HealthReport
    {
        get => _healthReport;
        set
        {
            if (Set(ref _healthReport, value))
                OnPropertyChanged(nameof(HasReport));
        }
    }

    /// <summary>是否已有自检结果（界面显隐用）。</summary>
    public bool HasReport => _healthReport != null;

    public ObservableCollection<BiosAttributeInfo> Capabilities { get; } = new();
}