using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace OpenUtauMobile.Controls;

/// <summary>沿用普通滑块主题，支持双击恢复默认值。</summary>
public class ResettableSlider : Slider
{
    public static readonly StyledProperty<double> DefaultValueProperty =
        AvaloniaProperty.Register<ResettableSlider, double>(nameof(DefaultValue));

    /// <summary>双击时恢复的值。</summary>
    public double DefaultValue
    {
        get => GetValue(DefaultValueProperty);
        set => SetValue(DefaultValueProperty, value);
    }

    protected override Type StyleKeyOverride => typeof(Slider);

    private IPointer? _resetPointer;

    public ResettableSlider()
    {
        // 在模板中的 Thumb 和轨道按钮之前处理第二次按下。
        AddHandler(PointerPressedEvent, OnResetPressed, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, OnResetReleased, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, OnResetMoved, RoutingStrategies.Tunnel);
    }

    /// <summary>主指针按下后、滑块值变化前执行。</summary>
    protected virtual void OnPrimaryPointerPressed() { }

    private void OnResetPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsEffectivelyEnabled ||
            (e.Pointer.Type != PointerType.Touch && !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)) return;
        OnPrimaryPointerPressed();
        if (e.ClickCount != 2) return;
        e.PreventGestureRecognition();
        SetCurrentValue(ValueProperty, DefaultValue);
        _resetPointer = e.Pointer;
        e.Handled = true;
        e.Pointer.Capture(this);
    }

    private void OnResetMoved(object? sender, PointerEventArgs e)
    {
        if (e.Pointer != _resetPointer) return;
        e.PreventGestureRecognition();
        e.Handled = true;
    }

    private void OnResetReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer != _resetPointer) return;
        _resetPointer = null;
        e.PreventGestureRecognition();
        e.Handled = true;
        e.Pointer.Capture(null);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        if (e.Pointer == _resetPointer) _resetPointer = null;
        base.OnPointerCaptureLost(e);
    }
}
