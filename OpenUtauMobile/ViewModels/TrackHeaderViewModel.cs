using System;
using System.Diagnostics;
using System.Linq;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using OpenUtau.Api;
using OpenUtau.Core;
using OpenUtau.Core.ExpressionGraph;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using OpenUtauMobile.Services;
using OpenUtauMobile.Services.Dialogs;
using OpenUtauMobile.Services.Tracks;
using OpenUtauMobile.Themes.OpenUtauMobile.Runtime;
using OpenUtauMobile.Themes.OpenUtauMobile.Runtime.Generation;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;
using Serilog;

namespace OpenUtauMobile.ViewModels;

/// <summary>
/// 单条轨道头的 ViewModel，对应一个 UTrack。
/// 由 TrackHeaderCanvas.Add() 创建，TrackHeaderCanvas.Remove() 释放。
/// </summary>
public class TrackHeaderViewModel : ViewModelBase, IDisposable
{
    private readonly UTrack _track;
    private readonly CompositeDisposable _disposable = [];
    private bool _isRefreshing;
    private byte[]? _avatarData;
    private bool _avatarInitialized;
    private CancellationTokenSource? _avatarLoading;
    private bool _disposed;

    [Reactive] public string TrackName { get; set; } = string.Empty;
    [Reactive] public bool Muted { get; set; }
    [Reactive] public bool Mute { get; set; }
    [Reactive] public bool Solo { get; set; }
    [Reactive] public double Volume { get; set; }
    [Reactive] public double Pan { get; set; }
    [Reactive] public IBrush TrackColorBrush { get; set; } = Brushes.Transparent;
    [Reactive] public string SingerName { get; set; } = string.Empty;
    [Reactive] public string SingerAvatarName { get; set; } = string.Empty;
    [Reactive] public USingerType SingerType { get; set; } = USingerType.Classic;
    [Reactive] public bool HasSinger { get; set; }
    [Reactive] public bool HasSingerAvatar { get; set; }
    [Reactive] public Bitmap? SingerIcon { get; set; }

    /// <summary>
    /// 音素器缩写，用于 UI 显示
    /// </summary>
    [Reactive]
    public string PhonemizerTag { get; set; } = string.Empty;

    [Reactive] public string RendererName { get; set; } = string.Empty;
    [Reactive] public bool IsExpanded { get; set; }

    public ReactiveCommand<Unit, Unit> MuteCommand { get; }
    public ReactiveCommand<Unit, Unit> SoloCommand { get; }
    public ReactiveCommand<Unit, Unit> SelectSingerCommand { get; }
    public ReactiveCommand<Control?, Unit> SelectPhonemizerCommand { get; }
    public ReactiveCommand<Unit, Unit> SelectRendererCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowSettingsCommand { get; }
    public ReactiveCommand<Unit, Unit> RemoveTrackCommand { get; }
    public ReactiveCommand<Unit, Unit> MoveUpCommand { get; }
    public ReactiveCommand<Unit, Unit> MoveDownCommand { get; }
    public ReactiveCommand<Unit, Unit> RenameCommand { get; }
    public ReactiveCommand<Unit, Unit> ChangeColorCommand { get; }

    public TrackHeaderViewModel(UTrack track)
    {
        _track = track;
        Refresh();
        // 订阅 Volume 属性变化
        this.WhenAnyValue(vm => vm.Volume)
            .Skip(1) // 跳过初始值
            .Subscribe(volume =>
            {
                if (_isRefreshing)
                    return;
                if (double.IsFinite(volume)) CommitMixParameter(new ChangeMixVolumeCommand(DocManager.Inst.Project, _track, volume));
            }).DisposeWith(_disposable);

        // 订阅 Pan 属性变化
        this.WhenAnyValue(vm => vm.Pan)
            .Skip(1) // 跳过初始值
            .Subscribe(pan =>
            {
                if (_isRefreshing)
                    return;
                if (double.IsFinite(pan)) CommitMixParameter(new ChangeMixPanCommand(DocManager.Inst.Project, _track, pan));
            }).DisposeWith(_disposable);
        // 静音切换
        MuteCommand = ReactiveCommand.Create(ToggleMute).DisposeWith(_disposable);

        SoloCommand = ReactiveCommand.Create(ToggleSolo).DisposeWith(_disposable);
        // 选择歌手命令
        SelectSingerCommand = ReactiveCommand.CreateFromTask(SelectSinger).DisposeWith(_disposable);
        // 选择音素器命令
        SelectPhonemizerCommand = ReactiveCommand.CreateFromTask<Control?>(SelectPhonemizer).DisposeWith(_disposable);
        // 选择渲染器命令
        SelectRendererCommand = ReactiveCommand.CreateFromTask(SelectRenderer).DisposeWith(_disposable);
        ShowSettingsCommand = ReactiveCommand.CreateFromTask(() => TrackHeaderService.Inst.ShowTrackSettingsAsync(_track)).DisposeWith(_disposable);
        // 删除命令
        RemoveTrackCommand = ReactiveCommand.Create(RemoveTrack).DisposeWith(_disposable);
        // 上移命令
        MoveUpCommand = ReactiveCommand.Create(MoveUp).DisposeWith(_disposable);
        // 下移命令
        MoveDownCommand = ReactiveCommand.Create(MoveDown).DisposeWith(_disposable);
        // 重命名命令
        RenameCommand = ReactiveCommand.CreateFromTask(Rename).DisposeWith(_disposable);
        // 更改轨道颜色命令
        ChangeColorCommand = ReactiveCommand.CreateFromTask(ChangeColor).DisposeWith(_disposable);
    }

    private async Task SelectSinger()
    {
        if (DocManager.Inst.HasOpenUndoGroup) return;
        UProject project = DocManager.Inst.Project;
        TrackPreparationOwner pickerOwner = new(project, _track);
        USinger? originalSinger = _track.Singer;
        URenderSettings originalSettings = _track.RendererSettings.Clone();
        string? originalGraph = _track.ExpressionGraph;
        SingerPickerResult? result = await TrackHeaderService.Inst.PickSingerAsync(originalSinger);
        if (result == null || _disposed || !pickerOwner.IsCurrent
            || !ReferenceEquals(project, DocManager.Inst.Project) || !project.tracks.Contains(_track)
            || !ReferenceEquals(originalSinger, _track.Singer) || originalGraph != _track.ExpressionGraph
            || originalSettings.renderer != _track.RendererSettings.renderer
            || originalSettings.resampler != _track.RendererSettings.resampler
            || originalSettings.wavtool != _track.RendererSettings.wavtool || DocManager.Inst.HasOpenUndoGroup) return;
        if (result.Singer is { } singer)
        {
            await SetSingerAsync(singer);
        }
        else
        {
            TrackHeaderService.ClearSinger(project, _track);
            Refresh();
        }
    }

    /// <summary>切换歌手，并在同一撤销事务中校验轨道的表情图。</summary>
    public async Task SetSingerAsync(USinger singer)
    {
        UProject project = DocManager.Inst.Project;
        if (_disposed || !project.tracks.Contains(_track) || DocManager.Inst.HasOpenUndoGroup || ReferenceEquals(_track.Singer, singer)) return;
        TrackPreparationOwner owner = new(project, _track);
        bool applied = false;
        try
        {
            await TrackPreparationService.Inst.RunAsync(async loading =>
            {
                Phonemizer? phonemizer = await TrackPreparationService.PrepareSingerAsync(singer, loading);
                string[] supported = await Task.Run(() => ExternalSingerPluginService.GetSupportedRenderers(singer));
                string renderer = supported.Contains(_track.RendererSettings.renderer)
                    ? _track.RendererSettings.renderer : await Task.Run(() => ExternalSingerPluginService.GetDefaultRenderer(singer));
                // 渲染器首次构造也可能加载资源，在提交前预热缓存。
                await Task.Run(() => OpenUtau.Core.Render.Renderers.GetOrCreate(renderer));
                if (_disposed || !owner.IsCurrent || !TrackPreparationOwner.IsAvailable(singer)) return;
                loading.SetIndeterminate(OpenUtauMobile.Helpers.L.S("TrackPreparation.Applying"));
                ApplySinger(project, singer, phonemizer, renderer);
                applied = true;
            });
        }
        catch (Exception error)
        {
            Log.Error(error, "Failed to prepare track singer");
            ErrorDialogService.Show(new ErrorDialogViewModel(new ErrorMessageNotification(error)));
        }
        if (!applied || !owner.IsSessionCurrent || !project.tracks.Contains(_track) || !ReferenceEquals(_track.Singer, singer)) return;
        // 保存最近使用的歌手；切换事务已经完成。
        if (!string.IsNullOrEmpty(singer.Id) && singer.Found)
        {
            Preferences.Default.RecentSingers.Remove(singer.Id);
            Preferences.Default.RecentSingers.Insert(0, singer.Id);
            if (Preferences.Default.RecentSingers.Count > 16)
                Preferences.Default.RecentSingers.RemoveRange(16, Preferences.Default.RecentSingers.Count - 16);
        }
        Preferences.Save();
        Refresh();
        try { await VoiceColorMappingService.ValidateAsync(project, _track, true); }
        catch (Exception error) { Log.Error(error, "Failed to remap track voice colors"); }
    }

    /// <summary>统一歌手、音素器、渲染设置和表情图的切换事务。</summary>
    private void ApplySinger(UProject project, USinger singer, Phonemizer? phonemizer, string renderer)
    {
        Stopwatch commit = Stopwatch.StartNew();
        DocManager.Inst.StartUndoGroup("切换歌手");
        try
        {
            Log.Information("正在为轨道 {TrackName} 选择歌手 {SingerName}", TrackName, singer.Name);
            // 执行切换歌手命令
            DocManager.Inst.ExecuteCmd(new TrackChangeSingerCommand(DocManager.Inst.Project, _track, singer));
            // 切音素器
            if (phonemizer != null)
                DocManager.Inst.ExecuteCmd(new TrackChangePhonemizerCommand(project, _track, phonemizer));

            // 切渲染器
            if (!singer.Found) // 默认渲染器
            {
                URenderSettings settings = new();
                DocManager.Inst.ExecuteCmd(new TrackChangeRenderSettingCommand(DocManager.Inst.Project, _track, settings));
            }
            else if (renderer != _track.RendererSettings.renderer)
            {
                URenderSettings settings = new()
                {
                    renderer = renderer,
                };
                DocManager.Inst.ExecuteCmd(new TrackChangeRenderSettingCommand(DocManager.Inst.Project, _track, settings));
            }

            TrackExpressionGraphSelection.Revalidate(project, _track);
        }
        catch
        {
            DocManager.Inst.RollBackUndoGroup();
            throw;
        }
        finally
        {
            try { if (DocManager.Inst.HasOpenUndoGroup) DocManager.Inst.EndUndoGroup(); }
            finally { Log.Information("轨道提交 Singer：{Milliseconds:F2} ms", commit.Elapsed.TotalMilliseconds); }
        }
    }

    private async Task SelectPhonemizer(Control? anchor)
    {
        if (DocManager.Inst.HasOpenUndoGroup) return;
        TrackPreparationOwner owner = new(DocManager.Inst.Project, _track);
        Phonemizer? phonemizer = await TrackHeaderService.Inst.PickPhonemizerAsync(_track.Phonemizer?.Id, anchor);
        if (!_disposed && owner.IsCurrent && phonemizer != null) SetPhonemizer(phonemizer);
    }

    public void SetPhonemizer(Phonemizer phonemizer)
    {
        if (!DocManager.Inst.Project.tracks.Contains(_track) || DocManager.Inst.HasOpenUndoGroup || _track.Phonemizer?.Id == phonemizer.Id) return;
        Log.Information("正在为轨道 {TrackName} 选择音素器 {PhonemizerName}", TrackName, phonemizer.Name);

        DocManager.Inst.StartUndoGroup("切换音素器");
        DocManager.Inst.ExecuteCmd(new TrackChangePhonemizerCommand(DocManager.Inst.Project, _track, phonemizer));
        DocManager.Inst.EndUndoGroup();
        string? name = phonemizer.Id;
        if (string.IsNullOrEmpty(name))
        {
            return;
        }

        if (!string.IsNullOrEmpty(_track.Singer?.Id) && phonemizer != null)
        {
            Preferences.Default.SingerPhonemizers[_track.Singer.Id] = name;
        }

        Preferences.Default.RecentPhonemizers.Remove(name);
        Preferences.Default.RecentPhonemizers.Insert(0, name);
        while (Preferences.Default.RecentPhonemizers.Count > 10)
        {
            Preferences.Default.RecentPhonemizers.RemoveRange(10, Preferences.Default.RecentPhonemizers.Count - 10);
        }

        Preferences.Save();
        Refresh();
    }

    private async Task SelectRenderer()
    {
        UProject project = DocManager.Inst.Project;
        USinger? singer = _track.Singer;
        URenderSettings original = _track.RendererSettings.Clone();
        string? originalGraph = _track.ExpressionGraph;
        RendererSettingsSelection? selection = await TrackHeaderService.Inst.PickRendererAsync(project, _track);
        // 弹窗关闭后的异步间隙也可能切换工程、歌手或设置，提交前再次检查。
        if (selection == null || !ReferenceEquals(project, DocManager.Inst.Project) || !project.tracks.Contains(_track)
            || !ReferenceEquals(singer, _track.Singer) || _track.Singer is not { Found: true }
            || original.renderer != _track.RendererSettings.renderer
            || original.resampler != _track.RendererSettings.resampler || original.wavtool != _track.RendererSettings.wavtool
            || originalGraph != _track.ExpressionGraph
            || !RendererGraphOption.CanKeep(project, selection.Settings.renderer, selection.ExpressionGraph))
        {
            return;
        }

        TrackExpressionGraphSelection.ApplyRenderer(project, _track, selection);
        Refresh();
    }


    /// <summary>切换渲染器，并保留兼容的表情图引用。</summary>
    public void SetRenderer(string renderer)
    {
        if (!DocManager.Inst.Project.tracks.Contains(_track) || DocManager.Inst.HasOpenUndoGroup || _track.Singer is not { Found: true } singer ||
            !OpenUtauMobile.Services.ExternalSingerPluginService.GetSupportedRenderers(singer).Contains(renderer) || _track.RendererSettings.renderer == renderer) return;
        URenderSettings settings = _track.RendererSettings.Clone();
        settings.renderer = renderer;
        DocManager.Inst.StartUndoGroup();
        try
        {
            DocManager.Inst.ExecuteCmd(new TrackChangeRenderSettingCommand(DocManager.Inst.Project, _track, settings));
            TrackExpressionGraphSelection.Revalidate(DocManager.Inst.Project, _track);
        }
        finally
        {
            DocManager.Inst.EndUndoGroup();
        }
        Refresh();
    }

    private void ToggleMute()
    {
        CommitMixParameter(new ChangeMixMuteCommand(DocManager.Inst.Project, _track, !_track.Mute));
    }

    private void ToggleSolo()
    {
        CommitMixParameter(new ChangeMixSoloCommand(DocManager.Inst.Project, _track, !_track.Solo));
    }

    /// <summary>
    /// 计算后端模型静音状态，同步数据
    /// </summary>
    private void CommitMixParameter(MixCommand command)
    {
        UProject project = DocManager.Inst.Project;
        if (!project.tracks.Contains(_track) || !command.HasChanges) return;
        bool ownGroup = !DocManager.Inst.HasOpenUndoGroup;
        if (ownGroup) DocManager.Inst.StartUndoGroup("调整混音参数");
        try { DocManager.Inst.ExecuteCmd(command); }
        finally { if (ownGroup) DocManager.Inst.EndUndoGroup(); }
        RefreshMix();
    }

    private void RemoveTrack()
    {
        DocManager.Inst.StartUndoGroup("删除轨道");
        DocManager.Inst.ExecuteCmd(new RemoveTrackCommand(DocManager.Inst.Project, _track));
        DocManager.Inst.EndUndoGroup();
    }

    private void MoveUp()
    {
        if (_track == DocManager.Inst.Project.tracks.First())
        {
            return;
        }

        DocManager.Inst.StartUndoGroup("上移轨道");
        DocManager.Inst.ExecuteCmd(new MoveTrackCommand(DocManager.Inst.Project, _track, true));
        DocManager.Inst.EndUndoGroup();
    }

    private void MoveDown()
    {
        if (_track == DocManager.Inst.Project.tracks.Last())
        {
            return;
        }

        DocManager.Inst.StartUndoGroup("下移轨道");
        DocManager.Inst.ExecuteCmd(new MoveTrackCommand(DocManager.Inst.Project, _track, false));
        DocManager.Inst.EndUndoGroup();
    }

    private async Task Rename()
    {
        string? trackName = await TrackHeaderService.Inst.PickTrackNameAsync(_track.TrackName);
        SetTrackName(trackName);
    }

    public void SetTrackName(string? trackName)
    {
        if (string.IsNullOrWhiteSpace(trackName) || !DocManager.Inst.Project.tracks.Contains(_track)) return;
        trackName = trackName.Trim();
        if (string.Equals(trackName, _track.TrackName, StringComparison.Ordinal))
        {
            return;
        }

        DocManager.Inst.StartUndoGroup("重命名轨道");
        DocManager.Inst.ExecuteCmd(new RenameTrackCommand(DocManager.Inst.Project, _track, trackName));
        DocManager.Inst.EndUndoGroup();
        Refresh();
    }

    private async Task ChangeColor()
    {
        string? colorName = await TrackHeaderService.Inst.PickTrackColorAsync(_track.TrackColor);
        if (string.IsNullOrEmpty(colorName) || string.Equals(colorName, _track.TrackColor, StringComparison.Ordinal))
        {
            return;
        }

        DocManager.Inst.StartUndoGroup("改变轨道颜色");
        DocManager.Inst.ExecuteCmd(new ChangeTrackColorCommand(DocManager.Inst.Project, _track, colorName));
        DocManager.Inst.EndUndoGroup();
        Refresh();
    }

    /// <summary>只在头像数据变化时请求后台解码，避免刷新轨道头时阻塞 UI。</summary>
    private void RefreshAvatar()
    {
        if (_disposed) return;
        byte[]? avatarData = _track.Singer?.AvatarData;
        if (_avatarInitialized && ReferenceEquals(_avatarData, avatarData)) return;
        _avatarInitialized = true;
        _avatarData = avatarData;
        _avatarLoading?.Cancel();
        _avatarLoading = null;
        Bitmap? previous = SingerIcon;
        SingerIcon = null;
        previous?.Dispose();
        HasSingerAvatar = false;
        if (avatarData is { Length: > 0 }) _ = LoadAvatarAsync(avatarData);
    }

    /// <summary>过时或已释放轨道头的解码结果不再进入绑定，并立即释放。</summary>
    private async Task LoadAvatarAsync(byte[] avatarData)
    {
        using CancellationTokenSource loading = new();
        _avatarLoading = loading;
        try
        {
            Bitmap bitmap = await BitmapLoader.DecodeAsync(avatarData, loading.Token);
            if (_disposed || loading.IsCancellationRequested || !ReferenceEquals(_avatarLoading, loading))
            {
                bitmap.Dispose();
                return;
            }
            SingerIcon = bitmap;
            HasSingerAvatar = true;
        }
        catch (OperationCanceledException) when (loading.IsCancellationRequested) { }
        catch (Exception e)
        {
            Log.Error(e, "Failed to decode avatar.");
        }
        finally
        {
            if (ReferenceEquals(_avatarLoading, loading)) _avatarLoading = null;
        }
    }

    /// <summary>
    /// 从 UTrack 重新同步所有属性到 ViewModel（响应 DocManager 命令后调用）。
    /// </summary>
    public void Refresh()
    {
        _isRefreshing = true;
        try
        {
            TrackName = _track.TrackName;
            RefreshMixFields();

            USinger? singer = _track.Singer;
            SingerName = singer?.Name ?? string.Empty; // 为什么 Core 项目里面乱写null啊啊啊啊！！！~~~
            SingerAvatarName = singer?.LocalizedName ?? string.Empty;
            SingerType = singer?.SingerType ?? USingerType.Classic;
            HasSinger = singer != null;
            PhonemizerTag = _track.Phonemizer?.Tag ?? string.Empty;
            RefreshRendererName();
            RefreshAvatar();
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    /// <summary>显示实际启用的正弦后备渲染器，保留正常渲染器的已配置名称。</summary>
    internal void RefreshRendererName() => RendererName = _track.RendererSettings.Renderer is SineRenderer sine
        ? sine.ToString() : _track.RendererSettings.renderer ?? string.Empty;

    public void Dispose()
    {
        _disposed = true;
        _avatarLoading?.Cancel();
        _avatarLoading = null;
        _disposable.Dispose();
        Bitmap? previous = SingerIcon;
        SingerIcon = null;
        previous?.Dispose();
        _avatarData = null;
        GC.SuppressFinalize(this);
    }

    /// <summary>混音连续更新只刷新轻量字段，避免反复解码歌手头像。</summary>
    public void RefreshMix()
    {
        _isRefreshing = true;
        try { RefreshMixFields(); }
        finally { _isRefreshing = false; }
    }

    private void RefreshMixFields()
    {
        Muted = _track.Muted;
        Mute = _track.Mute;
        Solo = _track.Solo;
        Volume = _track.Volume;
        Pan = _track.Pan;
        TrackColorBrush = _track.Muted ? Brushes.Gray : TrackPalette.GetTrackColor(_track.TrackColor).AccentColor;
    }
}
