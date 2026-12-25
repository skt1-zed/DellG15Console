using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace DellG15Console.Services;

/// <summary>
/// 基于 DXGI 桌面复制（Desktop Duplication）的应用内抓屏采集：采集线程在后台循环获取桌面帧，
/// 经 staging 纹理读回 BGRA 字节后投递到有界帧队列；编码层独立线程从队列取帧，采集线程不被编码背压阻塞。
/// 队列满时丢弃最旧帧，优先保证最新画面与实时性。
/// </summary>
public sealed class DxgiScreenCapture : IDisposable
{
    private const int MaxQueue = 10;

    private readonly int _x;
    private readonly int _y;
    private readonly int _w;
    private readonly int _h;
    private readonly int _fps;
    private readonly bool _fullScreen;

    private Thread? _thread;
    private volatile bool _running;
    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDXGIOutputDuplication? _duplication;
    private ID3D11Texture2D? _staging;

    private readonly ManualResetEventSlim _initDone = new(false);
    private string? _initError;

    private byte[]? _latest;
    private int _latestW;
    private int _latestH;

    private readonly Queue<CapturedFrame> _queue = new();
    private readonly object _queueLock = new();

    /// <summary>采集线程已投递的帧数（诊断用）。</summary>
    public int FramesProduced { get; private set; }

    /// <summary>首帧探测到的桌面物理宽高（诊断 / 与编码进程 video_size 对齐用）。</summary>
    public int DesktopWidth { get; private set; }

    /// <summary>首帧探测到的桌面物理高（诊断 / 与编码进程对齐用）。</summary>
    public int DesktopHeight { get; private set; }

    /// <summary>所用适配器友好名（诊断用）。</summary>
    public string AdapterName { get; private set; } = "";

    /// <summary>最近一次 Acquire 空帧计数（诊断用：长时间为 0 说明桌面复制拿不到帧）。</summary>
    public int EmptyFrames { get; private set; }

    /// <summary>启动或采集过程中的错误信息；成功启动后为空。</summary>
    public string? Error { get; private set; }

    /// <summary>
    /// 构造采集器。
    /// </summary>
    /// <param name="x">区域模式下的物理像素横坐标。</param>
    /// <param name="y">区域模式下的物理像素纵坐标。</param>
    /// <param name="w">目标宽度（全屏=桌面宽）。</param>
    /// <param name="h">目标高度（全屏=桌面高）。</param>
    /// <param name="fps">目标帧率（预留，采集节奏由编码线程按帧率出帧）。</param>
    /// <param name="fullScreen">是否全屏采集。</param>
    public DxgiScreenCapture(int x, int y, int w, int h, int fps, bool fullScreen)
    {
        _x = Math.Max(0, x);
        _y = Math.Max(0, y);
        _w = Math.Max(2, w);
        _h = Math.Max(2, h);
        _fps = Math.Clamp(fps, 1, 120);
        _fullScreen = fullScreen;
    }

    /// <summary>
    /// 启动采集线程；D3D11 设备与桌面复制句柄都在采集线程内创建，保证 immediate context 的线程亲和性。
    /// 失败返回 false 并记录 <see cref="Error"/>。
    /// </summary>
    public bool Start()
    {
        _running = true;
        _thread = new Thread(CaptureLoop) { IsBackground = true, Name = "DxgiScreenCapture" };
        _thread.Start();

        if (!_initDone.Wait(TimeSpan.FromSeconds(3)))
        {
            Error = "D3D11 / 桌面复制初始化超时";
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

    /// <summary>
    /// 编码线程取一帧；超时返回 false。队列空时由编码线程重复上一帧保持恒定帧率。
    /// </summary>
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

    /// <summary>在采集线程内创建 D3D11 设备、适配器与桌面复制句柄。</summary>
    private void InitDevice()
    {
        IDXGIAdapter? defaultAdapter = null;
        var featureLevels = System.Array.Empty<FeatureLevel>();
        var hr = D3D11.D3D11CreateDevice(
            defaultAdapter, DriverType.Hardware, DeviceCreationFlags.BgraSupport, featureLevels,
            out _device, out _context);
        if (_device is null || _context is null)
            throw new InvalidOperationException("D3D11 设备创建失败（" + hr + "）");

        var dxgiDevice = _device.QueryInterface<IDXGIDevice>();
        var adapter = dxgiDevice.GetAdapter();
        try
        {
            var desc = adapter.Description;
            AdapterName = desc.Description;
        }
        catch { AdapterName = "(适配器名读取失败)"; }
        adapter.EnumOutputs(0, out var output);
        var output1 = output.QueryInterface<IDXGIOutput1>();
        _duplication = output1.DuplicateOutput(_device);
    }

    private void CaptureLoop()
    {
        try
        {
            InitDevice();
        }
        catch (Exception ex)
        {
            _initError = ex.Message;
            _initDone.Set();
            return;
        }
        _initDone.Set();

        int index = 0;
        while (_running)
        {
            if (_duplication is not null)
            {
                try
                {
                    _duplication.AcquireNextFrame(50, out _, out var resource);
                    if (resource is not null)
                    {
                        try
                        {
                            UpdateLatest(resource);
                        }
                        finally
                        {
                            _duplication.ReleaseFrame();
                            resource.Dispose();
                        }

                        if (_latest is not null)
                        {
                            var frame = new CapturedFrame((byte[])_latest.Clone(), _latestW, _latestH,
                                Stopwatch.GetTimestamp(), index++);
                            Enqueue(frame);
                            FramesProduced++;
                        }
                    }
                    else
                    {
                        EmptyFrames++;
                        Thread.Sleep(5);
                    }
                }
                catch (Exception ex)
                {
                    Error = ex.Message;
                    break;
                }
            }
            else
            {
                Thread.Sleep(5);
            }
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

    private void UpdateLatest(IDXGIResource resource)
    {
        if (_device is null || _context is null) return;

        var desktop = resource.QueryInterface<ID3D11Texture2D>();
        var srcDesc = desktop.Description;
        int srcW = (int)srcDesc.Width;
        int srcH = (int)srcDesc.Height;
        DesktopWidth = srcW;
        DesktopHeight = srcH;

        if (_staging is null)
        {
            var desc = srcDesc;
            desc.Usage = ResourceUsage.Staging;
            desc.BindFlags = BindFlags.None;
            desc.CPUAccessFlags = CpuAccessFlags.Read;
            desc.MiscFlags = ResourceOptionFlags.None;
            _staging = _device.CreateTexture2D(in desc);
        }

        _context.CopyResource(_staging, desktop);
        _context.Map(_staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out var mapped);
        try
        {
            int outW = _fullScreen ? srcW : _w;
            int outH = _fullScreen ? srcH : _h;
            int srcX = _fullScreen ? 0 : _x;
            int srcY = _fullScreen ? 0 : _y;

            // 区域越界保护
            if (srcX + outW > srcW) outW = Math.Max(2, srcW - srcX);
            if (srcY + outH > srcH) outH = Math.Max(2, srcH - srcY);

            var dest = new byte[outW * outH * 4];
            int rowBytes = outW * 4;
            int pitch = (int)mapped.RowPitch;

            if (pitch == rowBytes)
            {
                // 行连续无额外对齐：整块一次性拷贝，省去逐行 Marshal.Copy 调用
                Marshal.Copy(mapped.DataPointer, dest, 0, dest.Length);
            }
            else
            {
                for (int row = 0; row < outH; row++)
                {
                    IntPtr src = IntPtr.Add(mapped.DataPointer, (srcY + row) * pitch + srcX * 4);
                    Marshal.Copy(src, dest, row * rowBytes, rowBytes);
                }
            }

            _latest = dest;
            _latestW = outW;
            _latestH = outH;
        }
        finally
        {
            _context.Unmap(_staging, 0, 0);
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
        _staging?.Dispose();
        _staging = null;
        _duplication?.Dispose();
        _duplication = null;
        _context?.Dispose();
        _context = null;
        _device?.Dispose();
        _device = null;
    }
}
