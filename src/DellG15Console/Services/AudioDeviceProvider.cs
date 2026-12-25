using NAudio.CoreAudioApi;

namespace DellG15Console.Services;

/// <summary>
/// 枚举本机 WASAPI 音频端点，供录屏页选择系统声（loopback 回放设备）与麦克风（录音设备）。
/// 设备 ID 取 <see cref="MMDevice.ID"/>，与 obs WASAPI 源的 device_id 口径一致。
/// </summary>
public static class AudioDeviceProvider
{
    /// <summary>枚举回放设备（系统声 loopback 用）；首项为"系统默认"（空 ID）。</summary>
    public static List<RecorderOption> EnumerateRender()
    {
        var list = new List<RecorderOption>
        {
            new("", "系统默认", "跟随系统默认回放设备。")
        };

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            foreach (MMDevice device in devices)
            {
                var id = device.ID ?? "";
                var name = string.IsNullOrWhiteSpace(device.FriendlyName) ? "回放设备" : device.FriendlyName;
                list.Add(new RecorderOption(id, name, "系统声采集设备。"));
            }
        }
        catch
        {
            // 枚举失败只保留"系统默认"，录制回退默认设备
        }

        return list;
    }

    /// <summary>枚举录音设备（麦克风用）；首项为"系统默认"（空 ID）。</summary>
    public static List<RecorderOption> EnumerateCapture()
    {
        var list = new List<RecorderOption>
        {
            new("", "系统默认", "跟随系统默认录音设备。")
        };

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
            foreach (MMDevice device in devices)
            {
                var id = device.ID ?? "";
                var name = string.IsNullOrWhiteSpace(device.FriendlyName) ? "录音设备" : device.FriendlyName;
                list.Add(new RecorderOption(id, name, "麦克风采集设备。"));
            }
        }
        catch
        {
            // 枚举失败只保留"系统默认"，录制回退默认设备
        }

        return list;
    }
}
