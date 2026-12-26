using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace DellG15Console.Services;

/// <summary>
/// 帧画幅缩放器：把采集到的原始 BGRA 帧等比缩放（contain）到目标输出画幅，
/// 比例不一致时居中补黑边，口径与旧 ffmpeg 管线
/// <c>scale=outW:outH:force_original_aspect_ratio=decrease,pad=...</c> 一致。
/// 采集侧仍抓桌面/区域原始帧保证画质，仅在喂给 obs 编码器前落到输出尺寸，
/// obs 画布与编码器输出尺寸相同，直通不做二次缩放。
/// </summary>
internal sealed class FrameScaler
{
    private readonly int _outW;
    private readonly int _outH;
    // 输出缓冲复用：画幅固定，缩放帧逐帧填回同一数组，避免每帧 new 整块 BGRA 缓冲。
    // 调用方在 PushFrame 内 Marshal.Copy 走后即不再持有本缓冲，串行缩放可安全复用。
    private byte[]? _dst;

    public FrameScaler(int outW, int outH)
    {
        _outW = Math.Max(2, AlignEven(outW));
        _outH = Math.Max(2, AlignEven(outH));
    }

    public int OutW => _outW;
    public int OutH => _outH;

    /// <summary>
    /// 缩放一帧到目标画幅。原始尺寸已与目标一致时直通返回，零拷贝零开销。
    /// </summary>
    public (byte[] Bgra, int W, int H) Scale(byte[] src, int sw, int sh)
    {
        if (sw == _outW && sh == _outH) return (src, _outW, _outH);
        if (sw < 2 || sh < 2 || src.Length < sw * sh * 4) return (src, sw, sh);

        using var srcBmp = new Bitmap(sw, sh, PixelFormat.Format32bppArgb);
        var srcLock = srcBmp.LockBits(new Rectangle(0, 0, sw, sh), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            int row = sw * 4;
            for (int y = 0; y < sh; y++)
                Marshal.Copy(src, y * row, IntPtr.Add(srcLock.Scan0, y * srcLock.Stride), row);
        }
        finally
        {
            srcBmp.UnlockBits(srcLock);
        }

        // contain：等比缩放到完整放进目标画幅，剩余区域居中补黑边。
        double scale = Math.Min((double)_outW / sw, (double)_outH / sh);
        int dw = Math.Max(2, (int)Math.Round(sw * scale));
        int dh = Math.Max(2, (int)Math.Round(sh * scale));
        int dx = (_outW - dw) / 2;
        int dy = (_outH - dh) / 2;

        using var dstBmp = new Bitmap(_outW, _outH, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(dstBmp))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Black);
            g.DrawImage(srcBmp, new Rectangle(dx, dy, dw, dh), new Rectangle(0, 0, sw, sh), GraphicsUnit.Pixel);
        }

        var dstLock = dstBmp.LockBits(new Rectangle(0, 0, _outW, _outH), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var dstSize = _outW * _outH * 4;
            _dst ??= new byte[dstSize];
            var dst = _dst;
            int row = _outW * 4;
            for (int y = 0; y < _outH; y++)
                Marshal.Copy(IntPtr.Add(dstLock.Scan0, y * dstLock.Stride), dst, y * row, row);
            return (dst, _outW, _outH);
        }
        finally
        {
            dstBmp.UnlockBits(dstLock);
        }
    }

    private static int AlignEven(int x) => (x / 2) * 2;
}
