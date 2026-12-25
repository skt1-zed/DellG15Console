using DellG15Console.Models;

namespace DellG15Console.Services;

/// <summary>自动识别内存型号、频率、容量（Win32_PhysicalMemory）。</summary>
public static class MemoryInfoProvider
{
    // SMBIOS MemoryType
    private static string MapMemoryType(int code) => code switch
    {
        20 => "DDR",
        21 => "DDR2",
        22 => "DDR2 FB-DIMM",
        24 => "DDR3",
        25 => "DDR3L",
        26 => "DDR4",
        27 => "LPDDR4",
        28 => "LPDDR4X",
        34 => "DDR5",
        35 => "LPDDR5",
        36 => "LPDDR5X",
        _ => ""
    };

    // SMBIOS FormFactor
    private static string MapFormFactor(int code) => code switch
    {
        8 => "DIMM",
        12 => "SODIMM",
        13 => "SRIMM",
        _ => ""
    };

    public static List<MemoryModuleInfo> Read()
    {
        var modules = new List<MemoryModuleInfo>();

        foreach (var row in Wmi.Query(
            "SELECT DeviceLocator, BankLabel, Manufacturer, PartNumber, Capacity, Speed, ConfiguredClockSpeed, SMBIOSMemoryType, FormFactor FROM Win32_PhysicalMemory"))
        {
            var capacityBytes = row.GetDouble("Capacity");
            var speed = row.GetInt("Speed");
            var configured = row.GetInt("ConfiguredClockSpeed");

            modules.Add(new MemoryModuleInfo
            {
                Slot = row.GetString("DeviceLocator"),
                Manufacturer = row.GetString("Manufacturer"),
                PartNumber = row.GetString("PartNumber"),
                CapacityGb = double.IsNaN(capacityBytes) ? 0 : Math.Round(capacityBytes / 1024d / 1024d / 1024d, 1),
                RatedMhz = speed,
                ConfiguredMhz = configured > 0 ? configured : speed,
                MemoryType = MapMemoryType(row.GetInt("SMBIOSMemoryType")),
                FormFactor = MapFormFactor(row.GetInt("FormFactor"))
            });
        }

        return modules
            .OrderBy(m => m.Slot, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>主板上的物理内存插槽总数，用于和已装条数对比。</summary>
    public static int ReadSlotCount()
    {
        foreach (var row in Wmi.Query("SELECT MemoryDevices FROM Win32_PhysicalMemoryArray"))
        {
            var count = row.GetInt("MemoryDevices");
            if (count > 0) return count;
        }

        return 0;
    }
}