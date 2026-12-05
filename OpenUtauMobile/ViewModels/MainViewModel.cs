using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using OpenUtau.Core;
using OpenUtau.Core.Pipeline;
using OpenUtau.Core.Ustx;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.Services;
using OpenUtauMobile.Services.Dialogs;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;
using Serilog;

namespace OpenUtauMobile.ViewModels;

public class MainViewModel : ViewModelBase
{
    [Reactive] public NavigateViewModelBase CurrentViewModel { get; set; }
    private readonly Stack<NavigateViewModelBase> _navigationStack = []; // 导航栈
    private bool _externalProjectOpeningReady;
    private bool _externalProjectDrainActive;
    private bool _projectOpening;
    private readonly SemaphoreSlim _projectReader = new(1);

    public EditorViewModel? ActiveEditor => System.Linq.Enumerable.FirstOrDefault(System.Linq.Enumerable.OfType<EditorViewModel>(_navigationStack));
    private bool HasActiveSingerInstallation
    {
        get
        {
            foreach (NavigateViewModelBase viewModel in _navigationStack)
                if (viewModel is ISingerInstallationPage { IsBusy: true }) return true;
            return false;
        }
    }

    /// <summary>在当前桌面工作区准备新工程，成功后再切换。</summary>
    public Task<bool> OpenDesktopProjectAsync(ProjectOpenOptions options) =>
        OpenProjectAsync(CurrentViewModel, options, desktop: true);

    /// <summary>从当前页面读取工程，完成后才导航至编辑器。</summary>
    internal async Task<bool> OpenProjectAsync(
        NavigateViewModelBase source, ProjectOpenOptions options, bool desktop = false)
    {
        if (_projectOpening || CurrentViewModel != source || (desktop && HasActiveSingerInstallation))
        {
            DeleteProjectSource(options.Path, options.DeleteSourceAfterRead);
            return false;
        }

        _projectOpening = true;
        bool readingStarted = false;
        try
        {
            EditorViewModel? editor = ActiveEditor;
            UProject? prepared = null;
            try
            {
                if (string.IsNullOrEmpty(options.Path) && _projectReader.CurrentCount > 0)
                {
                    readingStarted = true;
                    prepared = await ReadProjectAsync(options, CancellationToken.None);
                }
                else
                {
                    await LoadingPopupService.RunAsync(L.S("Editor.LoadingProject"), async (_, cancellation) =>
                    {
                        readingStarted = true;
                        try
                        {
                            prepared = await ReadProjectAsync(options, cancellation).WaitAsync(cancellation);
                        }
                        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                        {
                            // 停止等待，临时文件由仍在运行的读取任务清理。
                        }
                    });
                }
            }
            catch (Exception exception)
            {
                Log.Error(exception, "Failed to prepare project {Path}", options.Path);
                ErrorDialogService.Show(new ErrorDialogViewModel(new ErrorMessageNotification(exception)));
                return false;
            }

            if (prepared == null || CurrentViewModel != source || editor != ActiveEditor) return false;
            if (!await ConfirmCloseAsync()) return false;
            if (CurrentViewModel != source || editor != ActiveEditor) return false;
            if (desktop && HasActiveSingerInstallation) return false;
            while (_navigationStack.Count > 1 &&
                   (ActiveEditor != null ||
                    (desktop ? CurrentViewModel is not HomeViewModel : CurrentViewModel is ISingerInstallationPage)))
            {
                if (!TryRemoveCurrentViewModel(CurrentViewModel, false)) return false;
            }
            if (desktop && ServiceHub.BeforeDesktopProjectOpenAsync != null)
                await ServiceHub.BeforeDesktopProjectOpenAsync();
            EditorViewModel replacement = new(this, options, prepared);
            OnNavigate(replacement);
            return await replacement.ProjectLoadCompletion;
        }
        finally
        {
            if (!readingStarted) DeleteProjectSource(options.Path, options.DeleteSourceAfterRead);
            _projectOpening = false;
            if (ExternalProjectOpenService.HasPendingItems) RequestExternalProjectDrain();
        }
    }

    private async Task<UProject?> ReadProjectAsync(ProjectOpenOptions options, CancellationToken cancellation)
    {
        try
        {
            // 弹窗取消后，等旧读取结束再开始下一次读取，避免同时访问共享声库。
            await _projectReader.WaitAsync(cancellation);
            try
            {
                return await EditorViewModel.PrepareProjectAsync(options, cancellation);
            }
            finally
            {
                _projectReader.Release();
            }
        }
        catch (Exception exception) when (cancellation.IsCancellationRequested)
        {
            if (exception is not OperationCanceledException)
                Log.Warning(exception, "Project read failed after cancellation {Path}", options.Path);
            return null;
        }
        finally
        {
            DeleteProjectSource(options.Path, options.DeleteSourceAfterRead);
        }
    }

    public void NavigateDesktopUtility(NavigateViewModelBase viewModel)
    {
        if (HasActiveSingerInstallation)
        {
            (viewModel as IDisposable)?.Dispose();
            return;
        }
        if (CurrentViewModel.GetType() == viewModel.GetType())
        {
            (viewModel as IDisposable)?.Dispose();
            return;
        }
        while (_navigationStack.Count > 1 && CurrentViewModel != ActiveEditor && (ActiveEditor != null || CurrentViewModel is not HomeViewModel))
        {
            if (!TryRemoveCurrentViewModel(CurrentViewModel, false)) return;
        }
        if (CurrentViewModel is HomeViewModel && viewModel is HomeViewModel) return;
        OnNavigate(viewModel);
    }

    /// <summary>确认保存后关闭当前工程，并返回编辑器下方的页面。</summary>
    public async Task CloseProjectAsync(EditorViewModel editor)
    {
        NavigateViewModelBase source = CurrentViewModel;
        if (ActiveEditor != editor || !await ConfirmCloseAsync() || CurrentViewModel != source) return;

        while (ActiveEditor != null)
        {
            if (!TryRemoveCurrentViewModel(CurrentViewModel, false)) return;
        }
        CurrentViewModel.OnNavigatedTo();
    }

    public MainViewModel()
    {
        CurrentViewModel = new SplashScreenViewModel(this);
        _navigationStack.Push(CurrentViewModel);
        UpdatePlatformDisplayState();
        ExternalProjectOpenService.RegisterConsumer(RequestExternalProjectDrain);
        // 在UI线程上调用OnNavigatedTo
        Dispatcher.UIThread.Post(() =>
        {
            CurrentViewModel.OnNavigatedTo(); // 调用导航到新视图模型时的处理逻辑
        });
    }

    /// <summary>
    /// 导航到指定的视图模型
    /// </summary>
    /// <param name="vm">目标页面实例</param>
    public void Navigate(NavigateViewModelBase vm)
    {
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            NavigateViewModelBase source = CurrentViewModel;
            if (source is SandboxFileManagerViewModel sandbox &&
                (!await sandbox.ConfirmLeaveAsync() || CurrentViewModel != source))
            {
                (vm as IDisposable)?.Dispose();
                return;
            }
            if (source is ISingerInstallationPage setup)
            {
                if (!setup.TryLeave()) { (vm as IDisposable)?.Dispose(); return; }
                await setup.CloseSessionAsync();
                if (CurrentViewModel != source) { (vm as IDisposable)?.Dispose(); return; }
                if (!TryRemoveCurrentViewModel(source, false)) { (vm as IDisposable)?.Dispose(); return; }
            }
            OnNavigate(vm);
        });
    }

    private void OnNavigate(NavigateViewModelBase vm)
    {
        CurrentViewModel = vm;
        _navigationStack.Push(vm);
        this.RaisePropertyChanged(nameof(ActiveEditor));
        UpdatePlatformDisplayState();
        CurrentViewModel.OnNavigatedTo(); // 调用导航到新视图模型时的处理逻辑
    }

    /// <summary>
    /// 导航回上一个视图模型
    /// </summary>
    /// <param name="caller">调用者视图模型</param>
    public void NavigateBack(NavigateViewModelBase caller)
    {
        // 在UI线程上调用OnNavigateBack
        Dispatcher.UIThread.InvokeAsync(() => OnNavigateBackAsync(caller));
    }

    private async Task OnNavigateBackAsync(NavigateViewModelBase caller)
    {
        if (CurrentViewModel != caller) return;
        if (caller is SandboxFileManagerViewModel sandbox && !await sandbox.ConfirmLeaveAsync()) return;
        if (caller is ISingerInstallationPage setup)
        {
            if (!setup.TryLeave()) return;
            await setup.CloseSessionAsync();
        }
        TryRemoveCurrentViewModel(caller, notifyRevealedViewModel: true);
    }

    private bool TryRemoveCurrentViewModel(NavigateViewModelBase caller, bool notifyRevealedViewModel)
    {
        if (_navigationStack.Count <= 1 || _navigationStack.Peek() != caller)
        {
            return false;
        }
        if (caller is ISingerInstallationPage { IsSessionClosed: false }) return false;
        // 同步导航调用不能直接移除仍有任务或弹窗的沙箱页。
        if (caller is SandboxFileManagerViewModel { CanDetach: false }) return false;

        ViewModelBase popped = _navigationStack.Pop();
        if (popped is IDisposable disposable)
        {
            disposable.Dispose();
        }

        if (popped is EditorViewModel)
        {
            // 编辑器出栈即卸载工程，在显示下一页前清理旧工程的渲染和文档状态。
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(OpenUtau.Core.Format.Ustx.Create()));
        }

        CurrentViewModel = _navigationStack.Peek();
        this.RaisePropertyChanged(nameof(ActiveEditor));
        UpdatePlatformDisplayState();
        if (notifyRevealedViewModel)
        {
            CurrentViewModel.OnNavigatedTo();
        }

        return true;
    }

    /// <summary>
    /// 完成启动导航，并允许处理启动期间收到的外部工程请求。
    /// </summary>
    public void CompleteStartup(HomeViewModel homeViewModel)
    {
        void Complete()
        {
            OnNavigate(homeViewModel);
            _externalProjectOpeningReady = true;
            RequestExternalProjectDrain();
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            Complete();
        }
        else
        {
            Dispatcher.UIThread.Post(Complete);
        }
    }

    private void RequestExternalProjectDrain()
    {
        Dispatcher.UIThread.Post(() => _ = DrainExternalProjectItemsAsync());
    }

    private async Task DrainExternalProjectItemsAsync()
    {
        if (!_externalProjectOpeningReady || _externalProjectDrainActive || _projectOpening)
        {
            return;
        }

        _externalProjectDrainActive = true;
        try
        {
            while (ExternalProjectOpenService.TryDequeue(out ExternalProjectOpenItem? item))
            {
                try
                {
                    switch (item)
                    {
                        case ExternalProjectOpenRequest request:
                            await OpenExternalProjectAsync(request);
                            break;
                        case ExternalProjectOpenFailure failure:
                            ShowExternalProjectError(failure.Exception);
                            break;
                    }
                }
                catch (Exception exception)
                {
                    Log.Error(exception, "Failed to handle external project request");
                    ShowExternalProjectError(exception);
                }
            }
        }
        finally
        {
            _externalProjectDrainActive = false;
            if (_externalProjectOpeningReady && ExternalProjectOpenService.HasPendingItems)
            {
                RequestExternalProjectDrain();
            }
        }
    }

    private async Task OpenExternalProjectAsync(ExternalProjectOpenRequest request)
    {
        NavigateViewModelBase source = CurrentViewModel;
        bool desktop = ServiceHub.UseDesktopFileWorkflows;
        if (desktop && source is SandboxFileManagerViewModel sandbox)
        {
            bool canLeave = false;
            try
            {
                canLeave = await sandbox.ConfirmLeaveAsync() && CurrentViewModel == source;
                if (!canLeave) return;
            }
            finally
            {
                if (!canLeave) DeleteProjectSource(request.LocalPath, request.DeleteSourceAfterRead);
            }
        }

        ProjectOpenKind kind = desktop && !request.DeleteSourceAfterRead &&
                               Path.GetExtension(request.LocalPath).Equals(".ustx", StringComparison.OrdinalIgnoreCase)
            ? ProjectOpenKind.Normal : ProjectOpenKind.ExternalCopy;
        await OpenProjectAsync(source, new(request.LocalPath, kind, request.DeleteSourceAfterRead), desktop);
    }

    private static void DeleteProjectSource(string path, bool deleteAfterRead)
    {
        if (!deleteAfterRead || string.IsNullOrEmpty(path))
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch (Exception exception)
        {
            Log.Warning(exception, "Failed to delete external project cache {Path}", path);
        }
    }

    private static void ShowExternalProjectError(Exception exception)
    {
        ErrorDialogService.Show(new ErrorDialogViewModel(new ErrorMessageNotification(exception)));
    }

    /// <summary>将当前页面类型同步给平台显示服务。</summary>
    private void UpdatePlatformDisplayState()
    {
        ServiceHub.PlatformDisplayService?.SetEditorActive(CurrentViewModel is EditorViewModel);
    }

    public void OnBackRequested()
    {
        if (_navigationStack.Count > 1)
        {
            CurrentViewModel.OnBackRequested(); // 调用当前视图模型的返回事件处理逻辑
        }
        else // 没有上一页了，退出应用
        {
            _ = AppService.ExitApplication();
        }
    }

    /// <summary>供需要同步决策的平台判断离开页面前是否应提示用户。</summary>
    public bool RequiresCloseConfirmation => HasActiveSingerInstallation ||
        (CurrentViewModel is SandboxFileManagerViewModel sandbox && (sandbox.IsBusy || sandbox.NeedsPersistence)) ||
        ActiveEditor?.RequiresCloseConfirmation == true;

    /// <summary>
    /// 确认当前页面和工程是否可以关闭或被替换。
    /// </summary>
    /// <returns>当前工程允许退出时返回 true。</returns>
    public async Task<bool> ConfirmCloseAsync()
    {
        NavigateViewModelBase source = CurrentViewModel;
        if (source is ISingerInstallationPage setup)
        {
            if (!setup.TryLeave()) return false;
            await setup.CloseSessionAsync();
            if (CurrentViewModel != source) return false;
        }
        if (HasActiveSingerInstallation) return false;
        if (source is SandboxFileManagerViewModel sandbox &&
            (!await sandbox.ConfirmLeaveAsync() || CurrentViewModel != source)) return false;
        if (ActiveEditor is EditorViewModel editorViewModel)
        {
            // 缓存当前工程和修订版本引用
            UProject project = DocManager.Inst.Project;
            DocRevision revision = DocManager.Inst.Revision;
            bool confirmed = await editorViewModel.ConfirmExitAsync();

            // 弹窗等待期间可能替换工程或提交新修改，旧确认不能授权关闭新状态。
            return confirmed && !HasActiveSingerInstallation && ActiveEditor == editorViewModel && _navigationStack.Contains(editorViewModel) &&
                   ReferenceEquals(project, DocManager.Inst.Project) && revision == DocManager.Inst.Revision;
        }
        return true;
    }
}
