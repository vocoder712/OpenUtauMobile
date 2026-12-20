using System;
using Android.Views;
using AndroidX.Core.View;
using Avalonia;
using OpenUtau.Core.Util;
using OpenUtauMobile.Services.Platform;

namespace OpenUtauMobile.Android.Services.Platform;

/// <summary>应用 Android 系统栏与屏幕常亮偏好。</summary>
internal sealed class AndroidDisplayService : IPlatformDisplayService
{
    private readonly Func<MainActivity?> _getActivity;
    private bool _isEditorActive;

    private bool UseFullscreen => Preferences.Default.AndroidFullscreenMode switch
    {
        1 => _isEditorActive,
        2 => false,
        _ => true,
    };

    public AndroidDisplayService(Func<MainActivity?> getActivity)
    {
        _getActivity = getActivity;
    }

    /// <inheritdoc />
    public Thickness GetContentInsets(double renderScaling)
    {
        if (_getActivity()?.Window?.DecorView is not { } decor ||
            ViewCompat.GetRootWindowInsets(decor) is not { } insets)
        {
            return default;
        }

        // 按边取遮挡的并集，避免键盘与导航栏重复占位。沉浸模式临时滑出的系统栏不挤压编辑器。
        int types = WindowInsetsCompat.Type.DisplayCutout() | WindowInsetsCompat.Type.Ime()
            | WindowInsetsCompat.Type.CaptionBar();
        if (!UseFullscreen)
        {
            types |= WindowInsetsCompat.Type.SystemBars();
        }
        var area = insets.GetInsets(types)!;
        return new Thickness(area.Left / renderScaling, area.Top / renderScaling,
            area.Right / renderScaling, area.Bottom / renderScaling);
    }

    public void SetEditorActive(bool isEditorActive)
    {
        _isEditorActive = isEditorActive;
        Refresh();
    }

    public void Refresh()
    {
        MainActivity? activity = _getActivity();
        if (activity == null)
        {
            return;
        }

        activity.RunOnUiThread(() => Apply(activity));
    }

    private void Apply(MainActivity activity)
    {
        Window? window = activity.Window;
        View? decorView = window?.DecorView;
        if (window == null || decorView == null)
        {
            return;
        }

        WindowInsetsControllerCompat? controller = WindowCompat.GetInsetsController(window, decorView);
        if (controller != null)
        {
            if (UseFullscreen)
            {
                controller.Hide(WindowInsetsCompat.Type.SystemBars());
                controller.SystemBarsBehavior =
                    WindowInsetsControllerCompat.BehaviorShowTransientBarsBySwipe;
            }
            else
            {
                controller.SystemBarsBehavior = WindowInsetsControllerCompat.BehaviorDefault;
                controller.Show(WindowInsetsCompat.Type.SystemBars());
            }
            ViewCompat.RequestApplyInsets(decorView);
        }

        bool keepScreenAwake =
            _isEditorActive && Preferences.Default.AndroidKeepScreenAwakeWhileEditing;
        if (keepScreenAwake)
        {
            window.AddFlags(WindowManagerFlags.KeepScreenOn);
        }
        else
        {
            window.ClearFlags(WindowManagerFlags.KeepScreenOn);
        }
    }
}
