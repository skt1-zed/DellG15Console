using System;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace DellG15Console.Services;

/// <summary>
/// 主进程内轻量只读电平监听：只计算桌面声 / 麦克风峰值电平（0–1），不落盘、不喂编码。
/// 历史经验：主进程复杂托管环境下 WASAPI 回路可能在数秒后停止出包；
/// 本服务在正式录制开始后即停止，避免与隔离子进程抢会话；无新样本时电平由 <see cref="Tick"/> 衰减归零。
/// </summary>
public sealed class AudioLevelMeterService : IDisposable
{
    private WasapiCapture? _sys;
    private WasapiCapture? _mic;
    private double _sysPeak;
    private double _micPeak;
    private double _sysHold;
    private double _micHold;
    private int _sysCallbacks;
    private int _micCallbacks;
    private double _sysPeakMax;
    private double _micPeakMax;
    private string _sysFormat = "-";
    private string _micFormat = "-";
    private string _sysDevice = "-";
    private string _micDevice = "-";

    /// <summary>重新打开两路只读回路；按当前音频模式决定是否包含桌面声 / 麦克风。</summary>
    public void Start(bool includeSystem, bool includeMic)
    {
        Stop();
        _sysCallbacks = _micCallbacks = 0;
        _sysPeakMax = _micPeakMax = 0;
        try
        {
            var enumerator = new MMDeviceEnumerator();
            try { _sysDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).FriendlyName; }
            catch { _sysDevice = "枚举失败"; }
            try { _micDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia).FriendlyName; }
            catch { _micDevice = "枚举失败"; }

            if (includeSystem)
            {
                _sys = new WasapiLoopbackCapture();
                _sysFormat = FormatDesc(_sys.WaveFormat);
                var sys = _sys;
                sys.DataAvailable += (_, e) =>
                {
                    _sysCallbacks++;
                    var p = Peak(e.Buffer, e.BytesRecorded, sys.WaveFormat);
                    _sysPeak = Math.Max(_sysPeak, p);
                    _sysPeakMax = Math.Max(_sysPeakMax, p);
                };
                sys.StartRecording();
            }

            if (includeMic)
            {
                _mic = new WasapiCapture();
                _micFormat = FormatDesc(_mic.WaveFormat);
                var mic = _mic;
                mic.DataAvailable += (_, e) =>
                {
                    _micCallbacks++;
                    var p = Peak(e.Buffer, e.BytesRecorded, mic.WaveFormat);
                    _micPeak = Math.Max(_micPeak, p);
                    _micPeakMax = Math.Max(_micPeakMax, p);
                };
                mic.StartRecording();
            }
        }
        catch
        {
            // 电平监听失败不阻塞主界面；电平条保持 0。
            Stop();
        }
    }

    /// <summary>诊断：两路回调次数与历史峰值，判断回路是否真的出包。</summary>
    public (int SysCb, double SysMax, string SysFmt, string SysDev, int MicCb, double MicMax, string MicFmt, string MicDev) Diagnostics() =>
        (_sysCallbacks, _sysPeakMax, _sysFormat, _sysDevice, _micCallbacks, _micPeakMax, _micFormat, _micDevice);

    private static string FormatDesc(WaveFormat? f) => f is null
        ? "-"
        : $"{f.Encoding} {f.SampleRate}Hz {f.Channels}ch {f.BitsPerSample}bit";

    /// <summary>关闭两路回路并清零峰值。</summary>
    public void Stop()
    {
        TryStop(ref _sys);
        TryStop(ref _mic);
        _sysPeak = _micPeak = _sysHold = _micHold = 0;
    }

    /// <summary>UI 定时器调用：实时峰值向 0 衰减，峰值保持线缓慢回落；返回两路实时值与保持值（0–1）。</summary>
    public (double Sys, double SysHold, double Mic, double MicHold) Tick()
    {
        _sysPeak = Math.Max(0, _sysPeak * 0.7);
        _micPeak = Math.Max(0, _micPeak * 0.7);
        // 峰值保持：新高即覆盖，否则以更慢的速率回落，呈现必剪那种白线停在高位再缓慢下降的效果。
        _sysHold = Math.Max(_sysPeak, _sysHold * 0.92);
        _micHold = Math.Max(_micPeak, _micHold * 0.92);
        return (_sysPeak, _sysHold, _micPeak, _micHold);
    }

    private static void TryStop(ref WasapiCapture? cap)
    {
        if (cap is null) return;
        try { cap.StopRecording(); } catch { /* 已停止 */ }
        try { cap.Dispose(); } catch { /* 释放容错 */ }
        cap = null;
    }

    private static double Peak(byte[] buffer, int bytes, WaveFormat? format)
    {
        if (format is null || bytes <= 0) return 0;

        int ch = Math.Max(1, format.Channels);
        int width = Math.Max(1, format.BitsPerSample / 8);
        bool isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat;
        int frames = bytes / (ch * width);
        double peak = 0;

        for (int f = 0; f < frames; f++)
        {
            int basePos = f * ch * width;
            for (int c = 0; c < ch; c++)
            {
                int pos = basePos + c * width;
                float s = isFloat
                    ? BitConverter.ToSingle(buffer, pos)
                    : format.BitsPerSample == 16
                        ? (short)BitConverter.ToInt16(buffer, pos) / 32768f
                        : BitConverter.ToInt32(buffer, pos) / 2147483648f;
                var a = Math.Abs(s);
                if (a > peak) peak = a;
            }
        }

        return peak > 1 ? 1 : peak;
    }

    public void Dispose() => Stop();
}
