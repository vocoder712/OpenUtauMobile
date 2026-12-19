using System;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenUtau.Core.Util;
using OpenUtauMobile.Controls;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.Services.Editor;
using OpenUtauMobile.ViewModels;
using ReactiveUI;

namespace OpenUtauMobile.Views;

public partial class EditorView : UserControl
{
    private readonly EditorInputController _input;
    private Grid TrackAreaGrid => Arrangement.LayoutGrid;
    private Control PianoRollAreaGrid => PianoSurface;
    private Grid PART_PianoRollGrid => PianoSurface.LayoutGrid;
    private PhonemeParamPanel PhonemeParamPanel => PianoSurface.ParameterPanel;

    // ── 分割拖拽状态 ──
    private bool _splitPointerDown;
    private bool _splitDragging;
    private Point _splitPressAbsPoint;
    private double _splitPressPrimaryExtent;
    private double _splitPressHandleAxisRatio;
    private double _portraitTrackExtent = ViewConstants.EditorSplitDefaultTrackExtentPortrait;
    private double _landscapeTrackExtent;
    private double _portraitHandleAxisRatio = 0.5;
    private double _landscapeHandleAxisRatio = 0.5;
    private bool _isLandscape;
    private Color _detailShadowColor;
    private bool _responsiveLayoutInitialized;
    private MixerPanel? _mixerPanel;

    public bool IsMixerOpen => _mixerPanel != null && DetailAreaHost.Children.Contains(_mixerPanel);

    private void OnOpenMixerClick(object? sender, RoutedEventArgs e)
    {
        if (OpenMixerButton.IsChecked == true) OpenMixer();
        else CloseMixer();
    }

    public void OpenMixer()
    {
        if (IsMixerOpen || DataContext is not EditorViewModel vm) return;
        EditorModePicker.CloseOpenPicker();
        _input.CancelEditorInput();
        _mixerPanel ??= CreateMixerPanel();
        OnMagnifierClose();
        vm.PianoRollViewModel.SetPresentationSuspended(true);
        // 移除整个控件树，参数面板、模式按钮和上下文菜单一同停止绘制与命中。
        DetailAreaHost.Children.Remove(PianoRollAreaGrid);
        DetailAreaHost.Children.Add(_mixerPanel);
        OpenMixerButton.IsChecked = true;
        _input.ActiveArea = EditorInputController.EditArea.Mixer;
        _input.QueueEditorFocusRepair();
    }

    private MixerPanel CreateMixerPanel()
    {
        MixerPanel panel = new();
        panel.CloseRequested += CloseMixer;
        return panel;
    }

    public void CloseMixer()
    {
        if (!IsMixerOpen) return;
        DetailAreaHost.Children.Remove(_mixerPanel!);
        DetailAreaHost.Children.Add(PianoRollAreaGrid);
        OpenMixerButton.IsChecked = false;
        _input.ActiveArea = EditorInputController.EditArea.PianoRoll;
        _input.QueueEditorFocusRepair();
        if (DataContext is EditorViewModel vm)
        {
            vm.PianoRollViewModel.SetPresentationSuspended(false);
            // 暂停展示期间播放头仍可能移动，恢复时也需同步停止状态下的位置。
            vm.PianoRollViewModel.SyncPlaybackState(vm.PlayPosTick, vm.IsPlaying, vm.IsWaitingRender);
        }
    }

    // ── 轨道头列宽动画 ──
    private IDisposable? _viewModelSubscription;
    private DispatcherTimer? _widthAnimTimer;
    private double _widthAnimTarget;
    private double _widthAnimStart;
    private DateTime _widthAnimStartTime;

    public EditorView()
    {
        InitializeComponent();
        _input = new EditorInputController(this, Arrangement, PianoSurface,
            () => IsMixerOpen, () => _mixerPanel);

        SplitDragHandle.PointerPressed += OnSplitHandlePointerPressed;
        SplitDragHandle.PointerMoved += OnSplitHandlePointerMoved;
        SplitDragHandle.PointerReleased += OnSplitHandlePointerReleased;
        SplitDragHandle.PointerCaptureLost += OnSplitHandlePointerCaptureLost;
        EditorGrid.SizeChanged += (_, e) =>
        {
            if (!_responsiveLayoutInitialized || e.NewSize.Width <= 0 || e.NewSize.Height <= 0) return;
            SetCurrentTrackExtent(_isLandscape ? _landscapeTrackExtent : _portraitTrackExtent, remember: false);
            UpdateSplitOverlayVisual();
        };

        PhonemeParamPanel.RequestMagnifierOpen += OnParameterMagnifierOpen;
        PhonemeParamPanel.RequestMagnifierUpdate += OnParameterMagnifierUpdate;
        PhonemeParamPanel.RequestMagnifierClose += OnMagnifierClose;
        AttachedToVisualTree += (_, _) =>
        {
            if (DataContext is EditorViewModel vm) BindViewModel(vm);
            InitializeResponsiveLayout();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            EditorModePicker.CloseOpenPicker();
            // 临时离开页面不销毁编辑状态，但旧视图不能继续订阅编辑器或放大镜事件。
            _viewModelSubscription?.Dispose();
            _viewModelSubscription = null;
            _widthAnimTimer?.Stop();
        };

        // 初始化轨道头列宽动画
        InitializeTrackHeaderAnimation();

        // 订阅 DataContext 变化，绑定到 ViewModel
        this.WhenAnyValue(x => x.DataContext).Subscribe(context =>
        {
            _viewModelSubscription?.Dispose();
            _viewModelSubscription = null;
            PART_PianoRollGrid.DataContext = (context as EditorViewModel)?.PianoRollViewModel;
            if (this.IsAttachedToVisualTree() && context is EditorViewModel vm) BindViewModel(vm);
        });
    }

    private void BindViewModel(EditorViewModel vm)
    {
        // 直接绑定独立编辑区的上下文，避免继承传播期间重入赋值令子绑定失效；卸载时也保留绑定源。
        PART_PianoRollGrid.DataContext = vm.PianoRollViewModel;
        if (IsMixerOpen) vm.PianoRollViewModel.SetPresentationSuspended(true);
        _viewModelSubscription?.Dispose();
        CompositeDisposable disp = new();
        _viewModelSubscription = disp;
        this.GetResourceObservable("Sem.Value.Shadow").Subscribe(value =>
        {
            if (value is not Color color) return;
            _detailShadowColor = color;
            UpdateDetailShadow();
        }).DisposeWith(disp);
        new PartSelectionToolbarBinding(PartToolbar, EditorPageLayer, Arrangement.PartsCanvas, vm,
            () => Arrangement.IsEffectivelyVisible, () => _input.ActiveArea = EditorInputController.EditArea.Tracks).DisposeWith(disp);
        new NoteSelectionToolbarBinding(NoteToolbar, EditorPageLayer, PianoSurface.NotesCanvas, PianoSurface.NoteCreationPreview, vm,
            () => !IsMixerOpen, () => _input.ActiveArea = EditorInputController.EditArea.PianoRoll).DisposeWith(disp);

        // 立即设置初始列宽，不动画
        SetColWidth(vm.IsTrackHeaderExpanded
            ? ViewConstants.TrackHeaderWidthExpanded
            : ViewConstants.TrackHeaderWidthCollapsed);

        vm.WhenAnyValue(x => x.IsTrackHeaderExpanded)
            .Skip(1)
            .Subscribe(expanded => SetColWidth(expanded
                ? ViewConstants.TrackHeaderWidthExpanded
                : ViewConstants.TrackHeaderWidthCollapsed))
            .DisposeWith(disp);

        // 订阅放大镜打开事件
        Observable.FromEvent<Action<Point>, Point>(
                h => vm.PianoRollViewModel.RequestMagnifierOpen += h,
                h => vm.PianoRollViewModel.RequestMagnifierOpen -= h)
            .Subscribe(OnMagnifierOpen)
            .DisposeWith(disp);
        // 订阅放大镜更新事件
        Observable.FromEvent<Action<Point>, Point>(
                h => vm.PianoRollViewModel.RequestMagnifierUpdate += h,
                h => vm.PianoRollViewModel.RequestMagnifierUpdate -= h)
            .Subscribe(OnMagnifierUpdate)
            .DisposeWith(disp);
        // 订阅放大镜关闭事件
        Observable.FromEvent(
                h => vm.PianoRollViewModel.RequestMagnifierClose += h,
                h => vm.PianoRollViewModel.RequestMagnifierClose -= h)
            .Subscribe(_ => OnMagnifierClose())
            .DisposeWith(disp);
    }

    private void OnMagnifierOpen(Point point)
    {
        OpenMagnifier(MapPointFromNotesCanvasToPianoRoll(point));
    }

    private void OnParameterMagnifierOpen(Point point)
    {
        Point? targetPoint = PhonemeParamPanel.TranslateParameterPoint(point, PART_PianoRollGrid);
        if (targetPoint.HasValue)
        {
            OpenMagnifier(targetPoint.Value);
        }
    }

    private void OpenMagnifier(Point targetPoint)
    {
        if (IsMixerOpen) return;
        if (!PitchMagnifier.IsVisible)
        {
            PitchMagnifier.MagnificationFactor = MagnifierSettings.Normalize(
                Preferences.Default.MagnifierMagnificationFactor);
            // 使用 PART_PianoRollGrid 作为 source，以包含完整的钢琴卷帘区域：
            // 包括标尺行（Row 0, Col 1）、背景网格、琴键等。
            // 手势点虽然来自 NotesCanvas，但通过 MapPointFromNotesCanvasToPianoRoll 正确映射。
            PitchMagnifier.Source = PART_PianoRollGrid;
            PitchMagnifier.IsVisible = true;
        }

        UpdateMagnifier(targetPoint);
    }

    private void OnMagnifierUpdate(Point point)
    {
        if (!PitchMagnifier.IsVisible) return;

        UpdateMagnifier(MapPointFromNotesCanvasToPianoRoll(point));
    }

    private void OnParameterMagnifierUpdate(Point point)
    {
        Point? targetPoint = PhonemeParamPanel.TranslateParameterPoint(point, PART_PianoRollGrid);
        if (targetPoint.HasValue)
        {
            UpdateMagnifier(targetPoint.Value);
        }
    }

    private void UpdateMagnifier(Point targetPoint)
    {
        if (!PitchMagnifier.IsVisible)
        {
            return;
        }

        PitchMagnifier.UpdateView(targetPoint);
    }

    /// <summary>
    /// 将来自NotesCanvas的坐标映射到钢琴卷帘
    /// </summary>
    /// <param name="pointInNotesCanvas">相对NotesCanvas的坐标</param>
    /// <returns>相对钢琴卷帘的坐标</returns>
    private static Point MapPointFromNotesCanvasToPianoRoll(Point pointInNotesCanvas)
    {
        return new Point(
            pointInNotesCanvas.X + ViewConstants.PianoKeysWidth,
            pointInNotesCanvas.Y + ViewConstants.PianoRollTickRulerHeight);
    }

    private void OnMagnifierClose()
    {
        PitchMagnifier.IsVisible = false;
        PitchMagnifier.Source = null; // 停止渲染引用
    }

    private void InitializeResponsiveLayout()
    {
        if (_responsiveLayoutInitialized)
        {
            return;
        }

        _responsiveLayoutInitialized = true;

        if (_landscapeTrackExtent <= 0)
        {
            double width = Math.Max(Bounds.Width, EditorGrid.Bounds.Width);
            _landscapeTrackExtent = width * ViewConstants.EditorSplitDefaultTrackRatioLandscape;
        }

        _isLandscape = Bounds.Width > Bounds.Height;
        ApplyOrientationLayout();
    }

    private void ApplyOrientationLayout()
    {
        if (EditorGrid.RowDefinitions.Count < 2 || EditorGrid.ColumnDefinitions.Count < 2)
        {
            return;
        }

        EditorModePicker.CloseOpenPicker();
        UpdateToolbarLayout();
        if (_isLandscape)
        {
            ApplyLandscapeLayout();
        }
        else
        {
            ApplyPortraitLayout();
        }

        UpdateSplitHandleOrientation();
        UpdateDetailShadow();
        UpdateSplitHandleCursor();
        UpdateSplitOverlayVisual();
    }

    /// <summary>按方向分配各组的有限视口，组内溢出独立横向滚动。</summary>
    private void UpdateToolbarLayout()
    {
        LandscapeTransportHost.IsVisible = _isLandscape;
        LandscapeTransportViewport.IsVisible = _isLandscape;
        LandscapeProjectActions.IsVisible = _isLandscape;
        LandscapeProjectActionsViewport.IsVisible = _isLandscape;
        PlaybackTimeDisplay.IsVisible = _isLandscape;
        PlaybackGroupDivider.IsVisible = _isLandscape;
        ProjectActionsDivider.IsVisible = _isLandscape;
        PortraitTransportHost.IsVisible = !_isLandscape;

        QuantizeTimeGroupViewport.MaxWidth = QuantizeSelector.Width + (_isLandscape ? PlaybackTimeDisplay.Width : 0);
        CenteredToolbar.ColumnDefinitions[0].MaxWidth = ToggleGroupViewport.MaxWidth;
        CenteredToolbar.ColumnDefinitions[2].MaxWidth = QuantizeTimeGroupViewport.MaxWidth;
        CenteredToolbar.ColumnDefinitions[4].MaxWidth = LandscapeTransportViewport.MaxWidth;
        CenteredToolbar.ColumnDefinitions[4].Width = new GridLength(_isLandscape ? 1 : 0, GridUnitType.Star);
        // 每条分隔线占 1 DIP，两侧各留 8 DIP；足够宽时保持中间组整体居中。
        CenteredToolbar.MaxWidth = ToggleGroupViewport.MaxWidth + 17 + QuantizeTimeGroupViewport.MaxWidth
            + (_isLandscape ? 17 + LandscapeTransportViewport.MaxWidth : 0);
        TopToolbarGrid.ColumnDefinitions[3].MaxWidth = LandscapeProjectActionsViewport.MaxWidth;
        TopToolbarGrid.ColumnDefinitions[3].Width = new GridLength(_isLandscape ? 1 : 0, GridUnitType.Star);
    }

    /// <summary>MD3 二级海拔朝编曲区投影。拖动分隔条时只移动投影区域，不重建阴影。</summary>
    private void UpdateDetailShadow()
    {
        Color color = _detailShadowColor;
        int x = _isLandscape ? -1 : 0;
        int y = _isLandscape ? 0 : -1;
        DetailShadow.BoxShadow = new(
            new BoxShadow { OffsetX = x, OffsetY = y, Blur = 2, Color = Color.FromArgb((byte)(color.A * 0.30), color.R, color.G, color.B) },
            [new BoxShadow { OffsetX = 2 * x, OffsetY = 2 * y, Blur = 6, Spread = 2, Color = Color.FromArgb((byte)(color.A * 0.15), color.R, color.G, color.B) }]);
    }

    private void UpdateSplitHandleOrientation()
    {
        SplitDragHandle.RenderTransform = _isLandscape
            ? new RotateTransform(90)
            : null;
    }

    private void ApplyPortraitLayout()
    {
        EditorGrid.RowDefinitions[1].Height = new GridLength(1, GridUnitType.Star);
        EditorGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
        EditorGrid.ColumnDefinitions[1].Width = new GridLength(0, GridUnitType.Pixel);

        Grid.SetRow(Arrangement, 0);
        Grid.SetColumn(Arrangement, 0);
        Grid.SetRowSpan(Arrangement, 1);
        Grid.SetColumnSpan(Arrangement, 2);

        Grid.SetRow(DetailAreaHost, 1);
        Grid.SetColumn(DetailAreaHost, 0);
        Grid.SetRowSpan(DetailAreaHost, 1);
        Grid.SetColumnSpan(DetailAreaHost, 2);

        if (_portraitTrackExtent <= 0)
        {
            _portraitTrackExtent = ViewConstants.EditorSplitDefaultTrackExtentPortrait;
        }

        SetCurrentTrackExtent(_portraitTrackExtent, remember: false);
    }

    private void ApplyLandscapeLayout()
    {
        EditorGrid.RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
        EditorGrid.RowDefinitions[1].Height = new GridLength(0, GridUnitType.Pixel);
        EditorGrid.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);

        Grid.SetRow(Arrangement, 0);
        Grid.SetColumn(Arrangement, 0);
        Grid.SetRowSpan(Arrangement, 2);
        Grid.SetColumnSpan(Arrangement, 1);

        Grid.SetRow(DetailAreaHost, 0);
        Grid.SetColumn(DetailAreaHost, 1);
        Grid.SetRowSpan(DetailAreaHost, 2);
        Grid.SetColumnSpan(DetailAreaHost, 1);

        if (_landscapeTrackExtent <= 0)
        {
            _landscapeTrackExtent = GetPrimaryTotalExtent() * ViewConstants.EditorSplitDefaultTrackRatioLandscape;
        }

        SetCurrentTrackExtent(_landscapeTrackExtent, remember: false);
    }

    private double ClampTrackExtent(double extent)
    {
        double total = GetPrimaryTotalExtent();
        if (total <= 0)
        {
            return extent;
        }

        const double minTrack = 0;
        const double minPiano = 0;

        double maxTrack = total - minPiano;
        if (maxTrack < minTrack)
        {
            return Math.Clamp(total * 0.5, 0, total);
        }

        return Math.Clamp(extent, minTrack, maxTrack);
    }

    private double GetPrimaryTotalExtent()
    {
        return _isLandscape ? EditorGrid.Bounds.Width : EditorGrid.Bounds.Height;
    }

    private double GetCurrentTrackExtent()
    {
        return _isLandscape
            ? EditorGrid.ColumnDefinitions[0].Width.Value
            : EditorGrid.RowDefinitions[0].Height.Value;
    }

    /// <summary>按实际空间约束分区，临时缩小视口时保留用户原先设定的尺寸。</summary>
    private void SetCurrentTrackExtent(double extent, bool remember = true)
    {
        double clamped = ClampTrackExtent(extent);
        if (_isLandscape)
        {
            if (remember) _landscapeTrackExtent = clamped;
            EditorGrid.ColumnDefinitions[0].Width = new GridLength(clamped, GridUnitType.Pixel);
        }
        else
        {
            if (remember) _portraitTrackExtent = clamped;
            EditorGrid.RowDefinitions[0].Height = new GridLength(clamped, GridUnitType.Pixel);
        }
    }

    private static double ClampHandleAxisRatio(double ratio)
    {
        return Math.Clamp(ratio, 0, 1);
    }

    private void UpdateSplitOverlayVisual()
    {
        double totalWidth = EditorGrid.Bounds.Width;
        double totalHeight = EditorGrid.Bounds.Height;
        if (totalWidth <= 0 || totalHeight <= 0)
        {
            return;
        }

        double lineThickness = ViewConstants.EditorSplitLineThickness;
        double handleWidth = ViewConstants.EditorSplitHandleWidth;
        double handleHeight = ViewConstants.EditorSplitHandleHeight;
        double edgeInset = ViewConstants.EditorSplitHandleEdgeInset;

        if (_isLandscape)
        {
            double splitX = GetCurrentTrackExtent();
            SplitGuideLine.Width = lineThickness;
            SplitGuideLine.Height = totalHeight;
            Canvas.SetLeft(SplitGuideLine, splitX);
            Canvas.SetTop(SplitGuideLine, 0);

            _landscapeHandleAxisRatio = ClampHandleAxisRatio(_landscapeHandleAxisRatio);
            // 旋转 90 度后，手柄视觉高度等于原宽度，需要补偿布局高度与视觉高度差。
            double rotatedVisualHeight = handleWidth;
            double axisRange = Math.Max(0, totalHeight - rotatedVisualHeight - edgeInset * 2);
            double visualTop = edgeInset + axisRange * _landscapeHandleAxisRatio;
            double top = visualTop + (rotatedVisualHeight - handleHeight) / 2.0;
            Canvas.SetLeft(SplitDragHandle, splitX + handleHeight / 2.0);
            Canvas.SetTop(SplitDragHandle, top);
        }
        else
        {
            double splitY = GetCurrentTrackExtent();
            SplitGuideLine.Width = totalWidth;
            SplitGuideLine.Height = lineThickness;
            Canvas.SetLeft(SplitGuideLine, 0);
            Canvas.SetTop(SplitGuideLine, splitY - lineThickness / 2.0);

            _portraitHandleAxisRatio = ClampHandleAxisRatio(_portraitHandleAxisRatio);
            double axisRange = Math.Max(0, totalWidth - handleWidth - edgeInset * 2);
            double left = edgeInset + axisRange * _portraitHandleAxisRatio;
            Canvas.SetLeft(SplitDragHandle, left);
            Canvas.SetTop(SplitDragHandle, splitY - handleHeight / 2.0);
        }
    }

    private void UpdateSplitHandleCursor()
    {
        SplitDragHandle.Cursor = _isLandscape
            ? ViewConstants.cursorSizeWE
            : ViewConstants.cursorSizeNS;
    }

    private void ResetSplitDragState()
    {
        _splitPointerDown = false;
        _splitDragging = false;
    }

    private void InitializeTrackHeaderAnimation()
    {
        // ColumnDefinition不支持Transitions，使用Timer + Easing实现流畅动画
    }

    private void SetColWidth(double targetWidth)
    {
        double currentWidth = TrackAreaGrid.ColumnDefinitions[0].Width.Value;

        if (Math.Abs(currentWidth - targetWidth) < 0.1)
        {
            TrackAreaGrid.ColumnDefinitions[0].Width = new GridLength(targetWidth, GridUnitType.Pixel);
            return;
        }

        // 启动动画
        _widthAnimStart = currentWidth;
        _widthAnimTarget = targetWidth;
        _widthAnimStartTime = DateTime.Now;

        _widthAnimTimer?.Stop();
        _widthAnimTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) }; // ~60fps
        _widthAnimTimer.Tick += OnWidthAnimTick;
        _widthAnimTimer.Start();
    }

    private void OnWidthAnimTick(object? sender, EventArgs e)
    {
        const double durationMs = 200;
        double elapsed = (DateTime.Now - _widthAnimStartTime).TotalMilliseconds;
        double progress = Math.Min(elapsed / durationMs, 1.0);

        // CubicEaseInOut函数
        double eased = progress < 0.5
            ? 4 * progress * progress * progress
            : 1 - Math.Pow(-2 * progress + 2, 3) / 2;

        double currentWidth = _widthAnimStart + (_widthAnimTarget - _widthAnimStart) * eased;
        TrackAreaGrid.ColumnDefinitions[0].Width = new GridLength(currentWidth, GridUnitType.Pixel);

        if (progress >= 1.0)
        {
            _widthAnimTimer?.Stop();
            _widthAnimTimer = null;
        }
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);

        if (e.NewSize.Width <= 0 || e.NewSize.Height <= 0)
        {
            return;
        }

        EditorModePicker.CloseOpenPicker();
        UpdateToolbarLayout();

        bool newIsLandscape = e.NewSize.Width > e.NewSize.Height;
        if (!_responsiveLayoutInitialized)
        {
            _isLandscape = newIsLandscape;
            InitializeResponsiveLayout();
            return;
        }

        if (newIsLandscape != _isLandscape)
        {
            _isLandscape = newIsLandscape;
            ApplyOrientationLayout();
            return;
        }

        SetCurrentTrackExtent(_isLandscape ? _landscapeTrackExtent : _portraitTrackExtent, remember: false);
        UpdateSplitOverlayVisual();
    }

    #region 分割手势

    /// <summary>
    /// 指针按下
    /// </summary>
    /// <param name="sender"></param>
    /// <param name="e"></param>
    private void OnSplitHandlePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(SplitDragHandle).Properties.IsLeftButtonPressed)
        {
            return;
        }

        _splitPointerDown = true;
        _splitDragging = false;
        _splitPressAbsPoint = e.GetPosition(this);
        _splitPressPrimaryExtent = GetCurrentTrackExtent();
        _splitPressHandleAxisRatio = _isLandscape
            ? _landscapeHandleAxisRatio
            : _portraitHandleAxisRatio;

        e.Pointer.Capture(SplitDragHandle);
        e.Handled = true;
    }

    /// <summary>
    /// 指针移动
    /// </summary>
    /// <param name="sender"></param>
    /// <param name="e"></param>
    private void OnSplitHandlePointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_splitPointerDown)
        {
            return;
        }

        // 防御：若左键已在弹出层/外部释放，此处清理孤立状态
        if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed)
        {
            e.Pointer.Capture(null);
            ResetSplitDragState();
            return;
        }

        Point currentPoint = e.GetPosition(this);
        double primaryDelta = _isLandscape
            ? currentPoint.X - _splitPressAbsPoint.X
            : currentPoint.Y - _splitPressAbsPoint.Y;
        double axisDelta = _isLandscape
            ? currentPoint.Y - _splitPressAbsPoint.Y
            : currentPoint.X - _splitPressAbsPoint.X;

        if (!_splitDragging)
        {
            if (Math.Max(Math.Abs(primaryDelta), Math.Abs(axisDelta)) <= ViewConstants.SplitDragThreshold)
            {
                return;
            }

            _splitDragging = true;
        }

        SetCurrentTrackExtent(_splitPressPrimaryExtent + primaryDelta);

        double axisTotal = _isLandscape ? EditorGrid.Bounds.Height : EditorGrid.Bounds.Width;
        double handleSize = _isLandscape
            ? ViewConstants.EditorSplitHandleHeight
            : ViewConstants.EditorSplitHandleWidth;
        double axisRange = Math.Max(1, axisTotal - handleSize - ViewConstants.EditorSplitHandleEdgeInset * 2);
        double axisRatio = ClampHandleAxisRatio(_splitPressHandleAxisRatio + axisDelta / axisRange);
        if (_isLandscape)
        {
            _landscapeHandleAxisRatio = axisRatio;
        }
        else
        {
            _portraitHandleAxisRatio = axisRatio;
        }

        UpdateSplitOverlayVisual();
        e.Handled = true;
    }

    /// <summary>
    /// 指针释放
    /// </summary>
    /// <param name="sender"></param>
    /// <param name="e"></param>
    private void OnSplitHandlePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_splitPointerDown)
        {
            return;
        }

        ResetSplitDragState();
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void OnSplitHandlePointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        ResetSplitDragState();
    }

    #endregion

}
