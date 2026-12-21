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
/// 本机无系统音频回环通道，仅录制画面。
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

    public ScreenRecorderService()
    {
        var (screenW, screenH) = PrimaryScreen();
        ScreenWidth = screenW;
        ScreenHeight = screenH;

        ModeOptions = BuildModes();
        Resolutions = BuildResolutions(screenW, screenH);
        FpsOptions = BuildFps();
        Qualities = BuildQualities();
        Codecs = BuildCodecs();

        // 读回上次选择；找不到匹配项就回落到默认
        Select(ModeOptions, ModeOptions.FirstOrDefault(m => m.Key == AppSettings.Current.RecorderMode) ?? ModeOptions[0]);
        Select(Resolutions, Resolutions.FirstOrDefault(r => r.Key == AppSettings.Current.RecorderResolutionKey) ?? Resolutions[0]);
        Select(FpsOptions, FpsOptions.FirstOrDefault(f => f.Numeric == AppSettings.Current.RecorderFps) ?? FpsOptions[1]);
        Select(Qualities, Qualities.FirstOrDefault(q => q.Key == AppSettings.Current.RecorderQuality) ?? Qualities[1]);
        Select(Codecs, Codecs.FirstOrDefault(c => c.Key == AppSettings.Current.RecorderCodecKey) ?? Codecs[0]);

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
    public IReadOnlyList<RecorderOption> FpsOptions { get; }
    public IReadOnlyList<RecorderOption> Qualities { get; }
    public IReadOnlyList<RecorderOption> Codecs { get; }

    public ICommand StartCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand PickRegionCommand { get; }
    public ICommand BrowseDirCommand { get; }

    public RecorderOption SelectedMode { get; private set; } = null!;
    public RecorderOption SelectedResolution { get; private set; } = null!;
    public RecorderOption SelectedFps { get; private set; } = null!;
    public RecorderOption SelectedQuality { get; private set; } = null!;
    public RecorderOption SelectedCodec { get; private set; } = null!;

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
            ? Environment.GetFolderPath(Environment.SpecialFolder.Desktop)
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
            var process = TryStart(ffmpeg, encoder, resolution, fps, quality, _outputPath, out var error);
            if (process is null)
            {
                lastError = error;
                continue;
            }

            // 编码器不可用时 ffmpeg 会在一两秒内退出；存活即认为该编码器可用。
            await Task.Delay(1200).ConfigureAwait(true);

            if (process.HasExited)
            {
                lastError = ReadExitError(process);
                try { process.Dispose(); } catch { }
                continue;
            }

            _process = process;
            _activeEncoder = EncoderDisplayName(encoder);
            IsRecording = true;
            _elapsed.Restart();
            _tick.Start();
            RefreshRecordingStats();
            StatusText = $"录制中 · 编码 {_activeEncoder}";
            StatusKind = "ok";
            return;
        }

        StatusText = "编码器启动失败：" + (lastError ?? "本机当前无可用于所选格式的编码通道。");
        StatusKind = "error";
    }

    private string ResolveOutputDir()
    {
        if (string.IsNullOrWhiteSpace(_outputDir))
            return Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
        try
        {
            Directory.CreateDirectory(_outputDir);
            return _outputDir;
        }
        catch
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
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

            // 区域 + 原始档：保留框选尺寸，不做缩放；其余档统一缩放到目标分辨率并补黑边
            bool keepSource = IsRegionMode && resolution.Key == "source";
            if (!keepSource)
            {
                var scale =
                    $"scale={resolution.Width}:{resolution.Height}:force_original_aspect_ratio=decrease," +
                    $"pad={resolution.Width}:{resolution.Height}:(ow-iw)/2:(oh-ih)/2";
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
                Arguments = string.Join(" ", args),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardError = true,
                StandardErrorEncoding = System.Text.Encoding.UTF8
            };

            var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            // 异步排空 stderr：不读会填满重定向管道、反过来阻塞编码器进程。
            process.ErrorDataReceived += (_, _) => { };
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

        try
        {
            // 优雅退出：让 ffmpeg 写完 MP4 的 moov 索引；超时再强制结束。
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
        if (_process is not null)
        {
            try { _process.Kill(); } catch { }
            _process.Dispose();
            _process = null;
        }
    }
}
