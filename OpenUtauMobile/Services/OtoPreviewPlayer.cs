using System;
using System.IO;
using NAudio.Wave;
using OpenUtau.Audio;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtauMobile.Services;

/// <summary>Oto 试听：播放某条 oto 对应的 wav 片段。</summary>
internal static class OtoPreviewPlayer
{
    private const int DefaultLengthMs = 1000;

    /// <summary>播放指定 oto 的区间；重复调用会先停掉上一段。</summary>
    internal static void Play(UOto oto)
    {
        try
        {
            if (string.IsNullOrEmpty(oto.File) || !File.Exists(oto.File))
            {
                return;
            }
            WaveStream stream = Wave.OpenFile(oto.File);
            int rate = stream.WaveFormat.SampleRate;
            long startBytes = (long)(oto.Offset / 1000.0 * stream.WaveFormat.AverageBytesPerSecond);
            startBytes -= startBytes % stream.WaveFormat.BlockAlign;
            if (startBytes > 0 && startBytes < stream.Length)
            {
                stream.Position = startBytes;
            }
            int lengthMs = oto.Cutoff > 0 ? (int)oto.Cutoff : DefaultLengthMs;
            long lengthBytes = (long)(lengthMs / 1000.0 * stream.WaveFormat.AverageBytesPerSecond);
            ISampleProvider provider = new LimitedProvider(stream.ToSampleProvider(), lengthBytes / stream.WaveFormat.BlockAlign * stream.WaveFormat.Channels);
            IAudioOutput output = PlaybackManager.Inst.AudioOutput;
            output.Stop();
            output.Init(provider);
            output.Play();
        }
        catch (Exception exception)
        {
            Log.Warning(exception, "试听 oto 失败 {Alias}", oto.Alias);
        }
    }

    /// <summary>限制最大播放采样数，播放完即结束。</summary>
    private sealed class LimitedProvider : ISampleProvider
    {
        private readonly ISampleProvider inner;
        private long remaining;

        internal LimitedProvider(ISampleProvider inner, long samples)
        {
            this.inner = inner;
            remaining = Math.Max(samples, inner.WaveFormat.SampleRate / 10);
        }

        public WaveFormat WaveFormat => inner.WaveFormat;

        public int Read(float[] buffer, int offset, int count)
        {
            if (remaining <= 0)
            {
                return 0;
            }
            int want = (int)Math.Min(count, remaining);
            int read = inner.Read(buffer, offset, want);
            remaining -= read;
            return read;
        }
    }
}
