using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtauMobile.Themes.OpenUtauMobile.Runtime;
using OpenUtauMobile.Themes.OpenUtauMobile.Runtime.Resources;
using OpenUtauMobile.ViewModels;

namespace OpenUtauMobile.Controls;

/// <summary>钢琴卷帘音频模式中的波形及编辑范围。</summary>
public class WaveCanvas : Control, ICmdSubscriber
{
    // 波形数据
    public static readonly StyledProperty<UWavePart?> WavePartProperty =
        AvaloniaProperty.Register<WaveCanvas, UWavePart?>(nameof(WavePart));

    // 变换属性：像素/Tick (横向缩放)
    public static readonly StyledProperty<double> TickWidthProperty =
        AvaloniaProperty.Register<WaveCanvas, double>(nameof(TickWidth), 0.1);

    // 变换属性：X轴偏移 (平移/滚动)
    public static readonly StyledProperty<double> TickOffsetProperty =
        AvaloniaProperty.Register<WaveCanvas, double>(nameof(TickOffset));

    public UWavePart? WavePart
    {
        get => GetValue(WavePartProperty);
        set => SetValue(WavePartProperty, value);
    }

    public double TickWidth
    {
        get => GetValue(TickWidthProperty);
        set => SetValue(TickWidthProperty, value);
    }

    public double TickOffset
    {
        get => GetValue(TickOffsetProperty);
        set => SetValue(TickOffsetProperty, value);
    }

    public static readonly StyledProperty<IBrush?> WaveformFillProperty =
        AvaloniaProperty.Register<WaveCanvas, IBrush?>(nameof(WaveformFill));

    public static readonly StyledProperty<bool> IsHorizontalZoomingProperty =
        AvaloniaProperty.Register<WaveCanvas, bool>(nameof(IsHorizontalZooming));

    public IBrush? WaveformFill
    {
        get => GetValue(WaveformFillProperty);
        set => SetValue(WaveformFillProperty, value);
    }

    public bool IsHorizontalZooming
    {
        get => GetValue(IsHorizontalZoomingProperty);
        set => SetValue(IsHorizontalZoomingProperty, value);
    }

    private PianoRollViewModel? ViewModel => DataContext as PianoRollViewModel;
    private readonly WavePartEnvelopeCache _waveforms;
    private Task<WavePeaks>? _pendingPeaks;
    private bool _attached;

    static WaveCanvas()
    {
        AffectsRender<WaveCanvas>(WavePartProperty, TickWidthProperty, TickOffsetProperty,
            WaveformFillProperty, IsHorizontalZoomingProperty);
    }

    public WaveCanvas() => _waveforms = new WavePartEnvelopeCache(this);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != WavePartProperty || !_attached) return;
        _waveforms.Clear();
        _pendingPeaks = null;
        ObservePeaks();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        DocManager.Inst.AddSubscriber(this);
        ObservePeaks();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _attached = false;
        DocManager.Inst.RemoveSubscriber(this);
        _pendingPeaks = null;
        _waveforms.Clear();
    }

    /// <summary>当前分片的波形加载完成后重新绘制。</summary>
    private void ObservePeaks()
    {
        UWavePart? part = WavePart;
        Task<WavePeaks>? peaks = part?.Peaks;
        if (peaks == null || peaks.IsCompleted || ReferenceEquals(peaks, _pendingPeaks)) return;

        _pendingPeaks = peaks;
        peaks.ContinueWith(task => Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_pendingPeaks, task) || !ReferenceEquals(WavePart, part)) return;
            _pendingPeaks = null;
            if (ReferenceEquals(part?.Peaks, task) && task.IsCompletedSuccessfully) InvalidateVisual();
        }), TaskScheduler.Default);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        // 透明背景保留指针命中区域。
        context.DrawRectangle(Brushes.Transparent, null, new Rect(Bounds.Size));
        UWavePart? part = WavePart;
        double x = part == null ? 0 : (part.position - TickOffset) * TickWidth;
        double width = part == null ? 0 : part.Duration * TickWidth;
        DrawBound(context, part, x, x + width);

        if (part == null || WaveformFill is not { } fill) return;
        ObservePeaks();
        _waveforms.BeginFrame(TickWidth, IsHorizontalZooming);
        _waveforms.Draw(context, part, DocManager.Inst.Project.timeAxis,
            new Rect(x, 0, width, Bounds.Height), Bounds.Width, fill);
        _waveforms.EndFrame();
    }

    /// <summary>标记分片左右两侧的不可编辑范围。</summary>
    private void DrawBound(DrawingContext context, UWavePart? part, double start, double end)
    {
        IBrush brush = ThemeResources.GetBrush("Sem.Color.GlassOverlay");
        if (part == null)
        {
            context.DrawRectangle(brush, null, new Rect(Bounds.Size));
            return;
        }

        if (start > 0)
        {
            using (context.PushOpacity(0.5))
                context.DrawRectangle(brush, null, new Rect(0, 0, Math.Min(start, Bounds.Width), Bounds.Height));
        }
        if (end < Bounds.Width)
        {
            double left = Math.Max(end, 0);
            using (context.PushOpacity(0.5))
                context.DrawRectangle(brush, null, new Rect(left, 0, Bounds.Width - left, Bounds.Height));
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        ViewModel?.Gesture.OnPointerPressed(e, this);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        ViewModel?.Gesture.OnPointerMoved(e, this);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        ViewModel?.Gesture.OnPointerReleased(e, this);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        ViewModel?.Gesture.OnPointerCancelled(e, this);
    }

    /// <summary>音频分片或工程时轴更新时请求重绘，由缓存判断哪些数据失效。</summary>
    public void OnNext(UCommand cmd, bool isUndo)
    {
        if (cmd is ProjectCommand or LoadProjectNotification ||
            cmd is PartCommand partCommand && ReferenceEquals(partCommand.part, WavePart))
            InvalidateVisual();
    }
}
