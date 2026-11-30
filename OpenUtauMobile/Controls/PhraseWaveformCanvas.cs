using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using OpenUtau.Core;
using OpenUtau.Core.Pipeline;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using OpenUtauMobile.ViewModels;

namespace OpenUtauMobile.Controls;

/// <summary>绘制钢琴卷帘中与当前渲染结果对应的歌声波形。</summary>
public sealed partial class PhraseWaveformCanvas : Control, ICmdSubscriber
{
    private const double BaselineOffset = 48; // 波形基线相对音高区域的向下偏移量，单位像素。
    private const double AmplitudeScale = 30; // 波形振幅1.0f高度，单位像素。
    private const int FadeTicks = 120; // 波形淡入淡出区间，单位tick。
    private const int SampleRate = 44100;
    private const int TileColumns = 256;
    private const int ColdTileLimit = 96;
    private const double BuildBudgetMs = 4;

    public static readonly StyledProperty<ISolidColorBrush?> BaseBrushProperty =
        AvaloniaProperty.Register<PhraseWaveformCanvas, ISolidColorBrush?>(nameof(BaseBrush));

    public ISolidColorBrush? BaseBrush
    {
        get => GetValue(BaseBrushProperty);
        set => SetValue(BaseBrushProperty, value);
    }

    private readonly List<PhraseRange> _ranges = [];
    private readonly Dictionary<int, PhraseCache> _phrases = [];
    private readonly Dictionary<TileKey, WaveTile> _tiles = [];
    private readonly List<TileKey> _discard = [];
    private IDisposable? _renderSubscription;
    private PianoRollViewModel? _viewModel;
    private UVoicePart? _part;
    private PhraseSource? _source;
    private PhraseSource? _blockedSource;
    private RenderProjection? _projection;
    private bool _ready;
    private bool _drewWaveform;
    private bool _frameQueued;
    private int _frame;
    private int _coldTiles;
    private int _phraseCount;
    private double _columnsPerTick;
    private Color _fillColor;
    private IBrush? _fillBrush;

    static PhraseWaveformCanvas() => AffectsRender<PhraseWaveformCanvas>(BaseBrushProperty);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        DocManager.Inst.AddSubscriber(this);
        _renderSubscription = RenderView.Inst.Observe(OnRenderProjection);
        SetViewModel(DataContext as PianoRollViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        SetViewModel(null);
        _renderSubscription?.Dispose();
        _renderSubscription = null;
        DocManager.Inst.RemoveSubscriber(this);
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_renderSubscription != null) SetViewModel(DataContext as PianoRollViewModel);
    }

    private void SetViewModel(PianoRollViewModel? viewModel)
    {
        if (ReferenceEquals(_viewModel, viewModel)) return;
        if (_viewModel != null) _viewModel.PropertyChanged -= OnViewportChanged;
        _viewModel = viewModel;
        if (_viewModel != null) _viewModel.PropertyChanged += OnViewportChanged;
        SetPart(_viewModel?.EditingVoicePart);
    }

    private void SetPart(UVoicePart? part)
    {
        if (ReferenceEquals(_part, part)) return;
        _part = part;
        _source = null;
        _blockedSource = null;
        _projection = null;
        _ready = false;
        _ranges.Clear();
        _phrases.Clear();
        ClearTiles();
        _columnsPerTick = 0;
        if (part != null) OnRenderProjection(RenderView.Inst.Current(part));
        InvalidateVisual();
    }

    private void OnViewportChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(PianoRollViewModel.EditingVoicePart):
                SetPart(_viewModel!.EditingVoicePart);
                break;
            case nameof(PianoRollViewModel.TickWidth):
            case nameof(PianoRollViewModel.TickOffset):
            case nameof(PianoRollViewModel.KeyHeight):
            case nameof(PianoRollViewModel.KeyOffset):
            case nameof(PianoRollViewModel.IsHorizontalZooming):
                InvalidateVisual();
                break;
        }
    }

    /// <summary>编辑影响当前渲染输入时，立即隐藏仍对应旧快照的波形。</summary>
    public void OnNext(UCommand cmd, bool isUndo)
    {
        if (_part is not { } part) return;
        if (cmd is LoadProjectNotification)
        {
            SetPart(null);
            return;
        }
        if (cmd is UNotification && cmd is not PhonemizedNotification) return;
        ImpactSet impact = cmd.Impact;
        bool affectsPart = cmd switch
        {
            PhonemizedNotification phonemized => ReferenceEquals(phonemized.part, part),
            PartCommand partCommand => ReferenceEquals(partCommand.part, part) &&
                partCommand is not (RenamePartCommand or PartFadeInCommand or PartFadeOutCommand),
            TrackCommand trackCommand => trackCommand.track.TrackNo == part.trackNo &&
                trackCommand is not (RenameTrackCommand or ChangeTrackColorCommand),
            _ => impact.Kind switch
            {
                ImpactKind.Part or ImpactKind.Curves => ReferenceEquals(impact.Part, part),
                ImpactKind.Track => impact.Track.TrackNo == part.trackNo,
                ImpactKind.Project => cmd is not KeyCommand,
                _ => false,
            },
        };
        if (!affectsPart) return;

        _blockedSource = _source;
        if (cmd is not PhonemizedNotification && DocManager.Inst.HasOpenUndoGroup &&
            DocumentSnapshotStore.Inst.TryGetPart(part.Id, out PartSnapshot snapshot))
        {
            _blockedSource = snapshot.Source;
        }
        _ready = false;
        if (_drewWaveform) InvalidateVisual();
    }

    /// <summary>只配对来自同一构建快照的独占音符范围与渲染乐句。</summary>
    private void OnRenderProjection(RenderProjection projection)
    {
        if (_part is not { } part || !ReferenceEquals(projection.Part, part)) return;
        if (!DocumentSnapshotStore.Inst.TryGetPart(part.Id, out PartSnapshot snapshot) ||
            snapshot.Source is not { } source || ReferenceEquals(source, _blockedSource) ||
            !part.PhonemesUpToDate || part.renderPhrases.Count == 0 ||
            projection.Phrases.Count != part.renderPhrases.Count ||
            !ReferenceEquals(part.renderPhrases[0].timeAxis, source.Axis))
        {
            if (part.renderPhrases.Count == 0)
            {
                foreach (PhraseCache cache in _phrases.Values) cache.Pcm = null;
                ClearTiles();
            }
            if (_ready || _drewWaveform) InvalidateVisual();
            _ready = false;
            return;
        }

        bool changed = !_ready;
        if (!ReferenceEquals(_source, source))
        {
            SetRanges(source, part.renderPhrases);
            changed = true;
        }
        PianoRollViewModel vm = _viewModel!;
        double left = vm.TickOffset - part.position;
        double right = left + Bounds.Width / vm.TickWidth;
        _ready = true;
        _blockedSource = null;
        foreach (PhraseCache cache in _phrases.Values)
        {
            if (RefreshPcm(part, cache) && cache.Range.Start < right && cache.Range.End > left)
                changed = true;
        }
        if (_staleTiles) TrimTiles();
        if (!changed)
        {
            for (int i = FirstVisibleRange(left); i < _ranges.Count && _ranges[i].Start < right; i++)
            {
                PhraseRange range = _ranges[i];
                if (range.End > left && projection.Phrases[range.Index].Rendered != _projection!.Phrases[range.Index].Rendered)
                {
                    changed = true;
                    break;
                }
            }
        }
        _projection = projection;
        if (changed) InvalidateVisual();
    }

    private void SetRanges(PhraseSource source, List<RenderPhrase> phrases)
    {
        _source = source;
        _ranges.Clear();
        for (int i = 0; i < phrases.Count; i++)
        {
            (int start, int end) = source.PhraseGroups[i];
            int first = source.Phonemes[start].NoteIndex;
            int last = source.Phonemes[end - 1].NoteIndex;
            // 延音音符沿用乐句构建时的谱面归属，即使没有独立音素也参与布局。
            for (int next = source.Notes[last].Next; next >= 0 && source.Notes[next].Extends >= 0; next = source.Notes[last].Next)
                last = next;
            PhraseRange range = new(i, first, last, source.Notes[first].Position - FadeTicks,
                source.Notes[last].End + FadeTicks, phrases[i]);
            _ranges.Add(range);
            if (_phrases.TryGetValue(i, out PhraseCache? cache))
            {
                cache.Range = range;
                cache.LayoutSource = null;
            }
        }
        _ranges.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        int maxEnd = int.MinValue;
        for (int i = 0; i < _ranges.Count; i++)
        {
            maxEnd = Math.Max(maxEnd, _ranges[i].End);
            _ranges[i] = _ranges[i] with { MaxEnd = maxEnd };
        }
        // 结构变动后，淘汰已删除乐句的包络和布局。
        foreach (TileKey key in _tiles.Keys)
            if (key.Phrase >= phrases.Count) _discard.Add(key);
        DiscardTiles();
        for (int i = phrases.Count; i < _phraseCount; i++)
            _phrases.Remove(i);
        _phraseCount = phrases.Count;
    }

    private int FirstVisibleRange(double left)
    {
        int start = 0;
        int end = _ranges.Count;
        while (start < end)
        {
            int mid = (start + end) / 2;
            if (_ranges[mid].MaxEnd <= left) start = mid + 1;
            else end = mid;
        }
        return start;
    }

    /// <summary>按采样实例、实际放置及时间轴失效已有波形块。</summary>
    private bool RefreshPcm(UVoicePart part, PhraseCache cache)
    {
        RenderPhrase phrase = cache.Range.Phrase;
        PlaybackManager.Inst.MixPlanner.TryGetPhrasePcm(part, phrase.hash, out (double posMs, double durMs, int channels, Frozen<float> pcm) placement);
        Frozen<float>? pcm = placement.pcm is { Length: > 0 } ready ? ready : null;
        double startMs = phrase.Layout.StartMs;
        long timing = DocManager.Inst.Project.timeAxis.Timestamp;
        if (ReferenceEquals(pcm, cache.Pcm) && (pcm == null ||
            (startMs == cache.StartMs && cache.PartPosition == part.position && cache.Timing == timing))) return false;

        cache.Pcm = pcm;
        cache.StartMs = startMs;
        cache.PartPosition = part.position;
        cache.Timing = timing;
        if (pcm != null)
        {
            TimeAxis axis = phrase.timeAxis;
            cache.PcmStartTick = axis.MsPosToNonExactTickPos(startMs) - part.position;
            cache.PcmEndTick = axis.MsPosToNonExactTickPos(startMs + pcm.Length * (1000.0 / SampleRate)) - part.position;
        }
        cache.AudioVersion++;
        _staleTiles = true;
        return true;
    }

    /// <summary>在可见区内提交缓存路径，冷缓存生成按帧限时。</summary>
    public override void Render(DrawingContext context)
    {
        base.Render(context);
        _drewWaveform = false;
        if (!_ready || _part is not { } part || _viewModel is not { } vm || BaseBrush is not { } brush) return;
        if (!vm.IsHorizontalZooming)
        {
            double density = vm.TickWidth * (TopLevel.GetTopLevel(this)?.RenderScaling ?? 1);
            if (_columnsPerTick != density)
            {
                ClearTiles();
                _columnsPerTick = density;
            }
        }
        if (_columnsPerTick == 0) return;

        Color color = brush.Color;
        Color fillColor = Color.FromArgb((byte)(color.A * 0.55), color.R, color.G, color.B);
        if (_fillBrush == null || fillColor != _fillColor)
        {
            _fillColor = fillColor;
            _fillBrush = new SolidColorBrush(fillColor);
        }

        _frame++;
        double left = vm.TickOffset - part.position;
        double right = left + Bounds.Width / vm.TickWidth;
        long startBuild = 0;
        bool deferred = false;
        for (int i = FirstVisibleRange(left); i < _ranges.Count && _ranges[i].Start < right; i++)
        {
            PhraseRange range = _ranges[i];
            PhraseView view = _projection!.Phrases[range.Index];
            if (range.End <= left || !view.Rendered || view.Hash != range.Phrase.hash) continue;
            if (!_phrases.TryGetValue(range.Index, out PhraseCache? cache))
            {
                if (vm.IsHorizontalZooming || !HasBuildBudget(ref startBuild, ref deferred)) continue;
                cache = new PhraseCache { Range = range };
                RefreshPcm(part, cache);
                if (cache.Pcm == null) continue;
                _phrases.Add(range.Index, cache);
            }
            if (cache.Pcm == null) continue;
            if (!ReferenceEquals(cache.LayoutSource, _source))
            {
                if (vm.IsHorizontalZooming || !HasBuildBudget(ref startBuild, ref deferred)) continue;
                UpdateLayout(cache, range, _source!);
            }
            DrawPhrase(context, vm, range.Index, cache, left, right, ref startBuild, ref deferred);
        }
        TrimTiles();
        if (deferred && !_frameQueued)
        {
            _frameQueued = true;
            Dispatcher.UIThread.Post(ContinueBuilding, DispatcherPriority.Background);
        }
    }

    private void ContinueBuilding()
    {
        _frameQueued = false;
        if (_ready) InvalidateVisual();
    }

    private static bool HasBuildBudget(ref long start, ref bool deferred)
    {
        if (start == 0) start = Stopwatch.GetTimestamp();
        if (Stopwatch.GetElapsedTime(start).TotalMilliseconds < BuildBudgetMs) return true;
        deferred = true;
        return false;
    }

    private readonly record struct PhraseRange(int Index, int First, int Last, int Start, int End, RenderPhrase Phrase,
        int MaxEnd = 0);

    private sealed class PhraseCache
    {
        public PhraseRange Range;
        public Frozen<float>? Pcm;
        public double StartMs;
        public double PcmStartTick;
        public double PcmEndTick;
        public int PartPosition;
        public long Timing;
        public int AudioVersion;
        public PhraseSource? LayoutSource;
        public int LayoutVersion;
        public List<NoteShape> Notes = [];
        public List<WaveGroup> Groups = [];
    }
}
