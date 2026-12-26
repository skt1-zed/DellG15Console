using System.Text.RegularExpressions;
using DellG15Console.Models;

namespace DellG15Console.Services;

/// <summary>开机自动检测机型 / BIOS / 服务编号 / 主板 / 机箱。</summary>
public static class DeviceDetector
{
    private static readonly Regex GSeriesRegex = new(@"(?i)\bG\s?([0-9]{1,2})\s*[-_ ]?\s*([0-9]{4})?\b", RegexOptions.Compiled);
    private static readonly Regex ModelNumberRegex = new(@"\b([0-9]{4})\b", RegexOptions.Compiled);

    /// <summary>戴尔游戏本代号：旧 G3 / G5 / G7，新 G15 / G16（无 G17 / G18 代号）。先匹配两位数，避免 15 被截成 1。</summary>
    private static readonly Regex DellGFamilyRegex = new(@"(?i)\bG\s?(15|16|3|5|7)\b", RegexOptions.Compiled);

    public static DeviceProfile Detect()
    {
        string manufacturer = "";
        string model = "";
        string family = "";
        string product = "";
        string productVersion = "";
        string sku = "";
        string biosVersion = "";
        string biosDate = "";
        string serviceTag = "";
        string board = "";

        foreach (var row in Wmi.Query("SELECT Manufacturer, Model, SystemFamily FROM Win32_ComputerSystem"))
        {
            manufacturer = row.GetString("Manufacturer");
            model = row.GetString("Model");
            family = row.GetString("SystemFamily");
        }

        foreach (var row in Wmi.Query("SELECT Name, Version, SKUNumber FROM Win32_ComputerSystemProduct"))
        {
            product = row.GetString("Name");
            productVersion = row.GetString("Version");
            sku = row.GetString("SKUNumber");
        }

        foreach (var row in Wmi.Query("SELECT SMBIOSBIOSVersion, ReleaseDate, SerialNumber FROM Win32_BIOS"))
        {
            biosVersion = row.GetString("SMBIOSBIOSVersion");
            biosDate = row.GetString("ReleaseDate");
            serviceTag = row.GetString("SerialNumber");
        }

        foreach (var row in Wmi.Query("SELECT Product FROM Win32_BaseBoard"))
        {
            board = row.GetString("Product");
        }

        var chassis = ReadChassis();

        // 机型串跨多个字段：Model（常见）、ProductName（SMBIOS 产品名）、SystemFamily（产品线）、
        // SKU、产品版本号、主板型号。任一位置出现 G 系列代号或四位机型代码都纳入匹配，
        // 避免只写在 SKU / 主板上时漏掉。
        var raw = string.Join(" ", new[] { model, product, family, sku, productVersion, board }
            .Where(s => !string.IsNullOrWhiteSpace(s))).Trim();
        var isDell = manufacturer.Contains("Dell", StringComparison.OrdinalIgnoreCase);
        var hasGSeries = GSeriesRegex.IsMatch(raw);
        // 命中 G 代号才归一化成系列名；未命中时展示优先取简短机型字段，不把主板/SKU 长串塞进 DisplaySeries。
        var displaySeries = hasGSeries ? NormalizeSeries(raw) : FirstNonEmpty(model, product, family);
        var modelNumber = ExtractModelNumber(displaySeries);
        if (string.IsNullOrEmpty(modelNumber)) modelNumber = ExtractModelNumber(raw);

        return new DeviceProfile
        {
            Manufacturer = manufacturer,
            Model = model,
            ProductName = product,
            ProductVersion = productVersion,
            SystemSku = sku,
            BiosVersion = biosVersion,
            BiosDate = FormatBiosDate(biosDate),
            ServiceTag = serviceTag,
            Board = board,
            Chassis = chassis,
            DisplaySeries = displaySeries,
            ModelNumber = modelNumber,
            IsDellGSeries = isDell && DellGFamilyRegex.IsMatch(raw)
        };
    }

    /// <summary>从若干候选里取第一个非空字符串，用于无 G 代号时挑简短机型名。</summary>
    private static string FirstNonEmpty(params string[] candidates)
    {
        foreach (var c in candidates)
            if (!string.IsNullOrWhiteSpace(c)) return c.Trim();
        return "";
    }

    /// <summary>把 "Dell G15 5520" / "G5 5505" 之类归一化成 "G15 5520"。</summary>
    private static string NormalizeSeries(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";

        var match = GSeriesRegex.Match(raw);
        if (!match.Success) return raw;

        var number = match.Groups[1].Value;
        var chassis = match.Groups[2].Value;

        return string.IsNullOrEmpty(chassis) ? $"G{number}" : $"G{number} {chassis}";
    }

    /// <summary>从 "G15 5511" 里取出四位型号代码。</summary>
    private static string ExtractModelNumber(string series)
    {
        if (string.IsNullOrWhiteSpace(series)) return "";

        var match = ModelNumberRegex.Match(series);
        return match.Success ? match.Groups[1].Value : "";
    }

    /// <summary>
    /// 机箱类型。Win32_SystemEnclosure.ChassisTypes 是 UInt16 数组，WMI 桥接过来不好读，
    /// 所以优先用 Win32_ComputerSystem.PCSystemType（1 台式 / 2 笔记本 / 3 工作站…）。
    /// </summary>
    private static string ReadChassis()
    {
        foreach (var row in Wmi.Query("SELECT PCSystemType FROM Win32_ComputerSystem"))
        {
            var text = row.GetInt("PCSystemType") switch
            {
                1 => "台式机",
                2 => "笔记本",
                3 => "工作站",
                4 => "企业服务器",
                5 => "小型服务器",
                6 => "个人服务器",
                _ => ""
            };

            if (text.Length > 0) return text;
        }

        return "";
    }

    /// <summary>Win32_BIOS.ReleaseDate 是 "20240115000000.000000+000" 形式。</summary>
    private static string FormatBiosDate(string raw)
    {
        if (raw.Length >= 8 &&
            DateTime.TryParseExact(raw.Substring(0, 8), "yyyyMMdd",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var parsed))
        {
            return parsed.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        }

        return raw;
    }
}