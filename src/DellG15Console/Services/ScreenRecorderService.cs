using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Threading;
using DellG15Console.ViewModels;
using DellG15Console.Views;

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
        Action<RecorderOption>? select = null)
    {
        Key = key;
        Label = label;
        Description = description;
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

    public ScreenRecorderService()
    {
        var (screenW, screenH) = PrimaryScreen();
        ScreenWidth = screenW;
        ScreenHeight = screenH;

        ModeOptions = BuildModes();
        Resolutions = BuildResolutions(screenW, screenH);
        AspectRatios = BuildAspectRatios(screenW, screenH);
        FpsOptions = BuildFps();
        Qualities = BuildQualities();
        Codecs = BuildCodecs();
        AudioModes = BuildAudioModes();

        // 读回上次选择；找不到匹配项就回落到默认
        Select(ModeOptions, ModeOptions.FirstOrDefault(m => m.Key == AppSettings.Current.RecorderMode) ?? ModeOptions[0]);
        Select(Resolutions, Resolutions.FirstOrDefault(r => r.Key == AppSettings.Current.RecorderResolutionKey) ?? Resolutions[0]);
        Select(AspectRatios, AspectRatios.FirstOrDefault(a => a.Key == AppSettings.Current.RecorderAspectKey) ?? AspectRatios[0]);
        Select(FpsOptions, FpsOptions.FirstOrDefault(f => f.Numeric == AppSettings.Current.RecorderFps) ?? FpsOptions[1]);
        Select(Qualities, Qualities.FirstOrDefault(q => q.Key == AppSettings.Current.RecorderQuality) ?? Qualities[1]);
        Select(Codecs, Codecs.FirstOrDefault(c => c.Key == AppSettings.Current.RecorderCodecKey) ?? Codecs[0]);
        Select(AudioModes, AudioModes.FirstOrDefault(a => a.Key == AppSettings.Current.RecorderAudioMode) ?? AudioModes[0]);

        // 读回上次框选的区域矩形
        _regionX = AppSettings.Current.RecorderRegionX;
        _regionY = AppSettings.Current.RecorderRegionY;
        _regionW = AppSettings.Current.RecorderRegionW;
        _regionH = AppSettings.Current.RecorderRegionH;
        _outputDir = AppSettings.Current.RecorderOutputDir;
        RefreshRegionText();

        StartCommand = new AsyncRelayCommand(_ => StartAsync(), _ => !IsRecording);
        StopCommand = new RelayCommand(_ => Stop(), _ => IsRecording);
        PickRegionCommand = new RelayCommand(_ => PickRegion(), _ => !IsRecording);
        BrowseDirCommand = new RelayCommand(_ => BrowseDir(), _ => !IsRecording);

        _tick = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _tick.Tick += (_, _) => RefreshRecordingStats();
    }

    public int ScreenWidth { get; }
    public int ScreenHeight { get; }

    public IReadOnlyList<RecorderOption> ModeOptions { get; }
    public IReadOnlyList<RecorderOption> Resolutions { get; }
    public IReadOnlyList<RecorderOption> AspectRatios { get; }
    public IReadOnlyList<RecorderOption> FpsOptions { get; }
    public IReadOnlyList<RecorderOption> Qualities { get; }
    public IReadOnlyList<RecorderOption> Codecs { get; }
    public IReadOnlyList<RecorderOption> AudioModes { get; }

    public ICommand StartCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand PickRegionCommand { get; }
    public ICommand BrowseDirCommand { get; }

    public RecorderOption SelectedMode { get; private set; } = null!;
    public RecorderOption SelectedResolution { get; private set; } = null!;
    public RecorderOption SelectedAspect { get; private set; } = null!;
    public RecorderOption SelectedFps { get; private set; } = null!;
    public RecorderOption SelectedQuality { get; private set; } = null!;
    public RecorderOption SelectedCodec { get; private set; } = null!;
    public RecorderOption SelectedAudioMode { get; private set; } = null!;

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

    public bool CanStart => !IsRecording;
    public bool CanStop => IsRecording;

    /// <summary>是否已框选有效区域。</summary>
    public bool HasRegion => _regionW > 0 && _regionH > 0;

    public bool IsRegionMode => SelectedMode.Key == "region";

    /// <summary>是否不录声音。</summary>
    public bool IsAudioMuted => SelectedAudioMode.Key == "mute";

    /// <summary>是否包含麦克风。</summary>
    public bool IsMicIncluded => SelectedAudioMode.Key is "mic" or "systemmic";

    /// <summary>是否包含系统声音。</summary>
    public bool IsSystemIncluded => SelectedAudioMode.Key is "system" or "systemmic";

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
            OnPropertyChanged(nameof(IsRegionMode));
        }
        else if (ReferenceEquals(group, Resolutions))
        {
            SelectedResolution = option;
            AppSettings.Current.RecorderResolutionKey = option.Key;
        }
        else if (ReferenceEquals(group, AspectRatios))
        {
            SelectedAspect = option;
            AppSettings.Current.RecorderAspectKey = option.Key;
        }
        else if (ReferenceEquals(group, FpsOptions))
        {
            SelectedFps = option;
            AppSettings.Current.RecorderFps = option.Numeric;
        }
        else if (ReferenceEquals(group, Codecs))
        {
            SelectedCodec = option;
            AppSettings.Current.RecorderCodecKey = option.Key;
        }
        else if (ReferenceEquals(group, AudioModes))
        {
            SelectedAudioMode = option;
            AppSettings.Current.RecorderAudioMode = option.Key;
            OnPropertyChanged(nameof(IsAudioMuted));
            OnPropertyChanged(nameof(IsMicIncluded));
            OnPropertyChanged(nameof(IsSystemIncluded));
        }
        else
        {
            SelectedQuality = option;
            AppSettings.Current.RecorderQuality = option.Key;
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
            new("source", $"原始（{w}×{h}）", "按屏幕/框选当前分辨率录制，最清晰。", width: w, height: h,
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
            new("source", $"原始（{aw}:{ah}）", "按屏幕/框选当前比例录制，不强制画幅。",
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

    private List<RecorderOption> BuildFps() => new()
    {
        new("24", "24 fps", "电影感，占用较低。", numeric: 24, select: opt => Select(FpsOptions, opt)),
        new("30", "30 fps", "日常录制推荐，流畅与占用平衡。", numeric: 30, select: opt => Select(FpsOptions, opt)),
        new("60", "60 fps", "高帧率，适合游戏/快速操作画面。", numeric: 60, select: opt => Select(FpsOptions, opt))
    };

    private List<RecorderOption> BuildQualities() => new()
    {
        new("high", "高画质", "画面最清晰，文件体积较大，适合留存演示素材。",
            encoderChain: new[] { "h264_nvenc", "h264_amf", "h264_mf" }, bitrateKbps: 12000, nvencPreset: "p6",
            select: opt => Select(Qualities, opt)),
        new("balanced", "标准画质", "清晰度与体积平衡，日常录制推荐。",
            encoderChain: new[] { "h264_mf", "h264_nvenc", "h264_amf" }, bitrateKbps: 6000, nvencPreset: "p5",
            select: opt => Select(Qualities, opt)),
        new("low", "流畅省电", "降低资源占用，适合长时间后台录制。",
            encoderChain: new[] { "h264_mf", "h264_nvenc" }, bitrateKbps: 4000, nvencPreset: "p4",
            select: opt => Select(Qualities, opt))
    };

    private List<RecorderOption> BuildCodecs() => new()
    {
        new("h264", "H.264（通用兼容）", "兼容性最好，主流播放器与上传平台通用；优先显卡/核显硬编，不可用时回退软件编码。",
            encoderChain: new[] { "h264_nvenc", "h264_amf", "h264_mf", "libx264" },
            select: opt => Select(Codecs, opt)),
        new("hevc", "H.265（更小体积）", "同等画质文件更小，编码占用略高；部分旧设备与平台兼容性一般，本机不支持时自动改用 H.264。",
            encoderChain: new[] { "hevc_nvenc", "hevc_amf", "hevc_mf" },
            select: opt => Select(Codecs, opt)),
        new("av1", "AV1（高压缩率）", "同等画质体积更小，压缩率高；需要较新显卡硬编支持，本机不支持时自动回退 H.264。",
            encoderChain: new[] { "av1_nvenc", "av1_amf" },
            select: opt => Select(Codecs, opt))
    };

    private List<RecorderOption> BuildAudioModes() => new()
    {
        new("mute", "静音", "仅录制画面，不收录任何声音。", select: opt => Select(AudioModes, opt)),
        new("mic", "仅麦克风", "收录麦克风人声，不录系统播放声。", select: opt => Select(AudioModes, opt)),
        new("system", "仅系统声", "收录电脑播放的声音，不录麦克风。", select: opt => Select(AudioModes, opt)),
        new("systemmic", "系统声 + 麦克风", "同时收录系统声音与麦克风，自动混音。", select: opt => Select(AudioModes, opt))
    };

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
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        _outputPath = Path.Combine(outputDir, $"GConsole_{stamp}.mp4");

        // 录制期视频先落到临时目录，音频单独采集成 WAV，停止后再合并封装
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

        string? lastError = null;

        foreach (var encoder in chain)
        {
            _videoWarm = false;
            var process = TryStart(ffmpeg, encoder, resolution, fps, quality, _videoTemp, out var error);
            if (process is null)
            {
                lastError = error;
                continue;
            }

            // 编码器不可用时 ffmpeg 会在短时间内退出；判活阶段先不启动音频，
            // 避免编码器回退时反复开关 WASAPI 设备、拉长启动耗时。
            await Task.Delay(600).ConfigureAwait(true);

            if (process.HasExited)
            {
                lastError = ReadExitError(process);
                try { process.Dispose(); } catch { }
                continue;
            }

            // 视频先预热到出首帧，再贴后启动音频采集。
            // 否则音频起点早于视频第一帧，合并时两路都从 0 对齐，声音会超前画面。
            await WaitVideoWarm(process, TimeSpan.FromMilliseconds(450)).ConfigureAwait(true);
            if (process.HasExited)
            {
                lastError = ReadExitError(process);
                try { process.Dispose(); } catch { }
                continue;
            }

            StartAudioCaptures();

            _process = process;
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

        // 视频编码器全失败：清理已启动的音频采集与临时目录
        StopAudioCaptures();
        CleanupTemp();
        StatusText = "编码器启动失败：" + (lastError ?? "本机当前无可用于所选格式的编码通道。");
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
            if (!_systemCapture.Start("loopback"))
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
            if (!_micCapture.Start("mic"))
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

    /// <summary>当前音频通道的简短描述（用于状态条）。</summary>
    private string AudioSummary()
    {
        var hasSystem = _systemCapture is not null && WavReady(_systemWav);
        var hasMic = _micCapture is not null && WavReady(_micWav);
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

            args.AddRange(new[]
            {
                "-c:v", encoder,
                "-b:v", $"{quality.BitrateKbps}k",
                "-pix_fmt", "yuv420p",
                "-movflags", "+faststart",
                "-r", fps.ToString(),
                "\"" + output + "\""
            });

            if (encoder == "h264_nvenc")
                args.InsertRange(6, new[] { "-preset", quality.NvencPreset });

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
            // 同时识别首帧输出（frame=>0）作为视频预热就绪信号。
            process.ErrorDataReceived += (_, ev) =>
            {
                if (ev.Data is null) return;
                var m = System.Text.RegularExpressions.Regex.Match(ev.Data, @"frame=\s*(\d+)");
                if (m.Success && int.TryParse(m.Groups[1].Value, out var n) && n > 0)
                    _videoWarm = true;
            };
            process.Start();
            process.BeginErrorReadLine();
            return process;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    private void Stop()
    {
        if (!IsRecording || _process is null) return;

        var process = _process;
        _process = null;
        IsRecording = false;
        _tick.Stop();
        _elapsed.Stop();

        // 1) 先停视频编码进程，写完临时视频的 moov 索引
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

        // 2) 再停音频采集，把 WAV 落盘关闭（音频一直采到视频停止时刻）
        StopAudioCaptures();

        // 3) 合并视频与音频（静音模式直接采用临时视频）
        var merged = MergeAvIfNeeded(out var mergeNote);

        // 4) 清理临时目录
        CleanupTemp();

        RefreshRecordingStats();
        var size = File.Exists(_outputPath) ? new FileInfo(_outputPath).Length : 0;
        if (size > 0)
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

        if (systemReady)
        {
            args.AddRange(new[] { "-i", "\"" + _systemWav + "\"" });
            var vol = (SystemVol / 100.0).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
            filters.Add($"[{wavIndex}:a]{normalize},volume={vol}[s{wavIndex}]");
            inputTags.Add($"[s{wavIndex}]");
            wavIndex++;
        }

        if (micReady)
        {
            args.AddRange(new[] { "-i", "\"" + _micWav + "\"" });
            var vol = (MicVol / 100.0).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
            filters.Add($"[{wavIndex}:a]{normalize},volume={vol}[m{wavIndex}]");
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
            "-c:v", "copy", "-c:a", "aac", "-b:a", "128k",
            "-ar", "44100", "-ac", "2", "-shortest",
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
        var elapsed = _elapsed.Elapsed;
        ElapsedText = $"{(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}";

        long bytes = 0;
        try { if (File.Exists(_outputPath)) bytes = new FileInfo(_outputPath).Length; } catch { }
        FileSizeText = bytes >= 1048576 ? $"{bytes / 1048576.0:0.1} MB" : $"{bytes / 1024.0:0} KB";
    }

    private static string ReadExitError(Process process)
    {
        try { return $"编码器进程退出（退出码 {process.ExitCode}）"; }
        catch { return "编码器进程退出"; }
    }

    private static string EncoderDisplayName(string encoder) => encoder switch
    {
        "h264_nvenc" or "h264_amf" or "h264_mf" => "H.264",
        "hevc_nvenc" or "hevc_amf" or "hevc_mf" => "H.265",
        "av1_nvenc" or "av1_amf" => "AV1",
        "libx264" => "H.264 软件编码",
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
        return Path.Combine(baseDir, "tools", "ffmpeg", "ffmpeg.exe");
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    private static (int Width, int Height) PrimaryScreen()
    {
        var w = GetSystemMetrics(SmXScreen);
        var h = GetSystemMetrics(SmYScreen);
        return w > 0 && h > 0 ? (w, h) : (1920, 1080);
    }

    public void Dispose()
    {
        _tick.Stop();
        StopAudioCaptures();
        CleanupTemp();
        if (_process is not null)
        {
            try { _process.Kill(); } catch { }
            _process.Dispose();
            _process = null;
        }
    }
}
