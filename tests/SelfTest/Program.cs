using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using DellG15Console.Services;
using Microsoft.Win32;

var results = new List<(string Name, bool Ok, string Detail)>();
var failures = 0;

void Check(string name, bool ok, string detail = "")
{
    results.Add((name, ok, detail));
    if (!ok) failures++;
    Console.WriteLine((ok ? "[PASS] " : "[FAIL] ") + name + (detail.Length > 0 ? "  → " + detail : ""));
}

Console.OutputEncoding = Encoding.UTF8;

// 工具模式：用真实 BuildInstallerScript 生成替换脚本（端到端测试用）
// 用法：SelfTest.exe --genscript <staged> <target> <pid> <out>
var genIndex = Array.FindIndex(args, a => a == "--genscript");
if (genIndex >= 0 && genIndex + 4 < args.Length)
{
    File.WriteAllText(args[genIndex + 4],
        UpdateService.BuildInstallerScript(args[genIndex + 1], args[genIndex + 2], int.Parse(args[genIndex + 3])),
        new UTF8Encoding(false));
    return 0;
}

Console.WriteLine("== Dell G15 控制台 自检 ==");
Console.WriteLine($"进程：{Environment.ProcessPath}");

var isWindows = OperatingSystem.IsWindows();
if (isWindows)
{
    Console.WriteLine($"管理员：{new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent()).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator)}");

    var initial = StartupService.Query();
    Console.WriteLine($"起始状态：{initial}\n");
}
else
{
    Console.WriteLine("非 Windows 环境：开机自启 / 注册表 / 本地 HTTP 下载用例跳过，仅运行跨平台纯逻辑用例。\n");
}

if (isWindows)
{
    // ---------- 1. 开机自启：开启 ----------
    var enable = StartupService.Enable();
    Check("Enable() 成功", enable.ok, $"{enable.message}（{enable.mode}）");
    Check("开启后探测到计划任务", StartupService.Query() == StartupMode.Task, StartupService.Query().ToString());
    Check("IsEnabled 为 true", StartupService.IsEnabled);

    // ---------- 2. 计划任务内容是否正确 ----------
    var xml = Run("schtasks.exe", "/Query", "/TN", "DellG15Console.AutoStart", "/XML");
    Check("任务 XML 可读出", xml.exitCode == 0 && xml.output.Contains("<Task"), $"exit={xml.exitCode}");
    Check("动作里带 --silent", xml.output.Contains("--silent"));
    Check("运行级别为最高", xml.output.Contains("<RunLevel>HighestAvailable</RunLevel>"), ExtractTag(xml.output, "RunLevel"));
    Check("登录类型为交互式（能出界面）", xml.output.Contains("<LogonType>InteractiveToken</LogonType>"), ExtractTag(xml.output, "LogonType"));
    Check("触发条件是登录时", xml.output.Contains("<LogonTrigger>"), ExtractTag(xml.output, "LogonTrigger"));
    Check("动作路径指向本程序", xml.output.Contains("<Command>") && xml.output.Contains(Path.GetFileName(Environment.ProcessPath ?? "")), ExtractTag(xml.output, "Command"));
    Check("Command 里不带引号（带空格路径也能启动）", !xml.output.Contains("<Command>\""), ExtractTag(xml.output, "Command"));
    Check("用电池时也启动（笔记本关键）", xml.output.Contains("<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>"), ExtractTag(xml.output, "DisallowStartIfOnBatteries"));
    Check("切到电池不停止", xml.output.Contains("<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>"));
    Check("没有执行时长上限", xml.output.Contains("<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>"), ExtractTag(xml.output, "ExecutionTimeLimit"));
    Check("有登录用户 SID", xml.output.Contains("<UserId>S-1-"), ExtractTag(xml.output, "UserId"));

    // ---------- 3. 重复开启不报错、不重复建 ----------
    var again = StartupService.Enable();
    Check("重复 Enable() 依旧成功", again.ok, again.message);
    Check("重复开启后仍只有一条任务", StartupService.Query() == StartupMode.Task);

    // ---------- 4. 启动项没有被同时写入 ----------
    using (var runKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
    {
        Check("没有同时写注册表启动项", runKey?.GetValue("DellG15Console") is null);
    }

    // ---------- 5. 关闭 ----------
    var disable = StartupService.Disable();
    Check("Disable() 成功", disable.ok, disable.message);
    Check("关闭后状态为未启用", StartupService.Query() == StartupMode.Disabled, StartupService.Query().ToString());
    Check("IsEnabled 为 false", !StartupService.IsEnabled);

    var disableAgain = StartupService.Disable();
    Check("已经关了再关也不报错", disableAgain.ok, disableAgain.message);

    using (var runKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
    {
        Check("注册表启动项已清空", runKey?.GetValue("DellG15Console") is null);
    }
}

// ---------- 6. 设置文件往返 ----------
var settings = AppSettings.Current;
var original = settings.MinimizeOnClose;

settings.MinimizeOnClose = true;
settings.Save();

var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DellG15Console", "settings.json");
var text = File.Exists(path) ? File.ReadAllText(path) : "";
Check("settings.json 已写入", text.Length > 0, path);
Check("内容记录了 true", text.Contains("\"MinimizeOnClose\": true"), text.Replace("\r", " ").Replace("\n", " ").Trim());

settings.MinimizeOnClose = original;
settings.Save();

var text2 = File.ReadAllText(path);
Check("改回 false 后文件正确", text2.Contains($"\"MinimizeOnClose\": {(original ? "true" : "false")}"));

// ---------- 7. 版本更新：比较 / 清单 / 下载校验 / 替换脚本 ----------
Check("版本比较：3.4.0 > 3.3.14", UpdateService.IsNewer("3.4.0", "3.3.14"));
Check("版本比较：相同不算新", !UpdateService.IsNewer("3.4.0", "3.4.0"));
Check("版本比较：更旧不算新", !UpdateService.IsNewer("3.3.9", "3.4.0"));
Check("版本比较：格式非法不算新", !UpdateService.IsNewer("abc", "3.4.0"));

if (isWindows)
{
    // 本机起一个迷你更新服务器，走真实 HTTP 下载路径（HttpListener 仅 Windows 可用）。
    // 整段包容错：本地回环被系统代理 / 防火墙拦截时，下载链路用例在本环境跳过，不拖垮其余纯逻辑用例。
    try
    {
        var payload = new byte[300000];
        new Random(42).NextBytes(payload);
        var payloadSha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload)).ToLowerInvariant();

        var baseUrl = "http://127.0.0.1:18734/";
        using var listener = new System.Net.HttpListener();
        listener.Prefixes.Add(baseUrl);
        listener.Start();

        var goodManifest = $"{{\"version\":\"9.9.9\",\"url\":\"{baseUrl}payload.bin\",\"sha256\":\"{payloadSha}\",\"size\":{payload.Length},\"notes\":\"自检\"}}";
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                System.Net.HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); } catch { break; }

                var reqPath = ctx.Request.Url!.AbsolutePath;
                string type = "application/json";
                byte[] body = reqPath switch
                {
                    "/manifest.json" => Encoding.UTF8.GetBytes(goodManifest),
                    "/badjson" => Encoding.UTF8.GetBytes("{not json"),
                    "/nourl.json" => Encoding.UTF8.GetBytes("{\"version\":\"9.9.9\"}"),
                    "/nosha.json" => Encoding.UTF8.GetBytes($"{{\"version\":\"9.9.9\",\"url\":\"{baseUrl}payload.bin\",\"size\":{payload.Length}}}"),
                    "/badsha.json" => Encoding.UTF8.GetBytes($"{{\"version\":\"9.9.9\",\"url\":\"{baseUrl}payload.bin\",\"sha256\":\"{new string('0', 64)}\",\"size\":{payload.Length}}}"),
                    "/badsize.json" => Encoding.UTF8.GetBytes($"{{\"version\":\"9.9.9\",\"url\":\"{baseUrl}payload.bin\",\"sha256\":\"{payloadSha}\",\"size\":{payload.Length + 1}}}"),
                    "/payload.bin" => payload,
                    _ => Array.Empty<byte>()
                };
                if (reqPath == "/payload.bin") type = "application/octet-stream";

                try
                {
                    ctx.Response.ContentType = type;
                    ctx.Response.ContentLength64 = body.Length;
                    await ctx.Response.OutputStream.WriteAsync(body);
                    ctx.Response.Close();
                }
                catch { break; }
            }
        });

        var manifest = await UpdateService.FetchManifestAsync(baseUrl + "manifest.json");
        Check("清单解析正确", manifest.Version == "9.9.9" && manifest.Sha256 == payloadSha && manifest.Size == payload.Length && manifest.Notes == "自检");
        Check("坏 JSON 被拒绝", await Throws(() => UpdateService.FetchManifestAsync(baseUrl + "badjson")));
        Check("缺 url 字段被拒绝", await Throws(() => UpdateService.FetchManifestAsync(baseUrl + "nourl.json")));

        var progress = new SyncProgress();
        var stagedPath = await UpdateService.DownloadAsync(manifest, progress);
        Check("下载成功且指纹一致", UpdateService.Sha256Of(stagedPath) == payloadSha, stagedPath);
        Check("下载过程有进度上报", progress.Messages.Count > 0, $"{progress.Messages.Count} 条");
        Check("完成前有校验提示", progress.Messages.Exists(m => m.Contains("校验")));

        Check("缺 sha256 拒绝安装", await Throws(async () =>
        {
            var m = await UpdateService.FetchManifestAsync(baseUrl + "nosha.json");
            await UpdateService.DownloadAsync(m);
        }));
        Check("指纹不符拒绝（重试后仍失败）", await Throws(async () =>
        {
            var m = await UpdateService.FetchManifestAsync(baseUrl + "badsha.json");
            await UpdateService.DownloadAsync(m);
        }));
        Check("大小不符拒绝（重试后仍失败）", await Throws(async () =>
        {
            var m = await UpdateService.FetchManifestAsync(baseUrl + "badsize.json");
            await UpdateService.DownloadAsync(m);
        }));

        listener.Stop();
        try { File.Delete(stagedPath); } catch { }
    }
    catch (Exception ex)
    {
        Check("本地迷你更新服务器（本环境下载链路）", false,
            "回环请求被代理 / 防火墙拦截，下载链路用例在本环境跳过：" + ex.Message);
    }
}

var script = UpdateService.BuildInstallerScript(@"C:\tmp\new.exe", @"C:\app\DellG15Console.exe", 4321);
Check("替换脚本等待旧进程退出", script.Contains("PID eq 4321") && script.Contains(":waitexit"));
Check("替换脚本有覆盖重试上限", script.Contains(":copytry") && script.Contains("GEQ 15"));
Check("替换脚本重新拉起并打开设置页", script.Contains("start \"\" \"%TARGET%\" --page settings"));
Check("替换脚本拉起后校验并重试", script.Contains(":launchtry") && script.Contains("GEQ 8"));
Check("替换脚本最后自删", script.Contains("del \"%~f0\""));

// ---------- 8. 更新地址写进设置 ----------
var originalUrl = settings.UpdateManifestUrl;
settings.UpdateManifestUrl = "https://example.com/manifest.json";
settings.Save();
Check("更新地址已写入 settings.json", File.ReadAllText(path).Contains("example.com/manifest.json"));
settings.UpdateManifestUrl = originalUrl;
settings.Save();
Check("更新地址已还原", !File.ReadAllText(path).Contains("example.com/manifest.json"));

// ---------- 10. 灯光颜色规范化与方案序列化往返 ----------
Check("灯光颜色：#RRGGBB 规范化为小写", LightingColor.TryNormalize("#3B9EFF", out var c1) && c1 == "#3b9eff");
Check("灯光颜色：省略 # 也接受", LightingColor.TryNormalize("3B9EFF", out var c2) && c2 == "#3b9eff");
Check("灯光颜色：长度不足拒绝", !LightingColor.TryNormalize("#3B9", out _));
Check("灯光颜色：非十六进制拒绝", !LightingColor.TryNormalize("#3B9EGG", out _));
Check("灯光颜色：空值拒绝", !LightingColor.TryNormalize("  ", out _));

var profile = new LightingProfile
{
    Name = "自检方案",
    Mode = "breath",
    Speed = 72.5,
    Colors = new List<string> { "#112233", "#445566" }
};
var profileBack = JsonSerializer.Deserialize<LightingProfile>(JsonSerializer.Serialize(profile));
Check("灯光方案往返：名称", profileBack is not null && profileBack.Name == "自检方案");
Check("灯光方案往返：模式", profileBack is not null && profileBack.Mode == "breath");
Check("灯光方案往返：速度", profileBack is not null && Math.Abs(profileBack.Speed - 72.5) < 0.001);
Check("灯光方案往返：颜色条数", profileBack is not null && profileBack.Colors.Count == 2 && profileBack.Colors[0] == "#112233");

// ---------- 11. 偏好设置新字段往返（导航页 / 间隔 / 置顶 / 跟随 / 窗口几何） ----------
var origNav = settings.LastNavKey;
var origInterval = settings.IntervalMs;
var origTop = settings.IsTopmost;
var origFollow = settings.FollowExternal;
var origLeft = settings.WindowLeft;
var origTopPos = settings.WindowTop;
var origWidth = settings.WindowWidth;
var origHeight = settings.WindowHeight;
var origMax = settings.WindowMaximized;

settings.LastNavKey = "battery";
settings.IntervalMs = 2000;
settings.IsTopmost = true;
settings.FollowExternal = true;
settings.WindowLeft = 120.5;
settings.WindowTop = 80.25;
settings.WindowWidth = 1180;
settings.WindowHeight = 760;
settings.WindowMaximized = true;
settings.Save();

var reloaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path));
Check("导航页记忆往返", reloaded is not null && reloaded.LastNavKey == "battery");
Check("刷新间隔记忆往返", reloaded is not null && reloaded.IntervalMs == 2000);
Check("窗口置顶记忆往返", reloaded is not null && reloaded.IsTopmost);
Check("固件跟随开关记忆往返", reloaded is not null && reloaded.FollowExternal);
Check("窗口几何记忆往返", reloaded is not null &&
    Math.Abs(reloaded.WindowLeft - 120.5) < 0.001 &&
    Math.Abs(reloaded.WindowTop - 80.25) < 0.001 &&
    Math.Abs(reloaded.WindowWidth - 1180) < 0.001 &&
    Math.Abs(reloaded.WindowHeight - 760) < 0.001 &&
    reloaded.WindowMaximized);

settings.LastNavKey = origNav;
settings.IntervalMs = origInterval;
settings.IsTopmost = origTop;
settings.FollowExternal = origFollow;
settings.WindowLeft = origLeft;
settings.WindowTop = origTopPos;
settings.WindowWidth = origWidth;
settings.WindowHeight = origHeight;
settings.WindowMaximized = origMax;
settings.Save();

// ---------- 12. 版本比较位数 / 边界 ----------
Check("版本比较：3.10 新于 3.9", UpdateService.IsNewer("3.10", "3.9"));
Check("版本比较：3.9 不新于 3.10", !UpdateService.IsNewer("3.9", "3.10"));
Check("版本比较：修订号递进", UpdateService.IsNewer("3.6.7", "3.6.6"));
Check("版本比较：空串不算新", !UpdateService.IsNewer("", "3.6.6"));

// ---------- 13. 更新失败分类提示 ----------
Check("失败分类：网络连接失败",
    UpdateService.DescribeFailure(new HttpRequestException("no such host")).Contains("网络连接失败"));
Check("失败分类：超时",
    UpdateService.DescribeFailure(new OperationCanceledException()).Contains("超时"));
Check("失败分类：地址无效",
    UpdateService.DescribeFailure(new InvalidOperationException("地址无效，需要 http(s) 链接")).Contains("地址无效"));
Check("失败分类：清单格式有误",
    UpdateService.DescribeFailure(new InvalidOperationException("更新清单不是有效的 JSON")).Contains("清单格式"));
Check("失败分类：指纹校验未通过",
    UpdateService.DescribeFailure(new InvalidOperationException("SHA256 校验不一致，文件可能不完整或被改动")).Contains("校验未通过"));
Check("失败分类：大小不符归入完整性",
    UpdateService.DescribeFailure(new InvalidOperationException("大小不符：应为 100 字节，实际 90 字节")).Contains("校验未通过"));
Check("失败分类：版本号格式不对",
    UpdateService.DescribeFailure(new InvalidOperationException("清单里的版本号格式不对：abc")).Contains("版本号"));
Check("失败分类：其他异常保留原始信息",
    UpdateService.DescribeFailure(new Exception("磁盘已满")).Contains("磁盘已满"));

// ---------- 14. 日志写入不抛异常（轮转上限在真机长期运行生效） ----------
var logOk = true;
try
{
    LogWriter.Append("selftest.log", $"[{DateTime.Now:HH:mm:ss}] 自检写入一条{Environment.NewLine}");
}
catch { logOk = false; }
Check("日志写入不抛异常", logOk);

// ---------- 9. 线上更新清单（可选：--cdn <url>，走真实网络） ----------
var cdnIndex = Array.FindIndex(args, a => a == "--cdn");
if (cdnIndex >= 0 && cdnIndex + 1 < args.Length)
{
    try
    {
        var online = await UpdateService.FetchManifestAsync(args[cdnIndex + 1]);
        Check("线上清单可访问且解析成功", true, $"v{online.Version} · {online.Size} B");
        Check("线上清单带合法 sha256", online.Sha256.Length == 64 && online.Sha256.All(Uri.IsHexDigit));
        Check("线上版本比本机自检程序新", UpdateService.IsNewer(online.Version, UpdateService.CurrentVersion));
    }
    catch (Exception ex)
    {
        Check("线上清单可访问且解析成功", false, ex.Message);
    }
}

Console.WriteLine();
Console.WriteLine($"== 结果：{(failures == 0 ? "全部通过" : failures + " 项失败")}（共 {results.Count} 项）==");
return failures == 0 ? 0 : 1;

static async Task<bool> Throws(Func<Task> action)
{
    try { await action(); return false; }
    catch { return true; }
}

static string ExtractTag(string xml, string tag)
{
    var start = xml.IndexOf("<" + tag + ">", StringComparison.Ordinal);
    if (start < 0) return "未找到 <" + tag + ">";

    var end = xml.IndexOf("</" + tag + ">", start, StringComparison.Ordinal);
    if (end < 0) return xml.Substring(start, Math.Min(80, xml.Length - start));

    return xml.Substring(start, end - start).Replace("\r", "").Replace("\n", "");
}

static (int exitCode, string output) Run(string file, params string[] arguments)
{
    var info = new ProcessStartInfo(file)
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        StandardOutputEncoding = Encoding.UTF8,
        StandardErrorEncoding = Encoding.UTF8
    };

    foreach (var argument in arguments) info.ArgumentList.Add(argument);

    using var process = Process.Start(info);
    if (process is null) return (-1, "");

    var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
    process.WaitForExit(10000);
    return (process.ExitCode, output);
}

sealed class SyncProgress : IProgress<string>
{
    public List<string> Messages { get; } = new();
    public void Report(string value) { lock (Messages) Messages.Add(value); }
}