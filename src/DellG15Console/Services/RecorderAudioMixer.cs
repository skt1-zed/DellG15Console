using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace DellG15Console.Services;

/// <summary>
/// 实时录音混音器：WASAPI 采集系统声（loopback）与麦克风，统一归一到 48kHz 立体声浮点，
/// 按音量增益混音后经 Windows 命名管道以 f32le PCM 流入同一 ffmpeg 进程封装。
/// 采集回调只把样本推入缓冲队列，混音/写管道由独立写入线程完成，互不阻塞。
/// </summary>
public sealed class RecorderAudioMixer : IDisposable
{
    private const int TargetSampleRate = 48000;
    private const int Channels = 2;

    private readonly string _pipeName;
    private readonly double _systemVol;
    private readonly double _micVol;
    private readonly bool _useSystem;
    private readonly bool _useMic;
    private readonly int _leadMs;

    private WasapiLoopbackCapture? _systemCapture;
    private WasapiCapture? _micCapture;
    private NamedPipeServerStream? _pipe;
    private MemoryStream? _rawStream;
    private Thread? _writerThread;
    private volatile bool _running;

    private readonly SampleBuffer _systemBuffer = new();
    private readonly SampleBuffer _micBuffer = new();

    /// <summary>系统声是否成功启动。</summary>
    public bool SystemStarted { get; private set; }

    /// <summary>麦克风是否成功启动。</summary>
    public bool MicStarted { get; private set; }

    /// <summary>是否采到过有效音频字节。</summary>
    public bool HasAudio { get; private set; }

    public long SystemBytes { get; private set; }
    public long MicBytes { get; private set; }

    /// <summary>实际写入命名管道的 PCM 字节数（诊断用）。</summary>
    public long WriterBytes { get; private set; }

    /// <summary>解码/入队失败的回调块数（诊断用）。</summary>
    public long DecodeFailures { get; private set; }

    /// <summary>供给不足被补静音的帧数（诊断用）。</summary>
    public long UnderrunFrames { get; private set; }

    /// <summary>旁路落盘的编码前原始 WAV 路径（诊断用）。</summary>
    public string? RawPcmPath { get; private set; }

    /// <summary>系统声采集原始格式描述（诊断用）。</summary>
    public string SystemFormat { get; private set; } = "";

    /// <summary>麦克风采集原始格式描述（诊断用）。</summary>
    public string MicFormat { get; private set; } = "";

    /// <summary>采集启动时刻（<see cref="Stopwatch.GetTimestamp"/>），对齐基准用。</summary>
    public long StartTicks { get; private set; }

    public string? Error { get; private set; }

    public RecorderAudioMixer(string pipeName, bool useSystem, bool useMic, int systemVol, int micVol, int leadMs)
    {
        _pipeName = pipeName;
        _useSystem = useSystem;
        _useMic = useMic;
        _systemVol = Math.Clamp(systemVol, 0, 100) / 100.0;
        _micVol = Math.Clamp(micVol, 0, 100) / 100.0;
        _leadMs = Math.Clamp(leadMs, 0, 2000);
    }

    /// <summary>启动两路采集并准备管道服务端。返回是否至少一路可用。</summary>
    public bool Start()
    {
        StartTicks = Stopwatch.GetTimestamp();

        if (_useSystem)
        {
            try
            {
                _systemCapture = new WasapiLoopbackCapture();
                _systemCapture.DataAvailable += OnSystemAvailable;
                _systemCapture.StartRecording();
                SystemFormat = FormatDesc(_systemCapture.WaveFormat);
                SystemStarted = true;
            }
            catch (Exception ex)
            {
                Error = ex.Message;
                TryCleanupCapture(ref _systemCapture);
            }
        }

        if (_useMic)
        {
            try
            {
                _micCapture = new WasapiCapture();
                _micCapture.DataAvailable += OnMicAvailable;
                _micCapture.StartRecording();
                MicFormat = FormatDesc(_micCapture.WaveFormat);
                MicStarted = true;
            }
            catch (Exception ex)
            {
                Error = ex.Message;
                TryCleanupCapture(ref _micCapture);
            }
        }

        if (!SystemStarted && !MicStarted)
        {
            Error ??= "无可用音频采集设备";
            return false;
        }

        try
        {
            _pipe = new NamedPipeServerStream(
                _pipeName,
                PipeDirection.Out,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                65536,
                65536);
        }
        catch (Exception ex)
        {
            Error = "管道创建失败：" + ex.Message;
            StopCaptures();
            return false;
        }

        // 旁路累积编码前原始样本（内存流），停止时一次性写 WAV：避免热路径逐帧磁盘小 IO 拖慢音频链路。
        try
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
            RawPcmPath = Path.Combine(LogWriter.LogDirectory, $"GConsole_rec_audio_{stamp}.wav");
            _rawStream = new MemoryStream(65536);
        }
        catch (Exception ex)
        {
            RawPcmPath = null;
            _rawStream = null;
            // 旁路落盘失败不影响主录制链路。
            Error = "原始音频旁路落盘失败：" + ex.Message;
        }

        _running = true;
        _writerThread = new Thread(WriterLoop) { IsBackground = true, Name = "RecorderAudioWriter" };
        _writerThread.Start();
        return true;
    }

    private void OnSystemAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0 || _systemCapture is null) return;
        // 先把回调缓冲拷成独立数组再解码，避免 NAudio 复用内部缓冲造成重入撕裂。
        var copy = new byte[e.BytesRecorded];
        Buffer.BlockCopy(e.Buffer, 0, copy, 0, e.BytesRecorded);
        Append(copy, e.BytesRecorded, _systemCapture.WaveFormat, _systemBuffer);
        SystemBytes += e.BytesRecorded;
        HasAudio = true;
    }

    private void OnMicAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0 || _micCapture is null) return;
        var copy = new byte[e.BytesRecorded];
        Buffer.BlockCopy(e.Buffer, 0, copy, 0, e.BytesRecorded);
        Append(copy, e.BytesRecorded, _micCapture.WaveFormat, _micBuffer);
        MicBytes += e.BytesRecorded;
        HasAudio = true;
    }

    /// <summary>解码回调字节为 48kHz 立体声浮点样本推入缓冲。</summary>
    private void Append(byte[] buffer, int bytes, WaveFormat format, SampleBuffer target)
    {
        try
        {
            var stereo = DecodeToStereo(buffer, bytes, format);
            if (format.SampleRate != TargetSampleRate)
                stereo = Resample(stereo, format.SampleRate, TargetSampleRate);
            target.Enqueue(stereo);
        }
        catch
        {
            // 单块解码异常不打断采集；累计计数便于诊断
            DecodeFailures++;
        }
    }

    /// <summary>解码为立体声交织浮点（原采样率）。</summary>
    private static float[] DecodeToStereo(byte[] buffer, int bytes, WaveFormat format)
    {
        int ch = Math.Max(1, format.Channels);
        var frames = bytes / (ch * format.BitsPerSample / 8);
        var output = new float[frames * 2];
        int bytePos = 0;

        for (int f = 0; f < frames; f++)
        {
            float l = 0, r = 0;
            bool isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat;
            int sampleWidth = format.BitsPerSample / 8;
            for (int c = 0; c < ch; c++)
            {
                float s;
                if (isFloat)
                    s = BitConverter.ToSingle(buffer, bytePos);
                else if (format.BitsPerSample == 16)
                    s = (short)BitConverter.ToInt16(buffer, bytePos) / 32768f;
                else
                    s = BitConverter.ToInt32(buffer, bytePos) / 2147483648f;
                bytePos += sampleWidth;
                if (c == 0) l = s; else r = s;
            }
            if (ch == 1) r = l;
            output[f * 2] = Clamp(l);
            output[f * 2 + 1] = Clamp(r);
        }
        return output;
    }

    /// <summary>线性重采样立体声交织序列到目标采样率。</summary>
    private static float[] Resample(float[] input, int srcRate, int dstRate)
    {
        if (srcRate <= 0 || dstRate <= 0 || input.Length == 0) return input;
        int srcFrames = input.Length / 2;
        int dstFrames = (int)Math.Round(srcFrames * (double)dstRate / srcRate);
        if (dstFrames <= 0) return Array.Empty<float>();
        var output = new float[dstFrames * 2];
        double ratio = srcRate / (double)dstRate;

        for (int d = 0; d < dstFrames; d++)
        {
            double srcPos = d * ratio;
            int i0 = (int)Math.Floor(srcPos);
            int i1 = Math.Min(srcFrames - 1, i0 + 1);
            float t = (float)(srcPos - i0);
            float l0 = input[i0 * 2], l1 = input[i1 * 2];
            float r0 = input[i0 * 2 + 1], r1 = input[i1 * 2 + 1];
            output[d * 2] = Clamp(l0 + (l1 - l0) * t);
            output[d * 2 + 1] = Clamp(r0 + (r1 - r0) * t);
        }
        return output;
    }

    private static float Clamp(float s) => s < -1f ? -1f : s > 1f ? 1f : s;

    private static string FormatDesc(WaveFormat? f)
    {
        if (f is null) return "";
        var kind = f.Encoding == WaveFormatEncoding.IeeeFloat ? "Float" : "PCM";
        return $"{f.BitsPerSample}bit {kind} {f.SampleRate}Hz {f.Channels}ch";
    }

    /// <summary>写入线程：等待管道连接，垫起点延迟静音，循环混音取样本写 f32le。</summary>
    private void WriterLoop()
    {
        var frame = new byte[Channels * 4];
        try
        {
            if (_pipe is not null)
            {
                _pipe.WaitForConnection();
            }

            // 以管道连接（ffmpeg 就绪）为音频零点：清掉连接前积压的早期样本，
            // 避免这部分样本先于视频首帧吐出造成声音超前。
            _systemBuffer.Clear();
            _micBuffer.Clear();

            // 起点校准：正值先垫对应静音，把声音整体推后
            if (_leadMs > 0)
            {
                int leadSamples = TargetSampleRate * _leadMs / 1000 * Channels;
                WriteSilence(leadSamples);
            }

            while (_running)
            {
                bool hasSystem = _systemBuffer.Count >= 2;
                bool hasMic = _micBuffer.Count >= 2;
                if (!hasSystem && !hasMic)
                {
                    // 缓冲欠载：补静音保持音频流连续，避免管道阻塞
                    WriteSilence(Channels);
                    Thread.Sleep(3);
                    continue;
                }

                _systemBuffer.TryDequeue(out float sl, out float sr, hasSystem);
                _micBuffer.TryDequeue(out float ml, out float mr, hasMic);

                if ((_useSystem && !hasSystem) || (_useMic && !hasMic))
                {
                    UnderrunFrames++;
                }

                float l = Clamp(sl * (float)_systemVol + ml * (float)_micVol);
                float r = Clamp(sr * (float)_systemVol + mr * (float)_micVol);

                BitConverter.TryWriteBytes(frame.AsSpan(0, 4), l);
                BitConverter.TryWriteBytes(frame.AsSpan(4, 4), r);
                FlushToPipe(frame, frame.Length);
            }
        }
        catch (Exception ex)
        {
            Error = "音频管道写入异常：" + ex.Message;
        }
    }

    private void WriteSilence(int samples)
    {
        var zero = new byte[samples * 4];
        FlushToPipe(zero, zero.Length);
    }

    private void FlushToPipe(byte[] buffer, int length)
    {
        try
        {
            _pipe?.Write(buffer, 0, length);
            WriterBytes += length;
            _rawStream?.Write(buffer, 0, length);
        }
        catch
        {
            // 管道已断开（进程退出）：吞掉写入异常
        }
    }

    private void StopCaptures()
    {
        TryCleanupCapture(ref _systemCapture);
        TryCleanupCapture(ref _micCapture);
    }

    private static void TryCleanupCapture(ref WasapiCapture? capture)
    {
        try { capture?.StopRecording(); } catch { }
        try { capture?.Dispose(); } catch { }
        capture = null;
    }

    private static void TryCleanupCapture(ref WasapiLoopbackCapture? capture)
    {
        try { capture?.StopRecording(); } catch { }
        try { capture?.Dispose(); } catch { }
        capture = null;
    }

    public void Dispose()
    {
        _running = false;
        StopCaptures();
        if (_writerThread is not null && _writerThread.IsAlive)
            _writerThread.Join(500);
        try { _pipe?.Dispose(); } catch { }
        _pipe = null;
        FlushRawWav();
        _systemBuffer.Clear();
        _micBuffer.Clear();
    }

    /// <summary>把内存中累积的 f32le 样本一次性写成 IEEE-float WAV（诊断用）。</summary>
    private void FlushRawWav()
    {
        if (_rawStream is null) return;
        try
        {
            var data = _rawStream.ToArray();
            if (string.IsNullOrEmpty(RawPcmPath) || data.Length == 0)
            {
                RawPcmPath = null;
                return;
            }

            int dataLen = data.Length;
            int byteRate = TargetSampleRate * Channels * 4;
            int blockAlign = Channels * 4;

            using var fs = new FileStream(RawPcmPath, FileMode.Create, FileAccess.Write);
            using var bw = new BinaryWriter(fs);
            bw.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
            bw.Write((uint)(36 + dataLen));
            bw.Write(System.Text.Encoding.ASCII.GetBytes("WAVE"));
            bw.Write(System.Text.Encoding.ASCII.GetBytes("fmt "));
            bw.Write((uint)16);
            bw.Write((ushort)3);                 // IEEE float
            bw.Write((ushort)Channels);
            bw.Write((uint)TargetSampleRate);
            bw.Write((uint)byteRate);
            bw.Write((ushort)blockAlign);
            bw.Write((ushort)32);                 // bits per sample
            bw.Write(System.Text.Encoding.ASCII.GetBytes("data"));
            bw.Write((uint)dataLen);
            bw.Write(data);
        }
        catch
        {
            RawPcmPath = null;
        }
        finally
        {
            try { _rawStream.Dispose(); } catch { }
            _rawStream = null;
        }
    }

    private sealed class SampleBuffer
    {
        // 上限约 2 秒（48kHz 立体声）；超限丢弃最旧样本，保证实时性、防止无界膨胀
        private const int MaxSamples = 48000 * 2 * 2;
        private readonly ConcurrentQueue<float> _queue = new();

        public int Count => _queue.Count;

        public void Enqueue(float[] samples)
        {
            foreach (var s in samples)
            {
                while (_queue.Count >= MaxSamples && _queue.TryDequeue(out _)) { }
                _queue.Enqueue(s);
            }
        }

        public void TryDequeue(out float left, out float right, bool available)
        {
            left = 0; right = 0;
            if (!available) return;
            if (_queue.TryDequeue(out left) && _queue.TryDequeue(out right))
                return;
            // 声道样本不成对：补静音
            left = 0; right = 0;
        }

        public void Clear() => _queue.Clear();
    }
}
