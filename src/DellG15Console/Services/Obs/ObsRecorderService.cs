using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using DellG15Console.Services.Obs;

namespace DellG15Console.Services;

/// <summary>
/// libobs 进程内录制后端：复刻 OBS 一体化录制图（内核→媒体→编码器→ffmpeg 封装→出片），
/// 音视频时间戳由 libobs 内核统一调度。采集沿用现有 WGC/DX11 与 WASAPI 混音，
/// 这里只负责把 BGRA 帧与 48kHz 立体声浮点样本推入内核 source。
///
/// 生命周期：<see cref="Initialize"/>（加载内核/媒体/插件/录制图）→ <see cref="Start"/>（出片）
/// → 循环 <see cref="PushFrame"/> / <see cref="PushAudio"/> → <see cref="Stop"/> → <see cref="Dispose"/>。
/// </summary>
public sealed class ObsRecorderService : IDisposable
{
    // 随包白名单录制插件（纯后端无前端框架，浏览器/UI/采集类插件不加载）。
    private static readonly string[] RecordPlugins =
    {
        "obs-x264.dll",
        "obs-ffmpeg.dll",
        "obs-outputs.dll",
        "coreaudio-encoder.dll",
        "enc-amf.dll",
        "obs-qsv11.dll",
        "win-wasapi.dll",
    };

    private string _bundleRoot = "";
    private IntPtr _src = IntPtr.Zero;
    private IntPtr _scene = IntPtr.Zero;
    private IntPtr _wasOut = IntPtr.Zero;
    private IntPtr _wasIn = IntPtr.Zero;
    private IntPtr _venc = IntPtr.Zero;
    private IntPtr _aenc = IntPtr.Zero;
    private IntPtr _outp = IntPtr.Zero;
    private IntPtr _outSettings = IntPtr.Zero;
    private IntPtr _vencSettings = IntPtr.Zero;
    private IntPtr _aencSettings = IntPtr.Zero;

    private bool _started;
    private bool _disposed;
    private long _audioSamplePos;
    private int _diagFrameCount;
    private int _diagAudioCount;

    // 帧年龄统计：帧采集时刻（CapturedFrame.Ticks，Stopwatch 同一时钟）→ 推入 obs 时刻的相对耗时，仅用于诊断打点，不进时间戳。
    private double _frameAgeSumMs;
    private double _frameAgeMaxMs = -1;
    private double _frameAgeMinMs = double.MaxValue;
    private int _frameAgeCount;
    private string _systemDeviceId = "";
    private string _micDeviceId = "";

    // 回调 static 字段保活，避免被 GC 回收后内核回调到已释放内存。
    private static readonly ObsNative.SourceGetNameCb _srcGetName = SrcGetName;
    private static readonly ObsNative.SourceCreateCb _srcCreate = SrcCreate;
    private static readonly ObsNative.SourceDestroyCb _srcDestroy = SrcDestroy;
    private static IntPtr _srcNamePtr = IntPtr.Zero;
    private static IntPtr _srcIdPtr = IntPtr.Zero;

    private static IntPtr SrcGetName(IntPtr typeData) => _srcNamePtr;
    private static IntPtr SrcCreate(IntPtr settings, IntPtr source) => (IntPtr)1;
    private static void SrcDestroy(IntPtr data) { }

    /// <summary>视频首帧宽（诊断/对齐用）。</summary>
    public int Width { get; private set; }

    /// <summary>视频首帧高（诊断/对齐用）。</summary>
    public int Height { get; private set; }

    /// <summary>最近一次内核错误描述；正常为空。</summary>
    public string? LastError { get; private set; }

    /// <summary>实际创建成功的视频编码器 id（候选回退后命中的那个）。</summary>
    public string? VideoEncoderId { get; private set; }

    /// <summary>
    /// 初始化内核与最小录制图。
    /// </summary>
    /// <param name="bundleRoot">官方 bundle 根目录（含 bin/64bit、obs-plugins/64bit、data）。</param>
    /// <param name="fps">帧率。</param>
    /// <param name="width">输出宽。</param>
    /// <param name="height">输出高。</param>
    /// <param name="videoEncoderId">视频编码器 id（逗号分隔候选：obs_x264 / ffmpeg_nvenc / ffmpeg_hevc_nvenc / ffmpeg_svt_av1）。</param>
    /// <param name="videoBitrateKbps">视频码率 kbps；<=0 时由编码器取默认。</param>
    /// <param name="audioKbps">音频码率 kbps。</param>
    /// <param name="includeSystem">是否采集桌面系统声（原生 WASAPI 输出环回）。</param>
    /// <param name="includeMic">是否采集麦克风（原生 WASAPI 输入）。</param>
    /// <param name="systemDeviceId">系统声采集设备 ID（空=默认回放设备）。</param>
    /// <param name="micDeviceId">麦克风采集设备 ID（空=默认录音设备）。</param>
    /// <param name="error">失败原因。</param>
    public bool Initialize(string bundleRoot, uint fps, uint width, uint height,
        string videoEncoderId, int videoBitrateKbps, int audioKbps, bool includeSystem, bool includeMic,
        int systemVol, int micVol, string systemDeviceId, string micDeviceId, out string error)
    {
        error = "";
        _bundleRoot = bundleRoot;
        _systemDeviceId = systemDeviceId ?? "";
        _micDeviceId = micDeviceId ?? "";
        Width = (int)width;
        Height = (int)height;

        var binDir = Path.Combine(_bundleRoot, "bin", "64bit");
        var pluginBin = Path.Combine(_bundleRoot, "obs-plugins", "64bit");
        var pluginData = Path.Combine(_bundleRoot, "data", "obs-plugins");
        var coreData = Path.Combine(_bundleRoot, "data");

        if (!Directory.Exists(binDir)) { error = $"bundle 内核目录缺失：{binDir}"; return false; }

        Environment.SetEnvironmentVariable("PATH", binDir + ";" + Environment.GetEnvironmentVariable("PATH"));
        var swInit = Stopwatch.StartNew();

        // MTA 先于 obs_startup，避免 COM 模式告警。
        ObsNative.CoInitializeEx(IntPtr.Zero, 0u);

        if (!ObsNative.SetDllDirectory(binDir))
        {
            error = $"SetDllDirectory 失败：{Marshal.GetLastWin32Error()}";
            return false;
        }

        // 依赖预热，逐个预加载关键运行库，避免插件 LoadLibrary 报 126。
        string[] selfCheck =
        {
            "avcodec-59.dll", "avformat-59.dll", "avutil-57.dll", "swscale-6.dll",
            "swresample-4.dll", "avfilter-8.dll", "libx264-164.dll", "w32-pthreads.dll",
            "libcurl.dll", "libmbedcrypto.dll", "libmbedtls.dll", "Qt6Core.dll", "Qt6Gui.dll",
        };
        foreach (var dep in selfCheck)
        {
            if (ObsNative.LoadLibrary(dep) == IntPtr.Zero)
                Debug.WriteLine($"[obs] 预热 {dep} 失败 err={Marshal.GetLastWin32Error()}");
        }

        var lib = ObsNative.LoadLibrary(ObsNative.ObsDll);
        if (lib == IntPtr.Zero) { error = $"LoadLibrary obs.dll 失败：{Marshal.GetLastWin32Error()}"; return false; }

        if (!ObsNative.obs_startup("en-US", null, IntPtr.Zero))
        {
            error = "obs_startup 返回 false";
            return false;
        }
        LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] 打点 obs_startup+预热 {swInit.ElapsedMilliseconds}ms\n");

        // check_path 为 path+file 直拼、不补目录分隔符，末尾必须带 \，否则目录名与文件名粘连
        ObsNative.obs_add_data_path(coreData + Path.DirectorySeparatorChar);
        ObsNative.obs_add_data_path(Path.Combine(coreData, "libobs") + Path.DirectorySeparatorChar);

        var probeEffect = ObsNative.PtrUtf8(ObsNative.obs_find_data_file("default.effect"));
        LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] obs find default.effect -> {probeEffect ?? "(null)"}\n");

        var vinfo = new ObsNative.obs_video_info
        {
            graphics_module = "libobs-d3d11",
            fps_num = fps,
            fps_den = 1,
            base_width = width,
            base_height = height,
            output_width = width,
            output_height = height,
            output_format = ObsNative.VIDEO_FORMAT_BGRA,
            adapter = 0,
            gpu_conversion = false,
            colorspace = ObsNative.VIDEO_CS_DEFAULT,
            range = ObsNative.VIDEO_RANGE_FULL,
            scale_type = ObsNative.OBS_SCALE_DISABLE,
        };
        int vr = ObsNative.obs_reset_video(ref vinfo);
        if (vr != 0) { error = $"obs_reset_video={vr}（核心 shader/effect 数据未命中）"; return false; }
        LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] 打点 reset_video {swInit.ElapsedMilliseconds}ms\n");

        var ainfo = new ObsNative.obs_audio_info { samples_per_sec = 48000, speakers = ObsNative.SPEAKERS_STEREO };
        if (!ObsNative.obs_reset_audio(ref ainfo)) { error = "obs_reset_audio 失败"; return false; }
        LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] 打点 reset_audio {swInit.ElapsedMilliseconds}ms\n");

        ObsNative.obs_add_module_path(pluginBin, pluginData);
        LoadRecordPlugins(pluginBin, pluginData);
        LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] 打点 LoadPlugins {swInit.ElapsedMilliseconds}ms\n");

        if (!RegisterSource()) { error = "注册 async source 失败"; return false; }
        LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] 打点 RegisterSource {swInit.ElapsedMilliseconds}ms\n");

        _audioSamplePos = 0;
        _frameAgeSumMs = 0;
        _frameAgeMaxMs = -1;
        _frameAgeMinMs = double.MaxValue;
        _frameAgeCount = 0;
        LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] obs 初始化完成\n");

        if (!BuildScene(includeSystem, includeMic, systemVol, micVol)) { error = "原生 WASAPI 音频源/场景组合失败"; return false; }
        LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] 打点 BuildScene {swInit.ElapsedMilliseconds}ms\n");

        // 视频编码器：videoEncoderId 为逗号分隔候选（硬编优先、软编兜底），逐个 create，首个可用即生效。
        _vencSettings = ObsNative.obs_data_create();
        if (videoBitrateKbps > 0)
            ObsNative.obs_data_set_int(_vencSettings, "bitrate", videoBitrateKbps);

        // 兼容性兜底：强制每秒一个关键帧（GOP≈1s），避免成片关键帧稀疏、从头解码缺参考帧，
        // 导致部分播放器（Win11 自带播放器）重建解码器时画面停滞、音频继续（拖动进度条正常）。
        // keyint_sec 为 ffmpeg 通用编码器与原生 x264 共同识别的键；自由选项串按编码器类型分流。
        ObsNative.obs_data_set_int(_vencSettings, "keyint_sec", 1);
        var gopFrames = fps < 1 ? 30 : (int)fps;
        var encoderIds = videoEncoderId.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var id in encoderIds)
        {
            ApplyEncoderOptions(id, gopFrames);
            _venc = ObsNative.obs_video_encoder_create(id, "gconsole-v", _vencSettings, IntPtr.Zero);
            if (_venc != IntPtr.Zero)
            {
                VideoEncoderId = id;
                break;
            }
            LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] 视频编码器候选 {id} 创建失败，尝试下一候选\n");
        }
        if (_venc == IntPtr.Zero) { error = $"视频编码器全部候选创建失败: {videoEncoderId}"; return false; }
        ObsNative.obs_encoder_set_video(_venc, ObsNative.obs_get_video());
        LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] 视频编码器命中: {VideoEncoderId} 累计 {swInit.ElapsedMilliseconds}ms\n");

        // 音频编码器
        _aencSettings = ObsNative.obs_data_create();
        ObsNative.obs_data_set_int(_aencSettings, "audio_bitrate", audioKbps);
        _aenc = ObsNative.obs_audio_encoder_create("ffmpeg_aac", "gconsole-a", _aencSettings, 0, IntPtr.Zero);
        if (_aenc == IntPtr.Zero) { error = "音频编码器 ffmpeg_aac 创建失败"; return false; }
        ObsNative.obs_encoder_set_audio(_aenc, ObsNative.obs_get_audio());

        return true;
    }

    /// <summary>按编码器类型填充对应的自由选项串。三个选项键相互独立，逐候选只填自己那组，互不污染。</summary>
    private void ApplyEncoderOptions(string id, int gopFrames)
    {
        if (id.IndexOf("svt_av1", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            // SVT-AV1 私有选项走 svtav1_opts；ffmpeg_opts 对其不生效。
            ObsNative.obs_data_set_string(_vencSettings, "svtav1_opts", $"g={gopFrames}");
        }
        else if (id.IndexOf("x264", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            // 原生 x264 回退路径：关 B 帧。
            ObsNative.obs_data_set_string(_vencSettings, "x264opts", "bframes=0");
        }
        else
        {
            // ffmpeg 通用硬编/软编（nvenc / hevc_nvenc / aom_av1）：GOP 帧数兜底；
            // bf=0、b_ref_mode=0 尝试关 B 帧。部分 NVENC 私有选项 wrapper 可能不透传，被忽略不影响编码。
            ObsNative.obs_data_set_string(_vencSettings, "ffmpeg_opts", $"g={gopFrames} bf=0 b_ref_mode=0");
        }
    }

    private void LoadRecordPlugins(string pluginBin, string pluginData)
    {
        foreach (var plugin in RecordPlugins)
        {
            var dllPath = Path.Combine(pluginBin, plugin);
            if (!File.Exists(dllPath)) continue;
            var modName = Path.GetFileNameWithoutExtension(plugin);
            var dataPath = Path.Combine(pluginData, modName);
            int rc = ObsNative.obs_open_module(out var module, dllPath, dataPath);
            if (rc != 0 || module == IntPtr.Zero)
            {
                Debug.WriteLine($"[obs] open {plugin} rc={rc}");
                continue;
            }
            ObsNative.obs_init_module(module);
        }
    }

    private bool RegisterSource()
    {
        _srcNamePtr = Marshal.StringToHGlobalAnsi("GConsole Async Source");
        _srcIdPtr = Marshal.StringToHGlobalAnsi("gconsole_async");
        var info = new ObsNative.obs_source_info
        {
            id = _srcIdPtr,
            type = ObsNative.OBS_SOURCE_TYPE_INPUT,
            output_flags = ObsNative.OBS_SOURCE_ASYNC_VIDEO | ObsNative.OBS_SOURCE_AUDIO,
            get_name = Marshal.GetFunctionPointerForDelegate(_srcGetName),
            create = Marshal.GetFunctionPointerForDelegate(_srcCreate),
            destroy = Marshal.GetFunctionPointerForDelegate(_srcDestroy),
        };
        int infoSize = Marshal.SizeOf(info);
        IntPtr infoPtr = Marshal.AllocHGlobal(infoSize);
        Marshal.StructureToPtr(info, infoPtr, false);
        ObsNative.obs_register_source_s(infoPtr, (ulong)infoSize);
        Marshal.FreeHGlobal(infoPtr);

        _src = ObsNative.obs_source_create_private("gconsole_async", "gconsole-src", IntPtr.Zero);
        if (_src == IntPtr.Zero) return false;
        return true;
    }

    /// <summary>按设备 ID 构造 wasapi 源 settings；ID 为空时返回 Zero（走系统默认）。</summary>
    private static IntPtr DeviceSettings(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return IntPtr.Zero;
        var s = ObsNative.obs_data_create();
        ObsNative.obs_data_set_string(s, "device_id", deviceId);
        return s;
    }

    /// <summary>
    /// 组合场景：视频 async source + 原生 WASAPI 桌面声/麦克风源，挂到主输出通道。
    /// 音频由 obs 内核原生采集线程驱动，经全局音频总线送入音频编码器，绕开进程内 NAudio。
    /// </summary>
    private bool BuildScene(bool includeSystem, bool includeMic, int systemVol, int micVol)
    {
        _scene = ObsNative.obs_scene_create_private("gconsole-scene");
        if (_scene == IntPtr.Zero)
        {
            LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] obs scene 创建失败\n");
            return false;
        }
        ObsNative.obs_scene_add(_scene, _src);

        if (includeSystem)
        {
            var sysSettings = DeviceSettings(_systemDeviceId);
            _wasOut = ObsNative.obs_source_create("wasapi_output_capture", "gconsole-desktop-audio", sysSettings, IntPtr.Zero);
            if (sysSettings != IntPtr.Zero) ObsNative.obs_data_release(sysSettings);
            if (_wasOut != IntPtr.Zero)
            {
                ObsNative.obs_scene_add(_scene, _wasOut);
                ObsNative.obs_source_set_volume(_wasOut, Math.Max(0f, systemVol / 100f));
                ObsNative.obs_source_set_audio_active(_wasOut, true);
                LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] 原生桌面声源已挂: id={ObsNative.PtrUtf8(ObsNative.obs_source_get_id(_wasOut))} vol={systemVol} device={_systemDeviceId}\n");
            }
            else
            {
                LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] 原生桌面声源创建失败\n");
            }
        }

        if (includeMic)
        {
            var micSettings = DeviceSettings(_micDeviceId);
            _wasIn = ObsNative.obs_source_create("wasapi_input_capture", "gconsole-mic-audio", micSettings, IntPtr.Zero);
            if (micSettings != IntPtr.Zero) ObsNative.obs_data_release(micSettings);
            if (_wasIn != IntPtr.Zero)
            {
                ObsNative.obs_scene_add(_scene, _wasIn);
                ObsNative.obs_source_set_volume(_wasIn, Math.Max(0f, micVol / 100f));
                ObsNative.obs_source_set_audio_active(_wasIn, true);
                LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] 原生麦克风源已挂: id={ObsNative.PtrUtf8(ObsNative.obs_source_get_id(_wasIn))} vol={micVol} device={_micDeviceId}\n");
            }
            else
            {
                LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] 原生麦克风源创建失败\n");
            }
        }

        var sceneSrc = ObsNative.obs_scene_get_source(_scene);
        if (sceneSrc == IntPtr.Zero) { LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] scene 取源失败\n"); return false; }
        ObsNative.obs_set_output_source(0, sceneSrc);
        return true;
    }

    /// <summary>创建封装输出并启动出片。</summary>
    public bool Start(string outputPath)
    {
        _outSettings = ObsNative.obs_data_create();
        ObsNative.obs_data_set_string(_outSettings, "path", outputPath);
        ObsNative.obs_data_set_string(_outSettings, "format", "mp4");
        ObsNative.obs_data_set_bool(_outSettings, "allow_overwrite", true);

        _outp = ObsNative.obs_output_create("ffmpeg_muxer", "gconsole-out", _outSettings, IntPtr.Zero);
        if (_outp == IntPtr.Zero) { LastError = "ffmpeg_muxer 输出创建失败"; return false; }
        var swStart = Stopwatch.StartNew();

        if (_venc != IntPtr.Zero) ObsNative.obs_output_set_video_encoder(_outp, _venc);
        if (_aenc != IntPtr.Zero) ObsNative.obs_output_set_audio_encoder(_outp, _aenc, 0);

        _started = ObsNative.obs_output_start(_outp);
        LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] 打点 obs_output_start 返回={_started} 耗时={swStart.ElapsedMilliseconds}ms\n");
        if (!_started)
            LastError = ObsNative.PtrUtf8(ObsNative.obs_output_get_last_error(_outp));
        return _started;
    }

    /// <summary>推入一帧 BGRA 画面。时间戳取 obs 内核统一时钟 os_gettime_ns()，与原生 WASAPI 音频同一基准，避免音视频时间轴错位。</summary>
    public void PushFrame(byte[] bgra, int width, int height, long ticks)
    {
        if (_src == IntPtr.Zero || bgra.Length == 0) return;

        int plane = width * height * 4;
        IntPtr buf = Marshal.AllocHGlobal(plane);
        Marshal.Copy(bgra, 0, buf, Math.Min(plane, bgra.Length));

        if (_diagFrameCount == 0)
        {
            int nonBlack = 0;
            int cap = Math.Min(plane, bgra.Length);
            for (int i = 0; i < cap; i += 4)
            {
                if (bgra[i] != 0 || bgra[i + 1] != 0 || bgra[i + 2] != 0) nonBlack++;
            }
            LogWriter.Append("audio-debug.log",
                $"[{DateTime.Now:HH:mm:ss}] obs 首帧: {width}x{height} 非黑像素={nonBlack}\n");
        }
        _diagFrameCount++;

        // 帧年龄：采集时刻 ticks → 当前推入时刻（Stopwatch 同一时钟），仅累计打点，不用于时间戳换算。
        double ageMs = (Stopwatch.GetTimestamp() - ticks) * 1000.0 / Stopwatch.Frequency;
        if (ageMs < 0) ageMs = 0;
        _frameAgeCount++;
        _frameAgeSumMs += ageMs;
        if (ageMs > _frameAgeMaxMs) _frameAgeMaxMs = ageMs;
        if (ageMs < _frameAgeMinMs) _frameAgeMinMs = ageMs;

        var frame = new ObsNative.obs_source_frame
        {
            data = new IntPtr[ObsNative.MAX_AV_PLANES],
            linesize = new uint[ObsNative.MAX_AV_PLANES],
            width = (uint)width,
            height = (uint)height,
            timestamp = ObsNative.os_gettime_ns(),
            format = ObsNative.VIDEO_FORMAT_BGRA,
            full_range = true,
            color_matrix = new float[16],
            color_range_min = new float[3],
            color_range_max = new float[3],
        };
        frame.data[0] = buf;
        frame.linesize[0] = (uint)(width * 4);
        ObsNative.obs_source_output_video(_src, ref frame);
        Marshal.FreeHGlobal(buf);
    }

    /// <summary>
    /// 推入一帧 48kHz 立体声浮点样本（左右平面已分别给出，平面内为连续样本）。
    /// </summary>
    public void PushAudio(float[] left, float[] right, uint frames, long ticks)
    {
        if (_src == IntPtr.Zero || frames == 0) return;

        int f32 = (int)(frames * 4);
        IntPtr l = Marshal.AllocHGlobal(f32);
        IntPtr r = Marshal.AllocHGlobal(f32);
        Marshal.Copy(left, 0, l, (int)frames);
        Marshal.Copy(right, 0, r, (int)frames);

        int nonzero = 0;
        for (int i = 0; i < frames; i++)
        {
            if (left[i] != 0f || right[i] != 0f) nonzero++;
        }
        if (_diagAudioCount == 0)
        {
            LogWriter.Append("audio-debug.log",
                $"[{DateTime.Now:HH:mm:ss}] obs 首音频帧: frames={frames} 非零样本={nonzero}\n");
        }
        _diagAudioCount++;

        // 音频时间戳按累计样本位置推算（48kHz 音频时钟），连续单调、不受推送线程调度抖动影响；
        // 不再用推送时刻的 Stopwatch ticks，避免块间隔不均造成音频速度抖动/断续。
        ulong timestamp = (ulong)(_audioSamplePos * 1_000_000_000.0 / 48000);
        _audioSamplePos += frames;

        var au = new ObsNative.obs_source_audio
        {
            data = new IntPtr[ObsNative.MAX_AV_PLANES],
            frames = frames,
            speakers = ObsNative.SPEAKERS_STEREO,
            format = ObsNative.AUDIO_FORMAT_FLOAT_PLANAR,
            samples_per_sec = 48000,
            timestamp = timestamp,
        };
        au.data[0] = l;
        au.data[1] = r;
        ObsNative.obs_source_output_audio(_src, ref au);
        Marshal.FreeHGlobal(l);
        Marshal.FreeHGlobal(r);
    }

    /// <summary>停止出片并等待封装输出真正收尾（排空队列、flush、写完 MP4 moov、关闭文件）。</summary>
    public void Stop()
    {
        if (_outp == IntPtr.Zero) return;
        try { ObsNative.obs_output_stop(_outp); } catch { }

        // obs_output_stop 是异步通知；ffmpeg_muxer 仍需排空编码队列并写容器收尾。
        // 不等到 active 结束就 release/shutdown 会截断 MP4（moov 缺失），成片损坏或无法播放。
        // 轮询最多 3s 兜底（50ms 粒度），避免输出卡死时永久阻塞子进程。
        for (int i = 0; i < 60; i++)
        {
            try { if (!ObsNative.obs_output_active(_outp)) break; }
            catch { break; }
            Thread.Sleep(50);
        }

        if (_frameAgeCount > 0)
        {
            LogWriter.Append("audio-debug.log",
                $"[{DateTime.Now:HH:mm:ss}] 帧年龄统计: n={_frameAgeCount} 平均={_frameAgeSumMs / _frameAgeCount:F1}ms 最大={_frameAgeMaxMs:F1}ms 最小={_frameAgeMinMs:F1}ms\n");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_outp != IntPtr.Zero)
        {
            try { ObsNative.obs_output_release(_outp); } catch { }
            _outp = IntPtr.Zero;
        }
        if (_aenc != IntPtr.Zero) { ObsNative.obs_encoder_release(_aenc); _aenc = IntPtr.Zero; }
        if (_venc != IntPtr.Zero) { ObsNative.obs_encoder_release(_venc); _venc = IntPtr.Zero; }
        if (_wasOut != IntPtr.Zero) { ObsNative.obs_source_release(_wasOut); _wasOut = IntPtr.Zero; }
        if (_wasIn != IntPtr.Zero) { ObsNative.obs_source_release(_wasIn); _wasIn = IntPtr.Zero; }
        if (_scene != IntPtr.Zero) { ObsNative.obs_scene_release(_scene); _scene = IntPtr.Zero; }
        if (_src != IntPtr.Zero) { ObsNative.obs_source_release(_src); _src = IntPtr.Zero; }

        ObsNative.obs_data_release(_outSettings);
        ObsNative.obs_data_release(_aencSettings);
        ObsNative.obs_data_release(_vencSettings);

        var swShutdown = Stopwatch.StartNew();
        try { ObsNative.obs_shutdown(); } catch { }
        LogWriter.Append("audio-debug.log",
            $"[{DateTime.Now:HH:mm:ss}] [obs] obs_shutdown 耗时={swShutdown.ElapsedMilliseconds}ms\n");
    }
}
