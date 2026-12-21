using System.Windows.Input;
using DellG15Console.Services;

namespace DellG15Console.ViewModels;

/// <summary>
/// 显示快捷：亮度滑块走 WMI 显示器方法通道；分辨率 / 刷新率只读展示。
/// 刷新率切换不在本机通道内强制下发，避免出现"滑块动了屏幕没变"的假控制。
/// </summary>
public sealed class DisplayViewModel : ObservableObject
{
    private readonly DisplayService _service = new();
    private int _brightness = -1;
    private string _statusText = "";
    private string _statusKind = "muted";
    private bool _isBusy;

    public DisplayViewModel()
    {
        _brightness = _service.ReadBrightness();
        RefreshText = _service.RefreshText();
        ApplyCommand = new AsyncRelayCommand(_ => ApplyAsync());
    }

    /// <summary>亮度 0–100；通道读不到时给一个默认中值供滑块拖动。</summary>
    public int Brightness
    {
        get => _brightness < 0 ? 50 : _brightness;
        set => Set(ref _brightness, Math.Clamp(value, 0, 100));
    }

    /// <summary>是否存在可读亮度通道。</summary>
    public bool HasBrightness => _brightness >= 0;

    public string BrightnessText => _brightness < 0 ? "--" : $"{_brightness}%";

    /// <summary>当前分辨率与刷新率只读文本。</summary>
    public string RefreshText { get; }

    public ICommand ApplyCommand { get; }

    public string StatusText
    {
        get => _statusText;
        private set => Set(ref _statusText, value);
    }

    public string StatusKind
    {
        get => _statusKind;
        private set => Set(ref _statusKind, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set => Set(ref _isBusy, value);
    }

    private async Task ApplyAsync()
    {
        if (IsBusy) return;

        IsBusy = true;
        StatusText = "正在写入亮度…";
        StatusKind = "muted";

        var result = await Task.Run(() => _service.ApplyBrightness(Brightness)).ConfigureAwait(true);

        IsBusy = false;

        if (result.Ok)
        {
            StatusText = result.Message;
            StatusKind = "ok";
            OnPropertyChanged(nameof(HasBrightness));
            OnPropertyChanged(nameof(BrightnessText));
        }
        else
        {
            StatusText = result.Message;
            StatusKind = "warn";
        }
    }
}
