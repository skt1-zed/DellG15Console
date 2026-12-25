namespace DellG15Console.Services;

/// <summary>
/// 一次抓屏产出的一帧画面（BGRA 字节序，行连续）。帧由采集线程投递，编码层按统一时间轴消费。
/// </summary>
public sealed class CapturedFrame
{
    public CapturedFrame(byte[] bgra, int width, int height, long ticks, int frameIndex)
    {
        Bgra = bgra;
        Width = width;
        Height = height;
        Ticks = ticks;
        FrameIndex = frameIndex;
    }

    /// <summary>BGRA 像素字节，长度 = Width * Height * 4。</summary>
    public byte[] Bgra { get; }

    public int Width { get; }
    public int Height { get; }

    /// <summary>帧投递时刻（<see cref="Stopwatch.GetTimestamp"/>），对齐基准用。</summary>
    public long Ticks { get; }

    public int FrameIndex { get; }
}
