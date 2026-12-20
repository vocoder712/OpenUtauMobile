using Avalonia;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using OpenUtauMobile.ViewModels;

namespace OpenUtauMobile.Controls;

/// <summary>支持双击复位的混音滑块，管理混音参数的编辑会话。</summary>
public class MixerSlider : ResettableSlider
{
    private MixerViewModel? _editingMixer;

    public MixerSlider()
    {
        AddHandler(PointerReleasedEvent, (_, _) => EndEdit(), RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End or Key.PageUp or Key.PageDown) BeginEdit();
        }, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, (_, _) => EndEdit(), RoutingStrategies.Bubble, handledEventsToo: true);
        LostFocus += (_, _) => EndEdit();
    }

    protected override void OnPrimaryPointerPressed() => BeginEdit();

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        EndEdit();
        base.OnPointerCaptureLost(e);
    }

    private void BeginEdit()
    {
        _editingMixer ??= this.FindAncestorOfType<MixerPanel>()?.ViewModel;
        _editingMixer?.BeginEdit();
    }

    private void EndEdit()
    {
        _editingMixer?.EndEdit();
        _editingMixer = null;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        EndEdit();
        base.OnDetachedFromVisualTree(e);
    }
}
