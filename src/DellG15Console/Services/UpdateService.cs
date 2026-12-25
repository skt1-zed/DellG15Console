using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DellG15Console.Services;

/// <summary>
/// 更新清单：一个放在网上的 JSON 文件，描述最新整包在哪、多大、指纹是什么。
/// url 指向便携整包 zip（根内含 bin / data / obs-plugins / tools），
/// sha256 / size 对应该 zip 整包；下载校验通过后退出进程、解压覆盖安装根再拉起。
/// 例：{ "version": "3.8.0", "url": "https://…/GConsole-3.8.0.zip",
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
/// 检查更新 / 下载新版整包 / 退出后解压覆盖。
/// 平时不联网：只有用户点「检查更新」「下载并安装」才发请求。
/// 下载后必须通过 SHA256 校验才允许覆盖（大文件下载常被截断，不能只看下完没报错）。
/// 产物是散文件自包含整包（exe + 托管 dll + 运行库 + obs 插件/数据），
/// 单换 exe 覆盖不到 dll/插件，因此更新以 zip 整包镜像覆盖安装根的程序子目录。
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
    /// 把新版整包 zip 下载到本地暂存目录并校验。CDN 偶发截断，自动重试最多 3 次。
    /// 返回暂存 zip 路径；任何一次校验不过都不会返回成功。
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
        var staged = Path.Combine(stageDir, "GConsole.new.zip");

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
    /// 清理暂存目录里的残留整包 zip、解压临时目录与替换脚本。更新失败 / 中断后调用，
    /// 避免下次更新拿到上一轮留下的残缺 .new.zip、解压暂存或旧 cmd。
    /// </summary>
    public static void CleanupStaging()
    {
        try
        {
            var root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DellG15Console", "update");
            if (!Directory.Exists(root)) return;

            foreach (var file in Directory.GetFiles(root))
            {
                try { File.Delete(file); } catch { /* 单个删不掉不影响其余 */ }
            }

            var stage = Path.Combine(root, "stage");
            if (Directory.Exists(stage))
            {
                try { Directory.Delete(stage, true); } catch { /* 占用中留给下次 */ }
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
    /// 由 exe 路径反解安装根：便携层级为 &lt;root&gt;\bin\64bit\DellG15Console.exe，
    /// 因此 exe 目录的上一级是 bin，再上一级就是安装根。解压整包只镜像根下的程序子目录，
    /// 根里的说明文本 / 卸载脚本等用户文件不动。
    /// </summary>
    public static string ResolveInstallRoot(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath))
            throw new InvalidOperationException("拿不到当前 exe 路径，无法自我更新");

        var exeDir = Path.GetDirectoryName(exePath)
            ?? throw new InvalidOperationException("exe 路径没有目录部分");
        var binDir = Path.GetDirectoryName(exeDir)
            ?? throw new InvalidOperationException("便携层级异常：缺少 bin 目录");
        return Path.GetDirectoryName(binDir)
            ?? throw new InvalidOperationException("便携层级异常：缺少安装根目录");
    }

    /// <summary>
    /// 生成解压覆盖脚本并启动。调用方随后应立刻退出进程；
    /// 脚本等本进程消失后把整包 zip 解压到暂存目录，再把 bin/data/obs-plugins/tools
    /// 镜像覆盖到安装根，最后带 --page settings 重新拉起。
    /// 覆盖失败（文件被占用等）重试一段时间，仍失败就放弃，旧程序保持原样。
    /// </summary>
    public static void LaunchInstaller(string stagedZipPath, string manifestUrl = "")
    {
        var target = Environment.ProcessPath
            ?? throw new InvalidOperationException("拿不到当前 exe 路径，无法自我更新");
        var installRoot = ResolveInstallRoot(target);

        if (string.Equals(Path.GetFullPath(stagedZipPath), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("暂存整包和当前程序是同一个路径");
        }

        var script = Path.Combine(Path.GetDirectoryName(stagedZipPath)!, "apply-update.cmd");
        File.WriteAllText(script, BuildInstallerScript(stagedZipPath, installRoot, Environment.ProcessId, manifestUrl), new UTF8Encoding(false));

        Process.Start(new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
            Arguments = $"/c \"\"{script}\"\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(target)!
        });
    }

    /// <summary>
    /// 脚本单独拆出来，方便自检断言内容（等待退出、解压、镜像覆盖、重新拉起、自删）。
    /// 整包内可能包了一层顶层目录，脚本先探测 stage 下是否直接有 bin，没有就取唯一子目录作为包根。
    /// </summary>
    public static string BuildInstallerScript(string zipPath, string installRoot, int pid, string manifestUrl = "")
    {
        var exePath = Path.Combine(installRoot, "bin", "64bit", "DellG15Console.exe");
        var sb = new StringBuilder();
        sb.AppendLine("@echo off");
        sb.AppendLine("chcp 65001 >nul");
        sb.AppendLine($"set \"ZIP={zipPath}\"");
        sb.AppendLine($"set \"ROOT={installRoot}\"");
        sb.AppendLine($"set \"EXE={exePath}\"");
        sb.AppendLine("set \"STAGE=%LOCALAPPDATA%\\DellG15Console\\update\\stage\"");
        sb.AppendLine("set \"LOG=%LOCALAPPDATA%\\DellG15Console\\update.log\"");
        if (!string.IsNullOrWhiteSpace(manifestUrl))
        {
            sb.AppendLine($"set \"MANIFEST={manifestUrl}\"");
        }
        sb.AppendLine($"echo [%date% %time%] installer start, waiting pid {pid} >> \"%LOG%\"");

        // 1) 等旧进程退出（按 PID，再兜底映像名）
        sb.AppendLine("set /a tries=0");
        sb.AppendLine(":waitexit");
        sb.AppendLine($"tasklist /FI \"PID eq {pid}\" /NH 2>nul | findstr /I \"DellG15Console.exe\" >nul");
        sb.AppendLine("if errorlevel 1 goto extract");
        sb.AppendLine("set /a tries+=1");
        sb.AppendLine("if %tries% GEQ 60 goto fail");
        // 用 ping 做延时：timeout 在无控制台/重定向输入时会直接报错，隐藏窗口下不可靠
        sb.AppendLine("ping -n 2 127.0.0.1 >nul");
        sb.AppendLine("goto waitexit");

        // 2) 清掉上一轮解压暂存并重建
        sb.AppendLine(":extract");
        sb.AppendLine("echo [%date% %time%] old process gone, unpacking package >> \"%LOG%\"");
        sb.AppendLine("if exist \"%STAGE%\" rmdir /s /q \"%STAGE%\"");
        sb.AppendLine("mkdir \"%STAGE%\"");
        // 优先 bsdtar（Win11 自带，快）；失败回退 PowerShell Expand-Archive
        sb.AppendLine("tar -xf \"%ZIP%\" -C \"%STAGE%\"");
        sb.AppendLine("if not errorlevel 1 goto stageroot");
        sb.AppendLine("echo [%date% %time%] tar unpack failed, fallback Expand-Archive >> \"%LOG%\"");
        sb.AppendLine("powershell -NoProfile -ExecutionPolicy Bypass -Command \"Expand-Archive -LiteralPath '%ZIP%' -DestinationPath '%STAGE%' -Force\"");
        sb.AppendLine("if errorlevel 1 goto fail");

        // 3) 探测包根：zip 可能平铺，也可能包了一层同名顶层目录
        sb.AppendLine(":stageroot");
        sb.AppendLine("set \"STAGEROOT=%STAGE%\"");
        sb.AppendLine("if exist \"%STAGE%\\bin\" goto mirror");
        sb.AppendLine("for /d %%D in (\"%STAGE%\\*\") do if exist \"%%D\\bin\" set \"STAGEROOT=%%D\"");

        // 4) 镜像覆盖安装根下的四个程序子目录（/MIR 只作用于这些目录，根里的说明/卸载脚本保留）
        sb.AppendLine(":mirror");
        foreach (var dir in new[] { "bin", "data", "obs-plugins", "tools" })
        {
            sb.AppendLine($"robocopy \"%STAGEROOT%\\{dir}\" \"%ROOT%\\{dir}\" /MIR /NFL /NDL /NJH /NJS /R:2 /W:1 >> \"%LOG%\" 2>>&1");
            // robocopy 退出码 0-7 都算成功；>=8 才是真失败。每条后立即判断，避免被下一条覆盖
            sb.AppendLine("if %ERRORLEVEL% GEQ 8 goto fail");
        }

        // 5) 关键 exe 必须落位，否则不拉起
        sb.AppendLine("if not exist \"%EXE%\" goto fail");

        // 6) 重新拉起；刚覆盖完可能被杀毒短暂占用，拉起后校验进程真的出现，否则重试
        sb.AppendLine("set /a tries=0");
        sb.AppendLine(":relaunch");
        sb.AppendLine("if \"%MANIFEST%\"==\"\" (");
        sb.AppendLine("  start \"\" \"%EXE%\" --page settings");
        sb.AppendLine(") else (");
        sb.AppendLine("  start \"\" \"%EXE%\" --page settings --manifest \"%MANIFEST%\"");
        sb.AppendLine(")");
        sb.AppendLine("ping -n 3 127.0.0.1 >nul");
        sb.AppendLine("tasklist /FI \"IMAGENAME eq DellG15Console.exe\" /NH 2>nul | findstr /I \"DellG15Console.exe\" >nul");
        sb.AppendLine("if not errorlevel 1 goto ok");
        sb.AppendLine("set /a tries+=1");
        sb.AppendLine("echo [%date% %time%] launch attempt %tries% not running yet >> \"%LOG%\"");
        sb.AppendLine("if %tries% GEQ 8 goto fail");
        sb.AppendLine("goto relaunch");

        sb.AppendLine(":ok");
        sb.AppendLine("echo [%date% %time%] relaunched ok >> \"%LOG%\"");
        sb.AppendLine("goto cleanup");
        sb.AppendLine(":fail");
        sb.AppendLine("echo [%date% %time%] FAILED, keeping current install >> \"%LOG%\"");
        sb.AppendLine(":cleanup");
        sb.AppendLine("del \"%ZIP%\" >nul 2>&1");
        sb.AppendLine("if exist \"%STAGE%\" rmdir /s /q \"%STAGE%\"");
        sb.AppendLine("del \"%~f0\"");
        return sb.ToString();
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* 下次下载会覆盖 */ }
    }
}