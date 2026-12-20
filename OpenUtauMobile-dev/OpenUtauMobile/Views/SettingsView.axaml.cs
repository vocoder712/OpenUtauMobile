using Avalonia.Controls;
using OpenUtauMobile.ViewModels;
using OpenUtauMobile.Services;
using Avalonia.Interactivity;

namespace OpenUtauMobile.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();

        SizeChanged += OnSizeChanged;
        Loaded += (_, _) =>
        {
            if (DataContext is SettingsViewModel vm)
            {
                _ = vm.InitializeAsync();
            }
        };
    }

    /// <summary>设置分类模板加载后，创建属于当前模板实例的系统设备控件。</summary>
    private void OnAudioDevicePickerLoaded(object? sender, RoutedEventArgs e)
    {
        if (sender is ContentControl { Content: null } host)
        {
            host.Content = ServiceHub.AudioDevicePickerFactory?.Invoke(RefreshAudioRoute);
        }
    }

    /// <summary>系统路由变化后同步设置页中的实际输出设备。</summary>
    private void RefreshAudioRoute()
    {
        if (DataContext is SettingsViewModel vm && vm.ArePreferencesInitialized)
        {
            _ = vm.RefreshAudioDevicesAsync();
        }
    }

    /// <summary>只在切换布局模式时重置侧栏，保留用户在同一模式下的展开选择。</summary>
    private void OnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        bool wide = e.NewSize.Width >= ViewConstants.SettingsSidebarBreakpoint;
        var mode = wide ? SplitViewDisplayMode.CompactInline : SplitViewDisplayMode.CompactOverlay;
        if (Navigation.DisplayMode != mode)
        {
            Navigation.DisplayMode = mode;
            Navigation.IsPaneOpen = wide;
        }
    }

    private void OnToggleNavigation(object? sender, RoutedEventArgs e)
    {
        Navigation.IsPaneOpen = !Navigation.IsPaneOpen;
    }

    private void OnCategoryClick(object? sender, RoutedEventArgs e)
    {
        if (Navigation.DisplayMode == SplitViewDisplayMode.CompactOverlay)
        {
            Navigation.IsPaneOpen = false;
        }
    }
}
