using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtauMobile.Services;

/// <summary>按歌手实例共享后台头像请求和缩略图，重新扫描后随旧实例回收缓存。</summary>
internal static class SingerAvatarCache
{
    private const int ThumbnailSize = 128;
    private static readonly ConditionalWeakTable<USinger, Entry> Entries = new();
    private static readonly SemaphoreSlim DecodeSlot = new(1, 1);
    private static readonly Task<Bitmap?> NoAvatar = Task.FromResult<Bitmap?>(null);

    private sealed record Entry(object Source, Task<Bitmap?> Bitmap);

    /// <summary>在界面首次需要头像时发起读取；返回的位图由缓存共享。</summary>
    public static Task<Bitmap?> GetAsync(USinger? singer)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (singer?.Found != true) return NoAvatar;

        object? source = singer.AvatarData is { Length: > 0 } data ? data : singer.Avatar;
        if (source is null) return NoAvatar;
        if (Entries.TryGetValue(singer, out Entry? entry) && Equals(entry.Source, source))
            return entry.Bitmap;

        Task<Bitmap?> bitmap = LoadAsync(source, singer.Name);
        Entries.AddOrUpdate(singer, new Entry(source, bitmap));
        return bitmap;
    }

    /// <summary>后台串行读取并缩放头像；缺图时由界面继续显示占位。</summary>
    private static async Task<Bitmap?> LoadAsync(object source, string name)
    {
        await DecodeSlot.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                Stream? stream = source switch
                {
                    byte[] data => new MemoryStream(data),
                    string path when Path.IsPathRooted(path) && File.Exists(path) => File.OpenRead(path),
                    _ => null,
                };
                using (stream)
                {
                    if (stream is null) return null;
                    Bitmap bitmap = new(stream);
                    PixelSize size = bitmap.PixelSize;
                    int longestSide = Math.Max(size.Width, size.Height);
                    if (longestSide <= ThumbnailSize) return bitmap;
                    using (bitmap)
                    {
                        double scale = (double)ThumbnailSize / longestSide;
                        return bitmap.CreateScaledBitmap(new PixelSize(
                            Math.Max(1, (int)Math.Round(size.Width * scale)),
                            Math.Max(1, (int)Math.Round(size.Height * scale))));
                    }
                }
            }).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            Log.Warning(error, "读取歌手头像失败：{Singer}", name);
            return null;
        }
        finally
        {
            DecodeSlot.Release();
        }
    }
}
