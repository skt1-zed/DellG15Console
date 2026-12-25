using System.Collections.ObjectModel;
using System.Windows.Input;
using DellG15Console.Models;
using DellG15Console.Services;

namespace DellG15Console.ViewModels;

/// <summary>一个可选值（枚举型 BIOS 属性的一项）。</summary>
public sealed class BiosOption : ObservableObject
{
    private bool _isSelected;

    public BiosOption(string value, string label, string description, Func<BiosOption, Task> select, Func<bool>? canExecute = null)
    {
        Value = value;
        Label = label;
        Description = description;
        SelectCommand = new AsyncRelayCommand(_ => select(this), _ => canExecute?.Invoke() ?? true);
    }

    public string Value { get; }
    public string Label { get; }
    public string Description { get; }
    public ICommand SelectCommand { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
    }
}

/// <summary>
/// 一个 BIOS 枚举型属性对应的控件模型：负责显示当前值、写入、回读校验、失败提示。
/// 全部控制项都走这一套，界面只是换模板。
/// </summary>
public sealed class BiosControlViewModel : ObservableObject
{
    private readonly BiosAttributeService _service;
    private readonly string[] _aliases;
    private readonly bool _requiresRebootByDesign;
    private readonly Func<string, (bool Ok, string Message)>? _liveApply;
    private string _statusText = "";
    private string _statusKind = "muted";
    private bool _isBusy;
    private string? _attributeName;
    private string? _queuedValue;

    public BiosControlViewModel(
        BiosAttributeService service,
        string title,
        string subtitle,
        string note,
        string[] aliases,
        IReadOnlyList<(string Value, string Label, string Description)> options,
        bool requiresRebootByDesign = false,
        Func<string, (bool Ok, string Message)>? liveApply = null)
    {
        _service = service;
        _liveApply = liveApply;
        _aliases = aliases;
        _requiresRebootByDesign = requiresRebootByDesign;
        Title = title;
        Subtitle = subtitle;
        Note = note;

        foreach (var option in options)
        {
            Options.Add(new BiosOption(option.Value, option.Label, option.Description, SelectAsync,
                () => IsAvailable && !IsBusy));
        }

        Reload();
    }

    public string Title { get; }
    public string Subtitle { get; }
    public string Note { get; }

    public ObservableCollection<BiosOption> Options { get; } = new();

    public bool IsAvailable { get; private set; }
    public string UnavailableReason { get; private set; } = "";

    public string StatusText
    {
        get => _statusText;
        private set
        {
            Set(ref _statusText, value);
            OnPropertyChanged(nameof(StatusNote));
        }
    }

    /// <summary>除「当前：X」以外的状态消息（失败原因、G 键提示等），概览卡片底部单独显示。</summary>
    public string StatusNote =>
        _statusText.StartsWith("当前：", StringComparison.Ordinal) ? "" : _statusText;

    /// <summary>ok / warn / error / muted，界面按此上色。</summary>
    public string StatusKind
    {
        get => _statusKind;
        private set => Set(ref _statusKind, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (Set(ref _isBusy, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    public bool RequiresReboot => _requiresRebootByDesign;

    public string CurrentLabel =>
        Options.FirstOrDefault(o => o.IsSelected)?.Label ?? "未识别";

    /// <summary>重新读取属性并同步选中项。</summary>
    public void Reload()
    {
        var info = _service.Find(_aliases);

        if (info is null || info.Kind != "Enum")
        {
            IsAvailable = false;
            UnavailableReason = _service.IsReady
                ? "本机 BIOS 未提供该属性"
                : "未检测到 DCIM BIOS 属性接口";
            StatusText = UnavailableReason;
            StatusKind = "muted";
            OnPropertyChanged(nameof(IsAvailable));
            CommandManager.InvalidateRequerySuggested();
            return;
        }

        _attributeName = info.Name;
        IsAvailable = true;
        UnavailableReason = "";

        // 只保留 BIOS 真正支持的项
        var supported = info.PossibleValues.Count > 0
            ? info.PossibleValues
            : Options.Select(o => o.Value).ToArray();

        foreach (var option in Options)
        {
            option.IsSelected = string.Equals(option.Value, info.Value, StringComparison.OrdinalIgnoreCase);
        }

        var missing = Options.Where(o => !supported.Contains(o.Value, StringComparer.OrdinalIgnoreCase)).ToList();
        if (missing.Count > 0)
        {
            StatusText = "本机不支持其中 " + missing.Count + " 个档位";
            StatusKind = "muted";
        }
        else if (StatusText is "" or "写入中…")
        {
            StatusText = "当前：" + (Options.FirstOrDefault(o => o.IsSelected)?.Label ?? info.Value);
            StatusKind = "ok";
        }

        OnPropertyChanged(nameof(IsAvailable));
        OnPropertyChanged(nameof(CurrentLabel));
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>
    /// 固件那边已经变了（机身 G 键、AWCC、BIOS 自己改的），把界面同步过来。
    /// 不写任何东西，纯展示层更新。
    /// </summary>
    public void SetFromFirmware(string value, string statusText)
    {
        if (string.IsNullOrWhiteSpace(value)) return;

        foreach (var item in Options)
        {
            item.IsSelected = string.Equals(item.Value, value, StringComparison.OrdinalIgnoreCase);
        }

        StatusText = statusText;
        StatusKind = "ok";
        OnPropertyChanged(nameof(CurrentLabel));
    }

    private async Task SelectAsync(BiosOption option)
    {
        if (!IsAvailable || _attributeName is null) return;
        if (option.IsSelected) return;

        // 正在写的时候又点了别的档位：记下来，当前这笔做完再补一次，
        // 保证"最后点的那个"一定生效，而不是被静默丢掉。
        if (IsBusy)
        {
            _queuedValue = option.Value;
            return;
        }

        IsBusy = true;
        StatusText = "写入中…";
        StatusKind = "muted";

        var name = _attributeName;
        var value = option.Value;
        var live = _liveApply;
        var result = live is null
            ? await Task.Run(() => _service.Set(name, value)).ConfigureAwait(true)
            : await Task.Run(() =>
            {
                var applied = live(value);
                return (applied.Ok, RequiresReboot: false, Message: applied.Message);
            }).ConfigureAwait(true);

        IsBusy = false;

        if (!result.Ok)
        {
            StatusText = "切换失败：" + result.Message;
            StatusKind = "error";
            Reload();
            return;
        }

        foreach (var item in Options)
        {
            item.IsSelected = string.Equals(item.Value, value, StringComparison.OrdinalIgnoreCase);
        }

        StatusText = result.Message;
        StatusKind = result.RequiresReboot ? "warn" : "ok";
        OnPropertyChanged(nameof(CurrentLabel));
        CommandManager.InvalidateRequerySuggested();

        if (live is null) return;

        // 固件属性有时会晚一两秒才跟上 EC，多问几次，别一读到旧值就判失败
        string? confirmedValue = null;
        var onHardware = false;

        foreach (var wait in new[] { 700, 1200, 2000 })
        {
            await Task.Delay(wait).ConfigureAwait(true);
            if (IsBusy) return;

            // 属性值是 Refresh 时缓存下来的快照，必须重新问一次固件，否则会读到切换前的旧值
            var confirmed = await Task.Run(() =>
            {
                _service.Refresh();
                return _service.Find(_aliases);
            }).ConfigureAwait(true);

            confirmedValue = confirmed?.Value;
            onHardware = string.Equals(confirmedValue, value, StringComparison.OrdinalIgnoreCase);

            if (onHardware) break;
        }

        if (onHardware)
        {
            StatusText = result.Message + " · 固件已同步";
            StatusKind = "ok";
        }
        else
        {
            // EC 已经按新曲线跑起来了，只是 BIOS 属性还没刷新；这里不推翻选择，只如实标注
            StatusText = result.Message + " · BIOS 属性稍后同步（属性当前仍读到 " + (confirmedValue ?? "未知") + "，以风扇转速为准）";
            StatusKind = "ok";
        }

        await DrainQueueAsync();
    }

    private async Task DrainQueueAsync()
    {
        var next = _queuedValue;
        _queuedValue = null;

        if (next is null) return;

        var option = Options.FirstOrDefault(o => string.Equals(o.Value, next, StringComparison.OrdinalIgnoreCase));
        if (option is null || option.IsSelected) return;

        await SelectAsync(option);
    }
}

/// <summary>
/// 一对整数型 BIOS 属性（充电起止百分比这类），用两条滑块 + 应用按钮。
/// 拖动过程不写 BIOS，松手点"应用"才写，避免拖动时狂刷固件。
/// </summary>
public sealed class BiosRangeViewModel : ObservableObject
{
    private readonly BiosAttributeService _service;
    private readonly string[] _startAliases;
    private readonly string[] _stopAliases;
    private int _start;
    private int _stop;
    private string _statusText = "";
    private string _statusKind = "muted";
    private bool _isAvailable;
    private bool _isBusy;

    public BiosRangeViewModel(
        BiosAttributeService service,
        string title,
        string subtitle,
        string[] startAliases,
        string[] stopAliases)
    {
        _service = service;
        _startAliases = startAliases;
        _stopAliases = stopAliases;
        Title = title;
        Subtitle = subtitle;
        ApplyCommand = new AsyncRelayCommand(_ => ApplyAsync(), _ => IsAvailable && !IsBusy);
        Reload();
    }

    public string Title { get; }
    public string Subtitle { get; }
    public ICommand ApplyCommand { get; }

    public int MinStart { get; private set; } = 50;
    public int MaxStart { get; private set; } = 95;
    public int MinStop { get; private set; } = 55;
    public int MaxStop { get; private set; } = 100;

    public int Start
    {
        get => _start;
        set
        {
            value = Math.Clamp(value, MinStart, MaxStart);
            if (!Set(ref _start, value)) return;
            if (_stop < value) Stop = Math.Clamp(value, MinStop, MaxStop);
            OnPropertyChanged(nameof(Summary));
        }
    }

    public int Stop
    {
        get => _stop;
        set
        {
            value = Math.Clamp(value, MinStop, MaxStop);
            if (!Set(ref _stop, value)) return;
            if (_start > value) Start = Math.Clamp(value, MinStart, MaxStart);
            OnPropertyChanged(nameof(Summary));
        }
    }

    public string Summary => $"电量维持在 {Start}% – {Stop}%";

    public bool IsAvailable
    {
        get => _isAvailable;
        private set
        {
            if (Set(ref _isAvailable, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (Set(ref _isBusy, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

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

    public void Reload()
    {
        var start = _service.Find(_startAliases);
        var stop = _service.Find(_stopAliases);

        if (start is null || stop is null)
        {
            IsAvailable = false;
            StatusText = "本机 BIOS 未提供自定义充电区间";
            StatusKind = "muted";
            return;
        }

        IsAvailable = true;
        MinStart = start.MinValue > 0 ? start.MinValue : 50;
        MaxStart = start.MaxValue > 0 ? start.MaxValue : 95;
        MinStop = stop.MinValue > 0 ? stop.MinValue : 55;
        MaxStop = stop.MaxValue > 0 ? stop.MaxValue : 100;

        // 固件偶发把上下界写反 / 给成 0：归一成 min <= max，避免 Clamp 抛 ArgumentOutOfRangeException
        if (MaxStart < MinStart) (MinStart, MaxStart) = (MaxStart, MinStart);
        if (MaxStop < MinStop) (MinStop, MaxStop) = (MaxStop, MinStop);

        _start = Math.Clamp(start.IntValue, MinStart, MaxStart);
        _stop = Math.Clamp(stop.IntValue, MinStop, MaxStop);

        // 保证起充 <= 止充；越界时把另一路钳到合法区间
        if (_start > _stop)
        {
            _stop = Math.Clamp(_start, MinStop, MaxStop);
            _start = Math.Clamp(_stop, MinStart, MaxStart);
        }

        OnPropertyChanged(nameof(Start));
        OnPropertyChanged(nameof(Stop));
        OnPropertyChanged(nameof(MinStart));
        OnPropertyChanged(nameof(MaxStart));
        OnPropertyChanged(nameof(MinStop));
        OnPropertyChanged(nameof(MaxStop));
        OnPropertyChanged(nameof(Summary));

        StatusText = $"当前：{_start}% – {_stop}%";
        StatusKind = "ok";
    }

    private async Task ApplyAsync()
    {
        if (!IsAvailable || IsBusy) return;

        IsBusy = true;
        StatusText = "写入中…";
        StatusKind = "muted";

        var startName = _service.Find(_startAliases)?.Name ?? "";
        var stopName = _service.Find(_stopAliases)?.Name ?? "";
        var startValue = Start.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var stopValue = Stop.ToString(System.Globalization.CultureInfo.InvariantCulture);

        var result = await Task.Run(() =>
        {
            var first = _service.Set(startName, startValue);
            if (!first.Ok) return first;

            return _service.Set(stopName, stopValue);
        }).ConfigureAwait(true);

        IsBusy = false;

        if (!result.Ok)
        {
            StatusText = "写入失败：" + result.Message;
            StatusKind = "error";
            return;
        }

        StatusText = result.RequiresReboot ? "已提交，重启后生效" : "已应用：" + Summary;
        StatusKind = result.RequiresReboot ? "warn" : "ok";
    }
}