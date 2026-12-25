using System.IO;

namespace DellG15Console.Services;

/// <summary>
/// 带大小上限的本地日志写入：单文件超过阈值时只保留尾部一段，避免长期挂机无限膨胀。
/// </summary>
public static class LogWriter
{
    /// <summary>单文件超过该大小就触发截断（512 KB）。</summary>
    private const long MaxBytes = 512 * 1024;

    /// <summary>截断时保留尾部的字符数（约 128 KB UTF-8）。</summary>
    private const int KeepChars = 16 * 1024;

    private static readonly object _gate = new();

    public static string LogDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DellG15Console");

    /// <summary>追加一行/一段日志；超上限先截断保留尾部。任何 IO 异常都不外抛。</summary>
    public static void Append(string fileName, string text)
    {
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(LogDirectory);
                var path = Path.Combine(LogDirectory, fileName);

                if (File.Exists(path) && new FileInfo(path).Length > MaxBytes)
                {
                    var existing = File.ReadAllText(path);
                    if (existing.Length > KeepChars)
                    {
                        var trimmed = existing[^KeepChars..];
                        File.WriteAllText(path, trimmed);
                    }
                }

                File.AppendAllText(path, text);
            }
            catch
            {
                // 日志写不进去不影响主流程
            }
        }
    }
}
