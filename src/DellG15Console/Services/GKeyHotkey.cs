using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace DellG15Console.Services;

/// <summary>
/// 机身 G 键热键。
///
/// 背景：G15 的 G 键在很多机器上不是"固件直接改档位"，而是被 BIOS/AWCC 的服务转成一次普通按键事件，
/// 没装 AWCC 时按下去什么动静都没有。所以这里用 WH_KEYBOARD_LL 抓按键，
/// 让用户按一次把"按下 G 键时系统看到的那个键"记下来（学习），以后按它就切 G 模式。
///
/// 设计约束：
///   · 绝不吞键：钩子只观察，始终 CallNextHookEx，不影响其它程序的 F 键功能。
///   · 学习时只认第一个"非修饰键"，避免误记 Shift/Ctrl。
///   · 配置存在 %LOCALAPPDATA%\DellG15Console\gkey.json，删掉文件即解除绑定。
/// </summary>
internal sealed class GKeyHotkey : IDisposable
{
    private const int WhKeyboardLl = 13;
    private const int WmKeyDown = 0x0100;
    private const int WmSysKeyDown = 0x0104;
    private const int LlkhfExtended = 0x01;

    private static readonly HashSet<int> ModifierKeys = new()
    {
        0x10, 0x11, 0x12,        // Shift / Ctrl / Alt
        0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5,  // 左右 Shift/Ctrl/Alt
        0x5B, 0x5C               // Win
    };

    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct
    {
        public uint VkCode;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    private readonly object _gate = new();
    private readonly HookProc _proc;   // 必须字段持有，否则委托被回收会导致钩子回调野指针
    private IntPtr _hook = IntPtr.Zero;
    private bool _disposed;

    public GKeyHotkey()
    {
        _proc = HookCallback;
        Load();
    }

    /// <summary>记录下来的组合：vk + scan + extended（区分同一 VK 的不同物理键）。</summary>
    private (int Vk, int Scan, bool Extended)? Signature { get; set; }

    /// <summary>是否正在等用户按一下 G 键。</summary>
    public bool IsLearning { get; private set; }

    public string Status { get; private set; } = "未绑定";

    public event Action? Pressed;
    public event Action? StatusChanged;

    public void Start()
    {
        if (_hook != IntPtr.Zero) return;

        _hook = SetWindowsHookEx(WhKeyboardLl, _proc, GetModuleHandle(null), 0);

        if (_hook == IntPtr.Zero)
        {
            Status = "键盘钩子安装失败，G 键快捷键不可用";
            StatusChanged?.Invoke();
            return;
        }

        RefreshStatus();
    }

    /// <summary>开始学习：下一次按下的非修饰键会被记成 G 键。</summary>
    public void BeginLearn()
    {
        IsLearning = true;
        Status = "请按一下机身 G 键…";
        StatusChanged?.Invoke();
    }

    public void Clear()
    {
        Signature = null;
        IsLearning = false;
        Save();
        RefreshStatus();
    }

    private void RefreshStatus()
    {
        Status = Signature is { } sig
            ? $"已绑定：VK 0x{sig.Vk:X2} / Scan 0x{sig.Scan:X2}{(sig.Extended ? " / Extended" : "")}（按一下切换 G 模式）"
            : "未绑定：点“学习 G 键”再按一下机身上的 G 键";

        StatusChanged?.Invoke();
    }

    private IntPtr HookCallback(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && !_disposed)
        {
            var message = wParam.ToInt32();

            if (message is WmKeyDown or WmSysKeyDown)
            {
                var info = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
                HandleKey((int)info.VkCode, (int)info.ScanCode, (info.Flags & LlkhfExtended) != 0);
            }
        }

        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    private void HandleKey(int vk, int scan, bool extended)
    {
        lock (_gate)
        {
            if (ModifierKeys.Contains(vk)) return;

            if (IsLearning)
            {
                IsLearning = false;
                Signature = (vk, scan, extended);
                Save();
                RefreshStatus();
                return;
            }

            if (Signature is { } sig && sig.Vk == vk && sig.Scan == scan && sig.Extended == extended)
            {
                Pressed?.Invoke();
            }
        }
    }

    // ---------------- 配置 ----------------

    private static string ConfigPath
    {
        get
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DellG15Console");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "gkey.json");
        }
    }

    private sealed class Config
    {
        public int Vk { get; set; } = -1;
        public int Scan { get; set; } = -1;
        public bool Extended { get; set; }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(ConfigPath)) return;

            var config = JsonSerializer.Deserialize<Config>(File.ReadAllText(ConfigPath));
            if (config is null || config.Vk < 0) return;

            Signature = (config.Vk, config.Scan, config.Extended);
        }
        catch
        {
            // 配置文件坏了就当没绑定
        }
    }

    private void Save()
    {
        try
        {
            if (Signature is not { } sig)
            {
                if (File.Exists(ConfigPath)) File.Delete(ConfigPath);
                return;
            }

            var json = JsonSerializer.Serialize(new Config
            {
                Vk = sig.Vk,
                Scan = sig.Scan,
                Extended = sig.Extended
            });
            // 先写同目录临时文件再原子替换，避免半截 JSON
            var tmp = ConfigPath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, ConfigPath, overwrite: true);
        }
        catch
        {
            // 存不下来只影响下次启动，不影响本次使用
            try { if (File.Exists(ConfigPath + ".tmp")) File.Delete(ConfigPath + ".tmp"); } catch { }
        }
    }

    public void Dispose()
    {
        _disposed = true;

        if (_hook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }
    }
}