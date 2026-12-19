using System;
using System.Collections.Concurrent;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.Plugin.Abstractions;
using OpenUtauMobile.Services;
using OpenUtauMobile.Services.Platform;
using OpenUtauMobile.Services.SingerPlugins;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;
using Serilog;

namespace OpenUtauMobile.ViewModels;

/// <summary>独立网页设置页面，拥有一次插件会话和取消令牌。</summary>
public sealed class PluginWebSettingsViewModel : NavigateViewModelBase, IDisposable
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> sessionGates = new();
    private readonly RegisteredSingerPlugin plugin;
    private readonly CancellationTokenSource lifetime = new();
    private SemaphoreSlim? sessionGate;
    private IPluginWebSettingsSession? session;
    private Task opening = Task.CompletedTask;
    private bool started;
    private bool disposed;
    public string Title { get; }
    [Reactive] public Uri? Address { get; private set; }
    [Reactive] public bool IsBusy { get; private set; } = true;
    [Reactive] public string Error { get; private set; } = "";
    public ReactiveCommand<Unit, Unit> CloseCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenBrowserCommand { get; }

    public PluginWebSettingsViewModel(MainViewModel navigator, RegisteredSingerPlugin plugin, string title) : base(navigator)
    {
        this.plugin = plugin;
        Title = title;
        CloseCommand = ReactiveCommand.Create(OnBackRequested);
        OpenBrowserCommand = ReactiveCommand.CreateFromTask(OpenBrowserAsync, this.WhenAnyValue(vm => vm.Address).Select(value => value != null));
    }

    public override void OnNavigatedTo()
    {
        if (!started) { started = true; opening = OpenAsync(); }
    }

    private async Task OpenAsync()
    {
        try
        {
            SemaphoreSlim gate = sessionGates.GetOrAdd(plugin.PluginId, static _ => new(1, 1));
            await gate.WaitAsync(lifetime.Token);
            sessionGate = gate;
            session = await PluginWebSettingsService.OpenAsync(plugin, lifetime.Token);
            if (!disposed) Address = session.Address;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception exception)
        {
            Log.Error(exception, "Failed to open plugin web settings {PluginId}", plugin.PluginId);
            if (!disposed) Error = L.S("PluginWebSettings.OpenFailed");
        }
        finally { if (!disposed) IsBusy = false; }
    }

    private async Task OpenBrowserAsync()
    {
        if (Address == null) return;
        ExternalUrlLaunchResult result = await ExternalUrlService.OpenAsync(Address.AbsoluteUri);
        if (!result.Succeeded) Error = L.S("PluginWebSettings.BrowserFailed");
    }

    /// <summary>系统 WebView 加载失败时保留外部浏览器入口，重试成功后清除提示。</summary>
    internal void ReportWebViewNavigation(bool succeeded) => Error = succeeded ? "" : L.S("PluginWebSettings.WebViewFailed");

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Dispatcher.UIThread.Post(() => _ = CloseAsync());
        CloseCommand.Dispose();
        OpenBrowserCommand.Dispose();
    }

    /// <summary>离页后关闭本次会话；同一插件的下次打开等待本次设置保存完成。</summary>
    private async Task CloseAsync()
    {
        try
        {
            await lifetime.CancelAsync();
            await opening;
            if (session is not { } current) return;

            try { await Task.Run(async () => await current.DisposeAsync()); }
            catch (Exception exception) { Log.Error(exception, "Failed to close plugin web settings {PluginId}", plugin.PluginId); }

            await ServiceHub.FlushFileSystemAsync();
            if (current.ReloadResourcesOnClose) SingerDiscoveryService.Instance.RequestRefresh();
        }
        catch (Exception exception) { Log.Error(exception, "Failed to finish plugin web settings {PluginId}", plugin.PluginId); }
        finally
        {
            sessionGate?.Release();
            lifetime.Dispose();
        }
    }
}
