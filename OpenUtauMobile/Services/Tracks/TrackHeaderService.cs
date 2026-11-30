using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using OpenUtau.Api;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtauMobile.Controls;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.Services.Dialogs;
using OpenUtauMobile.ViewModels;

namespace OpenUtauMobile.Services.Tracks;

public class TrackHeaderService : ITrackHeaderService
{
    private static TrackHeaderService? _inst;

    public static TrackHeaderService Inst
    {
        get
        {
            if (_inst == null)
            {
                _inst = new TrackHeaderService();
            }

            return _inst;
        }
    }

    public async Task<SingerPickerResult?> PickSingerAsync(USinger? currentSinger = null)
    {
        if (ServiceHub.DesktopSingerPicker != null)
            return await ServiceHub.DesktopSingerPicker(currentSinger) is { } singer ? new SingerPickerResult(singer) : null;
        using SingerPickerViewModel picker = new();
        return await PopupService.Show<SingerPickerResult>(new SingerPickerPopup(), picker);
    }

    /// <summary>清空轨道歌手，并在撤销时恢复原有的歌手和渲染设置。</summary>
    internal static void ClearSinger(UProject project, UTrack track)
    {
        if (track.Singer != null)
        {
            DocManager manager = DocManager.Inst;
            manager.StartUndoGroup("Picker.Singer.Clear");
            try
            {
                // 撤销按相反顺序执行，须先恢复歌手再校验原渲染器。
                manager.ExecuteCmd(new TrackChangeRenderSettingCommand(project, track, track.RendererSettings));
                manager.ExecuteCmd(new TrackChangeSingerCommand(project, track, null!));
            }
            catch
            {
                manager.RollBackUndoGroup();
                throw;
            }
            finally
            {
                manager.EndUndoGroup();
            }
        }
        ToastService.Enqueue(string.Format(L.S("Picker.Singer.Cleared"), track.TrackName));
    }

    public Task<Phonemizer?> PickPhonemizerAsync() => PickPhonemizerAsync(null);

    public async Task<Phonemizer?> PickPhonemizerAsync(string? currentName, Control? anchor = null)
    {
        try
        {
            PhonemizerPickerResult? result = await PhonemizerPickerService.PickAsync(new(CurrentName: currentName, Anchor: anchor));
            if (result?.Factory is not { } factory) return null;
            Phonemizer? prepared = null;
            await TrackPreparationService.Inst.RunAsync(async loading =>
            {
                loading.SetIndeterminate(L.S("TrackPreparation.Phonemizer"));
                prepared = await Task.Run(factory.Create);
            });
            return prepared;
        }
        catch (System.Exception exception)
        {
            Serilog.Log.Error(exception, "Failed to create selected phonemizer");
            ErrorDialogService.Show(new ErrorDialogViewModel(new OpenUtau.Core.ErrorMessageNotification(exception)));
            return null;
        }
    }

    public async Task<RendererSettingsSelection?> PickRendererAsync(UProject project, UTrack track)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            using RendererPickerViewModel vm = new(project, track);
            return await PopupService.Show<RendererSettingsSelection?>(new RendererPickerPopup(), vm);
        });
    }

    public async Task<string?> PickRendererNameAsync(string[] supportedRenderers)
    {
        if (supportedRenderers.Length == 0) return null;
        if (ServiceHub.DesktopRendererPicker != null) return await ServiceHub.DesktopRendererPicker(supportedRenderers);
        return await Dispatcher.UIThread.InvokeAsync(() =>
        {
            OptionConfirmPopupViewModel vm = new(L.S("TrackSettings.Renderer"), string.Empty,
                supportedRenderers.Select(renderer => new[] { new OptionConfirmOption(renderer, renderer) }));
            return PopupService.Show<string?>(new OptionConfirmPopup(), vm);
        });
    }

    public async Task<string?> PickTrackNameAsync(string currentName)
    {
        if (ServiceHub.DesktopTrackNamePicker != null) return await ServiceHub.DesktopTrackNamePicker(currentName);
        return await Dispatcher.UIThread.InvokeAsync(() =>
            TextInputPopupService.ShowAsync(L.S("Picker.TrackRename.Title"), string.Empty,
                L.S("Picker.TrackRename.Placeholder"), currentName,
                name => string.IsNullOrWhiteSpace(name) ? L.S("TrackRename.Toast.Empty") : null));
    }

    public async Task<string?> PickTrackColorAsync(string currentColorName)
    {
        return await Dispatcher.UIThread.InvokeAsync(() =>
            PopupService.Show<string?>(new TrackColorPickerPopup(),
                new TrackColorPickerPopupViewModel(currentColorName)));
    }

    public Task ShowTrackSettingsAsync(UTrack track) => TrackSettingsService.Inst.ShowAsync(track);
}
