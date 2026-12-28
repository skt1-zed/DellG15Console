using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Threading;
using DellG15Console.ViewModels;
using DellG15Console.Views;
using ScreenCapture.NET;

namespace DellG15Console.Services;

/// <summary>
/// 录屏档位选项（分辨率 / 帧率 / 编码质量 / 采集范围共用）。带选中态与选择命令，
/// 复用现有 Chip / OptionCard 的 IsSelected 视觉触发器。
/// </summary>
public sealed class RecorderOption : ObservableObject
{
    private bool _isSelected;

    public RecorderOption(
        string key,
        string label,
        string description,
        int numeric = 0,
        int width = 0,
        int height = 0,
        string[]? encoderChain = null,
        int bitrateKbps = 0,
        string nvencPreset = "p5",
        int arWidth = 0,
        int arHeight = 0,
        Action<RecorderOption>? select = null,
        string? subtitle = null)
    {
        Key = key;
        Label = label;
        Description = description;
        Subtitle = subtitle ?? "";
        Numeric = numeric;
        Width = width;
        Height = height;
        EncoderChain = encoderChain ?? System.Array.Empty<string>();
        BitrateKbps = bitrateKbps;
        NvencPreset = nvencPreset;
        ArWidth = arWidth;
        ArHeight = arHeight;
        SelectCommand = new RelayCommand(_ => select?.Invoke(this));
    }

    public string Key { get; }
    public string Label { get; }
    public string Description { get; }

    /// <summary>按钮内第二行的短副标签（编码名下方的简述，可空）。</summary>
    public string Subtitle { get; }

    /// <summary>帧率数值（fps）。</summary>
    public int Numeric { get; }

    /// <summary>目标分辨率宽高（分辨率档用）。</summary>
    public int Width { get; }
    public int Height { get; }

    /// <summary>目标画面比例分子 / 分母（比例档用，0 表示跟随原始）。</summary>
    public int ArWidth { get; }
    public int ArHeight { get; }

    public string[] EncoderChain { get; }
    public int BitrateKbps { get; }
    public string NvencPreset { get; }

    public ICommand SelectCommand { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
    }

    public override string ToString() => Label;
}

/// <summary>
/// 桌面录屏引擎：便携 ffmpeg 的 gdigrab 抓屏，H.264 硬编优先（NVENC / AMF / MF），
/// 抓帧与编码都交给系统编码器完成，尽量压低 CPU / GPU 占用。支持全屏与区域框选两种采集范围；
/// 音频经 NAudio WASAPI 采集系统声（loopback）与麦克风，停止录制后由 ffmpeg 混音封装为 AAC。
/// </summary>
public sealed class ScreenRecorderService : ObservableObject, IDisposable
{
    private const int SmXScreen = 0;
    private const int SmYScreen = 1;

    private readonly DispatcherTimer _tick;
    private readonly DispatcherTimer _levelTick;
    private readonly AudioLevelMeterService _meter = new();
    private bool _active;
    private const double LevelBarHeight = 190;
    private const double LevelDbFloor = 45.0; // 电平表下限：−45dB→0dB
    private int _sysLevelHeight;
    private int _micLevelHeight;
    private int _sysHoldHeight;
    private int _micHoldHeight;
    private bool _systemMuted;
    private bool _micMuted;
    private readonly Stopwatch _levelDiag = Stopwatch.StartNew();
    private readonly Stopwatch _elapsed = new();
    private Process? _process;
    private string _activeEncoder = "";
    private string _outputPath = "";
    private string _statusText = "未开始录制";
    private string _statusKind = "muted";
    private string _elapsedText = "00:00";
    private string _fileSizeText = "0 MB";
    private string _regionText = "尚未框选区域";
    private string _outputDir = "";
    private bool _isRecording;
    private int _regionX, _regionY, _regionW, _regionH;
    private int _refreshRate;
    private bool _built;

    private AudioCaptureService? _systemCapture;
    private AudioCaptureService? _micCapture;
    private string _tempDir = "";
    private string _videoTemp = "";
    private string _systemWav = "";
    private string _micWav = "";
    private bool _systemHadAudio;
    private bool _micHadAudio;
    private volatile bool _videoWarm;
    private readonly List<string> _audioNotes = new();

    // 新 DXGI 应用内抓屏管线
    private IScreenCaptureBackend? _capture;
    private Stream? _encoderStdin;
    private bool _useDxgi;
    private int _captureW, _captureH;

    // 实时单进程管线：音频混音器（命名管道）+ 独立编码线程
    private const string AudioPipeName = "gconsole_rec_audio";
    private RecorderAudioMixer? _mixer;
    private Thread? _encodeThread;
    private volatile bool _encoding;
    private bool _hasAudioInPipeline;

    // libobs 进程内后端（路线甲，仅回退用）：与 OBS/必剪同源一体化录制图，编码/封装/时间轴由 libobs 内核调度。
    private ObsRecorderService? _obs;
    private bool _useObs;

    // 路线丙：整套录制管线隔离到独立子进程（--rec-child），主进程只做控制与状态回传。
    private Process? _recChild;
    private EventWaitHandle? _recStopEvent;
    private volatile bool _stopping;

    private readonly System.Text.StringBuilder _diagStderr = new();
    private string _diagLastWriteError = "";

    // 回退管线写入统计（帧/字节），用于收尾日志排障。
    private int _framesWritten;
    private long _bytesWritten;

    // 墙钟对齐：优先以视频首帧 / 音频首样本的实际到达时刻为基准；首帧未到或静音段无首样本时，
    // 回退到进程启动 / 采集启动时刻。合并时按差值给声音垫固定延迟，避免两路先后启动导致声音超前画面。
    private long _videoStartTicks;
    private long _videoFirstFrameTicks;
    private long _systemStartTicks;
    private long _micStartTicks;
    private long _systemFirstSampleTicks;
    private long _micFirstSampleTicks;

    public ScreenRecorderService()
    {
        // 设备枚举、显卡/刷新率探测、档位选项装配全部推迟到首次进入录屏页（EnsureBuilt），
        // 避免 WMI / WASAPI 枚举阻塞主窗口首屏。
        // 读回上次框选的区域矩形（纯设置读取，无枚举）
        _regionX = AppSettings.Current.RecorderRegionX;
        _regionY = AppSettings.Current.RecorderRegionY;
        _regionW = AppSettings.Current.RecorderRegionW;
        _regionH = AppSettings.Current.RecorderRegionH;
        _outputDir = AppSettings.Current.RecorderOutputDir;
        RefreshRegionText();

        StartCommand = new AsyncRelayCommand(_ => StartAsync(), _ => !IsRecording);
        StopCommand = new AsyncRelayCommand(_ => StopAsync(), _ => IsRecording && !_stopping);
        PickRegionCommand = new RelayCommand(_ => PickRegion(), _ => !IsRecording);
        BrowseDirCommand = new RelayCommand(_ => BrowseDir(), _ => !IsRecording);
        OpenFolderCommand = new RelayCommand(_ => OpenOutputFolder(), _ => !IsRecording);
        ToggleSystemMuteCommand = new RelayCommand(_ => IsSystemMuted = !IsSystemMuted, _ => !IsRecording && IsSystemIncluded);
        ToggleMicMuteCommand = new RelayCommand(_ => IsMicMuted = !IsMicMuted, _ => !IsRecording && IsMicIncluded);
        RemoveMicCommand = new RelayCommand(_ => RemoveMic(), _ => !IsRecording && IsMicIncluded);

        _tick = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _tick.Tick += (_, _) => RefreshRecordingStats();

        _levelTick = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(120) };
        _levelTick.Tick += (_, _) => RefreshLevels();
        // 电平监听（系统声回环 + 麦克风）按需启停：仅录屏页可见且窗口前台时才开回路，
        // 避免两路 WASAPI 采集在后台常驻抢 CPU/音频会话。
    }

    /// <summary>
    /// 首次进入录屏页 / 开始录制前，惰性完成显卡、刷新率、分辨率、音频端点与档位选项的探测装配。
    /// 幂等：重复调用直接返回。
    /// </summary>
    public void EnsureBuilt()
    {
        if (_built) return;
        _built = true;

        var (screenW, screenH) = PrimaryScreen();
        _screenWidth = screenW;
        _screenHeight = screenH;
        _refreshRate = PrimaryRefreshRate();
        GpuSummary = DetectGpuSummary();

        ModeOptions = BuildModes();
        Resolutions = BuildResolutions(screenW, screenH);
        AspectRatios = BuildAspectRatios(screenW, screenH);
        FpsOptions = BuildFps(_refreshRate);
        Qualities = BuildQualities();
        Codecs = BuildCodecs();
        AudioModes = BuildAudioModes();
        DisplayOptions = BuildDisplays();
        SystemDevices = AudioDeviceProvider.EnumerateRender();
        MicDevices = AudioDeviceProvider.EnumerateCapture();

        // 自适应识别结果：分辨率 · 刷新率 · 显卡，只读展示在录屏页。
        CaptureCapabilityText = $"{screenW}×{screenH} · {_refreshRate} Hz · {GpuSummary}";

        // 读回上次选择；找不到匹配项就回落到默认
        Select(ModeOptions, ModeOptions.FirstOrDefault(m => m.Key == AppSettings.Current.RecorderMode) ?? ModeOptions[0]);
        Select(Resolutions, Resolutions.FirstOrDefault(r => r.Key == AppSettings.Current.RecorderResolutionKey) ?? Resolutions[0]);
        Select(AspectRatios, AspectRatios.FirstOrDefault(a => a.Key == AppSettings.Current.RecorderAspectKey) ?? AspectRatios[0]);
        Select(FpsOptions, FpsOptions.FirstOrDefault(f => f.Numeric == AppSettings.Current.RecorderFps) ?? FpsOptions[1]);
        Select(Qualities, Qualities.FirstOrDefault(q => q.Key == AppSettings.Current.RecorderQuality) ?? Qualities[1]);
        Select(Codecs, Codecs.FirstOrDefault(c => c.Key == AppSettings.Current.RecorderCodecKey) ?? Codecs[0]);
        Select(AudioModes, AudioModes.FirstOrDefault(a => a.Key == AppSettings.Current.RecorderAudioMode) ?? AudioModes[0]);

        if (DisplayOptions.Count > 0)
        {
            var sel = DisplayOptions.FirstOrDefault(d => d.Key == AppSettings.Current.RecorderDisplayId) ?? DisplayOptions[0];
            Select(DisplayOptions, sel);
        }

        SelectedSystemDevice = SystemDevices.FirstOrDefault(d => d.Key == AppSettings.Current.RecorderSystemDeviceId) ?? SystemDevices[0];
        SelectedMicDevice = MicDevices.FirstOrDefault(d => d.Key == AppSettings.Current.RecorderMicDeviceId) ?? MicDevices[0];
    }

    /// <summary>激活录屏页：先完成首次选项装配，未在录制时启动只读电平监听回路。</summary>
    public void Activate()
    {
        EnsureBuilt();
        _active = true;
        if (!IsRecording)
        {
            _levelTick.Start();
            _meter.Start(IsSystemIncluded, IsMicIncluded);
        }
    }

    /// <summary>停用录屏页：停电平定时器并关闭两路 WASAPI 回路；录制中不动录制管线。</summary>
    public void Deactivate()
    {
        _active = false;
        _levelTick.Stop();
        if (!IsRecording) _meter.Stop();
    }

    private void RefreshLevels()
    {
        var (sys, sysHold, mic, micHold) = _meter.Tick();
        SystemLevelHeight = LevelHeightFromPeak(sys);
        MicLevelHeight = LevelHeightFromPeak(mic);
        SystemHoldHeight = LevelHeightFromPeak(sysHold);
        MicHoldHeight = LevelHeightFromPeak(micHold);

        if (_levelDiag.ElapsedMilliseconds >= 2000)
        {
            _levelDiag.Restart();
            var (sysCb, sysMax, sysFmt, sysDev, micCb, micMax, micFmt, micDev) = _meter.Diagnostics();
            LogWriter.Append("level-debug.log",
                $"[{DateTime.Now:HH:mm:ss}] system={IsSystemIncluded}({sysCb} 次, 峰值 {sysMax:0.000}, {sysFmt}, {sysDev}) " +
                $"mic={IsMicIncluded}({micCb} 次, 峰值 {micMax:0.000}, {micFmt}, {micDev}) mode={SelectedAudioMode.Key}\n");
        }
    }

    /// <summary>录制结束回到待机后，重启主进程只读电平监听（仅页面仍处于激活态时）。</summary>
    private void ResumeMeter()
    {
        if (!IsRecording && _active) _meter.Start(IsSystemIncluded, IsMicIncluded);
    }

    private int _screenWidth, _screenHeight;
    public int ScreenWidth => _screenWidth;
    public int ScreenHeight => _screenHeight;

    /// <summary>探测到的显卡厂商摘要（只读，用于录屏页展示）。</summary>
    public string GpuSummary { get; private set; } = "";

    /// <summary>自适应识别结果：分辨率 · 刷新率 · 显卡，只读展示。</summary>
    public string CaptureCapabilityText { get; private set; } = "--";

    /// <summary>桌面声电平条高度（0–120），供 XAML 竖条绑定。</summary>
    public int SystemLevelHeight
    {
        get => _sysLevelHeight;
        private set
        {
            if (_sysLevelHeight == value) return;
            _sysLevelHeight = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SystemMaskHeight));
            OnPropertyChanged(nameof(SystemLevelDbText));
        }
    }

    /// <summary>麦克风电平条高度（0–120），供 XAML 竖条绑定。</summary>
    public int MicLevelHeight
    {
        get => _micLevelHeight;
        private set
        {
            if (_micLevelHeight == value) return;
            _micLevelHeight = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(MicMaskHeight));
            OnPropertyChanged(nameof(MicLevelDbText));
        }
    }

    /// <summary>未达电平区遮罩高度（120 − 电平高度），盖在分段彩色背景上方。</summary>
    public int SystemMaskHeight => (int)LevelBarHeight - _sysLevelHeight;
    public int MicMaskHeight => (int)LevelBarHeight - _micLevelHeight;

    /// <summary>峰值保持线高度（白线，0–120），记录近期最高电平并缓慢回落。</summary>
    public int SystemHoldHeight
    {
        get => _sysHoldHeight;
        private set
        {
            if (_sysHoldHeight == value) return;
            _sysHoldHeight = value;
            OnPropertyChanged();
        }
    }
    public int MicHoldHeight
    {
        get => _micHoldHeight;
        private set
        {
            if (_micHoldHeight == value) return;
            _micHoldHeight = value;
            OnPropertyChanged();
        }
    }

    /// <summary>桌面声峰值读数（dB，−45.0 ~ 0.0），由条高位置反算，与条顶/刻度对齐。</summary>
    public string SystemLevelDbText => DbTextFromHeight(_sysLevelHeight);
    public string MicLevelDbText => DbTextFromHeight(_micLevelHeight);

    /// <summary>由条高(0–LevelBarHeight)反算 dB 读数：0→0dB，底部→−45dB。</summary>
    private static string DbTextFromHeight(double height)
    {
        if (height <= 0) return "-45.0";
        var dB = (height / LevelBarHeight) * LevelDbFloor - LevelDbFloor;
        return Math.Max(-LevelDbFloor, Math.Round(dB, 1)).ToString("0.0");
    }

    /// <summary>
    /// 线性幅度峰值(0–1)映射为条高(0–LevelBarHeight)，按 dB 对数标尺计算，
    /// 使条顶位置与右侧 dB 刻度、顶部 dB 读数对齐；低电平也有可见的起伏。
    /// </summary>
    private static int LevelHeightFromPeak(double peak)
    {
        if (peak <= 0.001) return 0;
        var dB = 20 * Math.Log10(Math.Min(1, peak));
        var ratio = (dB + LevelDbFloor) / LevelDbFloor; // -45dB→0，0dB→1
        ratio = Math.Max(0, Math.Min(1, ratio));
        return (int)Math.Round(ratio * LevelBarHeight);
    }

    private static readonly IReadOnlyList<RecorderOption> EmptyOptions = Array.Empty<RecorderOption>();
    public IReadOnlyList<RecorderOption> ModeOptions { get; private set; } = EmptyOptions;
    public IReadOnlyList<RecorderOption> Resolutions { get; private set; } = EmptyOptions;
    public IReadOnlyList<RecorderOption> AspectRatios { get; private set; } = EmptyOptions;
    public IReadOnlyList<RecorderOption> FpsOptions { get; private set; } = EmptyOptions;
    public IReadOnlyList<RecorderOption> Qualities { get; private set; } = EmptyOptions;
    public IReadOnlyList<RecorderOption> Codecs { get; private set; } = EmptyOptions;
    public IReadOnlyList<RecorderOption> AudioModes { get; private set; } = EmptyOptions;
    public IReadOnlyList<RecorderOption> DisplayOptions { get; private set; } = EmptyOptions;
    public IReadOnlyList<RecorderOption> SystemDevices { get; private set; } = EmptyOptions;
    public IReadOnlyList<RecorderOption> MicDevices { get; private set; } = EmptyOptions;

    public ICommand StartCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand PickRegionCommand { get; }
    public ICommand BrowseDirCommand { get; }
    public ICommand OpenFolderCommand { get; }
    public ICommand ToggleSystemMuteCommand { get; }
    public ICommand ToggleMicMuteCommand { get; }
    public ICommand RemoveMicCommand { get; }

    public RecorderOption SelectedMode { get; private set; } = null!;
    public RecorderOption SelectedResolution { get; private set; } = null!;
    public RecorderOption SelectedAspect { get; private set; } = null!;
    public RecorderOption SelectedFps { get; private set; } = null!;
    public RecorderOption SelectedQuality { get; private set; } = null!;
    public RecorderOption SelectedCodec { get; private set; } = null!;
    public RecorderOption SelectedAudioMode { get; private set; } = null!;

    private RecorderOption? _selectedDisplay;
    public RecorderOption? SelectedDisplay
    {
        get => _selectedDisplay;
        set
        {
            if (ReferenceEquals(_selectedDisplay, value)) return;
            _selectedDisplay = value;
            OnPropertyChanged();
            if (value is not null) Select(DisplayOptions, value);
        }
    }

    private RecorderOption? _selectedSystemDevice;
    public RecorderOption? SelectedSystemDevice
    {
        get => _selectedSystemDevice;
        set
        {
            if (ReferenceEquals(_selectedSystemDevice, value)) return;
            _selectedSystemDevice = value;
            OnPropertyChanged();
            if (value is not null) Select(SystemDevices, value);
        }
    }

    private RecorderOption? _selectedMicDevice;
    public RecorderOption? SelectedMicDevice
    {
        get => _selectedMicDevice;
        set
        {
            if (ReferenceEquals(_selectedMicDevice, value)) return;
            _selectedMicDevice = value;
            OnPropertyChanged();
            if (value is not null) Select(MicDevices, value);
        }
    }

    /// <summary>当前选中的系统声采集设备 ID（空=系统默认），供子进程/obs 源使用。</summary>
    public string SelectedSystemDeviceId => SelectedSystemDevice?.Key ?? "";

    /// <summary>当前选中的麦克风采集设备 ID（空=系统默认），供子进程/obs 源使用。</summary>
    public string SelectedMicDeviceId => SelectedMicDevice?.Key ?? "";

    /// <summary>系统声音量（0-100）。</summary>
    public int SystemVol
    {
        get => AppSettings.Current.RecorderSystemVol;
        set
        {
            var v = Math.Clamp(value, 0, 100);
            if (AppSettings.Current.RecorderSystemVol == v) return;
            AppSettings.Current.RecorderSystemVol = v;
            AppSettings.Current.Save();
            OnPropertyChanged();
        }
    }

    /// <summary>麦克风音量（0-100）。</summary>
    public int MicVol
    {
        get => AppSettings.Current.RecorderMicVol;
        set
        {
            var v = Math.Clamp(value, 0, 100);
            if (AppSettings.Current.RecorderMicVol == v) return;
            AppSettings.Current.RecorderMicVol = v;
            AppSettings.Current.Save();
            OnPropertyChanged();
        }
    }

    /// <summary>声音延后校准毫秒（-500~2000）；正值推后声音，负值提前声音。</summary>
    public int AudioDelayMs
    {
        get => AppSettings.Current.RecorderAudioDelayMs;
        set
        {
            var v = Math.Clamp(value, -500, 2000);
            if (AppSettings.Current.RecorderAudioDelayMs == v) return;
            AppSettings.Current.RecorderAudioDelayMs = v;
            AppSettings.Current.Save();
            OnPropertyChanged();
        }
    }

    /// <summary>是否把鼠标指针画进录制画面（WGC DrawCursor）。</summary>
    public bool IsCaptureCursor
    {
        get => AppSettings.Current.RecorderCaptureCursor;
        set
        {
            if (AppSettings.Current.RecorderCaptureCursor == value) return;
            AppSettings.Current.RecorderCaptureCursor = value;
            AppSettings.Current.Save();
            OnPropertyChanged();
        }
    }

    public bool IsRecording
    {
        get => _isRecording;
        private set
        {
            if (!Set(ref _isRecording, value)) return;
            OnPropertyChanged(nameof(CanStart));
            OnPropertyChanged(nameof(CanStop));
        }
    }

    public bool CanStart => !IsRecording && !_stopping;
    public bool CanStop => IsRecording || _stopping;

    private void NotifyStopFlags()
    {
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(CanStop));
    }

    /// <summary>是否已框选有效区域。</summary>
    public bool HasRegion => _regionW > 0 && _regionH > 0;

    public bool IsRegionMode => SelectedMode.Key == "region";

    /// <summary>是否不录声音。</summary>
    public bool IsAudioMuted => SelectedAudioMode.Key == "mute";

    /// <summary>是否包含麦克风。</summary>
    public bool IsMicIncluded => SelectedAudioMode.Key is "mic" or "systemmic";

    /// <summary>是否包含系统声音。</summary>
    public bool IsSystemIncluded => SelectedAudioMode.Key is "system" or "systemmic";

    /// <summary>分路静音：桌面声静音（不改变采集模式，仅把该路音量置 0）。</summary>
    public bool IsSystemMuted
    {
        get => _systemMuted;
        set
        {
            if (_systemMuted == value) return;
            _systemMuted = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(EffectiveSystemVol));
        }
    }

    /// <summary>分路静音：麦克风静音。</summary>
    public bool IsMicMuted
    {
        get => _micMuted;
        set
        {
            if (_micMuted == value) return;
            _micMuted = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(EffectiveMicVol));
        }
    }

    /// <summary>传给录制子进程的有效音量（静音路为 0）。</summary>
    public int EffectiveSystemVol => IsSystemMuted ? 0 : SystemVol;
    public int EffectiveMicVol => IsMicMuted ? 0 : MicVol;

    /// <summary>移除麦克风：仍含系统声则切到仅系统声，否则切到静音。</summary>
    private void RemoveMic()
    {
        if (!IsMicIncluded) return;
        var target = IsSystemIncluded ? "system" : "mute";
        var opt = AudioModes.FirstOrDefault(a => a.Key == target);
        if (opt is not null) Select(AudioModes, opt);
    }

    public string ElapsedText
    {
        get => _elapsedText;
        private set => Set(ref _elapsedText, value);
    }

    public string FileSizeText
    {
        get => _fileSizeText;
        private set => Set(ref _fileSizeText, value);
    }

    public string ActiveEncoderText
    {
        get => _activeEncoder;
        private set => Set(ref _activeEncoder, value);
    }

    public string OutputText
    {
        get => _outputPath;
        private set => Set(ref _outputPath, value);
    }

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

    public string RegionText
    {
        get => _regionText;
        private set => Set(ref _regionText, value);
    }

    public string OutputDirText
    {
        get => string.IsNullOrWhiteSpace(_outputDir)
            ? DefaultVideoDir()
            : _outputDir;
    }

    private void Select(IReadOnlyList<RecorderOption> group, RecorderOption option)
    {
        foreach (var item in group) item.IsSelected = ReferenceEquals(item, option);

        if (ReferenceEquals(group, ModeOptions))
        {
            SelectedMode = option;
            AppSettings.Current.RecorderMode = option.Key;
            OnPropertyChanged(nameof(SelectedMode));
            OnPropertyChanged(nameof(IsRegionMode));
        }
        else if (ReferenceEquals(group, Resolutions))
        {
            SelectedResolution = option;
            AppSettings.Current.RecorderResolutionKey = option.Key;
            OnPropertyChanged(nameof(SelectedResolution));
        }
        else if (ReferenceEquals(group, AspectRatios))
        {
            SelectedAspect = option;
            AppSettings.Current.RecorderAspectKey = option.Key;
            OnPropertyChanged(nameof(SelectedAspect));
        }
        else if (ReferenceEquals(group, FpsOptions))
        {
            SelectedFps = option;
            AppSettings.Current.RecorderFps = option.Numeric;
            OnPropertyChanged(nameof(SelectedFps));
        }
        else if (ReferenceEquals(group, Codecs))
        {
            SelectedCodec = option;
            AppSettings.Current.RecorderCodecKey = option.Key;
            OnPropertyChanged(nameof(SelectedCodec));
        }
        else if (ReferenceEquals(group, AudioModes))
        {
            SelectedAudioMode = option;
            AppSettings.Current.RecorderAudioMode = option.Key;
            OnPropertyChanged(nameof(SelectedAudioMode));
            OnPropertyChanged(nameof(IsAudioMuted));
            OnPropertyChanged(nameof(IsMicIncluded));
            OnPropertyChanged(nameof(IsSystemIncluded));
            if (!IsRecording && _active) _meter.Start(IsSystemIncluded, IsMicIncluded);
        }
        else if (ReferenceEquals(group, DisplayOptions))
        {
            _selectedDisplay = option;
            AppSettings.Current.RecorderDisplayId = option.Key;
            OnPropertyChanged(nameof(SelectedDisplay));
        }
        else if (ReferenceEquals(group, SystemDevices))
        {
            _selectedSystemDevice = option;
            AppSettings.Current.RecorderSystemDeviceId = option.Key;
            OnPropertyChanged(nameof(SelectedSystemDevice));
        }
        else if (ReferenceEquals(group, MicDevices))
        {
            _selectedMicDevice = option;
            AppSettings.Current.RecorderMicDeviceId = option.Key;
            OnPropertyChanged(nameof(SelectedMicDevice));
        }
        else
        {
            SelectedQuality = option;
            AppSettings.Current.RecorderQuality = option.Key;
            OnPropertyChanged(nameof(SelectedQuality));
        }

        AppSettings.Current.Save();
    }

    private List<RecorderOption> BuildModes() => new()
    {
        new("fullscreen", "全屏", "录制整个主屏。", select: opt => Select(ModeOptions, opt)),
        new("region", "区域", "拖拽框选一块屏幕区域录制。", select: opt => Select(ModeOptions, opt))
    };

    private List<RecorderOption> BuildResolutions(int w, int h)
    {
        var list = new List<RecorderOption>
        {
            new("source", $"原始 {w}×{h}", "按屏幕/框选当前分辨率录制，最清晰。", width: w, height: h,
                select: opt => Select(Resolutions, opt))
        };

        if (w >= 1920)
            list.Add(new("fhd", "1920×1080", "全高清，画面与体积平衡。", width: 1920, height: 1080,
                select: opt => Select(Resolutions, opt)));
        if (w >= 1280)
            list.Add(new("hd", "1280×720", "720p，体积更小、占用更低。", width: 1280, height: 720,
                select: opt => Select(Resolutions, opt)));

        return list;
    }

    private List<RecorderOption> BuildAspectRatios(int w, int h)
    {
        var (aw, ah) = Reduce(w, h);
        var list = new List<RecorderOption>
        {
            new("source", $"原始 {aw}:{ah}", "按屏幕/框选当前比例录制，不强制画幅。",
                arWidth: aw, arHeight: ah,
                select: opt => Select(AspectRatios, opt))
        };
        list.Add(new("16:9", "16:9", "横屏宽画幅，主流视频平台通用。", arWidth: 16, arHeight: 9,
            select: opt => Select(AspectRatios, opt)));
        list.Add(new("16:10", "16:10", "略窄的横屏比例，接近多数笔记本原生屏。", arWidth: 16, arHeight: 10,
            select: opt => Select(AspectRatios, opt)));
        list.Add(new("4:3", "4:3", "传统方画幅，画面偏紧凑。", arWidth: 4, arHeight: 3,
            select: opt => Select(AspectRatios, opt)));
        list.Add(new("1:1", "1:1", "方形画幅，适合社交媒体配图与短片。", arWidth: 1, arHeight: 1,
            select: opt => Select(AspectRatios, opt)));
        list.Add(new("9:16", "9:16", "竖屏画幅，适合手机全屏观看。", arWidth: 9, arHeight: 16,
            select: opt => Select(AspectRatios, opt)));
        return list;
    }

    private static (int Width, int Height) Reduce(int w, int h)
    {
        if (w <= 0 || h <= 0) return (16, 9);
        var g = Gcd(w, h);
        return (w / g, h / g);
    }

    private static int Gcd(int a, int b)
    {
        while (b != 0) { var t = a % b; a = b; b = t; }
        return a;
    }

    private List<RecorderOption> BuildFps(int refresh)
    {
        var list = new List<RecorderOption>
        {
            new("24", "24 fps", "电影感，占用较低。", numeric: 24, select: opt => Select(FpsOptions, opt)),
            new("30", "30 fps", "日常录制推荐，流畅与占用平衡。", numeric: 30, select: opt => Select(FpsOptions, opt))
        };

        // 低刷屏（≤60 Hz）给不出有意义的高帧率，只保留 24/30；高刷屏才提供 60 fps。
        if (refresh > 60)
            list.Add(new("60", "60 fps", "高帧率，适合游戏/快速操作画面。", numeric: 60, select: opt => Select(FpsOptions, opt)));

        return list;
    }

    private List<RecorderOption> BuildQualities() => new()
    {
        new("high", "高画质", "画面最清晰，文件体积较大，适合留存演示素材。",
            encoderChain: new[] { "h264_nvenc", "h264_amf", "h264_mf" }, bitrateKbps: 12000, nvencPreset: "p6",
            select: opt => Select(Qualities, opt)),
        new("balanced", "标准画质", "清晰度与体积平衡，日常录制推荐。",
            encoderChain: new[] { "h264_nvenc", "h264_amf", "h264_mf" }, bitrateKbps: 6000, nvencPreset: "p5",
            select: opt => Select(Qualities, opt)),
        new("low", "流畅省电", "降低资源占用，适合长时间后台录制。",
            encoderChain: new[] { "h264_nvenc", "h264_mf" }, bitrateKbps: 4000, nvencPreset: "p4",
            select: opt => Select(Qualities, opt))
    };

    private List<RecorderOption> BuildCodecs() => new()
    {
        new("h264", "H.264", "兼容性最好，主流播放器与上传平台通用；优先显卡/核显硬编，不可用时回退系统编码。",
            encoderChain: new[] { "h264_nvenc", "h264_amf", "h264_mf" },
            select: opt => Select(Codecs, opt), subtitle: "通用兼容"),
        new("hevc", "H.265", "同等画质文件更小，编码占用略高；部分旧设备与平台兼容性一般，本机不支持时自动改用 H.264。",
            encoderChain: new[] { "hevc_nvenc", "hevc_amf", "hevc_mf" },
            select: opt => Select(Codecs, opt), subtitle: "更小体积"),
        new("av1", "AV1", "同等画质体积更小，压缩率高；需要较新显卡硬编支持，本机不支持时自动回退 H.264。",
            encoderChain: new[] { "av1_nvenc", "av1_amf" },
            select: opt => Select(Codecs, opt), subtitle: "高压缩率")
    };

    private List<RecorderOption> BuildAudioModes() => new()
    {
        new("mute", "静音", "仅录制画面，不收录任何声音。", select: opt => Select(AudioModes, opt)),
        new("mic", "仅麦克风", "收录麦克风人声，不录系统播放声。", select: opt => Select(AudioModes, opt)),
        new("system", "仅系统声", "收录电脑播放的声音，不录麦克风。", select: opt => Select(AudioModes, opt)),
        new("systemmic", "系统声 + 麦克风", "同时收录系统声音与麦克风，自动混音。", select: opt => Select(AudioModes, opt))
    };

    private List<RecorderOption> BuildDisplays()
    {
        var list = new List<RecorderOption>();
        try
        {
            IScreenCaptureService? svc = null;
            if (WGCScreenCaptureService.IsSupported()) svc = new WGCScreenCaptureService();
            else if (DX11ScreenCaptureService.IsSupported()) svc = new DX11ScreenCaptureService();
            if (svc is null) return list;

            try
            {
                foreach (var card in svc.GetGraphicsCards())
                {
                    foreach (var d in svc.GetDisplays(card))
                    {
                        var id = d.Id?.ToString() ?? "";
                        var name = string.IsNullOrWhiteSpace(d.FriendlyName) ? "显示器" : d.FriendlyName.Trim();
                        var label = $"{name}  {d.Width}×{d.Height}";
                        var desc = $"偏移 ({d.X},{d.Y})";
                        list.Add(new RecorderOption(id, label, desc,
                            select: opt => Select(DisplayOptions, opt)));
                    }
                }
            }
            finally { (svc as IDisposable)?.Dispose(); }
        }
        catch
        {
            // 枚举显示器失败不阻塞主界面；录制后端会回落主屏。
        }

        if (list.Count == 0)
            list.Add(new RecorderOption("", $"主显示器  {ScreenWidth}×{ScreenHeight}", "回落主屏",
                select: opt => Select(DisplayOptions, opt)));
        return list;
    }

    private void PickRegion()
    {
        var owner = System.Windows.Application.Current?.MainWindow;
        var picker = new RegionPickerWindow((x, y, w, h) =>
        {
            _regionX = x;
            _regionY = y;
            _regionW = w;
            _regionH = h;
            AppSettings.Current.RecorderRegionX = x;
            AppSettings.Current.RecorderRegionY = y;
            AppSettings.Current.RecorderRegionW = w;
            AppSettings.Current.RecorderRegionH = h;
            AppSettings.Current.Save();
            RefreshRegionText();
        });

        if (owner is not null) picker.Owner = owner;
        picker.ShowDialog();
    }

    private void BrowseDir()
    {
        var owner = System.Windows.Application.Current?.MainWindow;
        var ownerHandle = owner is null
            ? IntPtr.Zero
            : new System.Windows.Interop.WindowInteropHelper(owner).Handle;

        var picked = FolderPicker.Show("选择录屏文件保存目录", ownerHandle);
        if (!string.IsNullOrWhiteSpace(picked))
        {
            _outputDir = picked;
            AppSettings.Current.RecorderOutputDir = picked;
            AppSettings.Current.Save();
            OnPropertyChanged(nameof(OutputDirText));
        }
    }

    private void RefreshRegionText()
    {
        RegionText = HasRegion
            ? $"{_regionX}, {_regionY} · {_regionW}×{_regionH}"
            : "尚未框选区域";
        OnPropertyChanged(nameof(HasRegion));
        OnPropertyChanged(nameof(IsRegionMode));
    }

    private async Task StartAsync()
    {
        if (IsRecording) return;

        EnsureBuilt();
        PruneLegacyTempDirs();

        var ffmpeg = ResolveFfmpeg();
        if (!File.Exists(ffmpeg))
        {
            StatusText = "未找到内置编码器（ffmpeg.exe），请重新安装本程序。";
            StatusKind = "error";
            return;
        }

        if (IsRegionMode && !HasRegion)
        {
            StatusText = "区域模式下请先点击「框选区域」划定录制范围。";
            StatusKind = "warn";
            return;
        }

        var outputDir = ResolveOutputDir();
        if (!TryProbeWritable(outputDir, out var freeBytes))
        {
            StatusText = "保存目录不可写，请更换目录或检查磁盘权限。";
            StatusKind = "error";
            return;
        }
        if (freeBytes < MinFreeBytes)
        {
            StatusText = $"磁盘空间不足（剩余 {freeBytes / 1048576} MB），请更换目录或清理磁盘。";
            StatusKind = "error";
            return;
        }

        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
        _outputPath = UniqueOutputPath(outputDir, stamp);

        // 录制期音频单独采集成 WAV；DXGI 管线在同一 ffmpeg 进程内封装，旧管线落到临时视频再合并。
        _tempDir = Path.Combine(Path.GetTempPath(), "GConsole_rec_" + stamp);
        Directory.CreateDirectory(_tempDir);
        _videoTemp = Path.Combine(_tempDir, "video.mp4");
        _systemWav = Path.Combine(_tempDir, "system.wav");
        _micWav = Path.Combine(_tempDir, "mic.wav");
        _audioNotes.Clear();

        var codec = SelectedCodec;
        var quality = SelectedQuality;
        var resolution = SelectedResolution;
        var fps = SelectedFps.Numeric;

        // 所选格式的编码器链；H.265 / AV1 硬编全不可用时，追加 H.264 硬编链兜底
        var chain = codec.EncoderChain.ToList();
        if (codec.Key is "hevc" or "av1")
            chain.AddRange(new[] { "h264_nvenc", "h264_amf", "h264_mf" });

        _captureW = IsRegionMode ? _regionW : ScreenWidth;
        _captureH = IsRegionMode ? _regionH : ScreenHeight;

        // 路线丙：整套采集/obs/音频隔离到独立子进程；失败再回退进程内 obs / 外部 ffmpeg 管线。
        if (await StartRecChild())
            return;

        // 优先实时单进程管线（DXGI 采集 + 编码线程 + 音频管道，同一 ffmpeg 封装）；
        // 初始化失败时回退旧 gdigrab 进程两段式管线。
        if (StartRealTime(ffmpeg, chain, quality, fps))
            return;

        await FallbackStartGdigrab(ffmpeg, chain, resolution, fps, quality);
    }

    /// <summary>
    /// 路线丙：整套采集/obs/音频管线隔离到独立子进程（--rec-child）。主进程不持有 obs 内核与会话，
    /// 绕开主进程复杂托管环境导致的环回几秒后断流。拉起并稳定出片返回 true；失败回退旧管线。
    /// </summary>
    private async Task<bool> StartRecChild()
    {
        try
        {
            var stopName = $"Local\\DellG15RecChild_{Environment.ProcessId}_{Guid.NewGuid():N}";
            _recStopEvent = new EventWaitHandle(false, EventResetMode.ManualReset, stopName);

            var psi = new ProcessStartInfo
            {
                FileName = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "DellG15Console.exe"),
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("--rec-child");
            psi.ArgumentList.Add(_outputPath ?? "");
            psi.ArgumentList.Add("3600"); // 兜底超时；正常由主进程置停止事件手动收尾
            psi.ArgumentList.Add(IsSystemIncluded ? "1" : "0");
            psi.ArgumentList.Add(IsMicIncluded ? "1" : "0");
            psi.ArgumentList.Add(EffectiveSystemVol.ToString());
            psi.ArgumentList.Add(EffectiveMicVol.ToString());
            psi.ArgumentList.Add(SelectedFps.Numeric.ToString());
            psi.ArgumentList.Add(_captureW.ToString());
            psi.ArgumentList.Add(_captureH.ToString());
            psi.ArgumentList.Add(stopName);
            psi.ArgumentList.Add(ResolveObsVideoEncoder());
            psi.ArgumentList.Add(_regionX.ToString());
            psi.ArgumentList.Add(_regionY.ToString());
            psi.ArgumentList.Add(IsRegionMode ? "1" : "0");
            var (outW, outH) = ResolveOutputSize(SelectedResolution, SelectedAspect);
            psi.ArgumentList.Add(outW.ToString());
            psi.ArgumentList.Add(outH.ToString());
            psi.ArgumentList.Add(SelectedQuality.BitrateKbps.ToString());
            psi.ArgumentList.Add(SelectedDisplay?.Key ?? "");
            psi.ArgumentList.Add(IsCaptureCursor ? "1" : "0");
            psi.ArgumentList.Add(SelectedSystemDeviceId);
            psi.ArgumentList.Add(SelectedMicDeviceId);

            LogWriter.Append("audio-debug.log",
                $"[{DateTime.Now:HH:mm:ss}] [rec-child] 拉起子进程: {string.Join(" ", psi.ArgumentList)}\n");

            _recChild = Process.Start(psi);
            if (_recChild is null)
            {
                CleanupRecChild();
                return false;
            }

            StatusText = "正在启动录制…";
            StatusKind = "warn";

            // 等待子进程 obs 初始化并稳定出片；期间退出即视为失败，回退旧管线。
            // 用 Task.Delay 分时让出 UI 消息泵，避免 Thread.Sleep 冻结界面。
            // 输出文件已落盘并有内容（编码器/封装已真正出片）即提前进入录制，
            // 不必死等满 2.5s；连续两次采样确认，避免刚建的空 header 误判。
            int fileOkTicks = 0;
            for (int i = 0; i < 25; i++)
            {
                await Task.Delay(100).ConfigureAwait(true);
                if (_recChild.HasExited)
                {
                    LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] [rec-child] 子进程过早退出 code={_recChild.ExitCode}\n");
                    CleanupRecChild();
                    return false;
                }

                bool fileReady = false;
                try
                {
                    if (File.Exists(_outputPath) && new FileInfo(_outputPath).Length > 0)
                        fileReady = true;
                }
                catch { fileReady = false; }

                if (fileReady)
                {
                    if (++fileOkTicks >= 2) break;
                }
                else
                {
                    fileOkTicks = 0;
                }
            }

            _activeEncoder = EncoderDisplayName(ResolveObsVideoEncoder().Split(',')[0]);
            IsRecording = true;
            _meter.Stop();
            _elapsed.Restart();
            _tick.Start();
            RefreshRecordingStats();
            StatusText = $"录制中 · 编码 {_activeEncoder} · 隔离子进程";
            StatusKind = "ok";
            return true;
        }
        catch (Exception ex)
        {
            LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] [rec-child] 拉起失败: {ex}\n");
            CleanupRecChild();
            return false;
        }
    }

    private void CleanupRecChild()
    {
        try { _recChild?.Dispose(); } catch { }
        _recChild = null;
        try { _recStopEvent?.Dispose(); } catch { }
        _recStopEvent = null;
    }

    /// <summary>
    /// 等待子进程优雅收尾 obs 内核与封装；超时强杀兜底。后台线程调用，不阻塞 UI。
    /// </summary>
    private void WaitRecChildExit()
    {
        var child = _recChild;
        if (child is null) return;
        try
        {
            if (!child.WaitForExit(8000))
            {
                try { child.Kill(); } catch { }
                child.WaitForExit(3000);
            }
        }
        catch (Exception ex)
        {
            LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] [rec-child] 停止收尾异常: {ex}\n");
        }
        LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] [rec-child] 子进程已退出 code={SafeExitCode(child)}\n");
    }

    /// <summary>路线丙收尾后校验成片是否真实落盘，给出“已保存 / 未生成”反馈，并清理空临时目录。</summary>
    private void ReportRecChildResult()
    {
        CleanupTemp();
        RefreshRecordingStats();
        var size = File.Exists(_outputPath) ? new FileInfo(_outputPath).Length : 0;
        if (size > 0)
        {
            StatusText = "已保存：" + Path.GetFileName(_outputPath);
            StatusKind = "ok";
        }
        else
        {
            StatusText = "录制文件未生成，可能被系统编码器拦截。";
            StatusKind = "warn";
        }
    }

    private static string SafeExitCode(Process? p)
    {
        try { return p is not null && p.HasExited ? p.ExitCode.ToString() : "running"; }
        catch { return "unknown"; }
    }

    /// <summary>
    /// 实时单进程管线：DXGI 采集器 + 音频混音管道，按编码器链拉起 ffmpeg（stdin 视频 + 管道音频），
    /// 独立编码线程从帧队列取帧写入标准输入。成功进入录制状态返回 true。
    /// </summary>
    private bool StartRealTime(string ffmpeg, List<string> chain, RecorderOption quality, int fps)
    {
        LogWriter.Append("audio-debug.log",
            $"[{DateTime.Now:HH:mm:ss}] 实时管线进入: 模式={SelectedMode.Key} 分辨率={SelectedResolution.Key} 比例={SelectedAspect.Key} 帧率={fps} 编码={SelectedCodec.Key} 音频={SelectedAudioMode.Key} 捕获={_captureW}x{_captureH}\n");


        var capture = new ScreenCaptureBackend(_regionX, _regionY, _captureW, _captureH, !IsRegionMode);
        if (!capture.Start())
        {
            LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] 抓屏启动失败: {capture.Error}\n");
            capture.Dispose();
            return false;
        }

        // 等待首帧探测真实桌面尺寸，确保编码进程 video_size 与帧字节一致
        var waitSw = Stopwatch.StartNew();
        while (capture.DesktopWidth == 0 && waitSw.ElapsedMilliseconds < 600) Thread.Sleep(30);
        if (!IsRegionMode)
        {
            if (capture.DesktopWidth > 0) _captureW = capture.DesktopWidth;
            if (capture.DesktopHeight > 0) _captureH = capture.DesktopHeight;
        }
        LogWriter.Append("audio-debug.log",
            $"[{DateTime.Now:HH:mm:ss}] 采集器就绪: 后端={capture.AdapterName} 桌面={capture.DesktopWidth}x{capture.DesktopHeight} 编码输入尺寸={_captureW}x{_captureH}\n");

        // 优先 libobs 进程内后端（路线甲）；初始化/启动失败再回退外部 ffmpeg 实时管线。
        if (TryStartObsRecorder(capture, fps, out var obsError))
        {
            _capture = capture;
            _useDxgi = true;
            var activeId = !string.IsNullOrEmpty(_obs?.VideoEncoderId)
                ? _obs.VideoEncoderId
                : ResolveObsVideoEncoder().Split(',')[0];
            _activeEncoder = EncoderDisplayName(activeId);
            System.Threading.Interlocked.Exchange(ref _framesWritten, 0);
            System.Threading.Interlocked.Exchange(ref _bytesWritten, 0);
            _encoding = true;
            _encodeThread = new Thread(() => EncodeLoop(capture, fps)) { IsBackground = true, Name = "RecorderEncode" };
            _encodeThread.Start();

            IsRecording = true;
            _elapsed.Restart();
            _tick.Start();
            RefreshRecordingStats();
            StatusText = $"录制中 · 编码 {_activeEncoder} · libobs";
            StatusKind = "ok";
            return true;
        }
        LogWriter.Append("audio-debug.log",
            $"[{DateTime.Now:HH:mm:ss}] libobs 后端不可用，回退 ffmpeg: {obsError}\n");

        // 音频混音管道（静音模式不起）；无可用设备时降级为仅画面
        RecorderAudioMixer? mixer = null;
        _hasAudioInPipeline = false;
        if (!IsAudioMuted)
        {
            mixer = new RecorderAudioMixer(AudioPipeName, IsSystemIncluded, IsMicIncluded, EffectiveSystemVol, EffectiveMicVol, AudioDelayMs);
            if (mixer.Start())
            {
                _hasAudioInPipeline = mixer.SystemStarted || mixer.MicStarted;
                LogWriter.Append("audio-debug.log",
                    $"[{DateTime.Now:HH:mm:ss}] 音频管道就绪: 系统={mixer.SystemStarted} 麦克={mixer.MicStarted} 起始ticks={mixer.StartTicks}\n");
            }
            else
            {
                LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] 音频管道启动失败: {mixer.Error}\n");
                mixer.Dispose();
                mixer = null;
            }
        }

        string? lastError = null;
        foreach (var encoder in chain)
        {
            var process = TryStartRealtimeProcess(ffmpeg, encoder, quality, fps, _hasAudioInPipeline, out var error);
            if (process is null)
            {
                lastError = error;
                LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] 编码器 {encoder} 进程未能启动: {error}\n");
                continue;
            }

            Thread.Sleep(300);
            if (process.HasExited)
            {
                lastError = ReadExitError(process);
                LogWriter.Append("audio-debug.log",
                    $"[{DateTime.Now:HH:mm:ss}] 编码器 {encoder} 启动后退出: {lastError}\n{TailStderr()}\n");
                try { process.Dispose(); } catch { }
                continue;
            }

            _capture = capture;
            _mixer = mixer;
            _process = process;
            _useDxgi = true;
            _activeEncoder = EncoderDisplayName(encoder);

            System.Threading.Interlocked.Exchange(ref _framesWritten, 0);
            System.Threading.Interlocked.Exchange(ref _bytesWritten, 0);
            _diagLastWriteError = "";

            // 启动编码线程：从采集队列取帧写 ffmpeg stdin
            _encoding = true;
            _encodeThread = new Thread(() => EncodeLoop(capture, fps)) { IsBackground = true, Name = "RecorderEncode" };
            _encodeThread.Start();

            IsRecording = true;
            _elapsed.Restart();
            _tick.Start();
            RefreshRecordingStats();

            var audioTag = _hasAudioInPipeline ? AudioSummary() : "静音";
            StatusText = $"录制中 · 编码 {_activeEncoder} · {audioTag}";
            StatusKind = "ok";
            return true;
        }

        // 编码器全失败：收尾采集与音频
        try { capture.Dispose(); } catch { }
        try { mixer?.Dispose(); } catch { }
        CleanupTemp();
        StatusText = "硬件编码器启动失败：" + (lastError ?? "本机未检测到可用硬件编码器（NVENC/AMF/MF），已不使用软件编码。");
        StatusKind = "error";
        return false;
    }

    /// <summary>
    /// 拉起实时 ffmpeg：输入 0 为 stdin rawvideo(BGRA)，输入 1 为命名管道 f32le PCM；
    /// 同一进程直接封装最终 MP4，音视频共用一条时间轴。
    /// </summary>
    private Process? TryStartRealtimeProcess(string ffmpeg, string encoder, RecorderOption quality, int fps, bool hasAudio, out string error)
    {
        error = "";
        try
        {
            var args = new List<string>
            {
                "-y", "-hide_banner",
                "-thread_queue_size", "1024",
                "-f", "rawvideo",
                "-pix_fmt", "bgra",
                "-video_size", $"{_captureW}x{_captureH}",
                "-framerate", fps.ToString(),
                "-i", "-",
            };

            if (hasAudio)
            {
                var pipePath = "\\\\.\\pipe\\" + AudioPipeName;
                args.AddRange(new[] { "-thread_queue_size", "1024", "-f", "f32le", "-ar", "48000", "-ac", "2", "-i", pipePath });
            }

            // 视频缩放 / 比例 / 补黑边（沿用现有口径）
            var (outW, outH) = ResolveOutputSize(SelectedResolution, SelectedAspect);
            bool sourceLike = SelectedResolution.Key == "source" && SelectedAspect.Key == "source";
            bool passthrough = sourceLike && outW == _captureW && outH == _captureH;
            if (!passthrough)
            {
                string scale;
                if (IsRegionMode && sourceLike)
                    scale = $"scale={outW}:{outH}";
                else
                    scale = $"scale={outW}:{outH}:force_original_aspect_ratio=decrease," +
                            $"pad={outW}:{outH}:(ow-iw)/2:(oh-ih)/2";
                args.AddRange(new[] { "-vf", scale });
            }

            args.AddRange(new[] { "-map", "0:v" });
            if (hasAudio) args.AddRange(new[] { "-map", "1:a" });

            var encArgs = new List<string>
            {
                "-c:v", encoder,
                "-b:v", $"{quality.BitrateKbps}k",
            };
            if (encoder == "h264_nvenc")
                encArgs.AddRange(new[] { "-preset", quality.NvencPreset });
            encArgs.AddRange(new[]
            {
                "-pix_fmt", "yuv420p",
                "-r", fps.ToString(),
                "-color_range", "tv",
                "-colorspace", "bt709",
                "-color_primaries", "bt709",
                "-color_trc", "bt709",
            });
            args.AddRange(encArgs);

            if (hasAudio)
                args.AddRange(new[] { "-c:a", "libfdk_aac", "-b:a", "192k", "-ar", "48000", "-ac", "2" });

            args.AddRange(new[] { "-shortest", "-movflags", "+faststart", "\"" + _outputPath + "\"" });

            var argumentLine = string.Join(" ", args);
            lock (_diagStderr) { _diagStderr.Clear(); }
            LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] ffmpeg 命令: {argumentLine}\n");

            var psi = new ProcessStartInfo
            {
                FileName = ffmpeg,
                WorkingDirectory = Path.GetDirectoryName(ffmpeg) ?? Path.GetDirectoryName(Environment.ProcessPath)!,
                Arguments = argumentLine,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardError = true,
                StandardErrorEncoding = System.Text.Encoding.UTF8
            };

            var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            process.ErrorDataReceived += (_, ev) =>
            {
                if (ev.Data is null) return;
                var m = System.Text.RegularExpressions.Regex.Match(ev.Data, @"frame=\s*(\d+)");
                if (m.Success && int.TryParse(m.Groups[1].Value, out var n) && n > 0)
                    _videoWarm = true;
                lock (_diagStderr)
                {
                    _diagStderr.AppendLine(ev.Data);
                    if (_diagStderr.Length > 4000)
                        _diagStderr.Remove(0, _diagStderr.Length - 4000);
                }
            };
            process.Start();
            _encoderStdin = process.StandardInput.BaseStream;
            process.BeginErrorReadLine();
            _videoStartTicks = Stopwatch.GetTimestamp();
            return process;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    /// <summary>
    /// 按所选格式映射 libobs 视频编码器 id，逗号分隔为候选回退顺序，交给
    /// <see cref="ObsRecorderService.Initialize"/> 逐个 create，首个可用即生效。
    /// 仅保留硬件编码器（NVENC/AMF/QSV），已移除全部软件编码（x264 / SVT-AV1 / AOM-AV1）；
    /// 无可用硬编设备时录制直接失败并提示，不回落软编。
    /// 随附 obs-ffmpeg 插件只注册了 h264/hevc 的 NVENC id，未注册 AV1 NVENC；
    /// AV1 在 obs 层留空，由外部 ffmpeg 管线的 av1_nvenc/av1_amf 硬编承接。
    /// </summary>
    private string ResolveObsVideoEncoder() => SelectedCodec.Key switch
    {
        "h264" => "ffmpeg_nvenc",
        "hevc" => "ffmpeg_hevc_nvenc",
        "av1" => "",
        _ => "ffmpeg_nvenc",
    };

    /// <summary>定位 libobs bundle 根目录；兼容开发平铺（tools\obs）与便携两级层级（exe 在 bin\64bit）。</summary>
    private static string? ResolveObsBundleRoot()
    {
        var baseDir = AppContext.BaseDirectory;

        // 候选 1：开发 build / 旧平铺，bundle 在 BaseDirectory\tools\obs 下
        var dev = Path.Combine(baseDir, "tools", "obs");
        if (File.Exists(Path.Combine(dev, "bin", "64bit", "obs.dll")))
            return dev;

        // 候选 2：便携两级层级，exe 位于 <root>\bin\64bit，bundle 铺在 <root>（data 两级基准）
        var root = Path.GetFullPath(Path.Combine(baseDir, "..", ".."));
        if (File.Exists(Path.Combine(root, "data", "libobs", "default.effect")))
            return root;

        return null;
    }

    /// <summary>初始化并启动 libobs 录制后端；失败释放并返回 false。</summary>
    private bool TryStartObsRecorder(IScreenCaptureBackend capture, int fps, out string error)
    {
        error = "";
        var bundleRoot = ResolveObsBundleRoot();
        LogWriter.Append("audio-debug.log",
            $"[{DateTime.Now:HH:mm:ss}] obs 探测: bundleRoot={bundleRoot ?? "(null)"} baseDir={AppContext.BaseDirectory}\n");
        if (bundleRoot == null)
        {
            error = "libobs bundle 缺失（未找到 bin/64bit/obs.dll 或 data/libobs/default.effect）";
            return false;
        }

        var encoderId = ResolveObsVideoEncoder();
        LogWriter.Append("audio-debug.log",
            $"[{DateTime.Now:HH:mm:ss}] obs 初始化: encoder={encoderId} {_captureW}x{_captureH}@{fps}\n");
        _obs = new ObsRecorderService();
        // 原生 WASAPI 源由 obs 内核采集线程驱动，经全局音频总线送入音频编码器（与 OBS/必剪同源）。
        if (!_obs.Initialize(bundleRoot, (uint)fps, (uint)_captureW, (uint)_captureH, encoderId,
                SelectedQuality.BitrateKbps, 192, IsSystemIncluded, IsMicIncluded, EffectiveSystemVol, EffectiveMicVol,
                SelectedSystemDeviceId, SelectedMicDeviceId, out error))
        {
            LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] obs Initialize 失败: {error}\n");
            _obs.Dispose();
            _obs = null;
            return false;
        }

        if (!_obs.Start(_outputPath))
        {
            error = _obs.LastError ?? "obs 输出启动失败";
            LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] obs Start 失败: {error}\n");
            _obs.Dispose();
            _obs = null;
            return false;
        }
        LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] obs 输出已启动: {_outputPath}\n");

        // 原生 WASAPI 源已在 obs 内核内采集混音，不再拉起独立子进程回送 PCM。
        _hasAudioInPipeline = !IsAudioMuted && (IsSystemIncluded || IsMicIncluded);
        LogWriter.Append("audio-debug.log",
            $"[{DateTime.Now:HH:mm:ss}] obs 原生音频: system={IsSystemIncluded} mic={IsMicIncluded} muted={IsAudioMuted}\n");

        _useObs = true;
        return true;
    }

    private void PushObsFrame(CapturedFrame frame)
    {
        try
        {
            _obs!.PushFrame(frame.Bgra, frame.Width, frame.Height, frame.Ticks);
            System.Threading.Interlocked.Increment(ref _framesWritten);
            System.Threading.Interlocked.Add(ref _bytesWritten, frame.Bgra.Length);
        }
        catch (Exception ex)
        {
            _diagLastWriteError = ex.Message;
        }
    }

    /// <summary>编码线程：从采集队列取帧按目标帧率写入 ffmpeg stdin；队列空时重复上一帧保持恒定帧率。</summary>
    private void EncodeLoop(IScreenCaptureBackend capture, int fps)
    {
        var intervalTicks = Stopwatch.Frequency / fps;
        long nextTick = Stopwatch.GetTimestamp();
        CapturedFrame? last = null;

        while (_encoding)
        {
            if (capture.TryDequeue(2, out var frame) && frame is not null)
            {
                last = frame;
                if (_useObs && _obs != null) PushObsFrame(frame); else WriteFrame(frame);
            }
            else if (last is not null)
            {
                if (_useObs && _obs != null) PushObsFrame(last); else WriteFrame(last);
            }

            nextTick += intervalTicks;
            var now = Stopwatch.GetTimestamp();
            var wait = nextTick - now;
            if (wait > 0)
                Thread.Sleep((int)Math.Ceiling(wait * 1000.0 / Stopwatch.Frequency));
            else
                nextTick = now; // 落后于节奏则重置基准，避免集中追赶爆发
        }
    }

    private void WriteFrame(CapturedFrame frame)
    {
        try
        {
            var stdin = _encoderStdin;
            if (stdin is null) return;
            stdin.Write(frame.Bgra, 0, frame.Bgra.Length);
            stdin.Flush();
            System.Threading.Interlocked.Increment(ref _framesWritten);
            System.Threading.Interlocked.Add(ref _bytesWritten, frame.Bgra.Length);
        }
        catch (Exception ex)
        {
            _diagLastWriteError = ex.Message;
        }
    }

    private string TailStderr()
    {
        lock (_diagStderr)
        {
            return _diagStderr.Length == 0 ? "(无 stderr 输出)" : _diagStderr.ToString();
        }
    }

    /// <summary>旧 gdigrab 进程管线（DXGI 不可用时的回退）：抓屏写临时视频，停止后合并音频。</summary>
    private async Task FallbackStartGdigrab(string ffmpeg, List<string> chain, RecorderOption resolution, int fps, RecorderOption quality)
    {
        string? lastError = null;

        foreach (var encoder in chain)
        {
            _videoWarm = false;
            _videoStartTicks = 0;
            _videoFirstFrameTicks = 0;
            var process = TryStart(ffmpeg, encoder, resolution, fps, quality, _videoTemp, out var error);
            if (process is null)
            {
                lastError = error;
                continue;
            }

            await Task.Delay(400).ConfigureAwait(true);
            if (process.HasExited)
            {
                lastError = ReadExitError(process);
                try { process.Dispose(); } catch { }
                continue;
            }

            await WaitVideoWarm(process, TimeSpan.FromMilliseconds(300)).ConfigureAwait(true);
            if (process.HasExited)
            {
                lastError = ReadExitError(process);
                try { process.Dispose(); } catch { }
                continue;
            }

            _systemStartTicks = 0;
            _micStartTicks = 0;
            _systemFirstSampleTicks = 0;
            _micFirstSampleTicks = 0;
            StartAudioCaptures();

            _process = process;
            _useDxgi = false;
            _activeEncoder = EncoderDisplayName(encoder);
            IsRecording = true;
            _elapsed.Restart();
            _tick.Start();
            RefreshRecordingStats();

            var audioTag = IsAudioMuted ? "静音" : AudioSummary();
            StatusText = $"录制中 · 编码 {_activeEncoder} · {audioTag}";
            StatusKind = "ok";
            return;
        }

        StopAudioCaptures();
        CleanupTemp();
        StatusText = "硬件编码器启动失败：" + (lastError ?? "本机未检测到可用硬件编码器（NVENC/AMF/MF），已不使用软件编码。");
        StatusKind = "error";
    }

    /// <summary>等待视频进程已产出首帧（stderr 出现 frame=&gt;0），超时兜底返回。</summary>
    private async Task WaitVideoWarm(Process process, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (!_videoWarm && !process.HasExited && sw.Elapsed < timeout)
            await Task.Delay(40).ConfigureAwait(true);
    }

    /// <summary>按所选音频模式启动系统声 / 麦克风采集；任一路失败则降级并记录说明。</summary>
    private void StartAudioCaptures()
    {
        _systemHadAudio = false;
        _micHadAudio = false;
        if (IsAudioMuted) return;

        if (IsSystemIncluded)
        {
            _systemCapture = new AudioCaptureService(_systemWav);
            if (!_systemCapture.Start("loopback", SelectedSystemDeviceId))
            {
                _audioNotes.Add("系统声音不可用");
                LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] 系统声采集启动失败: {_systemCapture.Error}\n");
                try { _systemCapture.Dispose(); } catch { }
                _systemCapture = null;
            }
            else
            {
                LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] 系统声采集已启动: {_systemCapture.Format}\n");
            }
        }

        if (IsMicIncluded)
        {
            _micCapture = new AudioCaptureService(_micWav);
            if (!_micCapture.Start("mic", SelectedMicDeviceId))
            {
                _audioNotes.Add("麦克风不可用");
                LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] 麦克风采集启动失败: {_micCapture.Error}\n");
                try { _micCapture.Dispose(); } catch { }
                _micCapture = null;
            }
            else
            {
                LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] 麦克风采集已启动: {_micCapture.Format}\n");
            }
        }
    }

    private void StopAudioCaptures()
    {
        try
        {
            if (_systemCapture is not null)
            {
                _systemHadAudio = _systemCapture.BytesRecorded > 0;
                _systemStartTicks = _systemCapture.StartTicks;
                _systemFirstSampleTicks = _systemCapture.FirstSampleTicks;
                LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] 系统声停止: 采集字节={_systemCapture.BytesRecorded}, WAV={WavSize(_systemWav)}\n");
            }
        }
        catch { }
        try { _systemCapture?.Stop(); } catch { }
        try { _systemCapture?.Dispose(); } catch { }
        _systemCapture = null;
        try
        {
            if (_micCapture is not null)
            {
                _micHadAudio = _micCapture.BytesRecorded > 0;
                _micStartTicks = _micCapture.StartTicks;
                _micFirstSampleTicks = _micCapture.FirstSampleTicks;
                LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] 麦克风停止: 采集字节={_micCapture.BytesRecorded}, WAV={WavSize(_micWav)}\n");
            }
        }
        catch { }
        try { _micCapture?.Stop(); } catch { }
        try { _micCapture?.Dispose(); } catch { }
        _micCapture = null;
    }

    private static long WavSize(string path) =>
        File.Exists(path) ? new FileInfo(path).Length : 0;

    /// <summary>当前音频通道的简短描述（用于状态条）。采集对象非空即表示该通道已启动；
    /// 启动缓冲期内 WAV 尚未写入足够字节，不能据此判为无音频。</summary>
    private string AudioSummary()
    {
        bool hasSystem, hasMic;
        if (_mixer is not null)
        {
            hasSystem = _mixer.SystemStarted;
            hasMic = _mixer.MicStarted;
        }
        else
        {
            hasSystem = _systemCapture is not null;
            hasMic = _micCapture is not null;
        }
        if (hasSystem && hasMic) return "系统声 + 麦克风";
        if (hasSystem) return "系统声";
        if (hasMic) return "麦克风";
        return "无可用音频";
    }

    private static bool WavReady(string path) =>
        File.Exists(path) && new FileInfo(path).Length > 44;

    /// <summary>
    /// 混流等待预算：视频流直接 copy、仅音频重编码并做 faststart 索引重排，
    /// 耗时随录像时长/文件体积增长。固定 15 秒会在长录像或慢速磁盘上误杀合并、
    /// 回退成无声画面，因此按录制时长放宽：30 秒起步、约 1 倍时长预算、10 分钟封顶。
    /// </summary>
    private int ResolveMergeTimeoutMs()
    {
        var recordedMs = _elapsed.ElapsedMilliseconds;
        var budget = 30_000 + recordedMs;
        return (int)Math.Clamp(budget, 30_000, 600_000);
    }

    /// <summary>
    /// 音频采集启动时刻相对视频进程启动时刻的墙钟延迟（毫秒）。两路时刻任一缺失时按 0 兜底；
    /// 结果钳制在 0~2000ms，避免异常时间戳把声音垫出过长静音。
    /// </summary>
    private static long AudioLeadMs(long videoStartTicks, long audioStartTicks)
    {
        if (videoStartTicks == 0 || audioStartTicks == 0) return 0;
        var ms = (long)Math.Round((audioStartTicks - videoStartTicks) * 1000.0 / Stopwatch.Frequency);
        return Math.Clamp(ms, 0, 2000);
    }

    private static string DefaultVideoDir() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "GConsole");

    private string ResolveOutputDir()
    {
        if (string.IsNullOrWhiteSpace(_outputDir))
        {
            var def = DefaultVideoDir();
            try { Directory.CreateDirectory(def); } catch { }
            return def;
        }
        try
        {
            Directory.CreateDirectory(_outputDir);
            return _outputDir;
        }
        catch
        {
            var def = DefaultVideoDir();
            try { Directory.CreateDirectory(def); } catch { }
            return def;
        }
    }

    /// <summary>输出目录预检：剩余可用空间低于该值（150 MB）视为不足。</summary>
    private const long MinFreeBytes = 150L * 1024 * 1024;

    /// <summary>探测目录可写（落一个探针文件再删），并读出所在盘剩余空间。</summary>
    private bool TryProbeWritable(string dir, out long freeBytes)
    {
        freeBytes = long.MaxValue;
        try
        {
            Directory.CreateDirectory(dir);
            var probe = Path.Combine(dir, $".__gconsole_write_{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            try
            {
                var root = Path.GetPathRoot(Path.GetFullPath(dir));
                if (!string.IsNullOrEmpty(root))
                    freeBytes = new DriveInfo(root).AvailableFreeSpace;
            }
            catch { freeBytes = long.MaxValue; }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>生成不与现有成片重名的输出路径（毫秒时间戳基础上追加序号）。</summary>
    private static string UniqueOutputPath(string dir, string stamp)
    {
        var basePath = Path.Combine(dir, $"GConsole_{stamp}.mp4");
        if (!File.Exists(basePath)) return basePath;
        for (int i = 1; i < 100; i++)
        {
            var candidate = Path.Combine(dir, $"GConsole_{stamp}_{i}.mp4");
            if (!File.Exists(candidate)) return candidate;
        }
        return basePath;
    }

    /// <summary>清理上次崩溃遗留、超过 24 小时的录屏临时目录，避免在临时目录堆积。</summary>
    private void PruneLegacyTempDirs()
    {
        try
        {
            var temp = Path.GetTempPath();
            foreach (var d in Directory.GetDirectories(temp, "GConsole_rec_*"))
            {
                try
                {
                    var age = DateTime.Now - Directory.GetCreationTime(d);
                    if (age.TotalHours > 24) Directory.Delete(d, recursive: true);
                }
                catch { /* 残留留待系统清理 */ }
            }
        }
        catch { }
    }

    /// <summary>在资源管理器中打开成片所在目录并选中文件；尚无成片则打开保存目录。</summary>
    private void OpenOutputFolder()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(_outputPath) && File.Exists(_outputPath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_outputPath}\"")
                {
                    UseShellExecute = true
                });
            }
            else
            {
                var dir = Directory.Exists(_outputDir) ? _outputDir : DefaultVideoDir();
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"")
                {
                    UseShellExecute = true
                });
            }
        }
        catch { }
    }

    private Process? TryStart(
        string ffmpeg,
        string encoder,
        RecorderOption resolution,
        int fps,
        RecorderOption quality,
        string output,
        out string error)
    {
        error = "";
        try
        {
            var args = new List<string>
            {
                "-y", "-hide_banner",
                "-f", "gdigrab",
            };

            // 采集范围：区域模式追加偏移与视频尺寸，全屏直接抓 desktop
            if (IsRegionMode)
            {
                args.AddRange(new[]
                {
                    "-offset_x", _regionX.ToString(),
                    "-offset_y", _regionY.ToString(),
                    "-video_size", $"{_regionW}x{_regionH}",
                });
            }

            args.AddRange(new[]
            {
                "-framerate", fps.ToString(),
                "-i", "desktop",
            });

            // 区域 + 原始分辨率档 + 原始比例：保留框选尺寸，不做缩放；其余情况按目标分辨率/比例缩放到画幅并补黑边
            var (outW, outH) = ResolveOutputSize(resolution, SelectedAspect);
            bool sourceLike = resolution.Key == "source" && SelectedAspect.Key == "source";
            // 原始区域尺寸本就是偶数时完全直通，零缩放开销；奇数尺寸仍需偶数化（yuv420p 要求宽高为偶数）
            bool passthrough = IsRegionMode && sourceLike
                && outW == _regionW && outH == _regionH;
            if (!passthrough)
            {
                string scale;
                if (IsRegionMode && sourceLike)
                {
                    // 仅把奇数宽高向下对齐到偶数，不补黑边、不改变画面比例
                    scale = $"scale={outW}:{outH}";
                }
                else
                {
                    scale =
                        $"scale={outW}:{outH}:force_original_aspect_ratio=decrease," +
                        $"pad={outW}:{outH}:(ow-iw)/2:(oh-ih)/2";
                }
                args.AddRange(new[] { "-vf", scale });
            }

            // preset 是编码器（输出）选项，必须紧跟编码器、置于输出文件之前；
            // 若插到 -i 之前会被 ffmpeg 当成输入解码选项而报错退出，导致硬编被误判不可用。
            var encArgs = new List<string>
            {
                "-c:v", encoder,
                "-b:v", $"{quality.BitrateKbps}k",
            };
            if (encoder == "h264_nvenc")
                encArgs.AddRange(new[] { "-preset", quality.NvencPreset });
            encArgs.AddRange(new[]
            {
                "-pix_fmt", "yuv420p",
                "-movflags", "+faststart",
                "-r", fps.ToString(),
            });
            args.AddRange(encArgs);
            args.Add("\"" + output + "\"");

            var psi = new ProcessStartInfo
            {
                FileName = ffmpeg,
                WorkingDirectory = Path.GetDirectoryName(ffmpeg) ?? Path.GetDirectoryName(Environment.ProcessPath)!,
                Arguments = string.Join(" ", args),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardError = true,
                StandardErrorEncoding = System.Text.Encoding.UTF8
            };

            var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            // 异步排空 stderr：不读会填满重定向管道、反过来阻塞编码器进程。
            // 识别首帧输出（frame=>0）作为视频预热就绪信号。
            process.ErrorDataReceived += (_, ev) =>
            {
                if (ev.Data is null) return;
                var m = System.Text.RegularExpressions.Regex.Match(ev.Data, @"frame=\s*(\d+)");
                if (m.Success && int.TryParse(m.Groups[1].Value, out var n) && n > 0)
                {
                    if (!_videoWarm)
                        _videoFirstFrameTicks = Stopwatch.GetTimestamp();
                    _videoWarm = true;
                }
            };
            process.Start();
            _videoStartTicks = Stopwatch.GetTimestamp();
            process.BeginErrorReadLine();
            return process;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    /// <summary>
    /// 停止命令入口：子进程收尾等待挪到后台线程，避免 WaitForExit 冻结 UI；其他兜底管线仍走同步 Stop。
    /// </summary>
    private async Task StopAsync()
    {
        if (_stopping) return;

        if (_recChild is not null)
        {
            _stopping = true;
            NotifyStopFlags();
            IsRecording = false;
            _tick.Stop();
            _elapsed.Stop();
            try { _recStopEvent?.Set(); } catch { }
            StatusText = "正在保存录制…";
            StatusKind = "warn";

            await Task.Run(WaitRecChildExit).ConfigureAwait(true);

            CleanupRecChild();
            ReportRecChildResult();
            _stopping = false;
            NotifyStopFlags();
            ResumeMeter();
            return;
        }

        Stop();
    }

    private void Stop()
    {
        // 路线丙：隔离子进程后端。置停止事件让子进程优雅收尾 obs/封装，超时再强杀兜底。
        if (_recChild is not null)
        {
            if (_stopping) return;
            _stopping = true;
            NotifyStopFlags();
            IsRecording = false;
            _tick.Stop();
            _elapsed.Stop();
            try { _recStopEvent?.Set(); } catch { }
            WaitRecChildExit();
            CleanupRecChild();
            ReportRecChildResult();
            _stopping = false;
            NotifyStopFlags();
            ResumeMeter();
            return;
        }

        // libobs 后端：无外部 ffmpeg 进程，独立释放采集 / 编码线程 / obs 实例。
        if (_useObs)
        {
            IsRecording = false;
            _tick.Stop();
            _elapsed.Stop();
            _encoding = false;
            try { _encodeThread?.Join(500); } catch { }
            _encodeThread = null;
            try { _capture?.Dispose(); } catch { }
            _capture = null;
            try { _obs?.Stop(); } catch { }
            try { _obs?.Dispose(); } catch { }
            _obs = null;
            _useObs = false;
            RefreshRecordingStats();
            return;
        }

        if (!IsRecording || _process is null) return;

        var process = _process;
        _process = null;
        IsRecording = false;
        _tick.Stop();
        _elapsed.Stop();

        if (_useDxgi)
        {
            // 1) 停采集线程（先读诊断再释放）
            var cap = _capture;
            int capFrames = cap?.FramesProduced ?? 0;
            int capEmpty = cap?.EmptyFrames ?? 0;
            var capError = cap?.Error ?? "";

            // 2) 停编码线程，排空队列后退出
            _encoding = false;
            try { _encodeThread?.Join(500); } catch { }
            _encodeThread = null;

            try { cap?.Dispose(); } catch { }
            _capture = null;

            // 3) 关闭标准输入（视频流 EOF）
            try { _encoderStdin?.Close(); } catch { }
            _encoderStdin = null;

            // 4) 停音频混音器并关闭命名管道（音频流 EOF）；先读采集量再释放
            long audioBytes = 0;
            long writerBytes = 0;
            long decodeFails = 0;
            long underrunFrames = 0;
            string rawPcm = "";
            string sysFmt = "", micFmt = "";
            if (_mixer is not null)
            {
                audioBytes = _mixer.SystemBytes + _mixer.MicBytes;
                writerBytes = _mixer.WriterBytes;
                decodeFails = _mixer.DecodeFailures;
                underrunFrames = _mixer.UnderrunFrames;
                rawPcm = _mixer.RawPcmPath ?? "";
                sysFmt = _mixer.SystemFormat;
                micFmt = _mixer.MicFormat;
                try { _mixer.Dispose(); } catch { }
            }
            _mixer = null;

            int exitCode = -999;
            var timedOut = false;
            try
            {
                if (!process.WaitForExit(ResolveMergeTimeoutMs()))
                {
                    timedOut = true;
                    try { process.Kill(); } catch { }
                }
                exitCode = process.ExitCode;
            }
            catch (Exception ex)
            {
                capError += "；等待进程退出异常: " + ex.Message;
                try { process.Kill(); } catch { }
            }
            finally
            {
                process.Dispose();
            }

            var writtenFrames = System.Threading.Interlocked.Add(ref _framesWritten, 0);
            var writtenBytes = System.Threading.Interlocked.Add(ref _bytesWritten, 0);

            CleanupTemp();
            RefreshRecordingStats();
            var size = File.Exists(_outputPath) ? new FileInfo(_outputPath).Length : 0;
            LogWriter.Append("audio-debug.log",
                $"[{DateTime.Now:HH:mm:ss}] 实时管线收尾: 采集帧={capFrames} 空帧={capEmpty} 写入帧={writtenFrames} 写入字节={writtenBytes} 音频字节={audioBytes} 送出管道={writerBytes} 欠载帧={underrunFrames} 解码失败={decodeFails} 系统格式={sysFmt} 麦克风格式={micFmt} 原始WAV={rawPcm} 写stdin异常={_diagLastWriteError} 退出码={exitCode}{(timedOut ? "(等待超时已强杀)" : "")} 产物={size} 采集错误={capError}\n{TailStderr()}\n");
            if (size > 0)
            {
                StatusText = "已保存：" + Path.GetFileName(_outputPath);
                StatusKind = "ok";
            }
            else
            {
                StatusText = "录制文件未生成，可能被系统编码器拦截。";
                StatusKind = "warn";
            }
            return;
        }

        // 旧 gdigrab 管线：先截断音频，再停视频进程，最后合并封装
        StopAudioCaptures();

        try
        {
            process.StandardInput.WriteLine("q");
            if (!process.WaitForExit(3000))
            {
                try { process.Kill(); } catch { }
            }
        }
        catch
        {
            try { process.Kill(); } catch { }
        }
        finally
        {
            process.Dispose();
        }

        // 合并视频与音频（静音模式直接采用临时视频）
        var merged = MergeAvIfNeeded(out var mergeNote);

        CleanupTemp();
        RefreshRecordingStats();
        var finalSize = File.Exists(_outputPath) ? new FileInfo(_outputPath).Length : 0;
        if (finalSize > 0)
        {
            var note = string.IsNullOrWhiteSpace(mergeNote) ? "" : $"（{mergeNote}）";
            StatusText = "已保存：" + Path.GetFileName(_outputPath) + note;
            StatusKind = string.IsNullOrWhiteSpace(mergeNote) ? "ok" : "warn";
        }
        else
        {
            StatusText = "录制文件未生成，可能被系统编码器拦截。";
            StatusKind = "warn";
        }
    }

    /// <summary>
    /// 把临时视频与采集到的 WAV 合并封装为最终 MP4；无音频时直接采用临时视频。
    /// </summary>
    /// <returns>是否产出了最终文件；<paramref name="note"/> 记录降级/合并提示。</returns>
    private bool MergeAvIfNeeded(out string note)
    {
        note = "";
        var systemReady = _systemHadAudio && WavReady(_systemWav);
        var micReady = _micHadAudio && WavReady(_micWav);

        // 无有效音频：直接把临时视频作为最终文件
        if (!systemReady && !micReady)
        {
            try
            {
                if (File.Exists(_videoTemp))
                {
                    File.Copy(_videoTemp, _outputPath, overwrite: true);
                    if (!IsAudioMuted) note = "未采到可用声音，已仅保存画面。";
                    return true;
                }
            }
            catch (Exception ex)
            {
                note = "音频合并失败：" + ex.Message;
            }
            return false;
        }

        var ffmpeg = ResolveFfmpeg();
        var args = new List<string> { "-y", "-hide_banner", "-i", "\"" + _videoTemp + "\"" };

        var wavIndex = 1;
        var filters = new List<string>();
        var inputTags = new List<string>();
        const string normalize = "aformat=sample_fmts=fltp:sample_rates=44100:channel_layouts=stereo";

        // 对齐基准：视频以进程启动时刻为流物理零点（gdigrab 启动后到首帧吐出之间存在预热积压，
        // 视频流 pts=0 对应的是进程启动时刻，而不是首帧吐出时刻）；音频以采集启动时刻（流起点，
        // 静音段也占时间戳）为基准。两路都回到视频进程启动时刻做差，晚启动的音频才会被正确延后补偿。
        // 注意系统声 loopback 静音段不回调首样本，首样本是“第一次出声”时刻，绝不能当流起点。
        var videoAnchor = _videoStartTicks;
        var sysAnchor = _systemStartTicks;
        var micAnchor = _micStartTicks;
        var dSys = Math.Clamp(AudioLeadMs(videoAnchor, sysAnchor) + AudioDelayMs, 0, 2000);
        var dMic = Math.Clamp(AudioLeadMs(videoAnchor, micAnchor) + AudioDelayMs, 0, 2000);
        LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] 对齐延迟: 视频首帧ticks={_videoFirstFrameTicks}(启动={_videoStartTicks}), 系统启动ticks={_systemStartTicks}(首样本={_systemFirstSampleTicks}), 麦克启动ticks={_micStartTicks}(首样本={_micFirstSampleTicks}), 手动校准ms={AudioDelayMs}, 补偿ms=系统{dSys}/麦克{dMic}\n");

        if (systemReady)
        {
            args.AddRange(new[] { "-i", "\"" + _systemWav + "\"" });
            var vol = (SystemVol / 100.0).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
            filters.Add($"[{wavIndex}:a]adelay={dSys}|{dSys},{normalize},volume={vol}[s{wavIndex}]");
            inputTags.Add($"[s{wavIndex}]");
            wavIndex++;
        }

        if (micReady)
        {
            args.AddRange(new[] { "-i", "\"" + _micWav + "\"" });
            var vol = (MicVol / 100.0).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
            filters.Add($"[{wavIndex}:a]adelay={dMic}|{dMic},{normalize},volume={vol}[m{wavIndex}]");
            inputTags.Add($"[m{wavIndex}]");
            wavIndex++;
        }

        // 多路取最长一路（短路补静音），单路直接保留；末端统一重采样归零起点并补静音到视频长度。
        if (inputTags.Count > 1)
        {
            filters.Add($"{string.Join("", inputTags)}amix=inputs={inputTags.Count}:duration=longest:normalize=0,aresample=async=1:first_pts=0,apad[aout]");
        }
        else
        {
            filters.Add($"{inputTags[0]}aresample=async=1:first_pts=0,apad[aout]");
        }

        args.AddRange(new[]
        {
            "-filter_complex", string.Join(";", filters),
            "-map", "0:v", "-map", "[aout]",
            "-c:v", "copy", "-c:a", "libfdk_aac", "-b:a", "192k",
            "-ar", "48000", "-ac", "2", "-shortest",
            "-movflags", "+faststart",
            "\"" + _outputPath + "\""
        });

        var err = new System.Text.StringBuilder();
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffmpeg,
                WorkingDirectory = Path.GetDirectoryName(ffmpeg) ?? Path.GetDirectoryName(Environment.ProcessPath)!,
                Arguments = string.Join(" ", args),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                StandardErrorEncoding = System.Text.Encoding.UTF8
            };
            using var merge = Process.Start(psi);
            if (merge is null) { note = "合并进程未能启动。"; KeepTempOnFailure(); return false; }
            merge.ErrorDataReceived += (_, e) => { if (e.Data is not null) err.AppendLine(e.Data); };
            merge.BeginErrorReadLine();
            var mergeTimeoutMs = ResolveMergeTimeoutMs();
            if (!merge.WaitForExit(mergeTimeoutMs))
            {
                try { merge.Kill(); } catch { }
                note = "音频合并超时，已仅保存画面。";
                LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] 合并超时({mergeTimeoutMs}ms)\n");
                KeepTempOnFailure();
                FallbackVideoCopy();
                return false;
            }

            var exitCode = merge.ExitCode;
            var tail = err.ToString();
            if (tail.Length > 1500) tail = tail[^1500..];
            LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] 合并退出码={exitCode} 系统WAV={WavSize(_systemWav)} 麦克风WAV={WavSize(_micWav)}\n{tail}\n");

            if (exitCode != 0)
            {
                note = "音频合并出错，已仅保存画面。";
                KeepTempOnFailure();
                FallbackVideoCopy();
                return false;
            }

            if (systemReady && !micReady && IsMicIncluded)
                note = "麦克风不可用，仅录制了系统声音。";
            else if (micReady && !systemReady && IsSystemIncluded)
                note = "系统声音不可用，仅录制了麦克风。";

            if (File.Exists(_outputPath) && new FileInfo(_outputPath).Length > 0)
                return true;

            note = "音频合并未产出文件，已仅保存画面。";
            KeepTempOnFailure();
            FallbackVideoCopy();
            return false;
        }
        catch (Exception ex)
        {
            note = "音频合并失败：" + ex.Message + "，已仅保存画面。";
            LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] 合并异常: {ex.Message}\n");
            KeepTempOnFailure();
            FallbackVideoCopy();
            return false;
        }
    }

    private bool _keepTempOnFailure;

    private void KeepTempOnFailure() => _keepTempOnFailure = true;

    private void FallbackVideoCopy()
    {
        try
        {
            if (File.Exists(_videoTemp))
                File.Copy(_videoTemp, _outputPath, overwrite: true);
        }
        catch { }
    }

    private void CleanupTemp()
    {
        if (_keepTempOnFailure)
        {
            LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] 保留临时目录供核查: {_tempDir}\n");
            return;
        }
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { /* 临时目录留待系统清理 */ }
    }

    private void RefreshRecordingStats()
    {
        // 路线丙：子进程意外退出时，主进程同步收尾，避免界面停留在“录制中”。
        if (_recChild is not null && _recChild.HasExited)
        {
            Stop();
            return;
        }

        var elapsed = _elapsed.Elapsed;
        ElapsedText = $"{(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}";

        long bytes = 0;
        try
        {
            // 录制期视频先写临时 video.mp4，最终 MP4 要停止后才合并生成；
            // 大小应优先读临时视频，否则录制中会一直显示 0 KB。
            var sizeSource = File.Exists(_videoTemp) ? _videoTemp : _outputPath;
            if (File.Exists(sizeSource)) bytes = new FileInfo(sizeSource).Length;
        }
        catch { }
        FileSizeText = bytes >= 1048576 ? $"{bytes / 1048576.0:0.1} MB" : $"{bytes / 1024.0:0} KB";

        // 录制中每秒刷新音频通道标签：启动缓冲期内 WAV 尚未落盘，标签不能一直停留在“无可用音频”。
        if (IsRecording)
        {
            if (_recChild is not null)
            {
                var tag = IsAudioMuted ? "静音" : (IsSystemIncluded || IsMicIncluded ? "音频" : "仅画面");
                StatusText = $"录制中 · 编码 {_activeEncoder} · 隔离子进程 · {tag}";
            }
            else if (_useObs)
            {
                var oTag = IsAudioMuted ? "静音" : ObsAudioSummary();
                StatusText = $"录制中 · 编码 {_activeEncoder} · libobs · {oTag}";
            }
            else
            {
                var tag = IsAudioMuted ? "静音" : AudioSummary();
                StatusText = $"录制中 · 编码 {_activeEncoder} · {tag}";
            }
        }
    }

    private string ObsAudioSummary()
    {
        if (IsAudioMuted) return "静音";
        if (IsSystemIncluded && IsMicIncluded) return "系统声 + 麦克风";
        if (IsSystemIncluded) return "系统声";
        if (IsMicIncluded) return "麦克风";
        return "无可用音频";
    }

    private static string ReadExitError(Process process)
    {
        try { return $"编码器进程退出（退出码 {process.ExitCode}）"; }
        catch { return "编码器进程退出"; }
    }

    private static string EncoderDisplayName(string encoder) => encoder switch
    {
        "h264_nvenc" or "h264_amf" or "h264_mf" or "ffmpeg_nvenc" => "H.264",
        "hevc_nvenc" or "hevc_amf" or "hevc_mf" or "ffmpeg_hevc_nvenc" => "H.265",
        "av1_nvenc" or "av1_amf" or "ffmpeg_av1_nvenc" => "AV1",
        _ => encoder
    };

    private (int OutW, int OutH) ResolveOutputSize(RecorderOption resolution, RecorderOption aspect)
    {
        int bw, bh;
        if (resolution.Key == "source")
        {
            bw = IsRegionMode ? _regionW : ScreenWidth;
            bh = IsRegionMode ? _regionH : ScreenHeight;
        }
        else
        {
            bw = resolution.Width;
            bh = resolution.Height;
        }

        if (aspect.Key == "source" || aspect.ArWidth <= 0 || aspect.ArHeight <= 0)
            return (AlignEven(bw), AlignEven(bh));

        var outH = AlignEven(bh);
        var outW = AlignEven((int)Math.Round(bh * (double)aspect.ArWidth / aspect.ArHeight));
        return (Math.Max(2, outW), Math.Max(2, outH));
    }

    private static int AlignEven(int x) => (x / 2) * 2;

    private static string ResolveFfmpeg()
    {
        var baseDir = AppContext.BaseDirectory;

        // 开发 build / 旧平铺
        var dev = Path.Combine(baseDir, "tools", "ffmpeg", "ffmpeg.exe");
        if (File.Exists(dev)) return dev;

        // 便携两级层级：exe 在 <root>\bin\64bit，tools\ffmpeg 在包根
        var root = Path.GetFullPath(Path.Combine(baseDir, "..", ".."));
        var portable = Path.Combine(root, "tools", "ffmpeg", "ffmpeg.exe");
        if (File.Exists(portable)) return portable;

        return dev;
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    private static (int Width, int Height) PrimaryScreen()
    {
        var w = GetSystemMetrics(SmXScreen);
        var h = GetSystemMetrics(SmYScreen);
        return w > 0 && h > 0 ? (w, h) : (1920, 1080);
    }

    /// <summary>读主屏刷新率（Hz）；WMI 取不到时回落 60。</summary>
    private static int PrimaryRefreshRate()
    {
        try
        {
            foreach (var row in Wmi.Query(
                         "SELECT CurrentRefreshRate FROM Win32_VideoController WHERE CurrentHorizontalResolution IS NOT NULL"))
            {
                var hz = row.GetInt("CurrentRefreshRate");
                if (hz >= 30) return hz;
            }
        }
        catch
        {
            // 探测失败按 60 Hz 兜底
        }
        return 60;
    }

    /// <summary>枚举显卡名，归纳成厂商短标签（去重）；探测不到时返回"显卡"。</summary>
    private static string DetectGpuSummary()
    {
        var tags = new List<string>();
        try
        {
            foreach (var row in Wmi.Query("SELECT Name FROM Win32_VideoController"))
            {
                var name = row.GetString("Name");
                if (name.Length == 0) continue;

                string tag;
                if (name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)) tag = "NVIDIA 独显";
                else if (name.Contains("Arc", StringComparison.OrdinalIgnoreCase)) tag = "Intel Arc 独显";
                else if (name.Contains("Radeon", StringComparison.OrdinalIgnoreCase)) tag = "AMD Radeon";
                else if (name.Contains("AMD", StringComparison.OrdinalIgnoreCase)) tag = "AMD Radeon";
                else if (name.Contains("Intel", StringComparison.OrdinalIgnoreCase)) tag = "Intel 核显";
                else tag = "显卡";

                if (!tags.Contains(tag)) tags.Add(tag);
            }
        }
        catch
        {
            // 枚举失败不阻塞录制
        }

        return tags.Count == 0 ? "显卡" : string.Join(" · ", tags);
    }

    public void Dispose()
    {
        _tick.Stop();
        _levelTick.Stop();
        _meter.Dispose();
        _encoding = false;
        try { _encodeThread?.Join(500); } catch { }
        _encodeThread = null;
        try { _capture?.Dispose(); } catch { }
        _capture = null;
        try { _obs?.Stop(); } catch { }
        try { _obs?.Dispose(); } catch { }
        _obs = null;
        try { _mixer?.Dispose(); } catch { }
        _mixer = null;
        StopAudioCaptures();
        CleanupTemp();
        if (_process is not null)
        {
            try { _process.Kill(); } catch { }
            _process.Dispose();
            _process = null;
        }
        if (_recChild is not null)
        {
            try { _recStopEvent?.Set(); } catch { }
            try { _recChild.Kill(); } catch { }
            _recChild.Dispose();
            _recChild = null;
            try { _recStopEvent?.Dispose(); } catch { }
            _recStopEvent = null;
        }
    }
}
