using DellG15Console.Models;

namespace DellG15Console.Services;

/// <summary>
/// 电池信息：设计容量 / 满充容量 / 循环次数 / 电量。
/// 走 root\wmi 的电池类（SMBIOS 之外的智能电池数据），拿不到就退化成 Win32_Battery 的电量。
/// </summary>
public static class BatteryInfoProvider
{
    public static BatteryInfo Read()
    {
        var design = 0;
        var full = 0;
        var cycles = -1;
        var voltage = 0;
        var percent = -1;
        var chemistry = "";
        var online = false;
        var charging = false;

        foreach (var row in Wmi.Query("SELECT DesignedCapacity FROM BatteryStaticData", @"root\wmi"))
        {
            design = row.GetInt("DesignedCapacity");
        }

        foreach (var row in Wmi.Query("SELECT FullChargedCapacity FROM BatteryFullChargedCapacity", @"root\wmi"))
        {
            full = row.GetInt("FullChargedCapacity");
        }

        foreach (var row in Wmi.Query("SELECT CycleCount FROM BatteryCycleCount", @"root\wmi"))
        {
            var value = row.GetInt("CycleCount");
            if (value > 0) cycles = value;
        }

        foreach (var row in Wmi.Query("SELECT Voltage, PowerOnline, Charging, DischargeRate FROM BatteryStatus", @"root\wmi"))
        {
            voltage = row.GetInt("Voltage");
            online = row.GetInt("PowerOnline") != 0;
            charging = row.GetInt("Charging") != 0;
        }

        foreach (var row in Wmi.Query("SELECT EstimatedChargeRemaining, BatteryStatus, Chemistry FROM Win32_Battery"))
        {
            percent = row.GetInt("EstimatedChargeRemaining");
            chemistry = MapChemistry(row.GetInt("Chemistry"));
        }

        var hasBattery = design > 0 || full > 0 || percent >= 0;

        return new BatteryInfo
        {
            ChargePercent = percent,
            DesignCapacityMwh = design,
            FullChargeCapacityMwh = full,
            CycleCount = cycles,
            VoltageMv = voltage,
            Chemistry = chemistry,
            IsCharging = charging || online,
            HasBattery = hasBattery
        };
    }

    private static string MapChemistry(int code) => code switch
    {
        3 => "铅酸",
        4 => "镍镉",
        5 => "镍氢",
        6 => "锂离子",
        8 => "锂聚合物",
        _ => ""
    };
}