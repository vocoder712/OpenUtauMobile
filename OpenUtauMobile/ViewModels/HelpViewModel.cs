using System;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading.Tasks;
using OpenUtauMobile.Services;
using OpenUtauMobile.Services.Help;
using OpenUtauMobile.Services.Platform;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;
using Serilog;

namespace OpenUtauMobile.ViewModels;

/// <summary>帮助与教程页面；内容由本机回环服务提供，离线可用。</summary>
public sealed class HelpViewModel : NavigateViewModelBase, IDisposable
{
    private HelpWebServer? server;
    private bool started;
    private bool disposed;

    public string Title => "帮助与教程";
    [Reactive] public Uri? Address { get; private set; }
    [Reactive] public bool IsBusy { get; private set; } = true;
    [Reactive] public string Error { get; private set; } = "";
    public ReactiveCommand<Unit, Unit> BackCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenBrowserCommand { get; }

    public HelpViewModel(MainViewModel navigator) : base(navigator)
    {
        BackCommand = ReactiveCommand.Create(OnBackRequested);
        OpenBrowserCommand = ReactiveCommand.CreateFromTask(OpenBrowserAsync,
            this.WhenAnyValue(model => model.Address).Select(address => address != null));
    }

    public override void OnNavigatedTo()
    {
        if (started) return;
        started = true;
        try
        {
            server = HelpWebServer.Start();
            Address = server.Address;
        }
        catch (Exception exception)
        {
            Log.Error(exception, "帮助页启动失败");
            Error = "帮助页面启动失败，请稍后重试。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task OpenBrowserAsync()
    {
        if (Address == null) return;
        ExternalUrlLaunchResult result = await ExternalUrlService.OpenAsync(Address.AbsoluteUri);
        if (!result.Succeeded)
        {
            Error = "系统浏览器打开失败。";
        }
    }

    /// <summary>系统 WebView 不可用时给出提示，仍可走外部浏览器。</summary>
    public void ReportWebViewFailure() => Error = "系统 WebView 不可用，可用右上角在浏览器中打开。";

    public override void OnBackRequested()
    {
        Close();
        Navigator.NavigateBack(this);
    }

    private void Close()
    {
        HelpWebServer? current = server;
        server = null;
        if (current == null) return;
        _ = current.DisposeAsync();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Close();
        BackCommand.Dispose();
        OpenBrowserCommand.Dispose();
    }
}
