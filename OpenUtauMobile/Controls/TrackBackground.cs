using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtauMobile.Themes.OpenUtauMobile.Runtime;
using OpenUtauMobile.Themes.OpenUtauMobile.Runtime.Resources;
using ReactiveUI;

namespace OpenUtauMobile.Controls;

/// <summary>
/// 绘制走带编曲区的选中轨道底色和轨道分隔线。
/// </summary>
public class TrackBackground : Control, ICmdSubscriber
{
    private IDisposable? _themeSubscription;

    public static readonly StyledProperty<double> TrackHeightProperty =
        AvaloniaProperty.Register<TrackBackground, double>(nameof(TrackHeight));

    public static readonly StyledProperty<double> TrackOffsetProperty =
        AvaloniaProperty.Register<TrackBackground, double>(nameof(TrackOffset));

    /// <summary>当前选中的轨道。</summary>
    public static readonly StyledProperty<UTrack?> SelectedTrackProperty =
        AvaloniaProperty.Register<TrackBackground, UTrack?>(nameof(SelectedTrack));

    /// <summary>按轨道引用跟随重排，空选区不绘制底色。</summary>
    public UTrack? SelectedTrack
    {
        get => GetValue(SelectedTrackProperty);
        set => SetValue(SelectedTrackProperty, value);
    }

    public double TrackHeight
    {
        get => GetValue(TrackHeightProperty);
        set => SetValue(TrackHeightProperty, value);
    }

    public double TrackOffset
    {
        get => GetValue(TrackOffsetProperty);
        set => SetValue(TrackOffsetProperty, value);
    }

    static TrackBackground()
    {
        AffectsRender<TrackBackground>(SelectedTrackProperty, TrackHeightProperty, TrackOffsetProperty);
    }

    public TrackBackground()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _themeSubscription = MessageBus.Current.Listen<ThemeChangedEvent>()
            .Subscribe(_ => InvalidateVisual());
        DocManager.Inst.AddSubscriber(this);
        InvalidateVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _themeSubscription?.Dispose();
        _themeSubscription = null;
        DocManager.Inst.RemoveSubscriber(this);
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>轨道增删改变分隔线数量，重排可能只改变选中轨道的序号。</summary>
    public void OnNext(UCommand cmd, bool isUndo)
    {
        if (cmd is LoadProjectNotification or AddTrackCommand or RemoveTrackCommand ||
            SelectedTrack != null && cmd is MoveTrackCommand or SetTrackNoCommand)
            InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        int trackCount = DocManager.Inst.Project.tracks.Count;

        double trackHeight = TrackHeight;
        double trackOffset = TrackOffset;

        if (trackHeight <= 0) return;

        double width = Bounds.Width;
        double height = Bounds.Height;

        if (SelectedTrack is { } track)
        {
            double top = track.TrackNo * trackHeight - trackOffset;
            using (context.PushOpacity(0.08))
                context.FillRectangle(ThemeResources.GetBrush("Sem.Color.Primary"), new Rect(0, top, width, trackHeight));
        }

        // 仅绘制视口内的轨道下边界，弱化分隔线以突出选中底色。
        int first = Math.Max(1, (int)Math.Ceiling(trackOffset / trackHeight));
        int last = Math.Min(trackCount, (int)Math.Floor((trackOffset + height) / trackHeight));
        IPen pen = ThemeResources.GetPen("Sem.Color.OutlineVariant", 1);
        using (context.PushOpacity(0.55))
        {
            for (int i = first; i <= last; i++)
            {
                double y = Math.Round(i * trackHeight - trackOffset) + 0.5;
                context.DrawLine(pen, new Point(0, y), new Point(width, y));
            }
        }
    }
}
