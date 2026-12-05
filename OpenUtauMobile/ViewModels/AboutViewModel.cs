using System.Linq;
using System;
using System.Reactive;
using System.Reflection;
using System.Threading.Tasks;
using IconPacks.Avalonia.PhosphorIcons;
using OpenUtau.Core;
using OpenUtauMobile.Plugin.Abstractions;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.Services.Dialogs;
using OpenUtauMobile.Services.Platform;
using ReactiveUI;

namespace OpenUtauMobile.ViewModels;

public class AboutViewModel : NavigateViewModelBase
{
    private enum UpdateState { Idle, Checking, UpToDate, UpdateAvailable, Error, UpdateDialog }

    private UpdateState updateState;

    public ReactiveCommand<Unit, Unit> BackCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenHomepageCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenLicenseCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenCreditsCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenFeedbackCommand { get; }

    /// <summary>打开上游内核源码目录。</summary>
    public ReactiveCommand<Unit, Unit> OpenCoreSourceCommand { get; }

    /// <summary>打开插件契约文档。</summary>
    public ReactiveCommand<Unit, Unit> OpenPluginContractCommand { get; }

    public string? AvailableUpdate { get; private set; }
    public bool HasAvailableUpdate => updateState is UpdateState.UpdateAvailable or UpdateState.UpdateDialog;
    public bool IsCheckingUpdate => updateState == UpdateState.Checking;
    public string UpdateStatusText => L.S(updateState switch
    {
        UpdateState.Checking => "About.Update.Checking",
        UpdateState.UpToDate => "About.Update.UpToDate",
        UpdateState.UpdateAvailable or UpdateState.UpdateDialog => "About.Update.Now",
        UpdateState.Error => "About.Update.Error",
        _ => "About.Update.Check",
    });
    public PackIconPhosphorIconsKind UpdateStatusIcon => updateState switch
    {
        UpdateState.UpToDate => PackIconPhosphorIconsKind.CheckCircle,
        UpdateState.UpdateAvailable or UpdateState.UpdateDialog => PackIconPhosphorIconsKind.ArrowSquareOut,
        _ => PackIconPhosphorIconsKind.ArrowsClockwise,
    };
    public string Version { get; }
    public string CoreVersion { get; }
    public string? CoreCommit { get; }
    public string BuildNumber { get; }
    public int PluginContractVersion { get; } = SingerPluginContract.Version;
    public int MinimumPluginContractVersion { get; } = SingerPluginContract.MinimumCompatibleVersion;
    public string BuildTimestamp { get; }
    public string BuildMachine { get; }
    public string SourceCommit { get; }
    public string ActionRunId { get; }

    public AboutViewModel(MainViewModel navigator) : base(navigator)
    {
        BackCommand = ReactiveCommand.Create(OnBack);
        OpenHomepageCommand = ReactiveCommand.CreateFromTask(
            () => OpenUrlAsync("https://github.com/vocoder712/OpenUtauMobile"));
        OpenLicenseCommand = ReactiveCommand.CreateFromTask(
            () => OpenUrlAsync("https://github.com/vocoder712/OpenUtauMobile/blob/dev/LICENSE"));
        OpenCreditsCommand = ReactiveCommand.CreateFromTask(
            () => OpenUrlAsync("https://github.com/vocoder712/OpenUtauMobile/graphs/contributors?all=1"));
        OpenFeedbackCommand = ReactiveCommand.CreateFromTask(
                () => OpenUrlAsync("https://github.com/vocoder712/OpenUtauMobile/blob/dev/CONTRIBUTING.md"));
        OpenCoreSourceCommand = ReactiveCommand.CreateFromTask(
            () => OpenUrlAsync("https://github.com/openutau/OpenUtau/tree/master/OpenUtau.Core"));
        OpenPluginContractCommand = ReactiveCommand.CreateFromTask(
            () => OpenUrlAsync("https://github.com/vocoder712/OpenUtauMobile/blob/dev/OpenUtauMobile.Plugin.Abstractions/README.md"));

        // 使用 typeof(...).Assembly 替代 GetEntryAssembly()，
        // 因为在 Android 等平台上 GetEntryAssembly() 可能无法正确识别入口程序集
        Assembly assembly = typeof(AboutViewModel).Assembly;

        Version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion ?? L.S("Common.Unknown");

        AssemblyMetadataAttribute[] metadata = [.. assembly.GetCustomAttributes<AssemblyMetadataAttribute>()];
        // 上游同步以“版本-短提交哈希”记录内核，版本自身可以包含连字符。
        string coreBuild = GetMetadata(metadata, "CoreVersion");
        int commitSeparator = coreBuild.LastIndexOf('-');
        CoreVersion = commitSeparator < 0 ? coreBuild : coreBuild[..commitSeparator];
        CoreCommit = commitSeparator < 0 ? null : coreBuild[(commitSeparator + 1)..];
        BuildNumber = GetMetadata(metadata, "BuildNumber");
        BuildTimestamp = GetMetadata(metadata, "BuildTimestamp");
        BuildMachine = GetMetadata(metadata, "BuildMachine");
        SourceCommit = GetMetadata(metadata, "SourceCommit");
        ActionRunId = GetMetadata(metadata, "ActionRunId");
    }

    /// <summary>根据当前状态检查更新或打开版本详情。</summary>
    internal async Task HandleUpdateClickAsync()
    {
        switch (updateState)
        {
            case UpdateState.Checking or UpdateState.UpdateDialog:
                return;
            case UpdateState.UpdateAvailable:
                SetUpdateState(UpdateState.UpdateDialog);
                try
                {
                    await OptionConfirmPopupService.ShowAsync(L.S("About.Update.Found"), AvailableUpdate!, [L.S("Common.Close")]);
                }
                finally
                {
                    SetUpdateState(UpdateState.UpdateAvailable);
                }
                return;
        }

        SetUpdateState(UpdateState.Checking);
        try
        {
            AvailableUpdate = await CheckForUpdateAsync();
            this.RaisePropertyChanged(nameof(AvailableUpdate));
            SetUpdateState(AvailableUpdate is null ? UpdateState.UpToDate : UpdateState.UpdateAvailable);
        }
        catch (NotSupportedException error)
        {
            SetUpdateState(UpdateState.Error);
            DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(error));
        }
    }

    /// <summary>应用内更新检查暂不可用。</summary>
    private static Task<string?> CheckForUpdateAsync()
    {
        throw new NotSupportedException("暂不支持应用内检查更新。");
    }

    /// <summary>发布更新状态及其对应的卡片内容。</summary>
    private void SetUpdateState(UpdateState state)
    {
        updateState = state;
        this.RaisePropertyChanged(nameof(UpdateStatusText));
        this.RaisePropertyChanged(nameof(UpdateStatusIcon));
        this.RaisePropertyChanged(nameof(HasAvailableUpdate));
        this.RaisePropertyChanged(nameof(IsCheckingUpdate));
    }

    private static string GetMetadata(AssemblyMetadataAttribute[] metadata, string key)
    {
        string? value = metadata.FirstOrDefault(attribute => attribute.Key == key)?.Value;
        return string.IsNullOrWhiteSpace(value) || value == "Unknown" ? L.S("Common.Unknown") : value;
    }

    private void OnBack()
    {
        Navigator.NavigateBack(this);
    }

    private static async Task OpenUrlAsync(string url)
    {
        ExternalUrlLaunchResult result = await ExternalUrlService.OpenAsync(url);
        if (!result.Succeeded)
        {
            ToastService.Enqueue(L.S("About.Toast.OpenLinkFailed"));
        }
    }
}
