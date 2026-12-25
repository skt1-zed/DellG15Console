using System.Diagnostics;
using System.Threading;
using ScreenCapture.NET;

namespace DellG15Console.Services;

/// <summary>
/// 基于 ScreenCapture.NET 的桌面采集后端：首选 Windows Graphics Capture（WGC，Win10 1903+，混合显卡友好），
/// 不可用时回退 DirectX11 桌面复制。采集线程在后台循环取帧，读回连续 BGRA 字节投递到有界帧队列；
/// 队列满时丢弃最旧帧，优先保证最新画面与实时性。编码层独立线程从队列取帧，采集线程不被编码背压阻塞。
/// </summary>
public sealed class ScreenCaptureBackend : IScreenCaptureBackend
{
    // 实时录制优先最新画面：缓冲只保留少量近期帧，避免队列积压把固定滞后放大（每帧约 33ms）。
    private const int MaxQueue = 3;

    private readonly int _x;
    private readonly int _y;
    private readonly int _w;
    private readonly int _h;
    private readonly bool _fullScreen;
    private readonly bool _drawCursor;
    private readonly string _displayId;

    private Thread? _thread;
    private volatile bool _running;
    private readonly ManualResetEventSlim _initDone = new(false);
    private string? _initError;

    private IScreenCaptureService? _service;
    private IScreenCapture? _screen;
    private ICaptureZone? _zone;

    private readonly Queue<CapturedFrame> _queue = new();
    private readonly object _queueLock = new();

    /// <inheritdoc />
    public int FramesProduced { get; private set; }

    /// <inheritdoc />
    public int DesktopWidth { get; private set; }

    /// <inheritdoc />
    public int DesktopHeight { get; private set; }

    /// <inheritdoc />
    public string AdapterName { get; private set; } = "";

    /// <inheritdoc />
    public int EmptyFrames { get; private set; }

    /// <summary>当前采集队列积压帧数（打点量化用）。</summary>
    public int QueueDepth { get { lock (_queueLock) return _queue.Count; } }

    /// <inheritdoc />
    public string? Error { get; private set; }

    /// <summary>
    /// 构造采集后端。
    /// </summary>
    /// <param name="x">区域模式下的物理像素横坐标。</param>
    /// <param name="y">区域模式下的物理像素纵坐标。</param>
    /// <param name="w">目标宽度（全屏=桌面宽）。</param>
    /// <param name="h">目标高度（全屏=桌面高）。</param>
    /// <param name="fullScreen">是否全屏采集。</param>
    /// <param name="drawCursor">WGC 是否把鼠标指针画进帧。</param>
    /// <param name="displayId">目标显示器 <see cref="Display.Id"/>；空或匹配不到时回落首个显示器。</param>
    public ScreenCaptureBackend(int x, int y, int w, int h, bool fullScreen, bool drawCursor = true, string displayId = "")
    {
        _x = Math.Max(0, x);
        _y = Math.Max(0, y);
        _w = Math.Max(2, w);
        _h = Math.Max(2, h);
        _fullScreen = fullScreen;
        _drawCursor = drawCursor;
        _displayId = displayId ?? "";
    }

    /// <summary>
    /// 初始化采集服务与采集会话，启动后台采集线程。失败返回 false 并记录 <see cref="Error"/>。
    /// </summary>
    public bool Start()
    {
        try
        {
            if (WGCScreenCaptureService.IsSupported())
            {
                _service = new WGCScreenCaptureService(new WGCCaptureOptions
                {
                    DrawCursor = _drawCursor,
                    ShowBorder = false,
                });
                AdapterName = "WGC";
            }
            else if (DX11ScreenCaptureService.IsSupported())
            {
                _service = new DX11ScreenCaptureService();
                AdapterName = "DX11";
            }
            else
            {
                Error = "当前系统不支持屏幕采集";
                return false;
            }

            var cards = _service.GetGraphicsCards().ToList();
            if (cards.Count == 0)
            {
                Error = "未找到可用显卡";
                Cleanup();
                return false;
            }

            // 遍历所有显卡收集显示器（混合显卡下显示器可能分散在不同 card），按选中 Id 匹配，回落首个。
            var all = new List<(GraphicsCard Card, Display Display)>();
            foreach (var gc in cards)
            {
                foreach (var d in _service.GetDisplays(gc))
                    all.Add((gc, d));
            }

            if (all.Count == 0)
            {
                Error = "未找到可用显示器";
                Cleanup();
                return false;
            }

            GraphicsCard pickedCard = default;
            Display pickedDisplay = default;
            bool matched = false;
            foreach (var p in all)
            {
                if (!string.IsNullOrEmpty(_displayId) &&
                    string.Equals(p.Display.Id?.ToString(), _displayId, StringComparison.Ordinal))
                {
                    pickedCard = p.Card;
                    pickedDisplay = p.Display;
                    matched = true;
                    break;
                }
            }
            if (!matched)
            {
                pickedCard = all[0].Card;
                pickedDisplay = all[0].Display;
            }

            var card = pickedCard;
            var display = pickedDisplay;

            DesktopWidth = display.Width;
            DesktopHeight = display.Height;
            AdapterName = $"{AdapterName} · {card.Name}";

            _screen = _service.GetScreenCapture(display);
            var region = _fullScreen
                ? new CaptureRegion(0, 0, display.Width, display.Height)
                : new CaptureRegion(_x, _y, _w, _h);
            _zone = _screen.RegisterCaptureZone(region);
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            Cleanup();
            return false;
        }

        _running = true;
        _thread = new Thread(CaptureLoop) { IsBackground = true, Name = "ScreenCaptureBackend" };
        _thread.Start();

        if (!_initDone.Wait(TimeSpan.FromSeconds(3)))
        {
            Error = "采集会话初始化超时";
            _running = false;
            Cleanup();
            return false;
        }
        if (_initError is not null)
        {
            Error = _initError;
            Cleanup();
            return false;
        }
        return true;
    }

    /// <inheritdoc />
    public bool TryDequeue(int timeoutMs, out CapturedFrame? frame)
    {
        lock (_queueLock)
        {
            var sw = Stopwatch.StartNew();
            while (_queue.Count == 0)
            {
                var remain = timeoutMs - (int)sw.ElapsedMilliseconds;
                if (remain <= 0)
                {
                    frame = null;
                    return false;
                }
                Monitor.Wait(_queueLock, remain);
            }
            frame = _queue.Dequeue();
            return true;
        }
    }

    private void CaptureLoop()
    {
        _initDone.Set();
        int index = 0;
        bool firstFrame = true;

        while (_running)
        {
            CaptureResult result;
            try
            {
                result = _screen!.CaptureScreen();
            }
            catch (Exception ex)
            {
                _initError ??= ex.Message;
                Error = ex.Message;
                break;
            }

            if (result == CaptureResult.NewFrame || firstFrame)
            {
                try
                {
                    using var f = _zone!.AcquireFrame();
                    if (f.Width > 0 && f.Height > 0)
                    {
                        DesktopWidth = f.Width;
                        DesktopHeight = f.Height;
                        // 探针已核实：RawBuffer 行连续、BGRA 字节序，可直接整体拷贝。
                        var bytes = f.RawBuffer.ToArray();
                        Enqueue(new CapturedFrame(bytes, f.Width, f.Height,
                            Stopwatch.GetTimestamp(), index++));
                        FramesProduced++;
                        firstFrame = false;
                    }
                }
                catch (Exception ex)
                {
                    Error = ex.Message;
                }
            }
            else
            {
                EmptyFrames++;
            }

            Thread.Sleep(5);
        }
    }

    private void Enqueue(CapturedFrame frame)
    {
        lock (_queueLock)
        {
            while (_queue.Count >= MaxQueue)
                _queue.Dequeue(); // 队列满：丢弃最旧帧，保留最新画面
            _queue.Enqueue(frame);
            Monitor.Pulse(_queueLock);
        }
    }

    public void Dispose()
    {
        _running = false;
        if (_thread is not null && _thread.IsAlive)
            _thread.Join(1000);
        Cleanup();
    }

    private void Cleanup()
    {
        lock (_queueLock) { _queue.Clear(); Monitor.PulseAll(_queueLock); }

        try { if (_zone is not null) _screen?.UnregisterCaptureZone(_zone); } catch { }
        _zone = null;
        try { (_screen as IDisposable)?.Dispose(); } catch { }
        _screen = null;
        try { (_service as IDisposable)?.Dispose(); } catch { }
        _service = null;
    }
}
