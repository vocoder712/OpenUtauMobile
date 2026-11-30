using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using DynamicData.Binding;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using OpenUtauMobile.Controls.Gestures;
using OpenUtauMobile.Themes.OpenUtauMobile.Runtime.Generation;
using OpenUtauMobile.Themes.OpenUtauMobile.Runtime.Resources;
using OpenUtauMobile.ViewModels;

namespace OpenUtauMobile.Controls;

/// <summary>
/// 编曲区分片画布。负责绘制所有 UPart（音符缩略图 / 波形缩略图 / 名称标签），
/// 并通过 ICmdSubscriber 订阅 DocManager 命令以维护内部绘制缓存的一致性。
/// </summary>
public partial class PartsCanvas : Control, ICmdSubscriber
{
    #region Avalonia 属性

    // 变换属性：像素/Tick (横向缩放)
    public static readonly StyledProperty<double> TickWidthProperty =
        AvaloniaProperty.Register<PartsCanvas, double>(nameof(TickWidth), 0.1);

    // 变换属性：轨道高度 (纵向缩放/固定高度)
    public static readonly StyledProperty<double> TrackHeightProperty =
        AvaloniaProperty.Register<PartsCanvas, double>(nameof(TrackHeight), 50.0);

    // 变换属性：X轴偏移 (平移/滚动)
    public static readonly StyledProperty<double> TickOffsetProperty =
        AvaloniaProperty.Register<PartsCanvas, double>(nameof(TickOffset));

    // 变换属性：Y轴偏移 (平移/滚动)
    public static readonly StyledProperty<double> TrackOffsetProperty =
        AvaloniaProperty.Register<PartsCanvas, double>(nameof(TrackOffset));

    public static readonly StyledProperty<IBrush?> WaveformFillProperty =
        AvaloniaProperty.Register<PartsCanvas, IBrush?>(nameof(WaveformFill));

    public static readonly StyledProperty<bool> IsHorizontalZoomingProperty =
        AvaloniaProperty.Register<PartsCanvas, bool>(nameof(IsHorizontalZooming));

    // 选中的 Parts 列表
    public static readonly StyledProperty<ObservableCollectionExtended<UPart>> SelectedPartsProperty =
        AvaloniaProperty.Register<PartsCanvas, ObservableCollectionExtended<UPart>>(nameof(SelectedParts));

    // 编辑模式
    public static readonly StyledProperty<TrackEditMode> TrackEditModeProperty =
        AvaloniaProperty.Register<PartsCanvas, TrackEditMode>(nameof(TrackEditMode));

    public double TickWidth
    {
        get => GetValue(TickWidthProperty);
        set => SetValue(TickWidthProperty, value);
    }

    public double TrackHeight
    {
        get => GetValue(TrackHeightProperty);
        set => SetValue(TrackHeightProperty, value);
    }

    public double TickOffset
    {
        get => GetValue(TickOffsetProperty);
        set => SetValue(TickOffsetProperty, value);
    }

    public double TrackOffset
    {
        get => GetValue(TrackOffsetProperty);
        set => SetValue(TrackOffsetProperty, value);
    }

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

    public ObservableCollectionExtended<UPart> SelectedParts
    {
        get => GetValue(SelectedPartsProperty);
        set => SetValue(SelectedPartsProperty, value);
    }

    public TrackEditMode TrackEditMode
    {
        get => GetValue(TrackEditModeProperty);
        set => SetValue(TrackEditModeProperty, value);
    }

    #endregion

    #region 静态绘制资源

    private const double PartCornerRadius = 6;
    private const double PhraseProgressHeight = 8;

    #endregion

    #region 内部缓存结构

    /// <summary>
    /// UVoicePart 的音符 tone 范围缓存。
    /// 仅与 part 内容相关，视口变化不使其失效。
    /// </summary>
    private struct ToneRangeEntry
    {
        public int MinTone;
        public int MaxTone;
    }

    private readonly Dictionary<UVoicePart, ToneRangeEntry>
        _toneRangeCache = []; // 缓存 UVoicePart 的音符 tone 范围，避免每帧扫描所有音符计算范围

    private readonly WavePartEnvelopeCache _waveforms;
    private readonly Dictionary<UWavePart, Task<WavePeaks>> _pendingPeakLoads = [];

    /// <summary>每个选中分片只缓存当前宽度的省略文本，避免滚动时反复排版或积累历史宽度。</summary>
    private sealed record SelectedLabelEntry(string Text, IBrush Brush, double MaxWidth, TextLayout Layout);

    private readonly Dictionary<UPart, SelectedLabelEntry> _selectedLabelCache = [];

    /// <summary>每个分片只保留当前标签尺寸的像素坐标轮廓，宽度变化时重建，避免逐帧分配。</summary>
    private readonly Dictionary<UPart, (Size Size, StreamGeometry Geometry)> _selectedLabelGeometryCache = [];

    /// <summary>释放随选区或画布生命周期结束的标签排版和轮廓缓存。</summary>
    private void ClearSelectedLabelCache()
    {
        foreach (SelectedLabelEntry entry in _selectedLabelCache.Values) entry.Layout.Dispose();
        _selectedLabelCache.Clear();
        _selectedLabelGeometryCache.Clear();
    }

    #endregion

    #region 手势解释器

    private readonly GestureInterpreter _gesture = new();
    private EditorViewModel? _boundViewModel;
    private bool _isAttached;

    #endregion

    // 静态构造
    static PartsCanvas()
    {
        // 以下属性变化时触发重绘
        AffectsRender<PartsCanvas>(
            TickWidthProperty, TrackHeightProperty,
            TickOffsetProperty, TrackOffsetProperty, SelectedPartsProperty,
            WaveformFillProperty, IsHorizontalZoomingProperty);
    }

    public PartsCanvas() => _waveforms = new WavePartEnvelopeCache(this);

    #region 生命周期

    protected override void OnDataContextChanged(EventArgs e)
    {
        EndDesktopPointer(true);
        _gesture.Cancel();
        base.OnDataContextChanged(e);

        // 订阅只在可见树中有效；导航重建视图不能留下指向旧画布的事件。
        if (_boundViewModel != null)
        {
            _boundViewModel.RequestInvalidateVisual -= InvalidateVisual;
            _boundViewModel.PhraseProgressChanged -= InvalidateVisual;
        }
        _boundViewModel = DataContext as EditorViewModel;
        DocManager.Inst.RemoveSubscriber(this);
        if (_isAttached && _boundViewModel != null)
        {
            DocManager.Inst.AddSubscriber(this);
            _boundViewModel.RequestInvalidateVisual += InvalidateVisual;
            _boundViewModel.PhraseProgressChanged += InvalidateVisual;
        }

        if (_boundViewModel is not { } vm)
        {
            _gesture.Tap = _gesture.DoubleTap = _gesture.DragBegin = null;
            _gesture.DragUpdate = null;
            _gesture.DragEnd = null;
            _gesture.PinchUpdate = null;
            _gesture.PinchEnd = null;
            _gesture.TwoFingerTap = _gesture.ThreeFingerTap = null;
            return;
        }

        _gesture.Tap = pt => vm.OnGestureTap(pt);
        _gesture.DoubleTap = pt => vm.OnGestureDoubleTap(pt);
        _gesture.DragBegin = start => vm.OnGestureDragBegin(start);
        _gesture.DragUpdate = (_, step, total, current, ts) => vm.OnGestureDragUpdate(current, step, total, ts);
        _gesture.DragEnd = (end, _, ts) => vm.OnGestureDragEnd(end, ts);
        _gesture.PinchUpdate = (scaleX, scaleY, center, panDelta) =>
            vm.OnGesturePinchUpdate(scaleX, scaleY, center, panDelta);
        _gesture.PinchEnd = vm.OnGesturePinchEnd;
        _gesture.TwoFingerTap = () => vm.OnTwoFingerTap();
        _gesture.ThreeFingerTap = () => vm.OnThreeFingerTap();
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (DataContext is EditorViewModel vm)
            vm.OnTrackAreaSizeChanged(e.NewSize.Width, e.NewSize.Height);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;
        DocManager.Inst.RemoveSubscriber(this);
        if (_boundViewModel != null)
        {
            DocManager.Inst.AddSubscriber(this);
            _boundViewModel.RequestInvalidateVisual -= InvalidateVisual;
            _boundViewModel.RequestInvalidateVisual += InvalidateVisual;
            _boundViewModel.PhraseProgressChanged -= InvalidateVisual;
            _boundViewModel.PhraseProgressChanged += InvalidateVisual;
        }
        if (SelectedParts != null)
        {
            SelectedParts.CollectionChanged -= OnCollectionChanged;
            SelectedParts.CollectionChanged += OnCollectionChanged;
        }
        InvalidateVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        EndDesktopPointer(true);
        _gesture.Cancel();
        _isAttached = false;
        if (_boundViewModel != null)
        {
            _boundViewModel.RequestInvalidateVisual -= InvalidateVisual;
            _boundViewModel.PhraseProgressChanged -= InvalidateVisual;
        }
        if (SelectedParts != null) SelectedParts.CollectionChanged -= OnCollectionChanged;
        base.OnDetachedFromVisualTree(e);
        DocManager.Inst.RemoveSubscriber(this);
        _waveforms.Clear();
        _pendingPeakLoads.Clear();
        ClearSelectedLabelCache();
        _toneRangeCache.Clear();
    }

    #endregion

    #region 属性/集合变更

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == SelectedPartsProperty)
        {
            ClearSelectedLabelCache();
            // 绑定/解绑集合变更事件
            if (change.OldValue is INotifyCollectionChanged oldList)
                oldList.CollectionChanged -= OnCollectionChanged;
            if (_isAttached && change.NewValue is INotifyCollectionChanged newList)
                newList.CollectionChanged += OnCollectionChanged;

            InvalidateVisual();
        }
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        ClearSelectedLabelCache();
        if (e.OldItems != null)
        {
            foreach (object? item in e.OldItems)
            {
                if (item is UVoicePart vp)
                    _toneRangeCache.Remove(vp);
            }
        }
        InvalidateVisual();
    }

    /// <summary>只为进入视口的音频分片等待当前波形任务。</summary>
    private void RegisterPeaksCallback(UWavePart part)
    {
        Task<WavePeaks> peaks = part.Peaks;
        if (peaks.IsCompleted ||
            _pendingPeakLoads.TryGetValue(part, out Task<WavePeaks>? pending) && ReferenceEquals(peaks, pending))
            return;
        _pendingPeakLoads[part] = peaks;
        peaks.ContinueWith(task => Dispatcher.UIThread.Post(() =>
        {
            if (!_pendingPeakLoads.TryGetValue(part, out Task<WavePeaks>? current) ||
                !ReferenceEquals(current, task)) return;
            _pendingPeakLoads.Remove(part);
            if (ReferenceEquals(part.Peaks, task) && task.IsCompletedSuccessfully) InvalidateVisual();
        }), TaskScheduler.Default);
    }

    private void ForgetWavePart(UWavePart part)
    {
        _waveforms.Remove(part);
        _pendingPeakLoads.Remove(part);
    }

    #endregion

    #region DocManager 命令订阅

    /// <summary>
    /// 接收 DocManager 命令通知。
    /// 任意 NoteCommand 完成后，在 UI 线程使对应 part 的 tone 范围缓存失效。
    /// </summary>
    public void OnNext(UCommand cmd, bool isUndo)
    {
        switch (cmd)
        {
            case LoadProjectNotification:
                ClearSelectedLabelCache();
                _waveforms.Clear();
                _pendingPeakLoads.Clear();
                InvalidateVisual();
                break;
            case RemoveTrackCommand removeTrack when !isUndo:
                foreach (UPart removed in removeTrack.removedParts)
                    if (removed is UWavePart removedWave) ForgetWavePart(removedWave);
                InvalidateVisual();
                break;
            case TrackCommand:
            case ProjectCommand:
            case PhonemizedNotification:
                InvalidateVisual();
                break;
            case PartCommand { part: UWavePart wave } partCommand:
                if (partCommand is RemovePartCommand && !isUndo || partCommand is AddPartCommand && isUndo)
                    ForgetWavePart(wave);
                InvalidateVisual();
                break;
            case NoteCommand noteCmd:
                Dispatcher.UIThread.Post(() =>
                {
                    _toneRangeCache.Remove(noteCmd.Part);
                    InvalidateVisual();
                });
                break;
        }
    }

    #endregion

    #region 绘图

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        UProject project = DocManager.Inst.Project;
        List<UPart> parts = project.parts;
        _waveforms.BeginFrame(TickWidth, IsHorizontalZooming);
        // 透明矩形确保控件能接收指针事件
        context.DrawRectangle(Brushes.Transparent, null, new Rect(Bounds.Size));

        foreach (UPart part in parts)
        {
            double x = (part.position - TickOffset) * TickWidth;
            double y = part.trackNo * TrackHeight - TrackOffset;
            double width = part.Duration * TickWidth;
            double height = TrackHeight;

            // 完全在视口外：跳过，不进行任何绘制
            if (x + width < 0 || x > Bounds.Width) continue;
            if (y + height < 0 || y > Bounds.Height) continue;

            bool selected = SelectedParts != null && SelectedParts.Contains(part); // 是否选中
            PartLayout layout = PartLayout.Calculate(x, y, width, height, selected);
            Rect rect = layout.Body;
            if (rect.Width <= 0 || rect.Height <= 0) continue;
            SolidColorBrush brush = TrackPalette.GetTrackColor(project.tracks[part.trackNo].TrackColor)
                .AccentColor;

            // 1. 背景色块 + 边框
            using (context.PushOpacity(selected ? 1 : 0.64))
            {
                if (selected)
                    context.DrawRectangle(ThemeResources.GetBrush("Sem.Color.Primary"), null, layout.Frame,
                        radiusX: PartCornerRadius, radiusY: PartCornerRadius);
                if (layout.Fill.Width > 0)
                    context.DrawRectangle(brush, null, layout.Fill,
                        radiusX: PartCornerRadius, radiusY: PartCornerRadius);
            }

            if (layout.Fill.Width > 0 && Preferences.Default.RenderStatusInTrackBar &&
                part is UVoicePart { notes.Count: > 0 } progressPart)
                DrawPhraseProgress(context, progressPart, layout);

            // 2. 缩略图按完整主体绘制在宽侧边框之上，两侧的音符和波形不被背景内缩裁掉。
            using (context.PushClip(new RoundedRect(layout.Body, PartCornerRadius)))
            {
                switch (part)
                {
                    case UVoicePart { notes.Count: > 0 } voicePart:
                        DrawNotePreview(context, voicePart, rect);
                        break;
                    case UWavePart wavePart when rect.Bottom > 0 && rect.Top < Bounds.Height &&
                                                     WaveformFill is { } fill:
                        RegisterPeaksCallback(wavePart);
                        _waveforms.Draw(context, wavePart, project.timeAxis, rect, Bounds.Width, fill);
                        break;
                }

                if (!selected) DrawPartLabel(context, part, rect, brush);
            }
        }
        _waveforms.EndFrame();

        // 选中标签和调整手柄统一置于分片内容之上。
        foreach (UPart part in parts)
        {
            if (SelectedParts == null || !SelectedParts.Contains(part)) continue;
            PartLayout layout = PartLayout.Calculate(
                (part.position - TickOffset) * TickWidth, part.trackNo * TrackHeight - TrackOffset,
                part.Duration * TickWidth, TrackHeight, true);
            if (layout.Body.Width <= 0 || layout.Body.Height <= 0 ||
                layout.Frame.Bottom <= 0 || layout.Frame.Top >= Bounds.Height) continue;
            DrawSelectedPartLabel(context, part, layout);
            DrawResizeGripLines(context, layout);
        }
        if (_desktopBox is { } box) context.DrawRectangle(null, ThemeResources.GetPen("Sem.Color.Primary", 1), box);
    }

    /// <summary>沿完整分片对齐乐句条段，并裁剪到选择边框内侧。</summary>
    private void DrawPhraseProgress(DrawingContext context, UVoicePart part, PartLayout layout)
    {
        if (_boundViewModel is not { } editor) return;

        using var clip = context.PushClip(new RoundedRect(layout.Fill, PartCornerRadius));
        using var opacity = context.PushOpacity(0.65);
        Rect body = layout.Body;
        double height = Math.Min(PhraseProgressHeight, body.Height);
        double top = body.Bottom - height;
        IBrush brush = ThemeResources.GetBrush("Sem.Color.Outline");
        if (part.renderPhrases.Count == 0)
        {
            context.FillRectangle(brush, new Rect(body.Left, top, body.Width, height));
            return;
        }

        double left = body.Left;
        for (int i = 0; i < part.renderPhrases.Count; i++)
        {
            RenderPhrase phrase = part.renderPhrases[i];
            // 与桌面分片一样，乐句块覆盖到其结束位置，末块延伸到分片末尾。
            double right = i == part.renderPhrases.Count - 1
                ? body.Right
                : Math.Clamp((phrase.end - TickOffset) * TickWidth, left, body.Right);
            if (right > left && !editor.IsPhraseRendered(part, phrase))
                context.FillRectangle(brush, new Rect(left, top, right - left, height));
            left = right;
        }
    }

    /// <summary>
    /// 按实际 dp 尺寸创建左侧页签：左下角为直角，右侧为固定 45° 斜边。
    /// 空间极窄时，斜边与左边缘相接。
    /// </summary>
    /// <param name="width">完整页签宽度，包含斜边占用的宽度。</param>
    /// <param name="height">页签高度，同时决定 45° 斜边的横向宽度。</param>
    private static StreamGeometry CreateTabGeometry(double width, double height)
    {
        StreamGeometry geometry = new();
        using StreamGeometryContext path = geometry.Open();
        path.BeginFigure(new Point(0, 0), true);
        path.LineTo(new Point(width, 0));
        path.LineTo(new Point(Math.Max(0, width - height), height));
        path.LineTo(new Point(0, height));
        path.EndFigure(true);
        return geometry;
    }

    /// <summary>复用当前分片标签的实际尺寸轮廓，保证标签长度变化时斜率不变。</summary>
    private StreamGeometry GetLabelTabGeometry(UPart part, Size size)
    {
        if (_selectedLabelGeometryCache.TryGetValue(part, out var cached) && cached.Size == size)
            return cached.Geometry;
        StreamGeometry geometry = CreateTabGeometry(size.Width, size.Height);
        _selectedLabelGeometryCache[part] = (size, geometry);
        return geometry;
    }

    /// <summary>在指定范围内绘制两条 OnPrimary 竖向手柄线。</summary>
    private static void DrawGripLines(DrawingContext context, Rect bounds)
    {
        if (bounds.Height <= 2 || bounds.Width <= 2) return;
        double halfLength = Math.Min(12, bounds.Height / 4);
        double halfGap = Math.Min(2, bounds.Width / 4);
        Point center = bounds.Center;
        IPen pen = ThemeResources.GetPen("Sem.Color.OnPrimary", 1.5);
        context.DrawLine(pen, new Point(center.X - halfGap, center.Y - halfLength),
            new Point(center.X - halfGap, center.Y + halfLength));
        context.DrawLine(pen, new Point(center.X + halfGap, center.Y - halfLength),
            new Point(center.X + halfGap, center.Y + halfLength));
    }

    /// <summary>在左右宽边框内绘制竖向抓握线，以整个轨道的 Frame 中心为竖直中心。</summary>
    private static void DrawResizeGripLines(DrawingContext context, PartLayout layout)
    {
        using (context.PushClip(new RoundedRect(layout.Frame, PartCornerRadius)))
        {
            DrawGripLines(context, new Rect(layout.Frame.Left, layout.Frame.Top, PartLayout.SideBorder,
                layout.Frame.Height));
            DrawGripLines(context, new Rect(layout.Frame.Right - PartLayout.SideBorder, layout.Frame.Top,
                PartLayout.SideBorder, layout.Frame.Height));
        }
    }

    /// <summary>
    /// 在 part 矩形左上角绘制名称标签。
    /// </summary>
    private void DrawPartLabel(DrawingContext context, UPart part, Rect rect, IBrush partBrush)
    {
        TextLayout textLayout = TextLayoutCache.Get(part.DisplayName, ThemeResources.GetBrush("Sem.Color.OnSurface"),
            PartLayout.LabelFontSize);
        double labelLeft = Math.Max(rect.Left + PartLayout.LabelHorizontalPadding, PartLayout.LabelHorizontalPadding);
        double labelRight = Math.Min(rect.Right - PartLayout.LabelHorizontalPadding, Bounds.Width - PartLayout.LabelHorizontalPadding);

        if (labelLeft + textLayout.Width > labelRight)
        {
            return;
        }

        using (context.PushClip(new RoundedRect(rect, PartCornerRadius)))
        using (context.PushTransform(Matrix.CreateTranslation(labelLeft, rect.Y + PartLayout.LabelVerticalPadding)))
        {
            using (context.PushOpacity(0.6))
            {
                // 半透明色块遮住缩略图，使文字清晰可读
                context.DrawRectangle(
                    partBrush,
                    null,
                    new Rect(0, 0, textLayout.Width, textLayout.Height));
            }

            textLayout.Draw(context, new Point());
        }
    }

    /// <summary>获取宽度受限的单行页签文本，空间不足时使用省略号。</summary>
    private TextLayout GetSelectedLabelLayout(UPart part, TextLayout full, double maxWidth)
    {
        if (full.Width <= maxWidth) return full;
        IBrush brush = ThemeResources.GetBrush("Sem.Color.OnPrimary");
        if (_selectedLabelCache.TryGetValue(part, out SelectedLabelEntry? cached))
        {
            if (cached.Text == part.DisplayName && ReferenceEquals(cached.Brush, brush) && cached.MaxWidth == maxWidth)
                return cached.Layout;
            cached.Layout.Dispose();
        }
        TextLayout trimmed = new(part.DisplayName, new Typeface(FontFamily.Default), PartLayout.LabelFontSize, brush,
            textWrapping: TextWrapping.NoWrap, textTrimming: TextTrimming.CharacterEllipsis,
            maxWidth: maxWidth, maxLines: 1);
        _selectedLabelCache[part] = new SelectedLabelEntry(part.DisplayName, brush, maxWidth, trimmed);
        return trimmed;
    }

    /// <summary>在顶边内侧绘制用于拖动分片的标签。</summary>
    private void DrawSelectedPartLabel(DrawingContext context, UPart part, PartLayout layout)
    {
        TextLayout full = PartLayout.GetSelectedLabelText(part.DisplayName);
        Rect tab = layout.GetLabelTab(Bounds.Width, full);
        if (tab.Width <= 0) return;
        double maxTextWidth = tab.Width - tab.Height - PartLayout.LabelHorizontalPadding * 2;
        using (context.PushClip(new RoundedRect(layout.Frame, PartCornerRadius)))
        using (context.PushClip(tab))
        using (context.PushTransform(Matrix.CreateTranslation(tab.Left, tab.Top)))
        {
            context.DrawGeometry(ThemeResources.GetBrush("Sem.Color.Primary"), null, GetLabelTabGeometry(part, tab.Size));
            if (maxTextWidth >= PartLayout.LabelFontSize)
            {
                TextLayout text = GetSelectedLabelLayout(part, full, maxTextWidth);
                text.Draw(context, new Point(PartLayout.LabelHorizontalPadding, PartLayout.LabelVerticalPadding));
            }
        }
    }

    /// <summary>
    /// 在 part 矩形内绘制音符线段缩略图。
    /// </summary>
    private void DrawNotePreview(DrawingContext context, UVoicePart part, Rect rect)
    {
        IPen notePen = ThemeResources.GetPen("Sem.Color.OnSurfaceVariant", 2);

        // 快速剪枝：检查 rect 是否在视口范围内完全可见
        if (rect.Right <= 0 || rect.Left >= Bounds.Width) return;
        if (rect.Bottom <= 0 || rect.Top >= Bounds.Height) return;
        // tone 范围：缓存命中直接用，miss 时全量扫描一次并写入
        if (!_toneRangeCache.TryGetValue(part, out ToneRangeEntry range))
        {
            int minTone = int.MaxValue, maxTone = int.MinValue;
            foreach (UNote n in part.notes)
            {
                if (n.tone < minTone) minTone = n.tone;
                if (n.tone > maxTone) maxTone = n.tone;
            }

            range = new ToneRangeEntry { MinTone = minTone, MaxTone = maxTone };
            _toneRangeCache[part] = range;
        }

        int lo = range.MinTone, hi = range.MaxTone;
        // 至少保持 52 个半音音域，防止单一音高的音符撑满全部高度
        if (hi - lo < 52)
        {
            int pad = (52 - (hi - lo)) / 2;
            lo -= pad;
            hi += pad;
        }

        int toneSpan = hi - lo;
        if (toneSpan <= 0) return;

        double scaleY = (rect.Height - 4) / toneSpan; // 上下各留 2px 内边距
        double partW = rect.Width;

        // 视口左边缘在 part 内部坐标系（x=0 = part.position）下对应的 tick
        int viewLeftTick = (int)(TickOffset - part.position);
        double viewLeftX = viewLeftTick * TickWidth;
        // 视口右边缘在 part 内部坐标系下的 x，用于提前终止有序音符遍历
        double viewRightX = (TickOffset + Bounds.Width / TickWidth - part.position) * TickWidth;

        using (context.PushClip(new RoundedRect(rect, PartCornerRadius)))
        using (context.PushTransform(Matrix.CreateTranslation(rect.X, rect.Y + 2)))
        {
            foreach (UNote note in part.notes)
            {
                double noteX1 = note.position * TickWidth;

                // SortedSet 按 position 升序；起点超出 part 右侧则后续全部超出
                if (noteX1 >= partW) break;
                // 音符起点超出视口右侧则后续全部不可见
                if (noteX1 >= viewRightX) break;

                double noteX2 = note.End * TickWidth;
                // 音符右端仍在视口左侧。
                if (noteX2 <= viewLeftX) continue;

                double noteY = (hi - note.tone) * scaleY;
                context.DrawLine(notePen, new Point(noteX1, noteY), new Point(noteX2, noteY));
            }
        }
    }


    #endregion

    #region 手势事件
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!HandleDesktopPressed(e)) _gesture.OnPointerPressed(e, this);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!HandleDesktopMoved(e)) _gesture.OnPointerMoved(e, this);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_desktopPointer == e.Pointer) { EndDesktopPointer(false, e.GetPosition(this), e.Timestamp); e.Handled = true; }
        else if (DataContext is not EditorViewModel { UseDesktopInput: true } || e.Pointer.Type != PointerType.Mouse) _gesture.OnPointerReleased(e, this);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_desktopPointer == e.Pointer) EndDesktopPointer(true);
        _gesture.OnPointerCancelled(e, this);
    }
    #endregion
}
