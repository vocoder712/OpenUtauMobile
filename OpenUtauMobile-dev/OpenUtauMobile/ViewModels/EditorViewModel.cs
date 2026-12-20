using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reactive;
using System.Reactive.Disposables;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Threading;
using DynamicData.Binding;
using IconPacks.Avalonia.PhosphorIcons;
using NAudio.Wave;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Pipeline;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using OpenUtauMobile.Controls;
using OpenUtauMobile.Controls.Gestures;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.Services;
using OpenUtauMobile.Services.Dialogs;
using OpenUtauMobile.Services.Editor;
using OpenUtauMobile.Services.Projects;
using OpenUtauMobile.Services.Tracks;
using OpenUtauMobile.Storage;
using OpenUtauMobile.Themes.OpenUtauMobile.Runtime.Generation;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;
using Serilog;

namespace OpenUtauMobile.ViewModels;

/// <summary>
/// 走带编曲区编辑模式
/// </summary>
public enum TrackEditMode
{
    Normal, // 正常模式
    MultiSelect // 多选模式
}

public enum TrackInputState
{
    Idle, // 空闲
    Panning, // 平移视口
    MovingParts, // 拖动分片
    ResizingParts, // 调整分片长度
}

public enum PartResizeEdge
{
    Start,
    End,
}

public readonly record struct PartResizeHandleHit(UPart Part, PartResizeEdge Edge);

/// <summary>钢琴卷帘没有活动分片时的提示。播放头独立更新，避免每帧重建提示。</summary>
public sealed record PartEmptyState(string Title, string? Hint = null,
    string? TrackName = null, Avalonia.Media.IBrush? TrackColor = null)
{
    /// <summary>仅选中轨道且没有分片选区时显示创建入口。</summary>
    public bool CanCreate => TrackColor != null;
}

public partial class EditorViewModel : NavigateViewModelBase, ICmdSubscriber, IDisposable, IEditorViewport
{
    private readonly Services.NoteExtraction.NoteExtractionAction noteExtraction = new();
    // 编辑器存活期间保留渲染状态，编曲画布离开可视树时仍接收通知。
    private readonly Dictionary<UVoicePart, HashSet<RenderPhrase>> _renderedPhrases = [];
    // ── 内部状态 ────────────────────────────────────────────────────────
    private readonly Action<UVoicePart, int>? _onRequestEditLyric;
    private readonly Action<UVoicePart, UNote, int>? _onRequestEditPhoneme;
    private readonly ProjectOpenOptions _projectOpenOptions;
    private bool _loadStarted;
    private UProject? _loadedProject;
    private UProject? _preparedProject;
    private bool _disposed;
    private readonly TaskCompletionSource<bool> _projectLoadCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Reactive]
    public bool IsLoadingProject { get; private set; } = true;

    /// <summary>手动保存期间限制工程交互，进度由主窗口的模态弹窗显示。</summary>
    [Reactive]
    public bool IsSavingProject { get; private set; }

    /// <summary>资源准备及映射提交期间限制编辑，音素化运行期间仍可编辑。</summary>
    [Reactive] public bool IsPreparingTrack { get; private set; }
    public bool CanEditProject => !IsSavingProject && !IsPreparingTrack;

    /// <summary>独立于渲染进度显示后台音素化，避免不同任务互相清空状态。</summary>
    [Reactive] public bool IsPhonemizing { get; private set; }
    [Reactive] public string PhonemizationMessage { get; private set; } = string.Empty;
    public string DisplayProgressMessage => IsPhonemizing ? PhonemizationMessage : ProgressMessage;

    #region 响应式命令

    /// <summary>
    /// 返回上一页
    /// </summary>
    public ReactiveCommand<Unit, Unit> BackCommand { get; set; }

    /// <summary>
    /// 切换播放/暂停状态
    /// </summary>
    public ReactiveCommand<Unit, Unit> PlayPauseCommand { get; set; }

    /// <summary>
    /// 停止回放
    /// </summary>
    public ReactiveCommand<Unit, Unit> StopCommand { get; set; }

    /// <summary>
    /// 撤销操作
    /// </summary>
    public ReactiveCommand<Unit, Unit> UndoCommand { get; set; }

    /// <summary>
    /// 重做操作
    /// </summary>
    public ReactiveCommand<Unit, Unit> RedoCommand { get; set; }
    /// <summary>
    /// 保存
    /// </summary>
    public ReactiveCommand<Unit, Task<bool>> SaveCommand { get; set; }

    /// <summary>
    /// 显示更多弹窗命令
    /// </summary>
    public ReactiveCommand<Unit, Unit> ShowMorePopupCommand { get; set; }

    /// <summary>
    /// 切换轨道头展开收起状态
    /// </summary>
    public ReactiveCommand<Unit, Unit> ToggleTrackHeaderCommand { get; }

    /// <summary>
    /// 编辑曲速命令
    /// </summary>
    public ReactiveCommand<Unit, Unit> EditBpmCommand { get; set; }

    /// <summary>
    /// 编辑拍号命令
    /// </summary>
    public ReactiveCommand<Unit, Unit> EditTimeSignatureCommand { get; set; }

    /// <summary>
    /// 编辑调号命令
    /// </summary>
    public ReactiveCommand<Unit, Unit> EditKeyCommand { get; set; }

    /// <summary>
    /// 新建轨道命令
    /// </summary>
    public ReactiveCommand<Unit, Unit> AddTrackCommand { get; set; }

    #endregion

    #region 数据源

    [Reactive] public string ProjectPath { get; set; } = string.Empty;
    [Reactive] public UVoicePart? EditingVoicePart { get; private set; }
    [Reactive] public UWavePart? EditingWavePart { get; private set; }
    [Reactive] public ObservableCollectionExtended<UPart> SelectedParts { get; init; } = [];

    /// <summary>编曲区的粘贴目标，独立于分片选区，随轨道重排保留。</summary>
    [Reactive] public UTrack? SelectedTrack { get; private set; }

    /// <summary>无活动分片时的操作和提示，进入编辑后移除遮罩。</summary>
    [Reactive] public PartEmptyState? EmptyPart { get; private set; }

    /// <summary>在选中轨道的播放头位置创建歌声分片。</summary>
    public ReactiveCommand<Unit, Unit> CreatePartAtPlayheadCommand { get; }

    /// <summary>粘贴按钮与编曲区快捷键共用的可用条件。</summary>
    public bool CanPasteParts => SelectedTrack != null && DocManager.Inst.PartsClipboard is { Count: > 0 };

    /// <summary>
    /// 走带编曲区编辑模式
    /// </summary>
    [Reactive]
    public TrackEditMode TrackEditMode { get; set; } = TrackEditMode.Normal;

    /// <summary>
    /// 走带编曲区当前编辑模式下的上下文操作列表。
    /// 由 RebuildTrackContextActions() 重新计算后推送给 ContextActionPanel.Actions。
    /// </summary>
    [Reactive]
    public IReadOnlyList<ContextActionItem> TrackContextActions { get; private set; } = [];

    /// <summary>
    /// 走带编曲区轨道头是否展开
    /// </summary>
    [Reactive]
    public bool IsTrackHeaderExpanded { get; set; }

    /// <summary>
    /// 项目曲速（第一个 Tempo），用于走带区轨道头主键显示。
    /// </summary>
    [Reactive]
    public string ProjectBpm { get; private set; } = "120";

    /// <summary>
    /// 项目拍号（第一个 TimeSignature），用于走带区轨道头主键显示。
    /// </summary>
    [Reactive]
    public string ProjectTimeSignature { get; private set; } = "4/4";

    /// <summary>
    /// 项目音名，用于走带区轨道头主键显示。格式为 "1 = C"。
    /// </summary>
    [Reactive]
    public string ProjectKey { get; private set; } = "1 = C";

    /// <summary>
    /// 当前进度百分比 (0-100)
    /// </summary>
    [Reactive]
    public double ProgressValue { get; set; }

    /// <summary>
    /// 进度消息
    /// </summary>
    [Reactive]
    public string ProgressMessage { get; set; } = string.Empty;
    public bool Saved => !string.IsNullOrEmpty(DocManager.Inst.Project.FilePath) && DocManager.Inst.Project.Saved;

    /// <summary>
    /// 钢琴卷帘视图模型
    /// </summary>
    [Reactive]
    public PianoRollViewModel PianoRollViewModel { get; set; } = new();

    // 视口控制属性
    public static IReadOnlyList<int> QuantizeOptions => ViewConstants.SnapDivOptions;
    [Reactive] public double TickWidth { get; set; } = ViewConstants.TickWidthDefault; // 缩放
    [Reactive] public double TrackHeight { get; set; } = 60; // 高度
    [Reactive] public double TickOffset { get; set; } // X 滚动
    [Reactive] public double TrackOffset { get; set; } // Y 滚动

    /// <summary>
    /// 走带编曲区吸附分度，仅作用于 Part 的创建和拖拽。
    /// -1 = 自动（根据 TickWidth 动态推导）；0 = 关闭（自由移动）；正数 = 固定分度。
    /// </summary>
    [Reactive]
    public int SnapDiv { get; set; } = -1;

    #endregion

    private bool WasPanMotionInterrupted { get; set; }

    // 走带编曲区视口尺寸
    private double TrackAreaWidth { get; set; }
    private double TrackAreaHeight { get; set; }

    // 走带编曲画布动态上限缓存
    private bool _maxOffsetsDirty = true;
    private double _cachedMaxTickOffset;

    private double _cachedMaxTrackOffset;

    // 回放定时器
    private DispatcherTimer PlaybackTimer { get; set; }
    private long _playbackStateRevision;

    // 自动保存定时器
    private readonly DispatcherTimer? _autoSaveTimer;

    // 走带自动翻页状态
    private readonly PlaybackViewportFollow _playbackFollow = new();
    private const double AutoPageViewportMarginRatio = PlaybackViewportFollow.MarginRatio;

    // 最近一次来自回放流的等待标记（SetPlayPosTickNotification.waitingRendering）
    private bool _streamWaitingRender;

    private int _stopSeekState;
    private bool _isSeekingInternally;
    private bool _playheadMovedSinceStart;

    // 随机数生成器
    private Random Randomer { get; } = new();

    // 释放资源
    private readonly CompositeDisposable _disposables = [];

    public event Action? RequestInvalidateVisual; // 请求视图重绘事件，供 PianoRollViewModel 调用，通知 PartsCanvas 刷新显示
    internal event Action? PhraseProgressChanged;

    /// <summary>查询当前分片中已完成渲染的乐句。</summary>
    internal bool IsPhraseRendered(UVoicePart part, RenderPhrase phrase) =>
        _renderedPhrases.TryGetValue(part, out HashSet<RenderPhrase>? phrases) && phrases.Contains(phrase);

    internal EditorViewModel(MainViewModel navigator, ProjectOpenOptions projectOpenOptions, UProject preparedProject) : base(navigator)
    {
        _projectOpenOptions = projectOpenOptions;
        _preparedProject = preparedProject;
        DocManager.Inst.AddSubscriber(this); // 订阅事件
        // 命令初始化
        BackCommand = ReactiveCommand.CreateFromTask(OnBackAsync);
        ToggleTrackHeaderCommand = ReactiveCommand.Create(() => { IsTrackHeaderExpanded = !IsTrackHeaderExpanded; });
        UndoCommand = ReactiveCommand.Create(Undo);
        RedoCommand = ReactiveCommand.Create(Redo);
        SaveCommand = ReactiveCommand.Create(Save);
        TrackPreparationService.Inst.WhenAnyValue(service => service.IsBusy)
            .Subscribe(busy => IsPreparingTrack = busy).DisposeWith(_disposables);
        this.WhenAnyValue(vm => vm.IsSavingProject, vm => vm.IsPreparingTrack)
            .Subscribe(_ => this.RaisePropertyChanged(nameof(CanEditProject))).DisposeWith(_disposables);
        this.WhenAnyValue(vm => vm.IsPhonemizing, vm => vm.PhonemizationMessage, vm => vm.ProgressMessage)
            .Subscribe(_ => this.RaisePropertyChanged(nameof(DisplayProgressMessage))).DisposeWith(_disposables);
        new PhonemizationStatus(() => OwnsSaveDocument() ? DocManager.Inst.Project : null,
            (pending, total, elapsed) =>
            {
                IsPhonemizing = pending > 0;
                PhonemizationMessage = pending > 0
                    ? string.Format(L.S("Editor.Phonemizing"), pending, total, (int)elapsed.TotalSeconds)
                    : string.Empty;
            }).DisposeWith(_disposables);
        InitializeEditorChrome();
        // 播放/暂停命令
        PlayPauseCommand = ReactiveCommand.Create(() =>
        {
            PlaybackManager.Inst.PlayOrPause(); // 切换播放/暂停状态
            SyncPlaybackStateFromAuthority();
            bool lockStartTime = Convert.ToBoolean(Preferences.Default.LockStartTime); // 是否锁定起始时间
            if (!PlaybackManager.Inst.OutputActive && !PlaybackManager.Inst.StartingToPlay &&
                lockStartTime) // 如果当前没有输出且不是正在启动播放状态，且用户设置了锁定起始时间，则重置播放位置到起始时间
            {
                DocManager.Inst.ExecuteCmd(new SeekPlayPosTickNotification(PlaybackManager.Inst.StartTick, true));
            }

            if (PlaybackManager.Inst.PlayingMaster || PlaybackManager.Inst.StartingToPlay)
            {
                _stopSeekState = 0;
            }
        }).DisposeWith(_disposables);
        // 停止命令
        StopCommand = ReactiveCommand.Create(() =>
        {
            bool wasPlaying = PlaybackManager.Inst.OutputActive || PlaybackManager.Inst.PlayingMaster;
            PlaybackManager.Inst.StopPlayback();
            SyncPlaybackStateFromAuthority();

            int mode = Preferences.Default.StopButtonBehavior;
            if (mode <= 0 || mode > 3)
            {
                mode = 1;
            }

            if (mode == 3)
            {
                _isSeekingInternally = true;
                DocManager.Inst.ExecuteCmd(new SeekPlayPosTickNotification(0));
                _stopSeekState = 3;
                _playheadMovedSinceStart = false;
                return;
            }

            if (wasPlaying)
            {
                _isSeekingInternally = true;
                DocManager.Inst.ExecuteCmd(new SeekPlayPosTickNotification(PlaybackManager.Inst.StartTick));
                _stopSeekState = 1;
                _playheadMovedSinceStart = false;
            }
            else
            {
                if (_stopSeekState == 0 && !_playheadMovedSinceStart)
                {
                    _isSeekingInternally = true;
                    DocManager.Inst.ExecuteCmd(new SeekPlayPosTickNotification(PlaybackManager.Inst.StartTick));
                    _stopSeekState = 1;
                }
                else
                {
                    switch (mode)
                    {
                        case 2:
                            _isSeekingInternally = true;
                            DocManager.Inst.ExecuteCmd(new SeekPlayPosTickNotification(0));
                            _stopSeekState = 3;
                            break;
                        case 3:
                            _isSeekingInternally = true;
                            DocManager.Inst.ExecuteCmd(new SeekPlayPosTickNotification(0));
                            break;
                        default:
                            if (_stopSeekState <= 1)
                            {
                                int? selectedTick = null;
                                if (SelectedParts is { Count: > 0 } parts)
                                {
                                    selectedTick = parts.Min(p => p.position);
                                }

                                if (selectedTick.HasValue && selectedTick.Value != PlayPosTick)
                                {
                                    _isSeekingInternally = true;
                                    DocManager.Inst.ExecuteCmd(new SeekPlayPosTickNotification(selectedTick.Value));
                                    _stopSeekState = 2;
                                }
                                else
                                {
                                    _isSeekingInternally = true;
                                    DocManager.Inst.ExecuteCmd(new SeekPlayPosTickNotification(0));
                                    _stopSeekState = 3;
                                }
                            }
                            else if (_stopSeekState == 2)
                            {
                                _isSeekingInternally = true;
                                DocManager.Inst.ExecuteCmd(new SeekPlayPosTickNotification(0));
                                _stopSeekState = 3;
                            }
                            else
                            {
                                _isSeekingInternally = true;
                                DocManager.Inst.ExecuteCmd(new SeekPlayPosTickNotification(0));
                                _stopSeekState = 3;
                            }
                            break;
                    }
                }
            }
        }).DisposeWith(_disposables);
        // 工程信息编辑命令
        EditBpmCommand = ReactiveCommand.CreateFromTask(EditBpmAsync);
        EditTimeSignatureCommand = ReactiveCommand.CreateFromTask(EditTimeSignatureAsync);
        EditKeyCommand = ReactiveCommand.CreateFromTask(EditKeyAsync);
        CreatePartAtPlayheadCommand = ReactiveCommand.Create(() =>
        {
            if (SelectedTrack != null && SelectedParts.Count == 0)
                CreateVoicePart(SelectedTrack, PlayPosTick);
        });
        AddTrackCommand = ReactiveCommand.Create(() =>
        {
            DocManager.Inst.StartUndoGroup();
            AppendTrack(DocManager.Inst.Project);
            DocManager.Inst.EndUndoGroup();
        });
        _panMotion.PanDelta = ApplyPanDeltaFromMotion;
        _panMotion.MotionCompleted = interrupted => WasPanMotionInterrupted = interrupted;
        // 打开更多功能弹窗命令
        ShowMorePopupCommand = ReactiveCommand.CreateFromTask(ShowMorePopupAsync);
        // 绑定 EditingVoicePart → PianoRollViewModel.EditingVoicePart，数据单向流动
        this.WhenAnyValue(x => x.EditingVoicePart)
            .Subscribe(part =>
            {
                PianoRollViewModel.EditingVoicePart = part;
                PianoRollViewModel.SelectedNotes.Clear();
                PianoRollViewModel.SyncPlaybackState(PlayPosTick, IsPlaying, IsWaitingRender);
            })
            .DisposeWith(_disposables);

        // 绑定 EditingWavePart → PianoRollViewModel.EditingWavePart，数据单向流动
        this.WhenAnyValue(x => x.EditingWavePart)
            .Subscribe(part =>
            {
                PianoRollViewModel.EditingWavePart = part;
                PianoRollViewModel.SyncPlaybackState(PlayPosTick, IsPlaying, IsWaitingRender);
            })
            .DisposeWith(_disposables);

        // 订阅歌词编辑弹窗请求
        _onRequestEditLyric = (part, noteIndex) => { if (!UseDesktopInput) _ = ShowLyricEditPopupAsync(part, noteIndex); };
        PianoRollViewModel.RequestEditLyric += _onRequestEditLyric;

        // 订阅音素别名编辑弹窗请求
        _onRequestEditPhoneme = (part, note, phonemeIndex) => { if (!UseDesktopInput) _ = ShowPhonemeEditPopupAsync(part, note, phonemeIndex); };
        PianoRollViewModel.RequestEditPhoneme += _onRequestEditPhoneme;

        PlaybackTimer = new() // 回放定时器，定时通知回放管理器更新播放位置
        {
            Interval = TimeSpan.FromSeconds(1 / Preferences.Default.PlaybackRefreshRate) // 按用户设置的刷新率计算间隔
        };
        PlaybackTimer.Tick += (_, _) => // 定时通知回放管理器更新播放位置
        {
            long revision = _playbackStateRevision;
            PlaybackManager.Inst.UpdatePlayPos();
            // 位置通知已经同步状态时，不在同一帧重复更新视口和绑定。
            if (_playbackStateRevision == revision) SyncPlaybackStateFromAuthority();
            UpdateTrackAutoPaging(); // 更新自动翻页状态
        };

        // 自动保存定时器
        if (Preferences.Default.AutoSaveEnabled)
        {
            _autoSaveTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(Math.Max(Preferences.Default.AutoSaveInterval, 30))
            };
            _autoSaveTimer.Tick += (_, _) => _ = AutoSaveProjectAsync();
        }

        // TrackHeight 变更时，MaxTrackOffset 依赖它，置脏并重新校验。目前设计下轨道高度不变，但预留了修改接口，保持逻辑完整性。
        this.WhenAnyValue(x => x.TrackHeight)
            .Subscribe(_ =>
            {
                InvalidateMaxOffsets();
                ApplyViewportLimits();
            })
            .DisposeWith(_disposables);

        // 粘贴入口由轨道和剪贴板决定，分片工具栏单独跟随编辑模式与选区。
        this.WhenAnyValue(x => x.SelectedTrack)
            .Subscribe(_ =>
            {
                RebuildTrackContextActions();
                RefreshEmptyPart();
            })
            .DisposeWith(_disposables);
        this.WhenAnyValue(x => x.TrackEditMode)
            .Subscribe(_ =>
            {
                IsPartToolbarExpanded = false;
                RebuildPartToolbarActions();
            })
            .DisposeWith(_disposables);
        SelectedParts.ObserveCollectionChanges()
            .Subscribe(_ =>
            {
                IsPartToolbarExpanded = false;
                UPart? part = SelectedParts.Count == 1 || ServiceHub.UseDesktopFileWorkflows
                    ? SelectedParts.LastOrDefault()
                    : null;
                EditingVoicePart = part as UVoicePart;
                EditingWavePart = part as UWavePart;
                RefreshEmptyPart();
                RebuildPartToolbarActions();
            })
            .DisposeWith(_disposables);

        // 量化统一：SnapDiv 同时驱动钢琴卷帘的吸附分度（初始值也在此同步）
        this.WhenAnyValue(x => x.SnapDiv)
            .Subscribe(div => PianoRollViewModel.PianoRollSnapDiv = div)
            .DisposeWith(_disposables);
    }

    public override void OnNavigatedTo()
    {
        if (_loadStarted || _disposed) return;
        _loadStarted = true;
        LoadProject(_projectOpenOptions);
    }

    internal Task<bool> ProjectLoadCompletion => _projectLoadCompletion.Task;

    internal static async Task<UProject> PrepareProjectAsync(ProjectOpenOptions openOptions, CancellationToken cancellation)
    {
        UProject project = await Task.Run(() =>
        {
            UProject loaded = (string.IsNullOrEmpty(openOptions.Path)
                ? Ustx.Create()
                : Formats.ReadProject([openOptions.Path]))
                ?? throw new InvalidDataException($"Project reader returned no project: {openOptions.Path}");
            cancellation.ThrowIfCancellationRequested();
            switch (openOptions.Kind)
            {
                case ProjectOpenKind.Template:
                case ProjectOpenKind.ExternalCopy:
                case ProjectOpenKind.Recovery:
                    loaded.FilePath = string.Empty;
                    loaded.Saved = false;
                    break;
            }
            NotePhonemizerResolver.Normalize(loaded);
            return loaded;
        }, cancellation);
        cancellation.ThrowIfCancellationRequested();
        ExternalSingerPluginService.NormalizeProject(project);
        return project;
    }

    private async Task AutoSaveProjectAsync()
    {
        if (OwnsSaveDocument() && !IsSavingProject)
            await ProjectSaveCoordinator.Inst.AutoSaveAsync(_loadedProject!);
    }

    /// <summary>
    /// 在 UI 线程提交已读取的工程并开启编辑会话。
    /// </summary>
    /// <param name="openOptions"></param>
    private void LoadProject(ProjectOpenOptions openOptions)
    {
        ProgressMessage = L.S("Editor.LoadingProject");
        bool loadSucceeded = false;
        try
        {
            UProject project = _preparedProject!;
            _preparedProject = null;
            if (_disposed || Navigator.CurrentViewModel != this) return;
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(project));
            // 读取时提交的音素化结果可能在工程切换前返回。切换后重新提交请求。
            DocManager.Inst.ExecuteCmd(new ValidateProjectNotification());
            DocManager.Inst.Recovered = false;
            DocManager.Inst.ExecuteCmd(new SeekPlayPosTickNotification(0));
            _loadedProject = project;
            loadSucceeded = true;
            PlaybackTimer.Start();
            _autoSaveTimer?.Start();
        }
        catch (Exception exception)
        {
            Log.Error(exception, "Failed to open project {Path}", openOptions.Path);
            if (!_disposed && Navigator.CurrentViewModel == this)
            {
                // 失败直接退回，不对尚未打开的工程触发保存确认。
                Navigator.NavigateBack(this);
                ErrorDialogService.Show(new ErrorDialogViewModel(new ErrorMessageNotification(exception)));
            }
        }
        finally
        {
            IsLoadingProject = false;
            ProgressValue = 0;
            ProgressMessage = string.Empty;
            _projectLoadCompletion.TrySetResult(loadSucceeded);
        }
    }

    #region 命令处理

    public void OnNext(UCommand cmd, bool isUndo)
    {
        switch (cmd)
        {
            case PhraseRenderStateNotification state:
                UpdatePhraseRenderState(state);
                return;
            case RebuildPhraseBlocksNotification rebuild:
                RebuildPhraseProgress(rebuild.Part);
                return;
        }
        if (cmd is not SetPlayPosTickNotification and not SeekPlayPosTickNotification and not ProgressBarNotification)
            RunOnUiThread(RefreshHistoryState);
        // TODO: 一定要发到UI线程吗？:不需要！docman已经做了
        switch (cmd)
        {
            case SeekPlayPosTickNotification seek:
                if (_isSeekingInternally)
                {
                    _isSeekingInternally = false;
                    if (UseDesktopInput)
                    {
                        TickOffset = seek.playPosTick - TrackAreaWidth * AutoPageViewportMarginRatio / TickWidth;
                        ApplyViewportLimits();
                        PianoRollViewModel.RevealDesktopPlaybackPosition(seek.playPosTick);
                    }
                }
                else
                {
                    _playheadMovedSinceStart = true;
                    _stopSeekState = 0;
                    PianoRollViewModel.RevealDesktopPlaybackPosition(seek.playPosTick, onlyIfOutside: true);
                }
                break;
            case SetPlayPosTickNotification setPlayPos:
                // 等待渲染期间冻结回放标记，避免位置在等待点附近抖动漂移。
                if (!setPlayPos.waitingRendering)
                {
                    PlayPosTick = setPlayPos.playPosTick;
                }

                SyncPlaybackStateFromAuthority(setPlayPos.waitingRendering);
                break;
            case ProgressBarNotification progressNotif:
                RunOnUiThread(() =>
                {
                    ProgressValue = progressNotif.Progress;
                    ProgressMessage = progressNotif.Info;
                });
                break;
            case VoiceColorRemappingNotification remapping:
                UProject mappingProject = DocManager.Inst.Project;
                UTrack? mappingTrack = remapping.TrackNo >= 0 && remapping.TrackNo < mappingProject.tracks.Count
                    ? mappingProject.tracks[remapping.TrackNo] : null;
                // 歌手选择仍处于原命令组中；下一轮 UI 调度再打开映射弹窗。
                Dispatcher.UIThread.Post(async void () =>
                {
                    try
                    {
                        await VoiceColorMappingService.ValidateAsync(mappingProject, mappingTrack,
                            mappingTrack == null || remapping.Validate);
                    }
                    catch (Exception exception)
                    {
                        Log.Error(exception, "Failed to remap voice colors");
                        ErrorDialogService.Show(new ErrorDialogViewModel(new ErrorMessageNotification(exception)));
                    }
                });
                break;
            case LoadProjectNotification loadProjectNotification:
                _renderedPhrases.Clear();
                // 添加最近打开的项目
                Preferences.AddRecentFileIfEnabled(loadProjectNotification.project.FilePath);
                RunOnUiThread(() =>
                {
                    SelectedTrack = null;
                    SelectedParts.Clear();
                    ProjectPath = loadProjectNotification.project.FilePath;
                    RefreshProjectInfo();
                    RequestInvalidateVisual?.Invoke();
                });
                break;
            case TrackChangeSingerCommand singer:
                ResetTrackPhraseProgress(singer.track);
                break;
            case TrackChangeRenderSettingCommand renderer:
                ResetTrackPhraseProgress(renderer.track);
                break;
            case RenameTrackCommand rename when rename.track == SelectedTrack:
            case ChangeTrackColorCommand color when color.track == SelectedTrack:
                RunOnUiThread(RefreshEmptyPart);
                break;
            case AddTrackCommand addTrack when isUndo:
                RunOnUiThread(() =>
                {
                    if (SelectedTrack == addTrack.track) SelectedTrack = null;
                });
                break;
            case RemoveTrackCommand removeTrack when !isUndo:
                foreach (UVoicePart removed in removeTrack.removedParts.OfType<UVoicePart>())
                    _renderedPhrases.Remove(removed);
                RunOnUiThread(() =>
                {
                    if (SelectedTrack == removeTrack.track) SelectedTrack = null;
                    if (SelectedParts.Any(removeTrack.removedParts.Contains))
                    {
                        ReplaceSelectedParts([.. SelectedParts.Where(part => !removeTrack.removedParts.Contains(part))]);
                    }
                });
                break;
            case PartCommand partCommand:
                UPart previousPart = partCommand is ReplacePartCommand replace && isUndo ? replace.newPart : partCommand.part;
                if (previousPart is UVoicePart voicePart && (partCommand is MovePartCommand or ReplacePartCommand ||
                    (isUndo ? partCommand is AddPartCommand : partCommand is RemovePartCommand)))
                    _renderedPhrases.Remove(voicePart);
                RunOnUiThread(() =>
                {
                    UPart[] remainingSelection =
                    [
                        .. SelectedParts
                            .Select(part => cmd is ReplacePartCommand replacement &&
                                            ReferenceEquals(part, isUndo ? replacement.newPart : replacement.part)
                                ? isUndo ? replacement.part : replacement.newPart
                                : part)
                            .Where(part => DocManager.Inst.Project.parts.Contains(part))
                    ];
                    if (!remainingSelection.SequenceEqual(SelectedParts))
                    {
                        ReplaceSelectedParts(remainingSelection);
                    }
                    RequestInvalidateVisual?.Invoke();
                });
                break;
            case ProjectCommand:
                // 曲速/拍号等工程级变更 → 刷新主键显示
                RunOnUiThread(() =>
                {
                    RefreshProjectInfo();
                    RefreshPlaybackTime();
                });
                RequestInvalidateVisual?.Invoke();
                break;
            case SaveProjectNotification saveProjectNotification:
                ProjectPath = DocManager.Inst.Project.FilePath;
                this.RaisePropertyChanged(nameof(Saved));
                break;
        }

        // 文档命令执行后读取实际边界，涵盖音符命令隐式延长分片及撤销、重做。
        // 校验可能延后到下一帧或命令组结束，相关通知到达时再同步最终结果。
        if (cmd is not UNotification ||
            cmd is LoadProjectNotification or ValidateProjectNotification or PreRenderNotification or
                SingersRefreshedNotification or OtoChangedNotification)
        {
            RefreshDocumentViewportLimits();
        }
    }

    /// <summary>分句重建后，按上游规则沿用哈希一致的已渲染状态。</summary>
    private void RebuildPhraseProgress(UVoicePart part)
    {
        if (_renderedPhrases.TryGetValue(part, out HashSet<RenderPhrase>? previous) && previous.Count > 0)
        {
            HashSet<ulong> hashes = [.. previous.Select(phrase => phrase.hash)];
            _renderedPhrases[part] = [.. part.renderPhrases.Where(phrase => hashes.Contains(phrase.hash))];
        }
        PhraseProgressChanged?.Invoke();
    }

    /// <summary>忽略过期乐句的完成通知，按当前分句更新显示状态。</summary>
    private void UpdatePhraseRenderState(PhraseRenderStateNotification state)
    {
        if (!DocManager.Inst.Project.parts.Contains(state.Part)) return;
        if (!_renderedPhrases.TryGetValue(state.Part, out HashSet<RenderPhrase>? rendered))
        {
            if (!state.Rendered) return;
            _renderedPhrases[state.Part] = rendered = [];
        }
        bool changed = false;
        foreach (RenderPhrase phrase in state.Part.renderPhrases)
        {
            bool matches = state.Phrase is { } exact ? ReferenceEquals(phrase, exact)
                : phrase.position < state.EndTick && phrase.end > state.StartTick;
            if (!matches) continue;
            changed |= state.Rendered ? rendered.Add(phrase) : rendered.Remove(phrase);
            if (state.Phrase != null) break;
        }
        if (changed) PhraseProgressChanged?.Invoke();
    }

    /// <summary>切换轨道的渲染输入后，清除该轨道各分片的旧渲染状态。</summary>
    private void ResetTrackPhraseProgress(UTrack track)
    {
        foreach (UVoicePart part in DocManager.Inst.Project.parts.OfType<UVoicePart>())
        {
            if (part.trackNo == track.TrackNo) _renderedPhrases.Remove(part);
        }
        PhraseProgressChanged?.Invoke();
    }

    private static void RunOnUiThread(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.Post(action);
        }
    }

    #endregion

    /// <summary>
    /// 从工程数据刷新 ProjectBpm / ProjectTimeSignature 显示字符串。
    /// </summary>
    private void RefreshProjectInfo()
    {
        UProject project = DocManager.Inst.Project;
        UTempo? tempo = project.tempos.Count > 0 ? project.tempos[0] : null;
        ProjectBpm = tempo != null ? tempo.bpm.ToString("0.##") : "120";
        UTimeSignature? ts = project.timeSignatures.Count > 0 ? project.timeSignatures[0] : null;
        ProjectTimeSignature = ts != null ? $"{ts.beatPerBar}/{ts.beatUnit}" : "4/4";
        int key = project.key;
        ProjectKey = $"1 = {MusicMath.KeysInOctave[key].Item1}";
    }

    #region 弹窗

    private async Task EditBpmAsync()
    {
        ProjectInfoEditViewModel vm = new ProjectInfoEditViewModel(ProjectInfoEditViewModel.EditMode.Bpm, ProjectBpm);
        bool? confirmed = await ShowProjectInfoEditPopupAsync(vm);
        if (confirmed != true) return;
        TrySetProjectBpm(vm.BpmText);
    }

    public bool TrySetProjectBpm(string? text)
    {
        if (!ProjectInfoEditViewModel.TryParseBpm(text, out double bpm)) return false;
        if (DocManager.Inst.Project.tempos.FirstOrDefault()?.bpm == bpm) return true;
        DocManager.Inst.StartUndoGroup();
        try { DocManager.Inst.ExecuteCmd(new BpmCommand(DocManager.Inst.Project, bpm)); }
        finally { DocManager.Inst.EndUndoGroup(); }
        return true;
    }

    private async Task EditTimeSignatureAsync()
    {
        ProjectInfoEditViewModel vm =
            new ProjectInfoEditViewModel(ProjectInfoEditViewModel.EditMode.TimeSignature, ProjectTimeSignature);
        bool? confirmed = await ShowProjectInfoEditPopupAsync(vm);
        if (confirmed != true) return;
        DocManager.Inst.StartUndoGroup();
        DocManager.Inst.ExecuteCmd(new TimeSignatureCommand(DocManager.Inst.Project, vm.ParsedBeatPerBar,
            vm.ParsedBeatUnit));
        DocManager.Inst.EndUndoGroup();
    }

    private async Task EditKeyAsync()
    {
        // 传入当前 key 索引，供 VM 预选高亮（暂用字符串传递，VM 内解析）
        int currentKey = DocManager.Inst.Project.key;
        ProjectInfoEditViewModel vm =
            new ProjectInfoEditViewModel(ProjectInfoEditViewModel.EditMode.Key, currentKey.ToString());
        bool? confirmed = await ShowProjectInfoEditPopupAsync(vm);
        if (confirmed != true) return;
        DocManager.Inst.StartUndoGroup();
        DocManager.Inst.ExecuteCmd(new KeyCommand(DocManager.Inst.Project, vm.SelectedKey));
        DocManager.Inst.EndUndoGroup();
    }

    private static Task<bool?> ShowProjectInfoEditPopupAsync(ProjectInfoEditViewModel vm)
    {
        return Dispatcher.UIThread.InvokeAsync(() =>
            PopupService.Show<bool?>(new ProjectInfoEditPopup(), vm)
        );
    }

    private async Task ShowMorePopupAsync()
    {
        EditorMoreViewModel vm = new()
        {
            CanBatchEdit = PianoRollViewModel.EditingVoicePart != null
        };
        EditorMoreAction action = await Dispatcher.UIThread.InvokeAsync(() =>
            PopupService.Show<EditorMoreAction>(new EditorMorePopup(), vm));

        await ExecuteEditorActionAsync(action);
    }

    public async Task ExecuteEditorActionAsync(EditorMoreAction action)
    {
        switch (action)
        {
            case EditorMoreAction.BatchEdit:
                await PianoRollViewModel.ShowBatchEditPopupAsync();
                break;
            case EditorMoreAction.ExpressionGraphs:
                if (_disposed || IsLoadingProject || Navigator.CurrentViewModel != this) break;
                UProject graphProject = DocManager.Inst.Project;
                Navigator.Navigate(new ExpressionGraphLibraryViewModel(Navigator, graphProject));
                break;
            case EditorMoreAction.Undo:
                Undo();
                break;
            case EditorMoreAction.Redo:
                Redo();
                break;
            case EditorMoreAction.ImportAudio:
                _ = ImportAudio();
                break;
            case EditorMoreAction.ImportTrack:
                await ImportTracksAsync();
                break;
            case EditorMoreAction.ExportAudio:
                _ = ShowExportAudioPopupAsync();
                break;
            case EditorMoreAction.SaveAsTemplate:
                await SaveAsTemplateAsync();
                break;
            case EditorMoreAction.Save:
                _ = Save();
                break;
            case EditorMoreAction.SaveAs:
                _ = SaveFromInputAsync(true);
                break;
        }
    }

    private async Task SaveAsTemplateAsync()
    {
        await RunManualSaveAsync(async () =>
        {
            if (!OwnsSaveDocument()) return false;
            string? name = await TextInputPopupService.ShowAsync(
                L.S("EditorMore.SaveAsTemplate"), string.Empty,
                L.S("ProjectTemplates.Name"), "default");
            if (string.IsNullOrWhiteSpace(name) || !OwnsSaveDocument()) return false;
            name = Path.GetFileNameWithoutExtension(name);
            if (string.IsNullOrWhiteSpace(name)) return false;
            return await SaveWithProgressAsync(Path.Combine(PathManager.Inst.TemplatesPath, $"{name}.ustx"), template: true);
        });
    }

    private static async Task ImportAudio()
    {
        string file = await FilePicker.PickSingleFileAsync(L.S("FilePicker.ImportAudio"),
            ["*.mp3", "*.wav", "*.flac", "*.aac", "*.ogg", "*.aiff", "*.aif", "*.aifc"]);
        if (file == string.Empty)
        {
            return;
        }

        ImportAudioFile(file);
    }

    public static void ImportAudioFile(string file)
    {
        UProject project = DocManager.Inst.Project;
        UWavePart part = new()
        {
            FilePath = file,
        };
        part.Load(project);
        int trackNo = project.tracks.Count;
        part.trackNo = trackNo;
        DocManager.Inst.StartUndoGroup();
        DocManager.Inst.ExecuteCmd(new AddTrackCommand(project, new UTrack(project) { TrackNo = trackNo }));
        DocManager.Inst.ExecuteCmd(new AddPartCommand(project, part));
        DocManager.Inst.EndUndoGroup();
    }

    private bool importingTracks;

    private async Task ImportTracksAsync()
    {
        if (importingTracks) return;
        importingTracks = true;
        try
        {
            UProject project = DocManager.Inst.Project;
            string[] files = await FilePicker.PickMultipleFilesAsync(L.S("EditorMore.ImportTrack"), TrackImportService.FilePatterns);
            if (files.Length == 0) return;
            IReadOnlyList<TrackImportSource> sources = [];
            await LoadingPopupService.RunAsync(L.S("ImportTracks.Reading"), async _ =>
            {
                sources = await Task.Run(() => TrackImportService.ReadFiles(files));
            });
            ImportTracksViewModel viewModel = new(project, sources);
            bool confirmed = await PopupService.Show<bool>(new ImportTracksPopup(), viewModel);
            if (!confirmed) return;
            if (!ReferenceEquals(project, DocManager.Inst.Project))
            {
                throw new InvalidOperationException(L.S("ImportTracks.ProjectChanged"));
            }
            PlaybackManager.Inst.StopPlayback();
            UProject[] loadedProjects = viewModel.GetSelectedProjects();
            int firstTrackIndex = project.tracks.Count;
            int importedTrackCount = loadedProjects.Sum(source => source.tracks.Count);
            await LoadingPopupService.RunAsync(L.S("ImportTracks.Importing"), _ =>
            {
                // 当前工程的修改与命令通知保持在 UI 线程。
                Formats.ImportTracks(project, loadedProjects, viewModel.UseSourceTiming);
                DocManager.Inst.MarkReloadedProjectDirty();
                return Task.CompletedTask;
            });
            // 加载弹窗完全关闭后，按桌面顺序检查所有轨道的音色与导入人声模式。
            await VoiceColorMappingService.ValidateAsync(project);
            TrackOffset = firstTrackIndex * TrackHeight;
            ApplyViewportLimits();
            ToastService.Enqueue(string.Format(L.S("ImportTracks.Success"), importedTrackCount));
        }
        catch (Exception exception)
        {
            Log.Error(exception, "Failed to import tracks");
            await PopupService.Show<object>(new ErrorDialogPopup(),
                new ErrorDialogViewModel(new ErrorMessageNotification(exception)));
        }
        finally
        {
            importingTracks = false;
        }
    }

    /// <summary>
    /// 显示歌词编辑弹窗。ViewModel 直接执行命令，弹窗关闭不返回任何信息。
    /// </summary>
    private static async Task<object?> ShowLyricEditPopupAsync(UVoicePart part, int noteIndex)
    {
        LyricEditViewModel vm = new LyricEditViewModel(part, noteIndex);
        try
        {
            return await Dispatcher.UIThread.InvokeAsync(() =>
                PopupService.Show<object>(new LyricEditPopup(), vm));
        }
        finally
        {
            // 弹窗关闭后释放 ViewModel 资源
            vm.Dispose();
        }
    }

    /// <summary>
    /// 显示音素编辑和错误详情；返回编辑时保留原有草稿，不重入模态宿主。
    /// </summary>
    private static async Task<object?> ShowPhonemeEditPopupAsync(UVoicePart part, UNote note, int phonemeIndex)
    {
        PhonemeEditViewModel vm = new PhonemeEditViewModel(part, note, phonemeIndex);
        UProject project = DocManager.Inst.Project;
        PhonemeEditPopup view = new();
        try
        {
            while (true)
            {
                object? result = await Dispatcher.UIThread.InvokeAsync(() => PopupService.Show<object>(view, vm));
                if (result is not ErrorDialogViewModel error) return result;
                await Dispatcher.UIThread.InvokeAsync(() => PopupService.Show<object>(new ErrorDialogPopup(), error));
                if (!ReferenceEquals(project, DocManager.Inst.Project) || !project.parts.Contains(part)) return null;
            }
        }
        finally
        {
            vm.Dispose();
        }
    }

    #endregion

    #region 视口限制

    /// <summary>
    /// 由 PartsCanvas.OnSizeChanged 推送控件尺寸。
    /// 置脏并重新校验，确保 offset 上限随控件尺寸实时更新。
    /// </summary>
    public void OnTrackAreaSizeChanged(double width, double height)
    {
        TrackAreaWidth = width;
        TrackAreaHeight = height;
        InvalidateMaxOffsets();
        ApplyViewportLimits();
    }

    /// <summary>
    /// 标记动态上限缓存失效。
    /// 应在 Parts/Tracks 内容变化、TickWidth/TrackHeight/画布尺寸变化时调用。
    /// </summary>
    private void InvalidateMaxOffsets() => _maxOffsetsDirty = true;

    /// <summary>从权威文档同步内容边界，再统一刷新编曲区与钢琴卷帘的视口限制。</summary>
    private void RefreshDocumentViewportLimits()
    {
        InvalidateMaxOffsets();
        ApplyViewportLimits();
        PianoRollViewModel.InvalidateMaxOffsets();
        PianoRollViewModel.ApplyViewportLimits();
        RequestInvalidateVisual?.Invoke();
    }

    /// <summary>
    /// 若缓存有效直接返回（O(1)），否则遍历 Parts 重算并缓存（O(Parts.Count)）。
    /// </summary>
    private void EnsureMaxOffsets()
    {
        if (!_maxOffsetsDirty) return;

        // MaxTickOffset：最远内容结尾（Tick）+ 余量 - 可见宽度（Tick）
        int resolution = DocManager.Inst.Project.resolution;
        int trackCount = DocManager.Inst.Project.tracks.Count;
        double contentEndTick = 0;
        foreach (UPart part in DocManager.Inst.Project.parts)
        {
            double end = part.position + part.Duration;
            if (end > contentEndTick) contentEndTick = end;
        }

        PianoRollViewModel.ContentEndTick = contentEndTick; // 同步钢琴卷帘内容结尾，供其限制使用
        double visibleTicks = TickWidth > 0 ? TrackAreaWidth / TickWidth : 0;
        _cachedMaxTickOffset = Math.Max(0,
            contentEndTick + ViewConstants.SpareQuarterCount * resolution - visibleTicks);

        // MaxTrackOffset：总轨道高度外加Adder高度 - 可见高度
        int totalTracks = trackCount + 1;
        _cachedMaxTrackOffset = Math.Max(0, totalTracks * TrackHeight - TrackAreaHeight);

        _maxOffsetsDirty = false;
    }

    /// <summary>
    /// 将所有视口控制量 Clamp 到合法范围。
    /// ========== 重要！！！ ==========
    /// 所有修改 TickWidth / TrackHeight / TickOffset / TrackOffset 的入口在赋值后都必须调用此方法。
    /// ===============================
    /// 拖拽平移时读缓存（O(1)）；缩放/内容变更时重算（O(Parts.Count)）。
    /// </summary>
    private void ApplyViewportLimits()
    {
        TickWidth = Math.Clamp(TickWidth, ViewConstants.TickWidthMin, ViewConstants.TickWidthMax);
        TrackHeight = Math.Clamp(TrackHeight, ViewConstants.TrackHeightMin, ViewConstants.TrackHeightMax);
        EnsureMaxOffsets(); // 缓存命中则 O(1)，否则重算
        // 拖动分片边界时保持横向视口稳定，避免视口回移改变下一次指针换算出的 Tick。
        if (_inputState != TrackInputState.ResizingParts)
        {
            TickOffset = Math.Clamp(TickOffset, 0, _cachedMaxTickOffset);
        }
        TrackOffset = Math.Clamp(TrackOffset, 0, _cachedMaxTrackOffset);
    }

    #endregion

    #region 回放相关

    // 播放状态
    /// <summary>
    /// 是否正在播放（不包含 StartingToPlay 状态）。UI 线程绑定此属性以响应图标状态，确保回放状态变化时图标实时更新。
    /// </summary>
    [Reactive]
    public bool IsPlaying { get; set; }

    /// <summary>
    /// 是否正在等待渲染（StartingToPlay 状态）。UI 线程绑定此属性以响应图标状态，确保回放状态变化时图标实时更新。
    /// </summary>
    [Reactive]
    public bool IsWaitingRender { get; set; }

    [Reactive] public int PlayPosTick { get; set; }

    /// <summary>
    /// 从 PlaybackManager 与播放位置通知同步 IsPlaying / IsWaitingRender。
    /// </summary>
    private void SyncPlaybackStateFromAuthority(bool? streamWaitingRender = null)
    {
        _playbackStateRevision++;
        if (streamWaitingRender.HasValue)
        {
            _streamWaitingRender = streamWaitingRender.Value;
        }

        PlaybackManager playback = PlaybackManager.Inst;
        bool transportRunning = playback.PlayingMaster &&
                                playback.AudioOutput.PlaybackState == PlaybackState.Playing;
        if (!transportRunning)
        {
            _streamWaitingRender = false;
        }

        bool waiting = playback.StartingToPlay || (transportRunning && _streamWaitingRender);
        IsWaitingRender = waiting;
        IsPlaying = transportRunning && !waiting;

        // 仅在播放或等待渲染时启动定时器
        if (IsPlaying || IsWaitingRender)
        {
            if (!PlaybackTimer.IsEnabled)
            {
                PlaybackTimer.Start();
            }
        }
        else
        {
            if (PlaybackTimer.IsEnabled)
            {
                PlaybackTimer.Stop();
            }

            _playbackFollow.Reset();
        }

        PianoRollViewModel.SyncPlaybackState(PlayPosTick, IsPlaying, IsWaitingRender);
    }

    private void UpdateTrackAutoPaging()
    {
        double offset = _playbackFollow.Update(Preferences.Default.PlaybackAutoScroll, IsPlaying,
            _inputState != TrackInputState.Idle || _viewportInputActive, PlayPosTick, TickOffset,
            TickWidth > 0 ? TrackAreaWidth / TickWidth : 0, PlaybackTimer.Interval.TotalSeconds);
        if (offset == TickOffset) return;
        TickOffset = offset;
        ApplyViewportLimits();
    }

    #endregion

    #region 坐标转换

    public bool UseDesktopInput { get; set; }

    public double CanvasXToTick(double x) => (x / TickWidth) + TickOffset;
    public int CanvasYToTrackNo(double y) => (int)((y + TrackOffset) / TrackHeight);
    public double TickToCanvasX(double tick) => (tick - TickOffset) * TickWidth;
    public double TrackNoToCanvasY(int trackNo) => trackNo * TrackHeight - TrackOffset;

    /// <summary>优先使用分片所属轨道，避免跨行的移动标签选中相邻轨道。</summary>
    internal void SelectTrackAt(Point point, UPart? hit)
    {
        int trackNo = hit?.trackNo ?? CanvasYToTrackNo(point.Y);
        SelectedTrack = DocManager.Inst.Project.tracks.ElementAtOrDefault(trackNo);
    }

    /// <summary>
    /// 将任意 tick 位置吸附到最近的网格点。
    /// SnapDiv == 0：关闭，直接返回原始 tick。
    /// SnapDiv == -1：自动，由 MusicMath.GetSnapUnit 根据当前 TickWidth 推导分度。
    /// SnapDiv == -2：自动三连音，根据当前 TickWidth 推导三连音分度。
    /// SnapDiv > 0：固定分度。
    /// </summary>
    public int SnapToRound(int tick)
    {
        int snapUnit = ResolveSnapUnit();
        if (snapUnit <= 0) return tick;
        return (int)(Math.Round((double)tick / snapUnit) * snapUnit);
    }

    /// <summary>
    /// 将任意 tick 位置向下（左）吸附到最近的网格点。
    /// 用于创建 Part 时确定起始位置。同 SnapTick 的分度规则。
    /// </summary>
    public int SnapTickFloor(int tick)
    {
        int snapUnit = ResolveSnapUnit();
        if (snapUnit <= 0) return tick;
        return (int)(Math.Floor((double)tick / snapUnit) * snapUnit);
    }

    /// <summary>
    /// 根据 SnapDiv 计算实际吸附单元（Tick 数）。
    /// 返回 0 表示关闭吸附（SnapDiv == 0）。
    /// </summary>
    private int ResolveSnapUnit()
    {
        if (SnapDiv == 0) return 0;
        int resolution = DocManager.Inst.Project.resolution;
        if (SnapDiv < 0)
        {
            // 自动：以像素宽度反推最合适的分度
            double minTicks = TickWidth > 0 ? ViewConstants.TrackMinTicklineWidth / TickWidth : resolution;
            MusicMath.GetSnapUnit(resolution, minTicks, triplet: SnapDiv == -2, out int ticks, out _);
            return ticks;
        }

        return resolution * 4 / SnapDiv;
    }

    #endregion

    #region 命中测试

    /// <summary>
    /// 命中可用于拖动的已选中分片标签，优先匹配绘制在上层的标签。
    /// </summary>
    public UPart? HitTestMoveLabel(Point canvasPoint)
    {
        if (canvasPoint.X < 0 || canvasPoint.X >= TrackAreaWidth ||
            canvasPoint.Y < 0 || canvasPoint.Y >= TrackAreaHeight) return null;
        List<UPart> parts = DocManager.Inst.Project.parts;
        for (int i = parts.Count - 1; i >= 0; i--)
        {
            UPart part = parts[i];
            if (!SelectedParts.Contains(part)) continue;
            PartLayout layout = PartLayout.Calculate(TickToCanvasX(part.position), TrackNoToCanvasY(part.trackNo),
                part.Duration * TickWidth, TrackHeight, true);
            if (!layout.Frame.Contains(canvasPoint)) continue;
            Rect tab = layout.GetLabelTab(TrackAreaWidth, PartLayout.GetSelectedLabelText(part.DisplayName));
            if (tab.Width > 0 && layout.GetLabelMoveHit(tab).Contains(canvasPoint)) return part;
        }
        return null;
    }

    public UPart? HitTestPart(Point canvasPoint)
    {
        return HitTestPart(canvasPoint, DocManager.Inst.Project.parts);
    }

    private UPart? HitTestPart(Point canvasPoint, IEnumerable<UPart> parts)
    {
        double tick = CanvasXToTick(canvasPoint.X);
        int trackNo = CanvasYToTrackNo(canvasPoint.Y);
        foreach (UPart part in parts)
        {
            if (part.trackNo == trackNo && tick >= part.position && tick < part.position + part.Duration)
                return part;
        }

        return null;
    }

    /// <summary>
    /// 对选中分片两侧的调整手柄区域进行命中测试。
    /// 命中宽度大于视觉宽度，保证移动端触摸友好。
    /// </summary>
    public PartResizeHandleHit? HitTestResizeHandle(Point canvasPoint)
    {
        PartResizeHandleHit? closestHit = null;
        double closestDistance = double.MaxValue;
        foreach (UPart part in SelectedParts)
        {
            double partLeft = TickToCanvasX(part.position);
            double partRight = TickToCanvasX(part.position + part.Duration);
            double partTop = TrackNoToCanvasY(part.trackNo);
            double partBottom = partTop + TrackHeight;
            if (canvasPoint.Y < partTop || canvasPoint.Y > partBottom)
            {
                continue;
            }

            double startDistance = canvasPoint.X - partLeft;
            if (startDistance >= 0 &&
                startDistance <= ViewConstants.ResizeHandleHitWidth &&
                startDistance < closestDistance)
            {
                closestHit = new PartResizeHandleHit(part, PartResizeEdge.Start);
                closestDistance = startDistance;
            }

            double endDistance = partRight - canvasPoint.X;
            if (endDistance >= 0 &&
                endDistance <= ViewConstants.ResizeHandleHitWidth &&
                endDistance < closestDistance)
            {
                closestHit = new PartResizeHandleHit(part, PartResizeEdge.End);
                closestDistance = endDistance;
            }
        }

        return closestHit;
    }

    #endregion

    #region 手势响应 (由 PartsCanvas 视图层调用)

    private TrackInputState _inputState = TrackInputState.Idle; // 输入状态机
    private readonly ViewportMotionController _panMotion = new();
    private UPart[] _movingParts = []; // 拖动使用排序后的选区快照，不修改选区或触发编辑状态切换。
    private (int position, int trackNo)[] _movingPartOrigins = []; // 拖动开始时各选中分片的初始位置（position, trackNo），用于从绝对偏移计算目标位置
    private int _resizingReferencePartIndex; // 触发 resize 的手柄所属分片在 SelectedParts 中的索引，用作吸附基准
    private PartResizeEdge _resizingEdge = PartResizeEdge.End;
    private double _resizingPointerTickOffset; // 保留按下点到边界的偏移，避免大触摸命中区导致首次拖动跳变

    /// <summary>
    /// 单击
    /// </summary>
    /// <param name="point"></param>
    public void OnGestureTap(Point point)
    {
        InterruptPanMotionIfRunning();
        UPart? hitTestPart = HitTestMoveLabel(point) ?? HitTestPart(point);
        SelectTrackAt(point, hitTestPart);
        switch (TrackEditMode)
        {
            case TrackEditMode.Normal:
                // 移动播放标记
                if (!UseDesktopInput && !IsPlaying)
                {
                    int tick = SnapToRound((int)CanvasXToTick(point.X));
                    DocManager.Inst.ExecuteCmd(new SeekPlayPosTickNotification(tick));
                }

                // 首次选中只进入编辑；再次点击同一分片才切换选区工具栏。
                if (hitTestPart != null && SelectedParts is [UPart selected] && ReferenceEquals(selected, hitTestPart))
                {
                    TogglePartToolbar();
                }
                else
                {
                    ReplaceSelectedParts(hitTestPart != null ? [hitTestPart] : []);
                }

                break;
            case TrackEditMode.MultiSelect:
                if (hitTestPart != null)
                {
                    // 反选
                    if (!SelectedParts.Remove(hitTestPart))
                        SelectedParts.Add(hitTestPart);
                }
                else
                {
                    SelectedParts.Clear();
                }

                break;
        }
    }

    /// <summary>
    /// 双击
    /// </summary>
    /// <param name="point"></param>
    public void OnGestureDoubleTap(Point point)
    {
        InterruptPanMotionIfRunning();
        UPart? hit = HitTestMoveLabel(point) ?? HitTestPart(point);
        switch (TrackEditMode)
        {
            case TrackEditMode.Normal:
                // 双击的第二次点击同样参与显隐切换，快速连续点击不丢失一次切换。
                if (hit != null)
                {
                    OnGestureTap(point);
                }
                // 双击空白：退出编辑，清空选择，创建新分片
                else
                {
                    SelectTrackAt(point, null);
                    if (SelectedTrack != null)
                        CreateVoicePart(SelectedTrack, SnapToRound((int)CanvasXToTick(point.X)));
                    else
                        SelectedParts.Clear();
                }

                break;
            case TrackEditMode.MultiSelect:
                break;
        }
    }

    /// <summary>
    /// 开始拖动
    /// </summary>
    /// <param name="point"></param>
    public void OnGestureDragBegin(Point point)
    {
        // 新手势进入，先打断惯性滑动。
        InterruptPanMotionIfRunning();
        if (WasPanMotionInterrupted)
        {
            WasPanMotionInterrupted = false;
        }

        _inputState = TrackInputState.Idle;
        // 标签优先，避免宽出的触摸调整区吞掉标签的拖动手势。
        UPart? moveHit = HitTestMoveLabel(point);
        PartResizeHandleHit? resizeHit = moveHit == null && SelectedParts.Count > 0 ? HitTestResizeHandle(point) : null;
        if (resizeHit.HasValue)
        {
            _inputState = TrackInputState.ResizingParts;
            _resizingReferencePartIndex = SelectedParts.IndexOf(resizeHit.Value.Part);
            _resizingEdge = resizeHit.Value.Edge;
            int boundaryTick = _resizingEdge == PartResizeEdge.Start
                ? resizeHit.Value.Part.position
                : resizeHit.Value.Part.End;
            _resizingPointerTickOffset = boundaryTick - CanvasXToTick(point.X);
            bool containsWavePart = SelectedParts.Any(part => part is UWavePart);
            DocManager.Inst.StartUndoGroup(deferValidate: !containsWavePart);
            return;
        }

        // 从标签开始拖动选中的分片。
        if (moveHit != null)
        {
            _inputState = TrackInputState.MovingParts;
            // 记录所有选中分片的初始位置
            _movingParts =
                [.. SelectedParts.OrderBy(p => p.position).ThenBy(p => p.trackNo)]; // 先按 position 排序，position 相同则按 trackNo 排序，确保移动时分片顺序稳定
            _movingPartOrigins = new (int, int)[_movingParts.Length];
            for (int i = 0; i < _movingParts.Length; i++)
            {
                _movingPartOrigins[i] = (_movingParts[i].position, _movingParts[i].trackNo);
            }

            DocManager.Inst.StartUndoGroup(deferValidate: true);
        }
        else
        {
            // 两种模式均允许在分片主体和空白区域平移，保留手柄的移动与缩放优先级。
            _inputState = TrackInputState.Panning;
        }
    }

    /// <summary>
    /// 拖拽更新
    /// </summary>
    /// <param name="point"></param>
    /// <param name="delta"></param>
    /// <param name="totalOffset"></param>
    /// <param name="timestamp"></param>
    public void OnGestureDragUpdate(Point point, Vector delta, Vector totalOffset, ulong timestamp)
    {
        switch (_inputState)
        {
            // 移动分片状态
            case TrackInputState.MovingParts:
                int tickTotal = (int)(totalOffset.X / TickWidth);
                int trackTotal = (int)(totalOffset.Y / TrackHeight);
                // 将第一个分片的开头吸附对齐
                int newPos0 = _movingPartOrigins[0].position + tickTotal;
                newPos0 = SnapToRound(newPos0);
                tickTotal = newPos0 - _movingPartOrigins[0].position;
                int trackMax = DocManager.Inst.Project.tracks.Count - 1;
                // 第一轮遍历：预计算所有目标位置，任一越界则放弃本次移动
                (int pos, int track)[] targets = new (int pos, int track)[_movingParts.Length];
                for (int i = 0; i < _movingParts.Length; i++)
                {
                    (int originPos, int originTrack) = _movingPartOrigins[i];
                    int newPos = originPos + tickTotal;
                    int newTrack = originTrack + trackTotal;
                    if (newTrack < 0 || newTrack > trackMax || newPos < 0 || (newPos == _movingParts[i].position &&
                                                                              newTrack == _movingParts[i].trackNo))
                    {
                        return;
                    }

                    targets[i] = (newPos, newTrack);
                }

                // 第二轮遍历：执行移动
                for (int i = 0; i < _movingParts.Length; i++)
                {
                    DocManager.Inst.ExecuteCmd(new MovePartCommand(
                        DocManager.Inst.Project, _movingParts[i], targets[i].pos, targets[i].track));
                }

                // O(SelectedParts.Count) 线性时间复杂度
                break;
            case TrackInputState.ResizingParts:
                UpdateResizePart(point);
                break;
            case TrackInputState.Panning:
                if (!_panMotion.IsRunning)
                {
                    _panMotion.BeginDirectManipulation(timestamp);
                }

                _panMotion.UpdateDirectManipulation(delta, timestamp);
                break;
        }
    }

    private void UpdateResizePart(Point point)
    {
        if (_resizingReferencePartIndex < 0 ||
            _resizingReferencePartIndex >= SelectedParts.Count)
        {
            return;
        }

        UProject project = DocManager.Inst.Project;
        UPart referencePart = SelectedParts[_resizingReferencePartIndex];
        int pointerTick = SnapToRound((int)Math.Round(
            CanvasXToTick(point.X) + _resizingPointerTickOffset));
        int deltaDuration = _resizingEdge == PartResizeEdge.Start
            ? referencePart.position - pointerTick
            : pointerTick - referencePart.End;

        if (deltaDuration < 0)
        {
            int maxDurationReduction = SelectedParts.Min(part =>
                _resizingEdge == PartResizeEdge.Start
                    ? Math.Max(0, part.GetMaxPosiTick(project) - part.position)
                    : Math.Max(0, part.Duration - part.GetMinDurTick(project)));
            deltaDuration = Math.Max(deltaDuration, -maxDurationReduction);
        }
        else if (deltaDuration > 0)
        {
            int maxDurationExtension = int.MaxValue;
            if (_resizingEdge == PartResizeEdge.Start)
            {
                maxDurationExtension = SelectedParts.Min(part =>
                    part is UWavePart wavePart
                        ? Math.Min(Math.Max(0, wavePart.skip), Math.Max(0, part.position))
                        : Math.Max(0, part.position));
            }
            else
            {
                IEnumerable<UWavePart> selectedWaveParts = SelectedParts.OfType<UWavePart>();
                // Avoid allocating a new array if the selectedWaveParts is already an array
                // 避免在 selectedWaveParts 已经是数组的情况下分配新的数组
                IEnumerable<UWavePart> uWaveParts = selectedWaveParts as UWavePart[] ?? [.. selectedWaveParts];
                if (uWaveParts.Any())
                {
                    maxDurationExtension = uWaveParts.Min(part => Math.Max(0, part.trim));
                }
            }
            deltaDuration = Math.Min(deltaDuration, maxDurationExtension);
        }

        if (deltaDuration == 0)
        {
            return;
        }

        foreach (UPart part in SelectedParts)
        {
            switch (part)
            {
                case UVoicePart voicePart:
                    DocManager.Inst.ExecuteCmd(
                        new ResizeVoicePartCommand(
                            project,
                            voicePart,
                            deltaDuration,
                            fromStart: _resizingEdge == PartResizeEdge.Start));
                    break;
                case UWavePart wavePart:
                    DocManager.Inst.ExecuteCmd(
                        new ResizeWavePartCommand(
                            project,
                            wavePart,
                            deltaDuration,
                            fromStart: _resizingEdge == PartResizeEdge.Start));
                    break;
            }
        }
    }

    /// <summary>
    /// 拖拽结束
    /// </summary>
    /// <param name="point"></param>
    /// <param name="timestamp"></param>
    public void OnGestureDragEnd(Point point, ulong timestamp)
    {
        bool wasResizing = _inputState == TrackInputState.ResizingParts;
        if (_inputState == TrackInputState.MovingParts || wasResizing)
        {
            DocManager.Inst.EndUndoGroup();
        }
        else if (_inputState == TrackInputState.Panning)
        {
            _panMotion.EndDirectManipulation(timestamp);
        }

        _inputState = TrackInputState.Idle;
        if (wasResizing)
        {
            ApplyViewportLimits();
        }
        _movingParts = [];
        _movingPartOrigins = [];
        _resizingReferencePartIndex = 0;
        _resizingEdge = PartResizeEdge.End;
        _resizingPointerTickOffset = 0;
    }

    /// <summary>
    /// 缩放更新
    /// 仅X轴
    /// </summary>
    /// <param name="scaleX"></param>
    /// <param name="scaleY"></param>
    /// <param name="center"></param>
    /// <param name="panDelta"></param>
    public void OnGesturePinchUpdate(double scaleX, double scaleY, Point center, Vector panDelta)
    {
        InterruptPanMotionIfRunning();

        double centerTick = CanvasXToTick(center.X);
        ApplyHorizontalZoom(scaleX);
        TickOffset = centerTick - center.X / TickWidth;
        TickOffset -= panDelta.X / TickWidth;
        InvalidateMaxOffsets(); // 更新视口限制缓存
        ApplyViewportLimits(); // 施加视口限制
    }

    /// <summary>捏合结束后按最终横向缩放比例刷新波形缓存。</summary>
    public void OnGesturePinchEnd() => IsHorizontalZooming = false;

    /// <summary>
    /// 双指点击
    /// </summary>
    public void OnTwoFingerTap()
    {
        InterruptPanMotionIfRunning();
        Undo();
    }

    /// <summary>
    /// 三指点击
    /// </summary>
    public void OnThreeFingerTap()
    {
        InterruptPanMotionIfRunning();
        Redo();
    }

    private void InterruptPanMotionIfRunning()
    {
        if (_panMotion.IsRunning)
        {
            _panMotion.Cancel();
        }
    }

    /// <summary>
    /// 视图平移
    /// </summary>
    /// <param name="delta"></param>
    private void ApplyPanDeltaFromMotion(Vector delta)
    {
        double prevTickOffset = TickOffset;
        double prevTrackOffset = TrackOffset;

        TickOffset -= delta.X / TickWidth;
        TrackOffset -= delta.Y;
        ApplyViewportLimits();
        RequestInvalidateVisual?.Invoke();

        if (_panMotion.IsInertiaRunning &&
            Math.Abs(TickOffset - prevTickOffset) < 1e-6 &&
            Math.Abs(TrackOffset - prevTrackOffset) < 1e-6)
        {
            _panMotion.Stop();
        }
    }

    #endregion

    #region 其他事件响应

    /// <summary>
    /// 撤销操作
    /// </summary>
    private void Undo()
    {
        UndoRedoService.Undo();
    }

    /// <summary>
    /// 重做操作
    /// </summary>
    private void Redo()
    {
        UndoRedoService.Redo();
    }

    /// <summary>
    /// 实际执行保存
    /// </summary>
    private Task<bool> Save() => SaveFromInputAsync(false);

    private async Task<bool> SaveCore()
    {
        if (!OwnsSaveDocument()) return false;
        if (ServiceHub.UseDesktopFileWorkflows ? string.IsNullOrEmpty(DocManager.Inst.Project.FilePath) : !Saved) return await RequestSaveAs();
        return await SaveWithProgressAsync(DocManager.Inst.Project.FilePath, template: false);
    }
    /// <summary>
    /// 打开弹窗获取保存filename
    /// </summary>
    /// <returns>是否成功保存</returns>
    private async Task<bool> RequestSaveAs()
    {
        if (!OwnsSaveDocument()) return false;
        if (ServiceHub.UseDesktopFileWorkflows || FilePickerWorkspace.IsSandboxed)
        {
            string destination = await FilePicker.SaveFileAsync(L.S("FilePicker.SaveProjectAs"), "ustx",
                string.IsNullOrEmpty(DocManager.Inst.Project.FilePath) ? L.S("FilePicker.DefaultProjectName") : Path.GetFileNameWithoutExtension(DocManager.Inst.Project.FilePath),
                Preferences.Default.LastSaveProjectDirectory);
            if (string.IsNullOrEmpty(destination) || !OwnsSaveDocument()) return false;
            return await SaveWithProgressAsync(destination, template: false);
        }
        FilePickerPopup view = new();
        // TODO: 使用统一文件入口
        FileSavePickerViewModel vm = new(
            L.S("FilePicker.SaveProjectAs"),
            "ustx",
            Preferences.Default.LastSaveProjectDirectory,
            L.S("FilePicker.DefaultProjectName"));
        string? fileName = await PopupService.Show<string>(view, vm);
        if (string.IsNullOrEmpty(fileName) || !OwnsSaveDocument())
        {
            return false;
        }
        return await SaveWithProgressAsync(fileName, template: false);
    }

    private static async Task<byte> ShowExitEditorConfirmPopupAsync()
    {
        ExitEditorConfirmViewModel vm = new();
        byte register = await PopupService.Show<byte>(new ExitEditorConfirmPopup(), vm);
        return (byte)(register & 0b11);
    }

    /// <summary>
    /// 异步打开导出音频弹窗
    /// </summary>
    private async Task ShowExportAudioPopupAsync()
    {
        string projectFilePath = DocManager.Inst.Project.FilePath;
        string defaultFileName = string.IsNullOrWhiteSpace(projectFilePath)
            ? "export"
            : Path.GetFileNameWithoutExtension(projectFilePath);

        string initialDirectory = Preferences.Default.LastSaveProjectDirectory;
        if (string.IsNullOrWhiteSpace(initialDirectory) && !string.IsNullOrWhiteSpace(projectFilePath))
        {
            initialDirectory = Path.GetDirectoryName(projectFilePath) ?? string.Empty;
        }

        ExportAudioPopupViewModel vm = new(defaultFileName, initialDirectory, ExecuteAudioExportAsync);
        await PopupService.Show<object?>(new ExportAudioPopup(), vm);
    }

    /// <summary>
    /// 异步导出音频
    /// </summary>
    /// <param name="request"></param>
    /// <returns></returns>
    private async Task<bool> ExecuteAudioExportAsync(ExportAudioRequest request)
    {
        try
        {
            DateTime startedAt = DateTime.UtcNow;
            bool success;
            switch (request.Mode)
            {
                // 缩混
                case ExportAudioMode.Mixdown:
                    await PlaybackManager.Inst.RenderMixdown(DocManager.Inst.Project, request.ExportPath);
                    await ServiceHub.FlushFileSystemAsync();
                    success = await Task.Run(() => File.Exists(request.ExportPath) &&
                              File.GetLastWriteTimeUtc(request.ExportPath) >= startedAt.AddSeconds(-1));
                    ToastService.Enqueue(L.S(success
                        ? "ExportAudioPopup.Toast.Success.Mixdown"
                        : "ExportAudioPopup.Toast.Failed"));
                    break;
                // 分轨
                case ExportAudioMode.Tracks:
                    await PlaybackManager.Inst.RenderToFiles(DocManager.Inst.Project, request.ExportPath);
                    await ServiceHub.FlushFileSystemAsync();
                    string? trackDir = Path.GetDirectoryName(request.ExportPath);
                    string trackBase = Path.GetFileNameWithoutExtension(request.ExportPath);
                    success = await Task.Run(() => !string.IsNullOrWhiteSpace(trackDir) &&
                              Directory.Exists(trackDir) &&
                              Directory.EnumerateFiles(trackDir, $"{trackBase}_*.wav")
                                  .Any(file => File.GetLastWriteTimeUtc(file) >= startedAt.AddSeconds(-1)));
                    ToastService.Enqueue(L.S(success
                        ? "ExportAudioPopup.Toast.Success.Tracks"
                        : "ExportAudioPopup.Toast.Failed"));
                    break;
                default:
                    success = false;
                    ToastService.Enqueue(L.S("ExportAudioPopup.Toast.Failed"));
                    break;
            }

            string? directory = Path.GetDirectoryName(request.ExportPath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Preferences.Default.LastSaveProjectDirectory = directory;
                Preferences.Save();
            }

            return success;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to export audio. mode={Mode}, path={Path}", request.Mode, request.ExportPath);
            ToastService.Enqueue(L.S("ExportAudioPopup.Toast.Failed"));
            return false;
        }
    }

    #endregion

    #region 上下文操作面板

    /// <summary>
    /// 重建走带编曲上下文菜单
    /// </summary>
    private void RebuildTrackContextActions()
    {
        bool canPaste = CanPasteParts;
        if (canPaste == (TrackContextActions.Count > 0)) return;
        TrackContextActions = canPaste
            ? [new ContextActionItem
            {
                Icon = PackIconPhosphorIconsKind.Clipboard,
                Tip = L.S("Common.Paste"),
                Command = ReactiveCommand.Create(PasteParts),
                HoldCommand = ReactiveCommand.Create(ClearPartsClipboard)
            }]
            : [];
    }

    /// <summary>优先保留已有的分片编辑状态，多选时显示数量而不提供新建操作。</summary>
    private void RefreshEmptyPart()
    {
        EmptyPart = (EditingVoicePart, EditingWavePart, SelectedParts.Count, SelectedTrack) switch
        {
            (not null, _, _, _) or (_, not null, _, _) => null,
            (_, _, > 1, _) => new(string.Format(L.S("Editor.EmptyPart.Multiple"), SelectedParts.Count),
                L.S("Editor.EmptyPart.EditOne")),
            (_, _, _, { } track) => new(L.S("Editor.EmptyPart.Start"),
                TrackName: track.TrackName, TrackColor: TrackPalette.GetTrackColor(track.TrackColor).AccentColor),
            _ => new(L.S("Editor.EmptyPart.Select"), L.S("Editor.EmptyPart.Hint"))
        };
    }

    /// <summary>双击与空状态入口共用默认长度和撤销操作，各自决定起始位置。</summary>
    private void CreateVoicePart(UTrack track, int tick)
    {
        UProject project = DocManager.Inst.Project;
        UVoicePart part = new()
        {
            position = tick,
            trackNo = track.TrackNo,
            Duration = project.resolution * 4 * 4,
            name = L.S("Editor.NewPart")
        };
        DocManager.Inst.StartUndoGroup();
        DocManager.Inst.ExecuteCmd(new AddPartCommand(project, part));
        DocManager.Inst.EndUndoGroup();
        ReplaceSelectedParts([part]);
    }

    /// <summary>在当前撤销组内追加一条轨道，手动新增和多轨粘贴共用配色逻辑。</summary>
    private void AppendTrack(UProject project)
    {
        IReadOnlyList<TrackPalette.TrackColorInfo> colors = TrackPalette.TrackColors;
        UTrack track = new(project)
        {
            TrackNo = project.tracks.Count,
            TrackColor = colors[Randomer.Next(colors.Count)].Name
        };
        DocManager.Inst.ExecuteCmd(new AddTrackCommand(project, track));
    }

    public void DeleteSelectedParts()
    {
        if (SelectedParts.Count == 0)
        {
            return;
        }

        UPart[] selected = [.. SelectedParts];
        SelectedParts.Clear();

        DocManager.Inst.StartUndoGroup(deferValidate: true);
        foreach (UPart part in selected)
        {
            DocManager.Inst.ExecuteCmd(new RemovePartCommand(DocManager.Inst.Project, part));
        }

        DocManager.Inst.EndUndoGroup();
    }

    private async Task RenameSelectedPart()
    {
        if (SelectedParts.Count != 1) return;

        UProject project = DocManager.Inst.Project;
        UPart part = SelectedParts[0];
        string? name = await TextInputPopupService.ShowAsync(
            L.S("Picker.PartRename.Title"), string.Empty,
            L.S("Picker.PartRename.Placeholder"), part.name,
            value => string.IsNullOrWhiteSpace(value) ? L.S("PartRename.Error.Empty") : null);
        if (string.IsNullOrWhiteSpace(name)) return;

        name = name.Trim();
        // 弹窗关闭前可能已切换工程或删除分片，不向失效对象提交命令。
        if (DocManager.Inst.Project != project || !project.parts.Contains(part) || name == part.name) return;

        DocManager.Inst.StartUndoGroup("重命名分片");
        try
        {
            DocManager.Inst.ExecuteCmd(new RenamePartCommand(project, part, name));
        }
        finally
        {
            DocManager.Inst.EndUndoGroup();
        }
    }

    /// <summary>音频分片的 Clone 不复制位置和轨号，统一从源分片计算新坐标。</summary>
    private static UPart ClonePartAtOffset(UPart source, int tickOffset, int trackOffset)
    {
        UPart clone = source.Clone();
        clone.position = source.position + tickOffset;
        clone.trackNo = source.trackNo + trackOffset;
        return clone;
    }

    /// <summary>复制和剪切都保留分片间的时间差和轨道间距。</summary>
    private void CopyPartsToClipboard()
    {
        DocManager.Inst.PartsClipboard = [.. SelectedParts.Select(p => ClonePartAtOffset(p, 0, 0))];
        RebuildTrackContextActions();
    }

    public void CopySelectedParts()
    {
        if (SelectedParts.Count == 0)
        {
            return;
        }

        CopyPartsToClipboard();
        if (!UseDesktopInput)
            ToastService.Enqueue(string.Format(L.S("Editor.Selection.Copied"), SelectedParts.Count), 1000);
    }

    public void CutSelectedParts()
    {
        if (SelectedParts.Count == 0)
        {
            return;
        }

        CopyPartsToClipboard();

        UPart[] selected = [.. SelectedParts];
        SelectedParts.Clear();

        DocManager.Inst.StartUndoGroup(deferValidate: true);
        try
        {
            foreach (UPart part in selected)
            {
                DocManager.Inst.ExecuteCmd(new RemovePartCommand(DocManager.Inst.Project, part));
            }
        }
        finally { DocManager.Inst.EndUndoGroup(); }

    }

    /// <summary>长按分片粘贴入口清空应用内分片剪贴板，并收起对应入口。</summary>
    private void ClearPartsClipboard()
    {
        DocManager.Inst.PartsClipboard = null;
        RebuildTrackContextActions();
        ToastService.Enqueue(L.S("Editor.Clipboard.Cleared"));
    }

    /// <summary>将最上方轨道对齐选中轨道，最早起点对齐播放头，补轨和粘贴一起撤销。</summary>
    public void PasteParts()
    {
        if (SelectedTrack == null || DocManager.Inst.PartsClipboard is not { Count: > 0 } parts) return;

        UProject project = DocManager.Inst.Project;
        int tickOffset = PlayPosTick - parts.Min(p => p.position);
        int trackOffset = SelectedTrack.TrackNo - parts.Min(p => p.trackNo);
        List<UPart> clones = [.. parts.Select(p => ClonePartAtOffset(p, tickOffset, trackOffset))];
        int lastTrackNo = clones.Max(p => p.trackNo);

        DocManager.Inst.StartUndoGroup(deferValidate: true);
        try
        {
            while (project.tracks.Count <= lastTrackNo) AppendTrack(project);
            foreach (UPart part in clones)
                DocManager.Inst.ExecuteCmd(new AddPartCommand(project, part));
        }
        finally
        {
            DocManager.Inst.EndUndoGroup();
        }

        ReplaceSelectedParts(clones);
    }

    private async Task SplitSelectedParts()
    {
        UProject project = DocManager.Inst.Project;
        int playTick = PlayPosTick;
        List<(UVoicePart source, UVoicePart left, UVoicePart right)> splits = [];
        List<UPart> selection = [.. SelectedParts];
        foreach (UVoicePart part in selection.OfType<UVoicePart>().ToArray())
        {
            if (!project.parts.Contains(part) || part.position >= playTick || part.End <= playTick) continue;
            int tick;
            bool skip = false;
            while (true)
            {
                tick = FindSplitTick(part, playTick);
                if (tick >= part.End)
                {
                    ToastService.Enqueue(string.Format(L.S("Editor.Split.NoValidPosition"), part.name));
                    skip = true;
                    break;
                }
                if (tick == playTick) break;

                int proposedPosition = part.position;
                string message = part.maskedCurves.Any(curve => !curve.IsEmpty)
                    ? string.Format(L.S("Editor.Split.MaskedGridAdjustment"), part.name,
                        playTick - proposedPosition, tick - proposedPosition)
                    : L.S("Editor.Split.NotesInTheWay");
                string? answer = await OptionConfirmPopupService.ShowAsync(
                    L.S("Editor.Action.Split"), message,
                    new OptionConfirmOption[]
                    {
                        new(L.S("Common.Cancel"), "cancel"),
                        new(L.S("Common.Confirm"), "split", isPrimary: true),
                    });
                // 弹窗期间可能切换工程或删除分片，不向失效对象提交命令。
                if (DocManager.Inst.Project != project) return;
                if (answer != "split" || !project.parts.Contains(part)
                    || part.position >= playTick || part.End <= playTick)
                {
                    skip = true;
                    break;
                }
                // 只能使用用户刚确认的切点；分片位置或避让结果变化后重新确认。
                if (part.position == proposedPosition && tick < part.End && FindSplitTick(part, playTick) == tick) break;
            }
            if (skip) continue;

            int relativeTick = tick - part.position;
            UVoicePart left = new()
            {
                name = part.name + "-1",
                comment = part.comment,
                trackNo = part.trackNo,
                position = part.position,
                notes = GetNotes(part.notes, relativeTick, after: false),
                curves = GetCurves(part.curves, relativeTick, after: false),
                maskedCurves = GetMaskedCurves(part.maskedCurves, relativeTick, after: false),
                Duration = relativeTick,
            };
            UVoicePart right = new()
            {
                name = part.name + "-2",
                comment = part.comment,
                trackNo = part.trackNo,
                position = tick,
                notes = GetNotes(part.notes, relativeTick, after: true),
                curves = GetCurves(part.curves, relativeTick, after: true),
                maskedCurves = GetMaskedCurves(part.maskedCurves, relativeTick, after: true),
                Duration = part.End - tick,
            };
            splits.Add((part, left, right));
            selection.Remove(part);
            selection.Add(left);
            selection.Add(right);
        }
        if (splits.Count == 0 || DocManager.Inst.Project != project
            || splits.Any(split => !project.parts.Contains(split.source))) return;

        DocManager.Inst.StartUndoGroup("Editor.Action.Split");
        try
        {
            foreach ((UVoicePart source, UVoicePart left, UVoicePart right) in splits)
            {
                DocManager.Inst.ExecuteCmd(new RemovePartCommand(project, source));
                DocManager.Inst.ExecuteCmd(new AddPartCommand(project, left));
                DocManager.Inst.ExecuteCmd(new AddPartCommand(project, right));
            }
        }
        finally
        {
            DocManager.Inst.EndUndoGroup();
        }
        ReplaceSelectedParts(selection.Where(project.parts.Contains));

        static int FindSplitTick(UVoicePart part, int playTick)
        {
            bool alignMaskedGrid = part.maskedCurves.Any(curve => !curve.IsEmpty);
            int Align(int tick) => alignMaskedGrid
                ? (int)Math.Min(part.duration, Math.Ceiling(tick / (double)UMaskedCurve.interval) * UMaskedCurve.interval)
                : tick;
            int relativeTick = Align(playTick - part.position);
            // 每次避开音符后再次向后对齐，继续扫描可能被对齐位置命中的音符。
            foreach (UNote note in part.notes)
            {
                if (note.position >= relativeTick) break;
                if (note.End > relativeTick) relativeTick = Align(note.End);
            }
            return part.position + relativeTick;
        }

        static SortedSet<UNote> GetNotes(IEnumerable<UNote> notes, int tick, bool after)
        {
            return new SortedSet<UNote>(notes
                .Where(note => after ? note.position >= tick : note.position < tick)
                .Select(note =>
                {
                    UNote clone = note.Clone();
                    if (after) clone.position -= tick;
                    return clone;
                }));
        }

        static List<UMaskedCurve> GetMaskedCurves(IEnumerable<UMaskedCurve> curves, int tick, bool after)
        {
            List<UMaskedCurve> result = [];
            foreach (UMaskedCurve curve in curves)
            {
                UMaskedCurve split = new(curve.abbr);
                foreach (UMaskedRun run in curve.runs)
                {
                    if (run.ys.Length == 0 || (after ? run.End < tick : run.x >= tick)) continue;

                    // 保留跨切点线段的相邻采样点，避免边缘变成无值或改变插值。
                    // 右侧只平移原始坐标；非网格切点不能重新吸附，否则会移动曲线。
                    double index = (tick - (double)run.x) / UMaskedCurve.interval;
                    int first = after ? (int)Math.Clamp(Math.Floor(index), 0, run.ys.Length - 1) : 0;
                    int last = after ? run.ys.Length - 1 : (int)Math.Clamp(Math.Ceiling(index), 0, run.ys.Length - 1);
                    split.runs.Add(new UMaskedRun
                    {
                        x = run.x + first * UMaskedCurve.interval - (after ? tick : 0),
                        ys = run.ys[first..(last + 1)],
                    });
                }
                if (!split.IsEmpty) result.Add(split);
            }
            return result;
        }

        static List<UCurve> GetCurves(IEnumerable<UCurve> curves, int tick, bool after)
        {
            return curves.Select(curve =>
            {
                UCurve clone = curve.Clone();
                IEnumerable<(int x, int y)> points = clone.xs.Zip(clone.ys, (x, y) => (x, y));
                points = after
                    ? points.Where(point => point.x >= tick).Select(point => (point.x - tick, point.y))
                    : points.Where(point => point.x < tick);
                (int x, int y)[] filtered = points.ToArray();
                clone.xs = filtered.Select(point => point.x).ToList();
                clone.ys = filtered.Select(point => point.y).ToList();
                return clone;
            }).ToList();
        }
    }

    public bool CanMergeSelectedParts => !DocManager.Inst.HasOpenUndoGroup && SelectedParts.OfType<UVoicePart>()
        .Where(DocManager.Inst.Project.parts.Contains).GroupBy(part => part.trackNo).Any(parts => parts.Count() > 1);

    /// <summary>合并同轨演唱分片，并保留音符、普通曲线及带掩码曲线。</summary>
    public void MergeSelectedParts()
    {
        if (!CanMergeSelectedParts) return;
        UProject project = DocManager.Inst.Project;
        List<(UVoicePart[] sources, UVoicePart merged)> merges = [];
        foreach (IGrouping<int, UVoicePart> group in SelectedParts.OfType<UVoicePart>().Where(project.parts.Contains).GroupBy(part => part.trackNo))
        {
            UVoicePart[] sources = group.OrderBy(part => part.position).ToArray();
            if (sources.Length < 2 || group.Key < 0 || group.Key >= project.tracks.Count) continue;
            UVoicePart merged = new()
            {
                name = sources[0].name,
                comment = string.Join(Environment.NewLine, sources.Select(part => part.comment).Where(comment => !string.IsNullOrEmpty(comment)).Distinct()),
                trackNo = group.Key,
                position = sources[0].position,
                Duration = sources.Max(part => part.End) - sources[0].position
            };
            foreach (UVoicePart source in sources)
            {
                foreach (UNote note in source.notes)
                {
                    UNote clone = note.Clone();
                    clone.position += source.position - merged.position;
                    merged.notes.Add(clone);
                }
            }
            foreach (string abbreviation in sources.SelectMany(part => part.curves).Select(curve => curve.abbr).Distinct())
            {
                if (!project.tracks[group.Key].TryGetExpDescriptor(project, abbreviation, out UExpressionDescriptor descriptor)) continue;
                SortedDictionary<int, int> points = [];
                foreach (UVoicePart source in sources)
                {
                    int offset = source.position - merged.position;
                    UCurve? curve = source.curves.FirstOrDefault(curve => curve.abbr == abbreviation);
                    int first = curve is { xs.Count: > 0 } ? curve.xs[0] : 0;
                    int last = curve is { xs.Count: > 0 } ? curve.xs[^1] : source.Duration - 1;
                    int start = offset + Math.Min(0, first);
                    int end = offset + Math.Max(source.Duration - 1, last);
                    UCurve previous = new(descriptor) { xs = points.Keys.ToList(), ys = points.Values.ToList() };
                    int before = previous.Sample(start - 1);
                    int after = previous.Sample(end + 1);
                    // 重叠域采用后一个分片；边界覆盖完整曲线，避免插入默认锚点破坏分片外的前后插值。
                    foreach (int tick in points.Keys.Where(tick => tick >= start && tick <= end).ToArray()) points.Remove(tick);
                    points[start - 1] = before;
                    points[start] = curve?.Sample(start - offset) ?? (int)descriptor.defaultValue;
                    points[end] = curve?.Sample(end - offset) ?? (int)descriptor.defaultValue;
                    points[end + 1] = after;
                    if (curve == null) continue;
                    foreach ((int x, int y) in curve.xs.Zip(curve.ys, (x, y) => (x, y)))
                    {
                        points[offset + x] = y;
                    }
                    if (curve.xs.Count > 0)
                    {
                        if (first > 0) points[offset + first - 1] = (int)descriptor.defaultValue;
                        if (last < source.Duration - 1) points[offset + last + 1] = (int)descriptor.defaultValue;
                    }
                }
                merged.curves.Add(new UCurve(descriptor) { xs = points.Keys.ToList(), ys = points.Values.ToList() });
            }
            merged.maskedCurves = MergeMaskedCurves(sources, merged.position);
            merges.Add((sources, merged));
        }
        if (merges.Count == 0) return;
        List<UPart> selection = SelectedParts.ToList();
        DocManager.Inst.StartUndoGroup("Editor.Action.Merge", deferValidate: true);
        try
        {
            foreach ((UVoicePart[] sources, UVoicePart merged) in merges)
            {
                foreach (UVoicePart source in sources)
                {
                    DocManager.Inst.ExecuteCmd(new RemovePartCommand(project, source));
                    selection.Remove(source);
                }
                DocManager.Inst.ExecuteCmd(new AddPartCommand(project, merged));
                selection.Add(merged);
            }
        }
        finally { DocManager.Inst.EndUndoGroup(); }
        ReplaceSelectedParts(selection.Where(project.parts.Contains));
    }

    /// <summary>平移并合并采样段；重叠区域由后一个分片覆盖，保留无值间隙与原始采样相位。</summary>
    private static List<UMaskedCurve> MergeMaskedCurves(IReadOnlyList<UVoicePart> sources, int position)
    {
        List<UMaskedCurve> result = [];
        foreach (string abbreviation in sources.SelectMany(part => part.maskedCurves).Select(curve => curve.abbr).Distinct())
        {
            UMaskedCurve merged = new(abbreviation);
            foreach (UVoicePart source in sources)
            {
                int offset = source.position - position;
                UMaskedRun[] incoming = source.maskedCurves.Where(curve => curve.abbr == abbreviation)
                    .SelectMany(curve => curve.runs).Where(run => run.ys.Length > 0)
                    .Select(run => new UMaskedRun { x = offset + run.x, ys = run.ys.ToArray() }).ToArray();
                int start = incoming.Length == 0 ? offset : Math.Min(offset, incoming.Min(run => run.x));
                int end = incoming.Length == 0 ? offset + source.Duration - 1
                    : Math.Max(offset + source.Duration - 1, incoming.Max(run => run.End));
                List<UMaskedRun> retained = [];
                foreach (UMaskedRun run in merged.runs)
                {
                    if (run.End < start || run.x > end)
                    {
                        retained.Add(run);
                        continue;
                    }
                    // 仅截取现有采样，不调用会重新吸附坐标的 SetValues/Clear。
                    int before = (int)Math.Clamp(Math.Ceiling((start - (double)run.x) / UMaskedCurve.interval), 0, run.ys.Length);
                    if (before > 0)
                    {
                        retained.Add(new UMaskedRun { x = run.x, ys = run.ys[..before] });
                    }
                    int after = (int)Math.Clamp(Math.Floor((end - (double)run.x) / UMaskedCurve.interval) + 1, 0, run.ys.Length);
                    if (after < run.ys.Length)
                    {
                        retained.Add(new UMaskedRun { x = run.x + after * UMaskedCurve.interval, ys = run.ys[after..] });
                    }
                }
                retained.AddRange(incoming);
                merged.runs = retained.OrderBy(run => run.x).ToList();
            }
            if (!merged.IsEmpty) result.Add(merged);
        }
        return result;
    }

    public void SelectAllParts()
    {
        ReplaceSelectedParts(DocManager.Inst.Project.parts);
    }

    private void ReplaceSelectedParts(IEnumerable<UPart> parts)
    {
        // Load 会先清空再逐项添加；合并通知，避免中间选区触发编辑切换和手势取消。
        using (SelectedParts.SuspendNotifications())
        {
            SelectedParts.Load(parts);
        }
    }

    private void AddTimeSignatureMarker()
    {
        ToastService.Enqueue("功能正在开发");
    }

    private void AddTempoMarker()
    {
        ToastService.Enqueue("功能正在开发");
    }

    private void GotoPrevTimeSignature()
    {
        ToastService.Enqueue("功能正在开发");
    }

    private void GotoNextTimeSignature()
    {
        ToastService.Enqueue("功能正在开发");
    }

    private void GotoPrevTempo()
    {
        ToastService.Enqueue("功能正在开发");
    }

    private void GotoNextTempo()
    {
        ToastService.Enqueue("功能正在开发");
    }

    private void DeleteTimeSignatureAtPrevBar()
    {
        ToastService.Enqueue("功能正在开发");
    }

    private void DeleteTempoAtPlayPos()
    {
        ToastService.Enqueue("功能正在开发");
    }

    private bool HasTimeSignatureAtPrevBar()
    {
        UProject project = DocManager.Inst.Project;
        int prevBarPos = GetPrevBarPosition();
        return project.timeSignatures.Any(ts => ts.barPosition == prevBarPos);
    }

    private bool HasTempoAtPlayPos()
    {
        UProject project = DocManager.Inst.Project;
        return project.tempos.Any(t => t.position == PlayPosTick);
    }

    private int GetPrevBarPosition()
    {
        // TODO: 实现正确的 tick→小节位置转换（参考 MusicMath.TickToBarBeat）
        return 0;
    }

    #endregion

    /// <summary>
    /// 当请求返回（返回按钮或返回键）
    /// </summary>
    private async Task OnBackAsync()
    {
        try
        {
            await Navigator.CloseProjectAsync(this);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error while handling back navigation in EditorViewModel");
        }
    }

    /// <summary>工程存在进行中的手动保存或尚未持久化的编辑时提示用户。</summary>
    internal bool RequiresCloseConfirmation => IsSavingProject ||
        (OwnsSaveDocument() && (!DocManager.Inst.ChangesSaved || DocManager.Inst.HasOpenUndoGroup));

    /// <summary>
    /// 确认是否可以退出当前工程。
    /// </summary>
    /// <returns>已保存或用户确认退出时返回 true。</returns>
    public async Task<bool> ConfirmExitAsync()
    {
        if (_manualSaveTask != null && !await _manualSaveTask) return false;
        // 同步格式读取器会继续运行；离开后丢弃结果，返回操作不等待读取。
        if (_loadedProject == null) return true;
        if (!OwnsSaveDocument()) return false;
        if (DocManager.Inst.ChangesSaved)
        {
            return true;
        }

        DocRevision revision = DocManager.Inst.Revision;
        byte actionRegister = await ShowExitEditorConfirmPopupAsync();
        if (!OwnsSaveDocument() || revision != DocManager.Inst.Revision) return false;
        switch ((ExitEditorActionRegister)actionRegister)
        {
            case ExitEditorActionRegister.ExitWithoutSave:
                ProjectSaveCoordinator.Inst.DismissRecovery();
                Preferences.Default.RecoveryPath = string.Empty;
                await PreferencesWriter.Inst.SaveAsync();
                await ServiceHub.FlushFileSystemAsync();
                return OwnsSaveDocument() && revision == DocManager.Inst.Revision;
            case ExitEditorActionRegister.SaveAndExit:
                return await Save() && OwnsSaveDocument() && DocManager.Inst.ChangesSaved;
            case ExitEditorActionRegister.Cancel:
            default:
                return false;
        }
    }

    public override void OnBackRequested()
    {
        _ = OnBackAsync();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        IsLoadingProject = false;
        ProgressValue = 0;
        ProgressMessage = string.Empty;
        PlaybackManager.Inst.StopPlayback(); // 停止回放
        IsPhonemizing = false;
        PhonemizationMessage = string.Empty;
        PlaybackTimer.Stop(); // 停止定时器
        _autoSaveTimer?.Stop(); // 停止自动保存定时器
        _loadedProject = null;
        _preparedProject = null;
        _panMotion.Dispose();
        DocManager.Inst.RemoveSubscriber(this); // 取消订阅事件

        // 取消订阅歌词与音素别名编辑弹窗请求
        if (_onRequestEditLyric != null)
        {
            PianoRollViewModel.RequestEditLyric -= _onRequestEditLyric;
        }
        if (_onRequestEditPhoneme != null)
        {
            PianoRollViewModel.RequestEditPhoneme -= _onRequestEditPhoneme;
        }

        _disposables.Dispose(); // 释放绑定订阅
        PianoRollViewModel.Dispose(); // 释放子 ViewModel
        BackCommand.Dispose(); // 释放命令
        PlayPauseCommand.Dispose(); // 释放播放暂停命令
        StopCommand.Dispose(); // 释放停止命令
        GC.SuppressFinalize(this); // 告知 GC 无需调用终结器
    }
}
