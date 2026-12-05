using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Media;

namespace OpenUtauMobile.Controls;

/// <summary>波形列的闭合填充几何与每帧构建预算。</summary>
internal static class WaveformEnvelope
{
    public const int TileColumns = 256;
    private const double BuildBudgetMs = 4;

    /// <summary>单列保留的振幅下限和上限。</summary>
    public readonly record struct Peak(float Min, float Max);

    /// <summary>在冷缓存首次访问时开始计时，将余下工作推迟到下一帧。</summary>
    public static bool HasBuildBudget(ref long start, ref bool deferred)
    {
        if (start == 0) start = Stopwatch.GetTimestamp();
        if (Stopwatch.GetElapsedTime(start).TotalMilliseconds < BuildBudgetMs) return true;
        deferred = true;
        return false;
    }

    /// <summary>从峰值正向绘制到谷值反向绘制，相邻块用同一组边界插值点。</summary>
    public static void AppendFigure(StreamGeometryContext path, ReadOnlySpan<Peak> peaks,
        double start, double end, double amplitude, double baseline = 0)
    {
        Peak first = Interpolate(peaks, start);
        Peak last = Interpolate(peaks, end);
        int firstCenter = (int)Math.Floor(start + 0.5);
        int pastLastCenter = (int)Math.Ceiling(end - 0.5);
        path.BeginFigure(new Point(start, baseline - first.Max * amplitude), true);
        for (int i = firstCenter; i < pastLastCenter; i++)
            path.LineTo(new Point(i + 0.5, baseline - peaks[i + 1].Max * amplitude));
        path.LineTo(new Point(end, baseline - last.Max * amplitude));
        path.LineTo(new Point(end, baseline - last.Min * amplitude));
        for (int i = pastLastCenter - 1; i >= firstCenter; i--)
            path.LineTo(new Point(i + 0.5, baseline - peaks[i + 1].Min * amplitude));
        path.LineTo(new Point(start, baseline - first.Min * amplitude));
        path.EndFigure(true);
    }

    private static Peak Interpolate(ReadOnlySpan<Peak> peaks, double x)
    {
        int i = (int)Math.Floor(x - 0.5);
        float t = (float)(x - 0.5 - i);
        Peak a = peaks[i + 1];
        Peak b = peaks[i + 2];
        return new Peak(a.Min + (b.Min - a.Min) * t, a.Max + (b.Max - a.Max) * t);
    }
}
