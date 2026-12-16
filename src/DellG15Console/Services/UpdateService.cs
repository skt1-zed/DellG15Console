using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DellG15Console.Services;

/// <summary>
/// 更新清单：一个放在网上的 JSON 文件，描述最新版本在哪、多大、指纹是什么。
/// 例：{ "version": "3.4.0", "url": "https://…/DellG15Console.exe",
///       "sha256": "…64位十六进制…", "size": 67330000, "notes": "新增版本更新" }
/// </summary>
public sealed class UpdateManifest
{
    public string Version { get; set; } = "";
    public string Url { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long Size { get; set; }
    public string Notes { get; set; } = "";
}

/// <summary>
/// 检查更新 / 下载新版 / 自我替换。
/// 平时不联网：只有用户点「检查更新」「下载并安装」才发请求。
/// 下载后必须通过 SHA256 校验才允许替换（大文件下载常被截断，不能只看下完没报错）。
/// </summary>
public static class UpdateService
{
    public static string CurrentVersion =>
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";

    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AutomaticDecompression = System.Net.DecompressionMethods.All
    })
    {
        Timeout = TimeSpan.FromMinutes(30)
    };

    /// <summary>remote 是否比 current 新（按 System.Version 比较，格式不对就当不新）。</summary>
    public static bool IsNewer(string remote, string current)
    {
        return Version.TryParse(remote, out var r)
            && Version.TryParse(current, out var c)
            && r > c;
    }

    /// <summary>
    /// 把更新过程中的异常归成用户能看懂的类别：网络 / 超时 / 地址 / 清单格式 / 完整性 / 其他。
    /// 只做分类与文案，不吞掉原始信息。
    /// </summary>
    public static string DescribeFailure(Exception ex)
    {
        switch (ex)
        {
            case HttpRequestException:
                return "网络连接失败：请检查联网、代理或防火墙后重试。";

            case OperationCanceledException:
                return "请求超时，请稍后重试。";

            case InvalidOperationException ioe:
            {
                var m = ioe.Message;
                if (m.Contains("地址无效", StringComparison.OrdinalIgnoreCase) ||
                    m.Contains("http", StringComparison.OrdinalIgnoreCase))
                    return "清单地址无效：需要一个可访问的 http(s) 链接。";
                if (m.Contains("JSON", StringComparison.OrdinalIgnoreCase))
                    return "更新清单格式有误：不是有效的 JSON 文件。";
                if (m.Contains("版本号", StringComparison.OrdinalIgnoreCase))
                    return "清单里的版本号格式不对，无法比较新旧。";
                if (m.Contains("sha256", StringComparison.OrdinalIgnoreCase) ||
                    m.Contains("SHA256", StringComparison.OrdinalIgnoreCase) ||
                    m.Contains("大小不符", StringComparison.OrdinalIgnoreCase))
                    return "文件校验未通过：下载内容不完整或被改动，当前程序未被替换。";
                return m;
            }

            default:
                return "更新失败：" + ex.Message;
        }
    }

    /// <summary>拉取并解析更新清单。失败抛异常，message 已尽量说人话。</summary>
    public static async Task<UpdateManifest> FetchManifestAsync(string url, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new InvalidOperationException("地址无效，需要 http(s) 链接");
        }

        string text;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            text = await Http.GetStringAsync(uri, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("连接超时（20 秒），请检查网络或地址");
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException("无法访问更新地址：" + ex.Message);
        }

        UpdateManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<UpdateManifest>(text,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("更新清单不是有效的 JSON");
        }

        if (manifest is null || string.IsNullOrWhiteSpace(manifest.Version) || string.IsNullOrWhiteSpace(manifest.Url))
        {
            throw new InvalidOperationException("更新清单缺少 version 或 url 字段");
        }

        if (!Version.TryParse(manifest.Version, out _))
        {
            throw new InvalidOperationException("清单里的版本号格式不对：" + manifest.Version);
        }

        return manifest;
    }

    /// <summary>
    /// 把新版 exe 下载到本地暂存目录并校验。CDN 偶发截断，自动重试最多 3 次。
    /// 返回暂存文件路径；任何一次校验不过都不会返回成功。
    /// </summary>
    public static async Task<string> DownloadAsync(UpdateManifest manifest, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(manifest.Sha256))
        {
            throw new InvalidOperationException("清单缺少 sha256 指纹，为防残片包拒绝安装");
        }

        var expected = manifest.Sha256.Trim().ToLowerInvariant();
        if (expected.Length != 64 || expected.Any(ch => !Uri.IsHexDigit(ch)))
        {
            throw new InvalidOperationException("清单里的 sha256 不是 64 位十六进制");
        }

        var stageDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DellG15Console", "update");
        Directory.CreateDirectory(stageDir);
        var staged = Path.Combine(stageDir, "DellG15Console.new.exe");

        Exception? last = null;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                progress?.Report(attempt == 1 ? "开始下载新版本…" : $"下载中断，第 {attempt} 次重试…");
                await DownloadCoreAsync(manifest, staged, progress, ct);

                var length = new FileInfo(staged).Length;
                if (manifest.Size > 0 && length != manifest.Size)
                {
                    throw new InvalidOperationException($"大小不符：应为 {manifest.Size} 字节，实际 {length} 字节");
                }

                progress?.Report("下载完成，正在校验 SHA256…");
                var actual = await Task.Run(() => Sha256Of(staged), ct);
                if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("SHA256 校验不一致，文件可能不完整或被改动");
                }

                return staged;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException)
            {
                last = ex;
                TryDelete(staged);
            }
        }

        CleanupStaging();
        throw new InvalidOperationException("下载失败（已重试 3 次）：" + last?.Message);
    }

    /// <summary>
    /// 清理暂存目录里的残留下载与替换脚本。更新失败 / 中断后调用，
    /// 避免下次更新拿到上一轮留下的残缺 .new.exe 或旧 cmd。
    /// </summary>
    public static void CleanupStaging()
    {
        try
        {
            var stageDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DellG15Console", "update");
            if (!Directory.Exists(stageDir)) return;

            foreach (var file in Directory.GetFiles(stageDir))
            {
                try { File.Delete(file); } catch { /* 单个删不掉不影响其余 */ }
            }
        }
        catch
        {
            // 清理失败不影响本次程序运行
        }
    }

    private static async Task DownloadCoreAsync(UpdateManifest manifest, string staged, IProgress<string>? progress, CancellationToken ct)
    {
        using var response = await Http.GetAsync(manifest.Url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        var total = manifest.Size > 0 ? manifest.Size : (response.Content.Headers.ContentLength ?? 0);

        await using var remote = await response.Content.ReadAsStreamAsync(ct);
        await using var file = new FileStream(staged, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, true);

        var buffer = new byte[1 << 16];
        long done = 0;
        var lastReport = 0;
        int read;
        while ((read = await remote.ReadAsync(buffer, ct)) > 0)
        {
            await file.WriteAsync(buffer.AsMemory(0, read), ct);
            done += read;

            var percent = total > 0 ? (int)(done * 100 / total) : 0;
            if (percent != lastReport)
            {
                lastReport = percent;
                progress?.Report(total > 0
                    ? $"下载中 {percent}%（{done / 1048576.0:0.0} / {total / 1048576.0:0.0} MB）"
                    : $"下载中… 已收 {done / 1048576.0:0.0} MB");
            }
        }
    }

    public static string Sha256Of(string path)
    {
        using var sha = SHA256.Create();
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }

    /// <summary>
    /// 生成自我替换脚本并启动。调用方随后应立刻退出进程；
    /// 脚本等本进程消失后把暂存 exe 覆盖到当前位置，再带 --page settings 重新拉起。
    /// 替换失败（文件被占用等）重试 15 秒，仍失败就放弃，旧程序保持原样。
    /// </summary>
    public static void LaunchInstaller(string stagedPath, string manifestUrl = "")
    {
        var target = Environment.ProcessPath
            ?? throw new InvalidOperationException("拿不到当前 exe 路径，无法自我更新");

        if (string.Equals(Path.GetFullPath(stagedPath), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("暂存文件和当前程序是同一个路径");
        }

        var script = Path.Combine(Path.GetDirectoryName(stagedPath)!, "apply-update.cmd");
        File.WriteAllText(script, BuildInstallerScript(stagedPath, target, Environment.ProcessId, manifestUrl), new UTF8Encoding(false));

        Process.Start(new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
            Arguments = $"/c \"\"{script}\"\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(target)!
        });
    }

    /// <summary>脚本单独拆出来，方便自检断言内容（等待退出、覆盖重试、重新拉起、自删）。</summary>
    public static string BuildInstallerScript(string stagedPath, string targetPath, int pid, string manifestUrl = "")
    {
        var sb = new StringBuilder();
        sb.AppendLine("@echo off");
        sb.AppendLine("chcp 65001 >nul");
        sb.AppendLine($"set \"NEW={stagedPath}\"");
        sb.AppendLine($"set \"TARGET={targetPath}\"");
        sb.AppendLine("set \"LOG=%LOCALAPPDATA%\\DellG15Console\\update.log\"");
        if (!string.IsNullOrWhiteSpace(manifestUrl))
        {
            sb.AppendLine($"set \"MANIFEST={manifestUrl}\"");
        }
        sb.AppendLine($"echo [%date% %time%] installer start, waiting pid {pid} >> \"%LOG%\"");
        sb.AppendLine("set /a tries=0");
        sb.AppendLine(":waitexit");
        sb.AppendLine($"tasklist /FI \"PID eq {pid}\" /NH 2>nul | findstr /I \"DellG15Console.exe\" >nul");
        sb.AppendLine("if errorlevel 1 goto replace");
        sb.AppendLine("set /a tries+=1");
        sb.AppendLine("if %tries% GEQ 60 goto fail");
        // 用 ping 做延时：timeout 在无控制台/重定向输入时会直接报错，隐藏窗口下不可靠
        sb.AppendLine("ping -n 2 127.0.0.1 >nul");
        sb.AppendLine("goto waitexit");
        sb.AppendLine(":replace");
        sb.AppendLine("echo [%date% %time%] old process gone, replacing >> \"%LOG%\"");
        sb.AppendLine("set /a tries=0");
        sb.AppendLine(":copytry");
        sb.AppendLine("copy /y \"%NEW%\" \"%TARGET%\" >nul 2>>\"%LOG%\"");
        sb.AppendLine("if not errorlevel 1 goto relaunch");
        sb.AppendLine("set /a tries+=1");
        sb.AppendLine("if %tries% GEQ 15 goto fail");
        sb.AppendLine("ping -n 2 127.0.0.1 >nul");
        sb.AppendLine("goto copytry");
        sb.AppendLine(":relaunch");
        sb.AppendLine("del \"%NEW%\" >nul 2>&1");
        sb.AppendLine("set /a tries=0");
        sb.AppendLine(":launchtry");
        // 刚覆盖完的大 exe 可能还被杀毒/文件系统短暂占用，start 会失败；拉起后校验进程真的出现，否则重试
        sb.AppendLine("if \"%MANIFEST%\"==\"\" (");
        sb.AppendLine("  start \"\" \"%TARGET%\" --page settings");
        sb.AppendLine(") else (");
        sb.AppendLine("  start \"\" \"%TARGET%\" --page settings --manifest \"%MANIFEST%\"");
        sb.AppendLine(")");
        sb.AppendLine("ping -n 3 127.0.0.1 >nul");
        sb.AppendLine("tasklist /FI \"IMAGENAME eq DellG15Console.exe\" /NH 2>nul | findstr /I \"DellG15Console.exe\" >nul");
        sb.AppendLine("if not errorlevel 1 goto ok");
        sb.AppendLine("set /a tries+=1");
        sb.AppendLine("echo [%date% %time%] launch attempt %tries% not running yet >> \"%LOG%\"");
        sb.AppendLine("if %tries% GEQ 8 goto fail");
        sb.AppendLine("goto launchtry");
        sb.AppendLine(":ok");
        sb.AppendLine("echo [%date% %time%] relaunched ok >> \"%LOG%\"");
        sb.AppendLine("goto cleanup");
        sb.AppendLine(":fail");
        sb.AppendLine("echo [%date% %time%] FAILED, keeping current exe >> \"%LOG%\"");
        sb.AppendLine(":cleanup");
        sb.AppendLine("del \"%~f0\"");
        return sb.ToString();
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* 下次下载会覆盖 */ }
    }
}