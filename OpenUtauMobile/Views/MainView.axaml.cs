using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Interactivity;
using OpenUtauMobile.Controls;
using OpenUtauMobile.Services;
using OpenUtauMobile.Services.Dialogs;
using OpenUtauMobile.ViewModels;

namespace OpenUtauMobile.Views;

public partial class MainView : UserControl
{
    private DocumentValidationScheduler? _validationScheduler;
    private TopLevel? _insetsHost;

    public MainView()
    {
        InitializeComponent();
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            TopLevel.SetAutoSafeAreaPadding(this, false);
        }
        WarningOverlay.SetPageHost(PageHost);
        WarningOverlay.SetPresentationReady(false);
        PageHost.PropertyChanged += (_, change) =>
        {
            if (change.Property == ContentControl.ContentProperty)
                WarningOverlay.SetPresentationReady(PageHost.Content is ViewModelBase and not SplashScreenViewModel);
        };
        WarningOverlay.CenterVisibilityChanged += open => PerformanceLayer.IsVisible = !open;
    }

    public MainView(Avalonia.Controls.Templates.IDataTemplate pageTemplate) : this()
    {
        PageHost.ContentTemplate = pageTemplate;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        WarningOverlay.SetPresentationReady(PageHost.Content is ViewModelBase and not SplashScreenViewModel);
        // Android 的 Material You 色值在 TopLevel 建立后才可由平台设置读取。
        App.RefreshSystemThemeColor();
        if (TopLevel.GetTopLevel(this) is { } validationHost)
        {
            _validationScheduler = new DocumentValidationScheduler(validationHost);
            // Android 11 起统一使用窗口 Insets，旧版继续由系统 AdjustResize 调整窗口。
            if (OperatingSystem.IsAndroidVersionAtLeast(30) && validationHost.InsetsManager is { } insets)
            {
                _insetsHost = validationHost;
                insets.DisplayEdgeToEdgePreference = true;
                insets.SafeAreaChanged += OnInsetsChanged;
                validationHost.InputPane?.StateChanged += OnInsetsChanged;
                UpdateContentInsets();
            }
        }

        TopLevel? topLevel = AppService.GetTopLevel();
        topLevel?.BackRequested += OnBackRequested;
        ErrorDialogService.Register(
            async vm => { await PopupService.Show<object>(new ErrorDialogPopup(), vm); },
            () =>
            {
                if (DataContext is MainViewModel navigator)
                {
                    navigator.Navigate(new DependencyManagerViewModel(navigator));
                }
            });
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _insetsHost?.InsetsManager?.SafeAreaChanged -= OnInsetsChanged;
        _insetsHost?.InputPane?.StateChanged -= OnInsetsChanged;
        _insetsHost = null;
        _validationScheduler?.Dispose();
        _validationScheduler = null;
        base.OnDetachedFromVisualTree(e);
        TopLevel? topLevel = AppService.GetTopLevel();
        topLevel?.BackRequested -= OnBackRequested;
        ErrorDialogService.Unregister();
    }

    private void OnInsetsChanged(object? sender, EventArgs e) => UpdateContentInsets();

    /// <summary>按当前窗口缩放比例将系统遮挡一次性应用到内容层。</summary>
    private void UpdateContentInsets()
    {
        ContentArea.Margin = ServiceHub.PlatformDisplayService!.GetContentInsets(_insetsHost!.RenderScaling);
    }

    private void OnBackRequested(object? sender, RoutedEventArgs e)
    {
        if (MainDialogHost.CurrentSession is { IsEnded: false } session)
        {
            IPopupContext? popup = session.Content switch
            {
                IPopupContext context => context, // 使用ViewLocator解析的Dialog会直接是IDialogContext
                ContentControl { DataContext: IPopupContext pvm } => pvm, // 手动绑定
                _ => null
            };
            popup?.RequestBack();

            e.Handled = true;
            return;
        }

        if (WarningOverlay.RequestBack())
        {
            e.Handled = true;
            return;
        }

        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        vm.OnBackRequested();
        e.Handled = true;
    }
}
