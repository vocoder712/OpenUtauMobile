using System;
using System.Buffers;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Media;
using OpenUtau.Core;
using OpenUtau.Core.Pipeline;
using OpenUtauMobile.ViewModels;

namespace OpenUtauMobile.Controls;

public sealed partial class PhraseWaveformCanvas
{
    private readonly List<NoteShape> _noteScratch = [];
    private int[] _suffixMin = [];
    private int[] _suffixMax = [];
    private bool _staleTiles;

    private readonly record struct NoteShape(int Start, int End, int Tone);
    private readonly record struct WaveGroup(int Start, int End, int Tone);
    private readonly record struct Peak(float Min, float Max);
    private readonly record struct TileKey(int Phrase, long Column);

    private sealed class WaveTile(int audioVersion, Peak[] peaks, Peak range)
    {
        public readonly int AudioVersion = audioVersion;
        public readonly Peak[] Peaks = peaks;
        public readonly Peak Range = range;
        public readonly Dictionary<int, WavePath> Paths = [];
        public int LayoutVersion;
        public int UsedInFrame;
    }

    private sealed class WavePath(StreamGeometry geometry, double start, double end)
    {
        public readonly StreamGeometry Geometry = geometry;
        public readonly double Start = start;
        public readonly double End = end;
        public IBrush? Brush;
        public Color Color;
    }

    /// <summary>仅当实际音符序列不同才重算当前乐句的布局。</summary>
    private void UpdateLayout(PhraseCache cache, PhraseRange range, PhraseSource source)
    {
        cache.LayoutSource = source;
        _noteScratch.Clear();
        int index = range.First;
        while (true)
        {
            NoteSource note = source.Notes[index];
            _noteScratch.Add(new NoteShape(note.Position, note.End, note.Tone));
            if (index == range.Last) break;
            index = note.Next;
        }

        int count = _noteScratch.Count;
        bool same = count == cache.Notes.Count;
        for (int i = 0; same && i < count; i++)
            same = _noteScratch[i] == cache.Notes[i];
        if (same) return;

        cache.Notes.Clear();
        cache.Notes.AddRange(_noteScratch);
        cache.LayoutVersion++;
        cache.Groups.Clear();
        if (_suffixMin.Length < count)
        {
            _suffixMin = new int[count];
            _suffixMax = new int[count];
        }
        int start = 0;
        for (int i = 1; i < count; i++)
        {
            NoteShape previous = _noteScratch[i - 1];
            NoteShape next = _noteScratch[i];
            if (next.Start <= previous.End && Math.Abs(next.Tone - previous.Tone) < 3) continue;
            SplitGroups(cache.Groups, start, i);
            start = i;
        }
        SplitGroups(cache.Groups, start, count);
    }

    /// <summary>比较每个切点的跨度和、数量差与位置，复用整次分组的后缀暂存区。</summary>
    private void SplitGroups(List<WaveGroup> groups, int start, int end)
    {
        int last = end - 1;
        _suffixMin[last] = _suffixMax[last] = _noteScratch[last].Tone;
        int endTick = _noteScratch[last].End;
        for (int i = last - 1; i >= start; i--)
        {
            NoteShape note = _noteScratch[i];
            _suffixMin[i] = Math.Min(note.Tone, _suffixMin[i + 1]);
            _suffixMax[i] = Math.Max(note.Tone, _suffixMax[i + 1]);
            endTick = Math.Max(endTick, note.End);
        }
        if (_suffixMax[start] - _suffixMin[start] <= 3)
        {
            groups.Add(new WaveGroup(_noteScratch[start].Start, endTick, _suffixMin[start]));
            return;
        }

        int leftMin = _noteScratch[start].Tone;
        int leftMax = leftMin;
        int bestCost = int.MaxValue;
        int bestBalance = int.MaxValue;
        int bestSplit = start + 1;
        for (int split = start + 1; split < end; split++)
        {
            int tone = _noteScratch[split - 1].Tone;
            leftMin = Math.Min(leftMin, tone);
            leftMax = Math.Max(leftMax, tone);
            int cost = leftMax - leftMin + _suffixMax[split] - _suffixMin[split];
            int balance = Math.Abs(2 * split - start - end);
            if (cost > bestCost || (cost == bestCost && balance >= bestBalance)) continue;
            bestCost = cost;
            bestBalance = balance;
            bestSplit = split;
        }
        SplitGroups(groups, start, bestSplit);
        SplitGroups(groups, bestSplit, end);
    }

    /// <summary>裁剪乐句中的可见音符组和波形块，再把局部几何变换到视口。</summary>
    private void DrawPhrase(DrawingContext context, PianoRollViewModel vm,
        int phraseIndex, PhraseCache cache, double left, double right, ref long startBuild, ref bool deferred)
    {
        double xScale = vm.TickWidth / _columnsPerTick;
        for (int groupIndex = 0; groupIndex < cache.Groups.Count; groupIndex++)
        {
            WaveGroup group = cache.Groups[groupIndex];
            if (group.Start - FadeTicks >= right) break;
            double start = Math.Max(group.Start - FadeTicks, cache.PcmStartTick);
            double end = Math.Min(group.End + FadeTicks, cache.PcmEndTick);
            double visibleStart = Math.Max(start, left);
            double visibleEnd = Math.Min(end, right);
            if (visibleStart >= visibleEnd) continue;

            double baseline = vm.TickPitchToPoint(0, group.Tone).Y + vm.KeyHeight + BaselineOffset;
            long firstTile = (long)Math.Floor(visibleStart * _columnsPerTick / TileColumns);
            long pastLastTile = (long)Math.Ceiling(visibleEnd * _columnsPerTick / TileColumns);
            for (long index = firstTile; index < pastLastTile; index++)
            {
                TileKey key = new(phraseIndex, index);
                _tiles.TryGetValue(key, out WaveTile? tile);
                if (tile != null && tile.AudioVersion != cache.AudioVersion)
                {
                    RemoveTile(key);
                    tile = null;
                }
                if (tile == null)
                {
                    if (vm.IsHorizontalZooming || !HasBuildBudget(ref startBuild, ref deferred)) continue;
                    tile = BuildTile(cache, index);
                    _tiles.Add(key, tile);
                    _coldTiles++;
                }
                tile.UsedInFrame = _frame;
                if (baseline - tile.Range.Min * AmplitudeScale <= 0 ||
                    baseline - tile.Range.Max * AmplitudeScale >= Bounds.Height) continue;

                if (tile.LayoutVersion != cache.LayoutVersion)
                {
                    tile.Paths.Clear();
                    tile.LayoutVersion = cache.LayoutVersion;
                }
                if (!tile.Paths.TryGetValue(groupIndex, out WavePath? path))
                {
                    if (vm.IsHorizontalZooming || !HasBuildBudget(ref startBuild, ref deferred)) continue;
                    double column = index * TileColumns;
                    path = BuildPath(tile, Math.Max(0, start * _columnsPerTick - column),
                        Math.Min(TileColumns, end * _columnsPerTick - column));
                    tile.Paths.Add(groupIndex, path);
                }
                Rect bounds = path.Geometry.Bounds;
                if (bounds.Height <= 0 || baseline + bounds.Bottom <= 0 || baseline + bounds.Top >= Bounds.Height) continue;
                double x = index * TileColumns * xScale - left * vm.TickWidth;
                using DrawingContext.PushedState transform = context.PushTransform(new Matrix(xScale, 0, 0, 1, x, baseline));
                context.DrawGeometry(GetFill(path, group, index), null, path.Geometry);
                _drewWaveform = true;
            }
        }
    }

    /// <summary>按时间轴分别换算各列边界，逐列保留实际 PCM 中的峰谷。</summary>
    private WaveTile BuildTile(PhraseCache cache, long tileIndex)
    {
        Peak[] peaks = ArrayPool<Peak>.Shared.Rent(TileColumns + 2);
        ReadOnlySpan<float> pcm = cache.Pcm!.Span;
        TimeAxis axis = cache.Range.Phrase.timeAxis;
        double column = tileIndex * TileColumns - 1;
        double sample = ToSample(column);
        float min = float.PositiveInfinity;
        float max = float.NegativeInfinity;
        for (int i = 0; i < TileColumns + 2; i++)
        {
            double next = ToSample(column + i + 1);
            Peak peak = ReadPeak(pcm, sample, next);
            peaks[i] = peak;
            min = Math.Min(min, peak.Min);
            max = Math.Max(max, peak.Max);
            sample = next;
        }
        return new WaveTile(cache.AudioVersion, peaks, new Peak(min, max));

        double ToSample(double x) =>
            (axis.TickPosToMsPos(cache.PartPosition + x / _columnsPerTick) - cache.StartMs) * (SampleRate / 1000.0);
    }

    /// <summary>聚合像素列内的每个 PCM 极值，兼容不足一采样间隔的列。</summary>
    private static Peak ReadPeak(ReadOnlySpan<float> pcm, double left, double right)
    {
        float first = Interpolate(left, pcm);
        float last = Interpolate(right, pcm);
        float min = Math.Min(first, last);
        float max = Math.Max(first, last);
        int start = (int)Math.Clamp(Math.Ceiling(left), 0, pcm.Length);
        int end = (int)Math.Clamp(Math.Ceiling(right), 0, pcm.Length);
        for (int i = start; i < end; i++)
        {
            float sample = pcm[i];
            min = Math.Min(min, sample);
            max = Math.Max(max, sample);
        }
        return new Peak(min, max);

        static float Interpolate(double x, ReadOnlySpan<float> samples)
        {
            if (x < 0 || x >= samples.Length) return 0;
            int i = (int)x;
            float next = i + 1 < samples.Length ? samples[i + 1] : 0;
            return samples[i] + (next - samples[i]) * (float)(x - i);
        }
    }

    /// <summary>相邻块共享边界的插值点，峰谷各沿一个方向组成闭合轮廓。</summary>
    private static WavePath BuildPath(WaveTile tile, double start, double end)
    {
        StreamGeometry geometry = new();
        using (StreamGeometryContext path = geometry.Open())
        {
            Peak first = ColumnPeak(tile.Peaks, start);
            Peak last = ColumnPeak(tile.Peaks, end);
            int firstCenter = (int)Math.Floor(start + 0.5);
            int pastLastCenter = (int)Math.Ceiling(end - 0.5);
            path.BeginFigure(new Point(start, -first.Max * AmplitudeScale), true);
            for (int i = firstCenter; i < pastLastCenter; i++)
                path.LineTo(new Point(i + 0.5, -tile.Peaks[i + 1].Max * AmplitudeScale));
            path.LineTo(new Point(end, -last.Max * AmplitudeScale));
            path.LineTo(new Point(end, -last.Min * AmplitudeScale));
            for (int i = pastLastCenter - 1; i >= firstCenter; i--)
                path.LineTo(new Point(i + 0.5, -tile.Peaks[i + 1].Min * AmplitudeScale));
            path.LineTo(new Point(start, -first.Min * AmplitudeScale));
            path.EndFigure(true);
        }
        return new WavePath(geometry, start, end);

        static Peak ColumnPeak(Peak[] peaks, double x)
        {
            int i = (int)Math.Floor(x - 0.5);
            float t = (float)(x - 0.5 - i);
            Peak a = peaks[i + 1];
            Peak b = peaks[i + 2];
            return new Peak(a.Min + (b.Min - a.Min) * t, a.Max + (b.Max - a.Max) * t);
        }
    }

    private IBrush GetFill(WavePath path, WaveGroup group, long tileIndex)
    {
        if (path.Brush != null && path.Color == _fillColor) return path.Brush;
        path.Color = _fillColor;
        double column = tileIndex * TileColumns;
        double start = (column + path.Start) / _columnsPerTick;
        double end = (column + path.End) / _columnsPerTick;
        if (start >= group.Start && end <= group.End)
            return path.Brush = _fillBrush!;

        GradientStops stops =
        [
            new GradientStop(ColorAt(start), 0)
        ];
        if (group.Start > start && group.Start < end)
            stops.Add(new GradientStop(_fillColor, (group.Start - start) / (end - start)));
        if (group.End > start && group.End < end)
            stops.Add(new GradientStop(_fillColor, (group.End - start) / (end - start)));
        stops.Add(new GradientStop(ColorAt(end), 1));
        return path.Brush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
            GradientStops = stops,
        };

        Color ColorAt(double tick)
        {
            double distance = Math.Max(group.Start - tick, tick - group.End);
            byte alpha = (byte)Math.Round(_fillColor.A * Math.Clamp(1 - distance / FadeTicks, 0, 1));
            return Color.FromArgb(alpha, _fillColor.R, _fillColor.G, _fillColor.B);
        }
    }

    private void TrimTiles()
    {
        if (!_staleTiles && _coldTiles <= ColdTileLimit) return;
        int cold = 0;
        foreach ((TileKey key, WaveTile tile) in _tiles)
        {
            if (tile.AudioVersion != _phrases[key.Phrase].AudioVersion ||
                (tile.UsedInFrame != _frame && ++cold > ColdTileLimit))
            {
                _discard.Add(key);
            }
        }
        DiscardTiles();
        _coldTiles = Math.Min(cold, ColdTileLimit);
        _staleTiles = false;
    }

    private void DiscardTiles()
    {
        foreach (TileKey key in _discard) RemoveTile(key);
        _discard.Clear();
    }

    private void RemoveTile(TileKey key)
    {
        ArrayPool<Peak>.Shared.Return(_tiles[key].Peaks);
        _tiles.Remove(key);
    }

    private void ClearTiles()
    {
        foreach (WaveTile tile in _tiles.Values) ArrayPool<Peak>.Shared.Return(tile.Peaks);
        _tiles.Clear();
        _coldTiles = 0;
        _staleTiles = false;
    }
}
