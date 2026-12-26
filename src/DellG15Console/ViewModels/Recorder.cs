using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DellG15Console.Services;

namespace DellG15Console.ViewModels;

/// <summary>录屏页：包装桌面录制引擎，页面直接绑定到 <see cref="Recorder"/>。</summary>
public sealed class RecorderViewModel : ObservableObject, IDisposable
{
    private PreviewCaptureService? _preview;
    private DispatcherTimer? _previewTimer;
    private BitmapSource? _previewBitmap;
    private bool _active;

    public RecorderViewModel(ScreenRecorderService recorder, SensorHub sensors)
    {
        Recorder = recorder;
        Sensors = sensors;
    }

    public ScreenRecorderService Recorder { get; }

    public SensorHub Sensors { get; }

    /// <summary>预览区最新一帧画面（后台低帧率回显）。</summary>
    public BitmapSource? PreviewBitmap
    {
        get => _previewBitmap;
        private set => Set(ref _previewBitmap, value);
    }

    /// <summary>
    /// 激活录屏页：启动一路低帧率桌面预览抓屏。仅在页面可见且窗口处于前台时调用，
    /// 避免一路全屏 WGC/DX11 抓屏线程在后台空跑抢时间片与桌面复制通路。
    /// </summary>
    public void Activate()
    {
        if (_active) return;
        _active = true;
        Recorder.EnsureBuilt();

        try
        {
            _preview ??= new PreviewCaptureService(Recorder.ScreenWidth, Recorder.ScreenHeight);
            if (_preview.Start())
            {
                _previewTimer ??= new DispatcherTimer(DispatcherPriority.Background)
                {
                    Interval = TimeSpan.FromMilliseconds(250)
                };
                _previewTimer.Tick -= OnPreviewTick;
                _previewTimer.Tick += OnPreviewTick;
                _previewTimer.Start();
                return;
            }

            // 启动失败：释放残留，避免下次复用一次性会话状态
            _preview.Dispose();
            _preview = null;
        }
        catch
        {
            _preview?.Dispose();
            _preview = null;
            _previewTimer?.Stop();
        }
    }

    /// <summary>停用录屏页：停掉预览定时器并释放抓屏后端（捕获会话/线程一并回收）。</summary>
    public void Deactivate()
    {
        _active = false;
        _previewTimer?.Stop();
        _preview?.Dispose();
        _preview = null;
        PreviewBitmap = null;
    }

    private void OnPreviewTick(object? sender, EventArgs e)
    {
        if (_preview is null) return;
        if (_preview.TryGetLatest(out var bitmap))
            PreviewBitmap = bitmap;
    }

    public void Dispose() => Deactivate();
}
