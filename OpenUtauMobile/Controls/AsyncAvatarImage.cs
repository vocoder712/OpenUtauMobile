using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using OpenUtau.Core.Ustx;
using OpenUtauMobile.Services;

namespace OpenUtauMobile.Controls;

/// <summary>头像进入视口时才请求共享的缩略图。</summary>
public sealed class AsyncAvatarImage : Image
{
    private Rect _viewport;
    private Task<Bitmap?>? _request;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        EffectiveViewportChanged += OnViewportChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        EffectiveViewportChanged -= OnViewportChanged;
        _viewport = default;
        _request = null;
        Source = null;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _request = null;
        Source = null;
        RequestAvatar();
    }

    private void OnViewportChanged(object? sender, EffectiveViewportChangedEventArgs e)
    {
        _viewport = e.EffectiveViewport;
        RequestAvatar();
    }

    /// <summary>筛选换项或卸载后，晚到的头像不能覆盖当前项。</summary>
    private async void RequestAvatar()
    {
        if (_request != null || DataContext is not USinger singer
            || !_viewport.Intersects(new Rect(Bounds.Size))) return;

        Task<Bitmap?> request = _request = SingerAvatarCache.GetAsync(singer);
        Bitmap? bitmap = await request;
        if (ReferenceEquals(_request, request)) Source = bitmap;
    }
}
