namespace DellG15Console.Services;

/// <summary>
/// 桌面采集后端抽象：采集线程投递 BGRA 帧，编码线程按统一时间轴消费。
/// 现有 DXGI 后端与新的 WGC/DX11 后端都实现该接口，编码管线只依赖此抽象。
/// </summary>
public interface IScreenCaptureBackend : IDisposable
{
    /// <summary>启动采集；失败返回 false 并写入 <see cref="Error"/>。</summary>
    bool Start();

    /// <summary>编码线程取一帧；超时返回 false。队列空时由编码线程重复上一帧保持恒定帧率。</summary>
    bool TryDequeue(int timeoutMs, out CapturedFrame? frame);

    /// <summary>采集线程已投递的帧数（诊断用）。</summary>
    int FramesProduced { get; }

    /// <summary>首帧探测到的桌面物理宽（诊断 / 与编码进程 video_size 对齐用）。</summary>
    int DesktopWidth { get; }

    /// <summary>首帧探测到的桌面物理高（诊断 / 与编码进程 video_size 对齐用）。</summary>
    int DesktopHeight { get; }

    /// <summary>所用采集后端 / 适配器友好名（诊断用）。</summary>
    string AdapterName { get; }

    /// <summary>最近一次采集未拿到新帧的计数（诊断用）。</summary>
    int EmptyFrames { get; }

    /// <summary>当前采集队列积压帧数（打点量化用）。</summary>
    int QueueDepth { get; }

    /// <summary>启动或采集过程中的错误信息；成功启动后为空。</summary>
    string? Error { get; }
}
