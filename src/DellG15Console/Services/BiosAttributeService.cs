using DellG15Console.Models;

namespace DellG15Console.Services;

/// <summary>
/// 戴尔 BIOS 属性读写层。
///
/// 真机实测（G15 5511 / BIOS 1.29.0）可用路径：
///   · 读：root\dcim\sysman\biosattributes 下的 EnumerationAttribute / IntegerAttribute / StringAttribute
///   · 写：同命名空间的 BIOSAttributeInterface.SetAttribute(AttributeName, AttributeValue, ...)
/// 备用写路径：root\dcim\sysman 的 DCIM_BIOSService.SetBIOSAttributes（部分机型只暴露后者）。
///
/// 注意：属性名在不同代 G 系列上不统一（5511 用 ThermalManagement，部分机型叫 ThermalMode），
/// 所以全部按"别名列表 + 存在性探测"来定位，绝不硬编码单一名。
/// </summary>
public sealed class BiosAttributeService
{
    private const string AttrScope = @"root\dcim\sysman\biosattributes";
    private const string ServiceScope = @"root\dcim\sysman";

    private readonly Dictionary<string, BiosAttributeInfo> _attributes = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _sync = new();

    /// <summary>是否连上了 BIOS 属性提供程序（命名空间存在且有属性）。</summary>
    public bool IsReady { get; private set; }

    /// <summary>后端说明，用于诊断输出。</summary>
    public string Backend { get; private set; } = "未检测";

    /// <summary>最近一次失败原因，界面直接展示，不吞掉。</summary>
    public string LastError { get; private set; } = "";

    public IReadOnlyDictionary<string, BiosAttributeInfo> Attributes
    {
        get { lock (_sync) return new Dictionary<string, BiosAttributeInfo>(_attributes, StringComparer.OrdinalIgnoreCase); }
    }

    public int AttributeCount
    {
        get { lock (_sync) return _attributes.Count; }
    }

    /// <summary>重新枚举全部属性。可在"重新检测"时重复调用。</summary>
    public void Refresh()
    {
        lock (_sync)
        {
            _attributes.Clear();
            LastError = "";
        }

        var found = new Dictionary<string, BiosAttributeInfo>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in Wmi.Query("SELECT * FROM EnumerationAttribute", AttrScope))
        {
            var name = row.GetString("AttributeName");
            if (name.Length == 0) continue;

            found[name] = new BiosAttributeInfo
            {
                Name = name,
                Value = row.GetString("CurrentValue"),
                PossibleValues = row.GetStringArray("PossibleValue"),
                IsReadOnly = row.GetInt("ReadOnly") != 0,
                Kind = "Enum"
            };
        }

        foreach (var row in Wmi.Query("SELECT * FROM IntegerAttribute", AttrScope))
        {
            var name = row.GetString("AttributeName");
            if (name.Length == 0) continue;

            found[name] = new BiosAttributeInfo
            {
                Name = name,
                Value = row.GetString("CurrentValue"),
                IsReadOnly = row.GetInt("ReadOnly") != 0,
                Kind = "Integer",
                IntValue = row.GetInt("CurrentValue"),
                MinValue = row.GetInt("LowerBound"),
                MaxValue = row.GetInt("UpperBound")
            };
        }

        foreach (var row in Wmi.Query("SELECT * FROM StringAttribute", AttrScope))
        {
            var name = row.GetString("AttributeName");
            if (name.Length == 0) continue;

            found[name] = new BiosAttributeInfo
            {
                Name = name,
                Value = row.GetString("CurrentValue"),
                IsReadOnly = true,
                Kind = "String"
            };
        }

        lock (_sync)
        {
            foreach (var pair in found) _attributes[pair.Key] = pair.Value;

            IsReady = _attributes.Count > 0;
            Backend = IsReady
                ? $"DCIM BIOS 属性接口 · {_attributes.Count} 项"
                : "未找到 DCIM BIOS 属性接口";
        }
    }

    /// <summary>按别名列表找第一个存在的属性。</summary>
    public BiosAttributeInfo? Find(params string[] aliases)
    {
        lock (_sync)
        {
            foreach (var alias in aliases)
            {
                if (_attributes.TryGetValue(alias, out var info)) return info;
            }

            // 退一步做模糊匹配：IgnoreCase 的前缀/包含
            foreach (var alias in aliases)
            {
                foreach (var pair in _attributes)
                {
                    if (pair.Key.Contains(alias, StringComparison.OrdinalIgnoreCase))
                    {
                        return pair.Value;
                    }
                }
            }
        }

        return null;
    }

    public string GetValue(params string[] aliases) => Find(aliases)?.Value ?? "";

    /// <summary>
    /// 只问固件一个枚举属性的当前值，不走 _attributes 缓存。
    /// 用于盯着"外部改了散热档位"（机身 G 键、AWCC、BIOS 自己）这类变化，
    /// 全量 Refresh 要枚举 90 多项，几秒一次太浪费。
    /// </summary>
    public string ReadLive(params string[] aliases)
    {
        foreach (var alias in aliases)
        {
            if (string.IsNullOrWhiteSpace(alias)) continue;

            var rows = Wmi.Query(
                "SELECT AttributeName, CurrentValue FROM EnumerationAttribute WHERE AttributeName='" + alias.Replace("'", "''") + "'",
                AttrScope);

            var hit = rows.FirstOrDefault(r =>
                string.Equals(r.GetString("AttributeName"), alias, StringComparison.OrdinalIgnoreCase));

            if (hit is not null)
            {
                return hit.GetString("CurrentValue");
            }
        }

        return "";
    }

    /// <summary>
    /// 写入一个属性并立刻回读校验。
    /// 返回 (成功, 需要重启才生效, 提示语)。
    /// </summary>
    public (bool Ok, bool RequiresReboot, string Message) Set(string attributeName, string value)
    {
        if (string.IsNullOrWhiteSpace(attributeName)) return (false, false, "属性名为空");

        var before = Find(attributeName)?.Value ?? "";
        if (string.Equals(before, value, StringComparison.OrdinalIgnoreCase))
        {
            return (true, false, "已是当前值");
        }

        var (writeOk, writeMessage) = TryWrite(attributeName, value);
        if (!writeOk) return (false, false, writeMessage);

        // 回读：多数属性立即生效；少数（显卡模式等）要重启才反映
        var after = ReadFresh(attributeName);
        if (string.Equals(after, value, StringComparison.OrdinalIgnoreCase))
        {
            return (true, false, "已应用");
        }

        return (true, true, "已提交，重启后生效");
    }

    private string ReadFresh(string attributeName)
    {
        Refresh();
        return Find(attributeName)?.Value ?? "";
    }

    private (bool Ok, string Message) TryWrite(string attributeName, string value)
    {
        // 后端 1：BIOSAttributeInterface.SetAttribute
        var message = "";
        var ok = Wmi.TryWithObject("SELECT * FROM BIOSAttributeInterface", AttrScope, obj =>
        {
            foreach (var handles in new[] { Array.Empty<string>(), new string[] { "" } })
            {
                try
                {
                    using var inParams = obj.GetMethodParameters("SetAttribute");
                    inParams["AttributeName"] = attributeName;
                    inParams["AttributeValue"] = value;
                    inParams["SecHandle"] = handles;
                    inParams["SecHndCount"] = 0u;
                    inParams["SecType"] = 0u;

                    using var outParams = obj.InvokeMethod("SetAttribute", inParams, null);
                    var status = outParams is null ? 1u : ToUInt(outParams["Status"]);

                    if (status == 0)
                    {
                        message = "写入成功（DCIM SetAttribute）";
                        return true;
                    }

                    message = $"DCIM 返回状态 {status}";
                }
                catch (Exception ex)
                {
                    message = "DCIM 写入异常：" + ex.Message;
                }
            }

            return false;
        });

        if (ok) return (true, message);

        // 后端 2：DCIM_BIOSService.SetBIOSAttributes（部分机型）
        var ok2 = Wmi.TryWithObject("SELECT * FROM DCIM_BIOSService", ServiceScope, obj =>
        {
            try
            {
                using var inParams = obj.GetMethodParameters("SetBIOSAttributes");
                inParams["AttributeCount"] = 1u;
                inParams["AttributeNames"] = new[] { attributeName };
                inParams["AttributeValueNames"] = new[] { value };
                inParams["SecHandle"] = Array.Empty<string>();
                inParams["SecHndCount"] = 0u;
                inParams["SecType"] = 0u;

                using var outParams = obj.InvokeMethod("SetBIOSAttributes", inParams, null);
                var status = outParams is null ? 1u : ToUInt(outParams["Status"]);

                if (status == 0)
                {
                    message = "写入成功（DCIM_BIOSService）";
                    return true;
                }

                message = $"DCIM_BIOSService 返回状态 {status}";
            }
            catch (Exception ex)
            {
                if (message.Length == 0) message = "DCIM_BIOSService 不可用：" + ex.Message;
            }

            return false;
        });

        if (ok2) return (true, message);

        LastError = message;
        return (false, message.Length == 0 ? "写入失败：未找到可用的 BIOS 写入接口" : message);
    }

    private static uint ToUInt(object? value)
    {
        if (value is null) return 1u;

        try
        {
            return Convert.ToUInt32(value, System.Globalization.CultureInfo.InvariantCulture);
        }
        catch
        {
            return 1u;
        }
    }
}