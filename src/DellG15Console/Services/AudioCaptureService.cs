using System;
using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace DellG15Console.Services;

/// <summary>
/// 单路 WASAPI 采集：把麦克风或系统声音（loopback）原始波形写入 WAV 文件。
/// 混音、重采样与音量统一交给后续 ffmpeg 合并阶段处理，这里只负责可靠落盘。
/// </summary>
public sealed class AudioCaptureService : IDisposable
{
    private WasapiCapture? _capture;
    private WaveFileWriter? _writer;
    private readonly string _wavPath;
    private long _bytesRecorded;
    private long _firstSampleTicks;
    private long _startTicks;

    public AudioCaptureService(string wavPath)
    {
        _wavPath = wavPath;
    }

    /// <summary>采集是否已成功启动。</summary>
    public bool Started { get; private set; }

    /// <summary>启动失败时的错误信息。</summary>
    public string? Error { get; private set; }

    /// <summary>采集到的波形格式（供合并阶段参考）。</summary>
    public WaveFormat? Format { get; private set; }

    /// <summary>累计写入波形字节数（不含 WAV 头）。</summary>
    public long BytesRecorded => _bytesRecorded;

    /// <summary>采集启动调用时刻（<see cref="Stopwatch.GetTimestamp"/>），对齐基准用；未启动为 0。</summary>
    public long StartTicks => _startTicks;

    /// <summary>第一份样本到达时的墙钟刻，仅作诊断；loopback 静音段可能不回调，不可作对齐基准。</summary>
    public long FirstSampleTicks => _firstSampleTicks;

    /// <summary>
    /// 启动采集。
    /// </summary>
    /// <param name="kind"><c>loopback</c> 系统声音；<c>mic</c> 麦克风。</param>
    /// <param name="deviceId">采集设备 ID；空=系统默认端点。</param>
    public bool Start(string kind, string deviceId = "")
    {
        try
        {
            var dataFlow = kind == "loopback" ? DataFlow.Render : DataFlow.Capture;
            using var enumerator = new MMDeviceEnumerator();
            MMDevice? device = null;
            if (!string.IsNullOrWhiteSpace(deviceId))
            {
                try { device = enumerator.GetDevice(deviceId); } catch { device = null; }
            }
            device ??= enumerator.GetDefaultAudioEndpoint(dataFlow, Role.Multimedia);

            _capture = kind == "loopback"
                ? new WasapiLoopbackCapture(device)
                : new WasapiCapture(device);

            Format = _capture.WaveFormat;
            _writer = new WaveFileWriter(_wavPath, _capture.WaveFormat);
            _capture.DataAvailable += OnDataAvailable;
            _capture.StartRecording();
            _startTicks = Stopwatch.GetTimestamp();
            Started = true;
            return true;
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            Cleanup();
            return false;
        }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        try
        {
            if (_writer is not null && e.BytesRecorded > 0)
            {
                if (_firstSampleTicks == 0)
                    _firstSampleTicks = Stopwatch.GetTimestamp();
                _writer.Write(e.Buffer, 0, e.BytesRecorded);
                _bytesRecorded += e.BytesRecorded;
            }
        }
        catch
        {
            // 单帧写盘异常不打断采集；落盘结果以最终 WAV 大小为准。
        }
    }

    /// <summary>停止采集并落盘关闭 WAV。</summary>
    public void Stop()
    {
        try { _capture?.StopRecording(); }
        catch { /* 已停止无需处理 */ }
        Cleanup();
    }

    private void Cleanup()
    {
        try { _writer?.Flush(); } catch { }
        try { _writer?.Dispose(); } catch { }
        _writer = null;
        try { _capture?.Dispose(); } catch { }
        _capture = null;
    }

    public void Dispose() => Stop();
}
