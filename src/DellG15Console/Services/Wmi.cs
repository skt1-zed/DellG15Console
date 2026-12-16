using System.Management;

namespace DellG15Console.Services;

/// <summary>一行 WMI 查询结果的托管快照。属性在查询时就拷出来，避免 COM 对象生命周期问题。</summary>
internal sealed class WmiRow
{
    private readonly Dictionary<string, object?> _values = new(StringComparer.OrdinalIgnoreCase);

    public static WmiRow From(ManagementObject source)
    {
        var row = new WmiRow();

        try
        {
            foreach (PropertyData property in source.Properties)
            {
                row._values[property.Name] = property.Value;
            }
        }
        catch
        {
            // 取不到的属性就留空
        }

        return row;
    }

    public string GetString(string name)
    {
        if (!_values.TryGetValue(name, out var value) || value is null) return "";

        try
        {
            return Convert.ToString(value)?.Trim() ?? "";
        }
        catch
        {
            return "";
        }
    }

    public double GetDouble(string name)
    {
        if (!_values.TryGetValue(name, out var value) || value is null) return double.NaN;

        try
        {
            return Convert.ToDouble(value);
        }
        catch
        {
            return double.NaN;
        }
    }

    public int GetInt(string name)
    {
        var value = GetDouble(name);
        if (double.IsNaN(value) || value < int.MinValue || value > int.MaxValue) return 0;

        return (int)Math.Round(value);
    }

    public string[] GetStringArray(string name)
    {
        if (!_values.TryGetValue(name, out var value) || value is null) return Array.Empty<string>();

        try
        {
            if (value is string[] array)
            {
                return array.Select(s => (s ?? "").Trim()).Where(s => s.Length > 0).ToArray();
            }

            var single = Convert.ToString(value)?.Trim() ?? "";
            return single.Length == 0 ? Array.Empty<string>() : new[] { single };
        }
        catch
        {
            return Array.Empty<string>();
        }
    }
}

/// <summary>WMI 访问的薄封装：任何失败都退化成"无数据"，绝不把异常抛给界面。</summary>
internal static class Wmi
{
    /// <summary>执行查询并把结果拷成快照，命名空间缺失 / 权限不足时返回空列表。</summary>
    public static List<WmiRow> Query(string wql, string? scopePath = null)
    {
        var rows = new List<WmiRow>();

        try
        {
            using var searcher = string.IsNullOrEmpty(scopePath)
                ? new ManagementObjectSearcher(wql)
                : new ManagementObjectSearcher(new ManagementScope(scopePath), new ObjectQuery(wql));

            using var results = searcher.Get();

            foreach (ManagementObject item in results)
            {
                using (item)
                {
                    rows.Add(WmiRow.From(item));
                }
            }
        }
        catch
        {
            // 权限不足 / 命名空间不存在 / WMI 服务异常
        }

        return rows;
    }

    /// <summary>
    /// 在 COM 对象存活的作用域内执行操作，用于需要 InvokeMethod 的场景。
    /// 回调返回 true 表示调用成功。
    /// </summary>
    public static bool TryWithObject(string wql, string scopePath, Func<ManagementObject, bool> action)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(new ManagementScope(scopePath), new ObjectQuery(wql));
            using var results = searcher.Get();

            foreach (ManagementObject item in results)
            {
                using (item)
                {
                    return action(item);
                }
            }
        }
        catch
        {
            // 交由调用方按"失败"处理
        }

        return false;
    }
}