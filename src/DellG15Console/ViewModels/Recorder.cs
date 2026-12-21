using DellG15Console.Services;

namespace DellG15Console.ViewModels;

/// <summary>录屏页：包装桌面录制引擎，页面直接绑定到 <see cref="Recorder"/>。</summary>
public sealed class RecorderViewModel : ObservableObject
{
    public RecorderViewModel(ScreenRecorderService recorder)
    {
        Recorder = recorder;
    }

    public ScreenRecorderService Recorder { get; }
}
