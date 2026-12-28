using System.Diagnostics;
using System.IO;
using System.Threading;
using DellG15Console.Services.Obs;

namespace DellG15Console.Services;

/// <summary>
/// 录制管线隔离子进程主机（路线丙）：由主进程以 `--rec-child` 参数拉起同一 exe，
/// 在干净的独立进程内完成 WGC 桌面采集、libobs 内核初始化、原生 WASAPI 采集与出片封装。
/// 主进程不持有 obs 内核与会话，绕开主进程复杂托管环境导致的环回几秒后断流。
///
/// 参数：--rec-child <outPath> <sec> <sys 1/0> <mic 1/0> <sysVol 0-100> <micVol 0-100> [fps] [capW] [capH] [stopEvent] [encoder] [regionX] [regionY] [regionMode 1/0] [outW] [outH] [videoBitrateKbps] [displayId] [cursor 1/0] [sysDeviceId] [micDeviceId]
/// capW/capH 为采集区域尺寸（全屏时由 WGC 桌面实际尺寸覆盖）；outW/outH 为编码输出画幅，0 表示跟随采集原始；设备 ID 为空串表示跟随系统默认端点。
/// </summary>
internal static class RecChildHost
{
    public static int Run(string[] args)
    {
        string outPath = Arg(args, 1, "");
        double sec = Math.Max(1, ArgDouble(args, 2, 10));
        bool useSystem = ArgBool(args, 3, true);
        bool useMic = ArgBool(args, 4, false);
        int sysVol = Math.Clamp(ArgInt(args, 5, 100), 0, 100);
        int micVol = Math.Clamp(ArgInt(args, 6, 100), 0, 100);
        uint fps = (uint)Math.Clamp(ArgInt(args, 7, 30), 10, 120);
        int capW = Math.Clamp(ArgInt(args, 8, 1920), 320, 7680);
        int capH = Math.Clamp(ArgInt(args, 9, 1080), 240, 4320);
        string stopEventName = Arg(args, 10, "");
        string encoder = Arg(args, 11, "ffmpeg_nvenc");
        int regionX = Math.Clamp(ArgInt(args, 12, 0), 0, 7680);
        int regionY = Math.Clamp(ArgInt(args, 13, 0), 0, 4320);
        bool regionMode = ArgBool(args, 14, false);
        int reqOutW = Math.Clamp(ArgInt(args, 15, 0), 0, 7680);
        int reqOutH = Math.Clamp(ArgInt(args, 16, 0), 0, 4320);
        int videoBitrate = Math.Clamp(ArgInt(args, 17, 6000), 500, 30000);
        string displayId = Arg(args, 18, "");
        bool captureCursor = ArgBool(args, 19, true);
        string sysDeviceId = Arg(args, 20, "");
        string micDeviceId = Arg(args, 21, "");

        EventWaitHandle? stopEvent = null;
        if (!string.IsNullOrEmpty(stopEventName))
        {
            try { stopEvent = EventWaitHandle.OpenExisting(stopEventName); }
            catch { stopEvent = null; }
        }

        LogWriter.Append("audio-debug.log",
            $"[{DateTime.Now:HH:mm:ss}] [rec-child] 启动 pid={Environment.ProcessId} out={outPath} sec={sec} sys={useSystem} mic={useMic} vol={sysVol}/{micVol} cap={capW}x{capH} reqOut={reqOutW}x{reqOutH}@{fps} stopEv={stopEventName}\n");

        var obs = new ObsRecorderService();
        IScreenCaptureBackend? capture = null;
        Thread? frameThread = null;
        FrameScaler? scaler = null;
        string? bundleRoot = null;
        var running = true;
        var sw = Stopwatch.StartNew();
        long frameJoin1Ms = 0, obsStopMs = 0;

        try
        {
            bundleRoot = ResolveBundleRoot();
            if (bundleRoot == null)
            {
                LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] [rec-child] bundle 缺失\n");
                return 2;
            }

            // 先起 WGC 桌面采集，取桌面实际宽高作为输出尺寸兜底。
            capture = new ScreenCaptureBackend(regionX, regionY, capW, capH, !regionMode, captureCursor, displayId);
            if (!capture.Start())
            {
                LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] [rec-child] 采集启动失败: {capture.Error}\n");
                return 5;
            }
            int capRealW = capture.DesktopWidth > 0 ? capture.DesktopWidth : capW;
            int capRealH = capture.DesktopHeight > 0 ? capture.DesktopHeight : capH;

            // 编码输出画幅：主进程档位给定则用给定值，否则跟随采集原始。
            int outW = reqOutW > 0 && reqOutH > 0 ? reqOutW : capRealW;
            int outH = reqOutW > 0 && reqOutH > 0 ? reqOutH : capRealH;
            scaler = new FrameScaler(outW, outH);
            outW = scaler.OutW;
            outH = scaler.OutH;
            LogWriter.Append("audio-debug.log",
                $"[{DateTime.Now:HH:mm:ss}] [rec-child] 采集就绪: {capture.AdapterName} 采集={capRealW}x{capRealH} 输出={outW}x{outH}\n");

            // 先等采集首帧入队（短超时兜底），拿到后在出片前预热推送到场景源，
            // 避免 obs 输出刚启动、场景源还没有可合成纹理时，内核/编码器在前若干帧补黑帧。
            CapturedFrame? warmFrame = null;
            var warmSw = Stopwatch.StartNew();
            if (capture.TryDequeue(300, out var wf) && wf is not null) warmFrame = wf;
            LogWriter.Append("audio-debug.log",
                $"[{DateTime.Now:HH:mm:ss}] 首帧就绪等待={warmSw.ElapsedMilliseconds}ms 预热帧={warmFrame is not null}\n");

            if (!obs.Initialize(bundleRoot, fps, (uint)outW, (uint)outH, encoder, videoBitrate, 192,
                    useSystem, useMic, sysVol, micVol, sysDeviceId, micDeviceId, out var err))
            {
                LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] [rec-child] Initialize 失败: {err}\n");
                return 3;
            }

            // 出片前把首帧预热进场景源：输出启动时 source 已有最新画面纹理，缩短开头黑帧空窗。
            if (warmFrame is not null)
            {
                try
                {
                    var ws = scaler!.Scale(warmFrame.Bgra, warmFrame.Width, warmFrame.Height);
                    obs.PushFrame(ws.Bgra, ws.W, ws.H, warmFrame.Ticks);
                }
                catch (Exception ex) { LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] 预热推帧异常: {ex.Message}\n"); }
            }

            if (!obs.Start(outPath))
            {
                LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] [rec-child] Start 失败: {obs.LastError}\n");
                return 4;
            }
            LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] [rec-child] 出片已启动: {outPath}\n");

            // 帧推送线程：从采集队列取帧，按输出画幅缩放/补边后喂入 obs；队列空时重复上一帧保持恒定帧率。
            var intervalTicks = Stopwatch.Frequency / fps;
            long nextTick = Stopwatch.GetTimestamp();
            CapturedFrame? last = warmFrame;
            int maxQueueDepth = 0;
            int frameCount = 0;

            frameThread = new Thread(() =>
            {
                while (running)
                {
                    // 短超时取帧：拿不到新帧就重复上一帧，避免长阻塞打乱固定帧率节拍。
                    if (capture.TryDequeue(2, out var frame) && frame is not null) last = frame;
                    var depth = capture.QueueDepth;
                    if (depth > maxQueueDepth) maxQueueDepth = depth;
                    frameCount++;
                    if (last is not null)
                    {
                        try
                        {
                            var scaled = scaler!.Scale(last.Bgra, last.Width, last.Height);
                            obs.PushFrame(scaled.Bgra, scaled.W, scaled.H, last.Ticks);
                        }
                        catch (Exception ex) { LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] [rec-child] 推帧异常: {ex.Message}\n"); }
                    }

                    nextTick += intervalTicks;
                    var now = Stopwatch.GetTimestamp();
                    var wait = nextTick - now;
                    if (wait > 0) Thread.Sleep((int)Math.Ceiling(wait * 1000.0 / Stopwatch.Frequency));
                    else nextTick = now;
                }

                LogWriter.Append("audio-debug.log",
                    $"[{DateTime.Now:HH:mm:ss}] [rec-child] 帧线程结束: 推帧={frameCount} 队列最大积压={maxQueueDepth}\n");
            })
            {
                IsBackground = true,
                Name = "RecChildFrame"
            };
            frameThread.Start();

            // 等待主进程停止事件；sec 仅作兜底超时，避免异常退出后子进程挂死。
            // 无停止事件（独立命令行冒烟）时按兜底时长阻塞。
            bool stopped;
            if (stopEvent is not null)
            {
                stopped = stopEvent.WaitOne(TimeSpan.FromSeconds(sec));
            }
            else
            {
                Thread.Sleep(TimeSpan.FromSeconds(sec));
                stopped = false;
            }
            running = false;
            sw.Restart();
            frameThread.Join(500);
            frameJoin1Ms = sw.ElapsedMilliseconds;

            sw.Restart();
            obs.Stop();
            obsStopMs = sw.ElapsedMilliseconds;
            LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] [rec-child] 已停止出片 (event={stopped}) frameJoin={frameJoin1Ms}ms obsStop={obsStopMs}ms\n");
            return 0;
        }
        catch (Exception ex)
        {
            LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] [rec-child] 异常: {ex}\n");
            return 1;
        }
        finally
        {
            running = false;
            sw.Restart();
            try { frameThread?.Join(300); } catch { }
            var frameJoin2Ms = sw.ElapsedMilliseconds;
            sw.Restart();
            try { stopEvent?.Dispose(); } catch { }
            var evtDisposeMs = sw.ElapsedMilliseconds;
            sw.Restart();
            try { capture?.Dispose(); } catch { }
            var capDisposeMs = sw.ElapsedMilliseconds;
            sw.Restart();
            try { obs.Dispose(); } catch { }
            var obsDisposeMs = sw.ElapsedMilliseconds;
            LogWriter.Append("audio-debug.log",
                $"[{DateTime.Now:HH:mm:ss}] [rec-child] 收尾分段: frameJoin2={frameJoin2Ms}ms evtDispose={evtDisposeMs}ms captureDispose={capDisposeMs}ms obsDispose={obsDisposeMs}ms\n");

            // 出片文件已关闭后，无损把 moov 前置（faststart），改善部分播放器二次起播/首帧加载；失败保留原片。
            RemuxFastStart(ResolveFfmpeg(bundleRoot), outPath);
        }
    }

    private static string? ResolveBundleRoot()
    {
        var baseDir = AppContext.BaseDirectory;

        var dev = Path.Combine(baseDir, "tools", "obs");
        if (File.Exists(Path.Combine(dev, "bin", "64bit", "obs.dll"))) return dev;

        var root = Path.GetFullPath(Path.Combine(baseDir, "..", ".."));
        if (File.Exists(Path.Combine(root, "data", "libobs", "default.effect"))) return root;

        return null;
    }

    private static string? ResolveFfmpeg(string? bundleRoot)
    {
        var baseDir = AppContext.BaseDirectory;
        var candidates = new[]
        {
            Path.Combine(baseDir, "tools", "ffmpeg", "ffmpeg.exe"),
            Path.Combine(bundleRoot ?? "", "tools", "ffmpeg", "ffmpeg.exe"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "tools", "ffmpeg", "ffmpeg.exe")),
        };
        foreach (var c in candidates)
        {
            if (!string.IsNullOrEmpty(c) && File.Exists(c)) return c;
        }
        return null;
    }

    /// <summary>无损把 MP4 的 moov 前置（faststart）；不重编码，失败或超时均保留原片。</summary>
    private static void RemuxFastStart(string? ffmpeg, string inPath)
    {
        try
        {
            if (string.IsNullOrEmpty(ffmpeg) || !File.Exists(ffmpeg) ||
                string.IsNullOrEmpty(inPath) || !File.Exists(inPath)) return;

            var tmp = inPath + ".faststart.tmp.mp4";
            if (File.Exists(tmp)) File.Delete(tmp);

            var psi = new ProcessStartInfo
            {
                FileName = ffmpeg,
                Arguments = $"-y -i \"{inPath}\" -c copy -movflags +faststart \"{tmp}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = Process.Start(psi);
            if (p == null) return;
            if (!p.WaitForExit(TimeSpan.FromSeconds(30)))
            {
                try { p.Kill(); } catch { }
                try { File.Delete(tmp); } catch { }
                return;
            }
            if (p.ExitCode != 0)
            {
                try { File.Delete(tmp); } catch { }
                LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] faststart remux 退出码 {p.ExitCode}，保留原片\n");
                return;
            }
            File.Move(tmp, inPath, overwrite: true);
            LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] faststart remux 完成: {Path.GetFileName(inPath)}\n");
        }
        catch (Exception ex)
        {
            LogWriter.Append("audio-debug.log", $"[{DateTime.Now:HH:mm:ss}] faststart remux 异常: {ex.Message}\n");
        }
    }

    private static string Arg(string[] args, int idx, string def) =>
        args.Length > idx ? args[idx] : def;

    private static bool ArgBool(string[] args, int idx, bool def)
    {
        if (args.Length <= idx) return def;
        var s = args[idx].Trim();
        if (s.Equals("1", StringComparison.Ordinal) || s.Equals("true", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("yes", StringComparison.OrdinalIgnoreCase)) return true;
        if (s.Equals("0", StringComparison.Ordinal) || s.Equals("false", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("no", StringComparison.OrdinalIgnoreCase)) return false;
        return def;
    }

    private static int ArgInt(string[] args, int idx, int def) =>
        args.Length > idx && int.TryParse(args[idx], out var v) ? v : def;

    private static double ArgDouble(string[] args, int idx, double def) =>
        args.Length > idx && double.TryParse(args[idx], System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : def;
}
