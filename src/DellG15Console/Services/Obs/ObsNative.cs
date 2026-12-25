using System.Runtime.InteropServices;

namespace DellG15Console.Services.Obs;

/// <summary>
/// libobs（OBS 29.0.2）进程内 P/Invoke 绑定层。
/// 布局与探针 tests\ObsInprocProbe 已对齐；编码/封装/音视频时间轴由 libobs 内核统一调度。
/// 注意：obs.dll 本体可由 SetDllDirectory 任意目录加载，但核心 shader/effect 数据按
/// 可执行文件(exe)所在目录的 ../../data/libobs 两级相对路径解析（见经验 obs-inproc-probe）。
/// </summary>
internal static class ObsNative
{
    public const string ObsDll = "obs.dll";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool SetDllDirectory(string lpPathName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr LoadLibrary(string lpFileName);

    [DllImport("ole32.dll")]
    public static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    // ---- 内核生命周期 ----

    [DllImport(ObsDll, CharSet = CharSet.Ansi, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr obs_get_version_string();

    [DllImport(ObsDll, CharSet = CharSet.Ansi, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool obs_startup(string locale, string? moduleConfigPath, IntPtr profilerStore);

    [DllImport(ObsDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void obs_shutdown();

    [DllImport(ObsDll, CharSet = CharSet.Ansi, CallingConvention = CallingConvention.Cdecl)]
    public static extern void obs_add_module_path(string bin, string data);

    [DllImport(ObsDll, CharSet = CharSet.Ansi, CallingConvention = CallingConvention.Cdecl)]
    public static extern void obs_add_data_path(string path);

    [DllImport(ObsDll, CharSet = CharSet.Ansi, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr obs_find_data_file(string file);

    [DllImport(ObsDll, CharSet = CharSet.Ansi, CallingConvention = CallingConvention.Cdecl)]
    public static extern int obs_open_module(out IntPtr module, string path, string dataPath);

    [DllImport(ObsDll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool obs_init_module(IntPtr module);

    [DllImport(ObsDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void obs_log_loaded_modules();

    // ---- 媒体上下文 ----

    [DllImport(ObsDll, CharSet = CharSet.Ansi, CallingConvention = CallingConvention.Cdecl)]
    public static extern int obs_reset_video(ref obs_video_info ovi);

    [DllImport(ObsDll, CharSet = CharSet.Ansi, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool obs_reset_audio(ref obs_audio_info oai);

    [DllImport(ObsDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr obs_get_video();

    [DllImport(ObsDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr obs_get_audio();

    /// <summary>obs 内核统一时钟（系统启动以来的纳秒，单调递增）；音视频时间戳必须用同一基准。</summary>
    [DllImport(ObsDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern ulong os_gettime_ns();

    // ---- 编码器 ----

    [DllImport(ObsDll, CharSet = CharSet.Ansi, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr obs_video_encoder_create(string id, string name, IntPtr settings, IntPtr hotkeyData);

    [DllImport(ObsDll, CharSet = CharSet.Ansi, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr obs_audio_encoder_create(string id, string name, IntPtr settings, int mixerIdx, IntPtr hotkeyData);

    [DllImport(ObsDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void obs_encoder_release(IntPtr encoder);

    [DllImport(ObsDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void obs_encoder_set_video(IntPtr encoder, IntPtr video);

    [DllImport(ObsDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void obs_encoder_set_audio(IntPtr encoder, IntPtr audio);

    // ---- 输出 ----

    [DllImport(ObsDll, CharSet = CharSet.Ansi, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr obs_output_create(string id, string name, IntPtr settings, IntPtr service);

    [DllImport(ObsDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void obs_output_release(IntPtr output);

    [DllImport(ObsDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void obs_output_set_video_encoder(IntPtr output, IntPtr encoder);

    [DllImport(ObsDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void obs_output_set_audio_encoder(IntPtr output, IntPtr encoder, int mixer);

    [DllImport(ObsDll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool obs_output_start(IntPtr output);

    [DllImport(ObsDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void obs_output_stop(IntPtr output);

    [DllImport(ObsDll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool obs_output_active(IntPtr output);

    [DllImport(ObsDll, CharSet = CharSet.Ansi, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr obs_output_get_last_error(IntPtr output);

    // ---- 配置对象 ----

    [DllImport(ObsDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr obs_data_create();

    [DllImport(ObsDll, CharSet = CharSet.Ansi, CallingConvention = CallingConvention.Cdecl)]
    public static extern void obs_data_set_string(IntPtr data, string name, string value);

    [DllImport(ObsDll, CharSet = CharSet.Ansi, CallingConvention = CallingConvention.Cdecl)]
    public static extern void obs_data_set_int(IntPtr data, string name, long value);

    [DllImport(ObsDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void obs_data_set_bool(IntPtr data, string name, [MarshalAs(UnmanagedType.I1)] bool value);

    [DllImport(ObsDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void obs_data_set_double(IntPtr data, string name, double value);

    [DllImport(ObsDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void obs_data_release(IntPtr data);

    // ---- 自定义 source ----

    [DllImport(ObsDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void obs_register_source_s(IntPtr info, ulong size);

    [DllImport(ObsDll, CharSet = CharSet.Ansi, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr obs_source_create_private(string id, string name, IntPtr settings);

    [DllImport(ObsDll, CharSet = CharSet.Ansi, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr obs_source_create(string id, string name, IntPtr settings, IntPtr hotkeyData);

    [DllImport(ObsDll, CharSet = CharSet.Ansi, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr obs_source_get_id(IntPtr source);

    [DllImport(ObsDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void obs_source_release(IntPtr source);

    [DllImport(ObsDll, CharSet = CharSet.Ansi, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr obs_scene_create_private(string name);

    [DllImport(ObsDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr obs_scene_add(IntPtr scene, IntPtr source);

    [DllImport(ObsDll, CharSet = CharSet.Ansi, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr obs_scene_get_source(IntPtr scene);

    [DllImport(ObsDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void obs_source_set_audio_active(IntPtr source, [MarshalAs(UnmanagedType.I1)] bool active);

    [DllImport(ObsDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void obs_scene_release(IntPtr scene);

    [DllImport(ObsDll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool obs_source_active(IntPtr source);

    [DllImport(ObsDll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool obs_source_audio_active(IntPtr source);

    [DllImport(ObsDll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool obs_source_audio_pending(IntPtr source);

    [DllImport(ObsDll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool obs_source_muted(IntPtr source);

    [DllImport(ObsDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern float obs_source_get_volume(IntPtr source);

    [DllImport(ObsDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void obs_source_set_volume(IntPtr source, float volume);

    [DllImport(ObsDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void obs_source_set_muted(IntPtr source, [MarshalAs(UnmanagedType.I1)] bool muted);

    [DllImport(ObsDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern ulong obs_source_get_audio_timestamp(IntPtr source);

    [DllImport(ObsDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void obs_set_output_source(uint channel, IntPtr source);

    [DllImport(ObsDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void obs_source_output_video(IntPtr source, ref obs_source_frame frame);

    [DllImport(ObsDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void obs_source_output_audio(IntPtr source, ref obs_source_audio audio);

    // ---- 常量（29.0.2） ----

    public const int VIDEO_FORMAT_BGRA = 7;
    public const int VIDEO_CS_DEFAULT = 0;
    public const int VIDEO_RANGE_DEFAULT = 0;
    public const int VIDEO_RANGE_PARTIAL = 1;
    public const int VIDEO_RANGE_FULL = 2;
    public const int OBS_SCALE_DISABLE = 0;
    public const int SPEAKERS_STEREO = 2;
    public const int AUDIO_FORMAT_FLOAT_PLANAR = 8;

    public const int OBS_SOURCE_TYPE_INPUT = 0;
    public const uint OBS_SOURCE_VIDEO = 1u << 0;
    public const uint OBS_SOURCE_AUDIO = 1u << 1;
    public const uint OBS_SOURCE_ASYNC = 1u << 2;
    public const uint OBS_SOURCE_ASYNC_VIDEO = OBS_SOURCE_ASYNC | OBS_SOURCE_VIDEO;
    public const int MAX_AV_PLANES = 8;

    // ---- 结构 ----

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct obs_video_info
    {
        [MarshalAs(UnmanagedType.LPStr)] public string graphics_module;
        public uint fps_num;
        public uint fps_den;
        public uint base_width;
        public uint base_height;
        public uint output_width;
        public uint output_height;
        public int output_format;
        public uint adapter;
        [MarshalAs(UnmanagedType.I1)] public bool gpu_conversion;
        public int colorspace;
        public int range;
        public int scale_type;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct obs_audio_info
    {
        public uint samples_per_sec;
        public int speakers;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct obs_source_frame
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = MAX_AV_PLANES)] public IntPtr[] data;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = MAX_AV_PLANES)] public uint[] linesize;
        public uint width;
        public uint height;
        public ulong timestamp;
        public int format;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public float[] color_matrix;
        [MarshalAs(UnmanagedType.I1)] public bool full_range;
        public ushort max_luminance;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 3)] public float[] color_range_min;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 3)] public float[] color_range_max;
        [MarshalAs(UnmanagedType.I1)] public bool flip;
        public byte flags;
        public byte trc;
        public long refs;
        [MarshalAs(UnmanagedType.I1)] public bool prev_frame;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct obs_source_audio
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = MAX_AV_PLANES)] public IntPtr[] data;
        public uint frames;
        public int speakers;
        public int format;
        public uint samples_per_sec;
        public ulong timestamp;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct obs_source_info
    {
        public IntPtr id;
        public int type;
        public uint output_flags;
        public IntPtr get_name;
        public IntPtr create;
        public IntPtr destroy;
        public IntPtr get_width;
        public IntPtr get_height;
        public IntPtr get_defaults;
        public IntPtr get_properties;
        public IntPtr update;
        public IntPtr activate;
        public IntPtr deactivate;
        public IntPtr show;
        public IntPtr hide;
        public IntPtr video_tick;
        public IntPtr video_render;
        public IntPtr filter_video;
        public IntPtr filter_audio;
        public IntPtr enum_active_sources;
        public IntPtr save;
        public IntPtr load;
        public IntPtr mouse_click;
        public IntPtr mouse_move;
        public IntPtr mouse_wheel;
        public IntPtr focus;
        public IntPtr key_click;
        public IntPtr filter_remove;
        public IntPtr type_data;
        public IntPtr free_type_data;
        public IntPtr audio_render;
        public IntPtr enum_all_sources;
        public IntPtr transition_start;
        public IntPtr transition_stop;
        public IntPtr get_defaults2;
        public IntPtr get_properties2;
        public IntPtr audio_mix;
        public int icon_type;
        public IntPtr media_play_pause;
        public IntPtr media_restart;
        public IntPtr media_stop;
        public IntPtr media_next;
        public IntPtr media_previous;
        public IntPtr media_get_duration;
        public IntPtr media_get_time;
        public IntPtr media_set_time;
        public IntPtr media_get_state;
        public uint version;
        public IntPtr unversioned_id;
        public IntPtr missing_files;
        public IntPtr video_get_color_space;
    }

    // ---- 委托（回调须由 static 字段保活，避免被 GC 回收） ----

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate IntPtr SourceGetNameCb(IntPtr type_data);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate IntPtr SourceCreateCb(IntPtr settings, IntPtr source);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void SourceDestroyCb(IntPtr data);

    public static string PtrUtf8(IntPtr p) =>
        p == IntPtr.Zero ? "(null)" : Marshal.PtrToStringUTF8(p) ?? "(?)";
}
