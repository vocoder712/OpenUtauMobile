using System;
using System.Linq;
using System.Reactive;
using System.Text;
using System.Threading.Tasks;
using OpenUtau.Core;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.Services;
using OpenUtauMobile.Services.Dialogs;
using ReactiveUI;

namespace OpenUtauMobile.ViewModels;

/// <summary>
/// 全局错误弹窗的 ViewModel。
/// 由 <see cref="OpenUtau.Core.ErrorMessageNotification"/> 的内容构造。
/// </summary>
public class ErrorDialogViewModel : PopupViewModelBase
{
    // 报错和用户点击复制之间可能相隔很久。
    private readonly DateTimeOffset errorTime = DateTimeOffset.Now;

    public string Title { get; } = L.S("ErrorDialog.Title");
    public string Message { get; }
    public string Detail { get; }
    /// <summary>详情展示和复制共用的完整报告，保留所有内部异常与堆栈。</summary>
    public string ReportText { get; }
    public bool HasDetail => !string.IsNullOrWhiteSpace(Detail);
    public bool HasMissingPackage { get; }

    public ReactiveCommand<Unit, Unit> CloseCommand { get; }
    public ReactiveCommand<Unit, Unit> CopyCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenDependencyManagerCommand { get; }

    public ErrorDialogViewModel(ErrorMessageNotification notification)
    {
        // 渲染任务可能包裹单一异常；多项失败仍保留整体错误，避免隐藏其他原因。
        Exception? error = notification.e;
        while (error is AggregateException aggregate && aggregate.InnerExceptions.Count == 1)
        {
            error = aggregate.InnerExceptions[0];
        }
        // 提取友好摘要；只有上游明确的缺包元数据才显示依赖管理入口。
        if (error is MessageCustomizableException mce)
        {
            string[] packages = mce.TranslatableMessage == "<translate:packages.errors.missing>"
                ? mce.Replaces?.OfType<string>().Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToArray() ?? []
                : [];
            HasMissingPackage = packages.Length > 0;
            Message = HasMissingPackage
                ? string.Format(L.S("ErrorDialog.MissingPackage"), string.Join(", ", packages))
                : string.IsNullOrWhiteSpace(mce.Message) ? mce.SubstanceException.Message : mce.Message;
            Detail = mce.ShowStackTrace ? mce.SubstanceException.ToString() : string.Empty;
        }
        else if (notification.e != null)
        {
            Message = string.IsNullOrWhiteSpace(notification.message)
                ? error!.Message
                : notification.message;
            Detail = error!.ToString();
        }
        else
        {
            Message = string.IsNullOrWhiteSpace(notification.message)
                ? L.S("ErrorDialog.UnknownError")
                : notification.message;
            Detail = string.Empty;
        }

        StringBuilder report = new();
        report.AppendLine(Title);
        report.AppendLine(Message);
        if (HasDetail)
        {
            report.AppendLine();
            report.Append(Detail);
        }
        ReportText = report.ToString();

        CloseCommand = ReactiveCommand.Create(RequestBack);
        CopyCommand = ReactiveCommand.CreateFromTask(CopyErrorAsync);
        OpenDependencyManagerCommand = ReactiveCommand.Create(() =>
        {
            if (!HasMissingPackage) return;
            RequestBack();
            ErrorDialogService.OpenDependencyManager();
        });
    }

    /// <summary>在完整报告前附加系统和构建信息，仅用于复制。</summary>
    private async Task CopyErrorAsync()
    {
        string report = $"""
            Error Time: {errorTime:yyyy-MM-dd HH:mm:ss zzz}
            OS: {AppLogging.SystemInfo.Type}
            OS Version: {AppLogging.SystemInfo.Version}
            CPU: {AppLogging.SystemInfo.Architecture}
            OPUM Version: {AppLogging.AppVersion}
            Build: {AppLogging.BuildNumber}

            {ReportText}
            """;
        bool copied = await ServiceHub.ClipboardService.SetTextAsync(report);
        ToastService.Enqueue(L.S(copied
            ? "ErrorDialog.CopySucceeded"
            : "ErrorDialog.CopyFailed"));
    }

    public override void RequestBack()
    {
        RaiseClose(null);
    }
}
