using System;
using System.Buffers;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using static OpenUtauMobile.Controls.WaveformEnvelope;

namespace OpenUtauMobile.Controls;

/// <summary>音频分片的时间布局、Min-Max 包络和填充路径。块坐标独立于视口滚动。</summary>
internal sealed class WavePartEnvelopeCache(Control owner)
{
    private const int ColdTileLimit = 64;
    private const int ColumnsWithHalo = TileColumns + 2;
    private const float MinimumHalfHeight = 0.004f;

    private readonly Dictionary<UWavePart, PartLayout> _parts = [];
    private readonly LinkedList<Tile> _recentTiles = new();
    private double _density;
    private double _xScale;
    private bool _zooming;
    private int _frame;
    private int _visibleTiles;
    private long _buildStart;
    private bool _deferred;
    private bool _frameQueued;

    private readonly record struct LayoutKey(WavePeaks Peaks, TimeAxis Axis, long Timing, int Position,
        int Skip, int Duration);

    private sealed class PartLayout(LayoutKey key)
    {
        public readonly LayoutKey Key = key;
        public readonly double FileStartMs = key.Axis.TickPosToMsPos(key.Position - key.Skip);
        public readonly Dictionary<long, LinkedListNode<Tile>> Tiles = [];
    }

    private sealed class Tile(PartLayout layout, long index, Peak[] peaks)
    {
        public readonly PartLayout Layout = layout;
        public readonly long Index = index;
        public readonly Peak[] Peaks = peaks;
        public StreamGeometry? Geometry;
        public int Frame;
    }

    /// <summary>手势进行时保留原有密度，结束后按最终物理像素密度构建。</summary>
    public void BeginFrame(double tickWidth, bool zooming)
    {
        _zooming = zooming;
        if (!zooming)
        {
            double density = tickWidth * (TopLevel.GetTopLevel(owner)?.RenderScaling ?? 1);
            if (density != _density)
            {
                ClearTiles();
                _density = density;
            }
        }
        _xScale = _density > 0 ? tickWidth / _density : 0;
        _frame++;
        _visibleTiles = 0;
        _buildStart = 0;
        _deferred = false;
    }

    /// <summary>只请求可见块，复用已成形的路径并通过坐标变换绘制。</summary>
    public void Draw(DrawingContext context, UWavePart part, TimeAxis axis, Rect rect,
        double viewportWidth, IBrush fill)
    {
        double left = Math.Max(0, -rect.X);
        double right = Math.Min(rect.Width, viewportWidth - rect.X);
        if (left >= right || rect.Height <= 4 || _xScale <= 0) return;
        if (!part.Peaks.IsCompletedSuccessfully || part.Peaks.Result is not { Frames: > 0 } peaks)
        {
            Remove(part);
            return;
        }

        LayoutKey key = new(peaks, axis, axis.Timestamp, part.position, part.skip, part.Duration);
        if (!_parts.TryGetValue(part, out PartLayout? layout) || layout.Key != key)
        {
            Remove(part);
            if (_zooming) return;
            _parts.Add(part, layout = new PartLayout(key));
        }

        double tileWidth = TileColumns * _xScale;
        long first = (long)Math.Floor(left / tileWidth);
        long last = (long)Math.Ceiling(right / tileWidth);
        double yScale = (rect.Height - 4) * 0.5;
        double baseline = rect.Center.Y;
        if (_zooming && last - first > layout.Tiles.Count)
        {
            foreach ((long index, LinkedListNode<Tile> node) in layout.Tiles)
                if (index >= first && index < last)
                    DrawTile(context, node, rect.X + index * tileWidth, yScale, baseline, fill);
            return;
        }
        for (long index = first; index < last; index++)
        {
            if (!layout.Tiles.TryGetValue(index, out LinkedListNode<Tile>? node))
            {
                if (_zooming || _deferred || !HasBuildBudget(ref _buildStart, ref _deferred)) continue;
                node = _recentTiles.AddFirst(BuildTile(layout, index));
                layout.Tiles.Add(index, node);
            }

            DrawTile(context, node, rect.X + index * tileWidth, yScale, baseline, fill);
        }
    }

    /// <summary>记录可见块的访问次序，按需从已有包络构建填充路径。</summary>
    private void DrawTile(DrawingContext context, LinkedListNode<Tile> node, double x,
        double yScale, double baseline, IBrush fill)
    {
        if (!ReferenceEquals(node, _recentTiles.First))
        {
            _recentTiles.Remove(node);
            _recentTiles.AddFirst(node);
        }
        Tile tile = node.Value;
        tile.Frame = _frame;
        _visibleTiles++;
        if (tile.Geometry == null)
        {
            if (_zooming || _deferred || !HasBuildBudget(ref _buildStart, ref _deferred)) return;
            tile.Geometry = BuildGeometry(tile);
        }
        using DrawingContext.PushedState transform = context.PushTransform(new Matrix(_xScale, 0, 0, yScale, x, baseline));
        context.DrawGeometry(fill, null, tile.Geometry);
    }

    /// <summary>回收久未可见的块，按需安排下一帧补齐冷缓存。</summary>
    public void EndFrame()
    {
        while (_recentTiles.Count > _visibleTiles + ColdTileLimit &&
               _recentTiles.Last is { } node && node.Value.Frame != _frame)
        {
            node.Value.Layout.Tiles.Remove(node.Value.Index);
            ReleaseTile(node);
        }
        if (!_deferred || _frameQueued) return;
        _frameQueued = true;
        Dispatcher.UIThread.Post(ContinueBuilding, DispatcherPriority.Background);
    }

    /// <summary>释放分片的布局、包络缓冲和路径。</summary>
    public void Remove(UWavePart part)
    {
        if (!_parts.Remove(part, out PartLayout? layout)) return;
        foreach (LinkedListNode<Tile> node in layout.Tiles.Values)
            ReleaseTile(node);
    }

    /// <summary>清除当前画布的分片波形缓存。</summary>
    public void Clear()
    {
        ClearTiles();
        _parts.Clear();
        _density = 0;
    }

    private void ClearTiles()
    {
        foreach (PartLayout layout in _parts.Values)
            layout.Tiles.Clear();
        while (_recentTiles.Last is { } node)
            ReleaseTile(node);
    }

    private void ReleaseTile(LinkedListNode<Tile> node)
    {
        _recentTiles.Remove(node);
        ArrayPool<Peak>.Shared.Return(node.Value.Peaks);
    }

    private void ContinueBuilding()
    {
        _frameQueued = false;
        if (TopLevel.GetTopLevel(owner) != null) owner.InvalidateVisual();
    }

    /// <summary>每列按实际速度段换算采样范围，使用现有分块极值索引。</summary>
    private Tile BuildTile(PartLayout layout, long index)
    {
        WavePeaks source = layout.Key.Peaks;
        Peak[] buffer = ArrayPool<Peak>.Shared.Rent(ColumnsWithHalo * source.Channels);
        double endColumn = layout.Key.Duration * _density;
        double column = index * TileColumns - 1;
        double sample = ToSample(column);
        for (int i = 0; i < ColumnsWithHalo; i++)
        {
            double next = ToSample(column + i + 1);
            for (int channel = 0; channel < source.Channels; channel++)
                buffer[channel * ColumnsWithHalo + i] = ReadPeak(source, channel, sample, next);
            sample = next;
        }
        return new Tile(layout, index, buffer);

        double ToSample(double x) =>
            (layout.Key.Axis.TickPosToMsPos(layout.Key.Position + Math.Clamp(x, 0, endColumn) / _density)
             - layout.FileStartMs)
            * (source.SampleRate / 1000.0);
    }

    /// <summary>保留列内的峰谷。放大到单采样间隔时，插值保持填充连续。</summary>
    private static Peak ReadPeak(WavePeaks source, int channel, double left, double right)
    {
        if (right <= 0 || left >= source.Frames) return default;
        int start = (int)Math.Clamp(Math.Ceiling(left), 0, source.Frames);
        int stop = (int)Math.Clamp(Math.Floor(right) + 1, 0, source.Frames);
        float min;
        float max;
        if (stop - start >= 2)
        {
            source.MinMax(channel, start, stop, out min, out max);
        }
        else
        {
            float first = Interpolate(left);
            float last = Interpolate(right);
            min = Math.Min(first, last);
            max = Math.Max(first, last);
            if (stop > start)
            {
                source.MinMax(channel, start, stop, out float sample, out _);
                min = Math.Min(min, sample);
                max = Math.Max(max, sample);
            }
        }
        min = Math.Clamp(min, -1, 1);
        max = Math.Clamp(max, -1, 1);
        // 放大后的单值和静音也保留一条极窄填充。
        float center = (min + max) * 0.5f;
        return new Peak(Math.Max(-1, Math.Min(min, center - MinimumHalfHeight)),
            Math.Min(1, Math.Max(max, center + MinimumHalfHeight)));

        float Interpolate(double x)
        {
            if (x < 0 || x >= source.Frames) return 0;
            int i = (int)x;
            source.MinMax(channel, i, i + 1, out float a, out _);
            if (x == i) return a;
            float b = 0;
            if (i + 1 < source.Frames)
                source.MinMax(channel, i + 1, i + 2, out b, out _);
            return a + (b - a) * (float)(x - i);
        }
    }

    /// <summary>所有声道的闭合轮廓合并为一次填充，路径独立于控件高度和主题。</summary>
    private StreamGeometry BuildGeometry(Tile tile)
    {
        LayoutKey key = tile.Layout.Key;
        double end = Math.Min(TileColumns, key.Duration * _density - tile.Index * TileColumns);
        int channels = key.Peaks.Channels;
        double band = 1.0 / channels;
        StreamGeometry geometry = new();
        using StreamGeometryContext path = geometry.Open();
        for (int channel = 0; channel < channels; channel++)
            AppendFigure(path, tile.Peaks.AsSpan(channel * ColumnsWithHalo, ColumnsWithHalo),
                0, end, band, (2 * channel + 1) * band - 1);
        return geometry;
    }
}
