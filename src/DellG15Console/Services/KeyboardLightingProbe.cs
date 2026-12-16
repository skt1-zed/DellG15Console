using System.Text.RegularExpressions;

namespace DellG15Console.Services;

/// <summary>键盘背光的形态：单色（只有整体亮度档）还是多区彩色。</summary>
public enum KeyboardLightingKind
{
    Unknown,
    Monochrome,
    MultiColor
}

/// <summary>一次灯光能力探测的结果。</summary>
public sealed class KeyboardLightingProfile
{
    public KeyboardLightingKind Kind { get; init; } = KeyboardLightingKind.Unknown;

    /// <summary>物理分区数量；单色按 1 个区算。</summary>
    public int Zones { get; init; }

    /// <summary>界面标题右侧的短标签，例如「单色 · 3 档」「4 区 RGB」。</summary>
    public string TypeText { get; init; } = "未识别";

    /// <summary>判定依据，写成一句人话给用户看。</summary>
    public string Detail { get; init; } = "";

    /// <summary>可以直接写入的分区颜色属性名；为空表示只有识别结果、没有写入通道。</summary>
    public IReadOnlyList<string> ZoneAttributes { get; init; } = Array.Empty<string>();

    public bool CanWriteZones => ZoneAttributes.Count > 0;
}

/// <summary>
/// 键盘灯光能力探测：判断本机是单色背光还是多区彩色，并找出可写的通道。
///
/// 判定顺序（都是"有证据才算"，绝不按机型猜）：
///   1. BIOS 属性里出现分区/彩色类属性 → 多区彩色，且可直接写。
///   2. 系统里挂到 Alienware 灯效控制器（VID_187C / AW-ELC）→ 多区彩色，但没有直写通道。
///   3. 只有 KeyboardIllumination 这类整体亮度属性 → 单色，档位数按实际可选值算。
///   4. 都没有 → 未识别。
/// </summary>
public static class KeyboardLightingProbe
{
    /// <summary>分区颜色类属性名：Zone1Color / KeyboardColor / AlienFXZone…</summary>
    private static readonly Regex ZoneAttributePattern = new(
        @"(zone\s*\d*\s*(color|rgb))|(kbd\w*(color|rgb))|(keyboard\w*(color|rgb))|(alienfx)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] IlluminationAliases =
    {
        "KeyboardIllumination", "KeyboardBacklight", "KbdIllumination", "KeyboardLightingLevel"
    };

    public static KeyboardLightingProfile Probe(BiosAttributeService bios)
    {
        var zoneAttributes = new List<string>();

        try
        {
            foreach (var name in bios.Attributes.Keys)
            {
                if (name.Equals("KeyboardIllumination", StringComparison.OrdinalIgnoreCase)) continue;
                if (ZoneAttributePattern.IsMatch(name)) zoneAttributes.Add(name);
            }
        }
        catch
        {
            // 属性表读不到就继续往下判定
        }

        if (zoneAttributes.Count > 0)
        {
            return new KeyboardLightingProfile
            {
                Kind = KeyboardLightingKind.MultiColor,
                Zones = zoneAttributes.Count,
                TypeText = $"{zoneAttributes.Count} 区 RGB",
                Detail = "本机 BIOS 直接提供分区颜色属性，可以按区写颜色。",
                ZoneAttributes = zoneAttributes
            };
        }

        if (HasAlienwareLightingController())
        {
            return new KeyboardLightingProfile
            {
                Kind = KeyboardLightingKind.MultiColor,
                Zones = 4,
                TypeText = "4 区 RGB",
                Detail = "检测到 Alienware 灯效控制器，但系统里没有暴露可写的灯效通道（需要厂商灯光驱动接管）。"
            };
        }

        var illumination = bios.Find(IlluminationAliases);

        if (illumination is not null)
        {
            var levels = illumination.PossibleValues;
            var levelText = string.Join(" / ", levels.Select(FriendlyLevel));

            return new KeyboardLightingProfile
            {
                Kind = KeyboardLightingKind.Monochrome,
                Zones = 1,
                TypeText = levels.Count > 0 ? $"单色 · {levels.Count} 档" : "单色",
                Detail = levelText.Length > 0
                    ? $"BIOS 只提供 {levelText} 这几档整体亮度，没有分区与彩色通道。"
                    : "BIOS 只提供整体亮度档位，没有分区与彩色通道。"
            };
        }

        return new KeyboardLightingProfile
        {
            Kind = KeyboardLightingKind.Unknown,
            TypeText = "未识别",
            Detail = bios.IsReady ? "BIOS 没有提供键盘照明属性。" : "未检测到 BIOS 属性接口。"
        };
    }

    /// <summary>Alienware/戴尔灯效控制器：RGB 机型才会挂这个设备。</summary>
    private static bool HasAlienwareLightingController()
    {
        var rows = Wmi.Query(
            "SELECT Name FROM Win32_PnPEntity WHERE DeviceID LIKE '%VID_187C%' " +
            "OR Name LIKE '%Alienware%' OR Name LIKE '%AW-ELC%' OR Name LIKE '%AWELC%'");

        return rows.Count > 0;
    }

    private static string FriendlyLevel(string value) => value.ToLowerInvariant() switch
    {
        "disabled" or "off" or "none" => "关闭",
        "dim" or "low" => "微亮",
        "bright" or "high" => "明亮",
        "medium" or "mid" => "中亮",
        _ => value
    };
}