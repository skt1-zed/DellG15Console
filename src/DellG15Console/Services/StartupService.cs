using System.Diagnostics;
using System.IO;
using System.Text;
using Microsoft.Win32;

namespace DellG15Console.Services;

public enum StartupMode
{
    Disabled,
    Task,
    RunKey
}

/// <summary>
/// 开机自启。程序本身要管理员权限才能读写 BIOS 属性，所以优先用「登录时运行 + 最高权限」的计划任务，
/// 这样开机不会每次都弹 UAC；计划任务被组策略挡住时再退回注册表启动项（代价是登录时要手动点一次"是"）。
/// </summary>
public static class StartupService
{
    private const string TaskName = "DellG15Console.AutoStart";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "DellG15Console";

    /// <summary>自启时静默收进托盘；没开托盘时程序会忽略这个参数，照常显示窗口。</summary>
    private const string SilentArgument = "--silent";

    public static StartupMode Query()
    {
        if (TaskExists()) return StartupMode.Task;
        return RunValueExists() ? StartupMode.RunKey : StartupMode.Disabled;
    }

    public static bool IsEnabled => Query() != StartupMode.Disabled;

    public static string Describe(StartupMode mode) => mode switch
    {
        StartupMode.Task => "当前：已随登录启动（计划任务，直接以管理员身份运行，不弹 UAC）。",
        StartupMode.RunKey => "当前：已随登录启动（启动项，登录时会弹一次 UAC 授权）。",
        _ => "当前：未启用，登录后需要手动打开。"
    };

    public static (bool ok, StartupMode mode, string message) Enable()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
            return (false, StartupMode.Disabled, "找不到程序自身路径，无法设置自启");

        // 两种方式只留一种，避免登录时起两份
        DeleteRunValue();

        var (taskOk, taskMessage) = CreateTask(exe);
        if (taskOk) return (true, StartupMode.Task, "已开启：登录后自动启动");

        var (runOk, runMessage) = WriteRunValue(exe);
        if (runOk) return (true, StartupMode.RunKey, $"已开启：登录后自动启动（计划任务未建成：{taskMessage}，已改用启动项）");

        return (false, StartupMode.Disabled, $"开启失败：{taskMessage}；{runMessage}");
    }

    public static (bool ok, string message) Disable()
    {
        var (taskOk, taskMessage) = DeleteTask();
        DeleteRunValue();

        if (Query() != StartupMode.Disabled) return (false, $"关闭失败：{taskMessage}");

        return (true, "已关闭开机自启");
    }

    // ---------------- 计划任务 ----------------

    private static bool TaskExists() => RunSchtasks("/Query", "/TN", TaskName).exitCode == 0;

    /// <summary>
    /// 用任务 XML 建任务，不走 /TR 命令行。两个原因：
    /// 1) /TR 给的带引号路径会被原样塞进 &lt;Command&gt;，路径里一旦有空格，任务启动时就找不到程序；
    /// 2) schtasks 默认「使用电池时不启动」，笔记本拔了电开机就不会自启，必须显式关掉。
    /// </summary>
    private static (bool ok, string message) CreateTask(string exe)
    {
        var xmlPath = Path.Combine(Path.GetTempPath(), TaskName + ".xml");

        try
        {
            // schtasks 只吃 Unicode 的 XML，UTF-8 带 BOM 在部分系统上会报「文件格式无效」
            File.WriteAllText(xmlPath, BuildTaskXml(exe), new System.Text.UnicodeEncoding(false, true));
        }
        catch (Exception ex)
        {
            return (false, "写任务定义失败：" + ex.Message);
        }

        try
        {
            // /XML 也照样要求带 /TN：少了它会直接报「缺少强制选项 tn」
            var (exitCode, output) = RunSchtasks("/Create", "/TN", TaskName, "/XML", xmlPath, "/F");
            if (exitCode == 0) return (true, "");

            Log("create", output);
            return (false, $"创建计划任务失败（代码 {exitCode}）");
        }
        finally
        {
            try
            {
                File.Delete(xmlPath);
            }
            catch
            {
                // 临时文件删不掉不影响任务本身
            }
        }
    }

    private static string BuildTaskXml(string exe)
    {
        var userId = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value ?? "";
        var command = System.Security.SecurityElement.Escape(exe) ?? exe;

        return $"""
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo>
    <Description>Dell G 系列控制台：登录时自动启动（后台监控）</Description>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <UserId>{userId}</UserId>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id="Author">
      <UserId>{userId}</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>false</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <IdleSettings>
      <StopOnIdleEnd>false</StopOnIdleEnd>
      <RestartOnIdle>false</RestartOnIdle>
    </IdleSettings>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <WakeToRun>false</WakeToRun>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>7</Priority>
  </Settings>
  <Actions Context="Author">
    <Exec>
      <Command>{command}</Command>
      <Arguments>{SilentArgument}</Arguments>
    </Exec>
  </Actions>
</Task>
""";
    }

    private static (bool ok, string message) DeleteTask()
    {
        if (!TaskExists()) return (true, "");

        var (exitCode, output) = RunSchtasks("/Delete", "/TN", TaskName, "/F");
        if (exitCode == 0) return (true, "");

        Log("delete", output);
        return (false, $"删除计划任务失败（代码 {exitCode}）");
    }

    private static (int exitCode, string output) RunSchtasks(params string[] arguments)
    {
        try
        {
            var info = new ProcessStartInfo("schtasks.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8
            };

            foreach (var argument in arguments) info.ArgumentList.Add(argument);

            using var process = Process.Start(info);
            if (process is null) return (-1, "无法启动 schtasks");

            // 异步分别收集两路输出：先同步读一路再读另一路时，缓冲区满会互相阻塞死锁
            var output = new StringBuilder();
            process.OutputDataReceived += (_, e) => { if (e.Data is not null) output.AppendLine(e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data is not null) output.AppendLine(e.Data); };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            if (!process.WaitForExit(8000))
            {
                try
                {
                    process.Kill(true);
                }
                catch
                {
                    // 已经在退出
                }

                return (-1, "计划任务操作超时");
            }

            // 等异步输出缓冲排空，避免返回时漏掉日志行
            process.WaitForExit();

            return (process.ExitCode, output.ToString());
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }

    // ---------------- 注册表启动项 ----------------

    private static bool RunValueExists()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
            return key?.GetValue(RunValueName) is string value && value.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static (bool ok, string message) WriteRunValue(string exe)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, true);
            if (key is null) return (false, "无法写入启动项");

            key.SetValue(RunValueName, $"\"{exe}\" {SilentArgument}");
            return (true, "");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static void DeleteRunValue()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true);
            if (key?.GetValue(RunValueName) is not null) key.DeleteValue(RunValueName, false);
        }
        catch
        {
            // 删不掉就留给下次
        }
    }

    /// <summary>
    /// schtasks 的输出走控制台编码（中文系统是 GBK），直接回显到界面一定是乱码，
    /// 所以原始输出只写日志留档，界面只给错误码。
    /// </summary>
    private static void Log(string action, string output)
    {
        LogWriter.Append("startup.log",
            $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {action}{Environment.NewLine}{output}{Environment.NewLine}{Environment.NewLine}");
    }
}