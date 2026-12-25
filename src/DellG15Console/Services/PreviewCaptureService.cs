using System.Windows.Media.Imaging;

namespace DellG15Console.Services;

/// <summary>
/// 主界面预览专用采集：与录制隔离子进程完全独立，只在主进程跑一路低帧率桌面抓取，
/// 把最新 BGRA 帧转成 <see cref="BitmapSource"/> 回显到预览区，不进入录制管线。
/// </summary>
public sealed class PreviewCaptureService : IDisposable
{
    private readonly ScreenCaptureBackend _backend;
    private CapturedFrame? _latest;
    private readonly object _lock = new();
    private bool _started;

    public PreviewCaptureService(int screenW, int screenH)
    {
        _backend = new ScreenCaptureBackend(0, 0, screenW, screenH, fullScreen: true);
    }

    public string? Error { get; private set; }

    public bool Start()
    {
        if (_started) return true;
        _started = _backend.Start();
        if (!_started) Error = _backend.Error;
        return _started;
    }

    /// <summary>取队列里最新一帧；排空中间的旧帧。无新帧返回 false。</summary>
    public bool TryGetLatest(out BitmapSource? bitmap)
    {
        bitmap = null;
        if (!_started) return false;

        CapturedFrame? latest = null;
        while (_backend.TryDequeue(5, out var frame))
        {
            if (frame is not null) latest = frame;
        }

        if (latest is null) return false;
        lock (_lock)
        {
            _latest = latest;
        }

        var stride = latest.Width * 4;
        bitmap = BitmapSource.Create(latest.Width, latest.Height, 96, 96,
            System.Windows.Media.PixelFormats.Bgra32, null, latest.Bgra, stride);
        return true;
    }

    public void Dispose()
    {
        _backend.Dispose();
        lock (_lock) { _latest = null; }
    }
}
