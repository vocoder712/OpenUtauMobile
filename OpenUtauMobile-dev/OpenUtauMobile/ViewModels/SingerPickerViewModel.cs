using System;
using System.Reactive;
using DynamicData.Binding;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtauMobile.Helpers;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;

namespace OpenUtauMobile.ViewModels;

/// <summary>歌手选择结果。结果中的空歌手表示主动清空。</summary>
public sealed record SingerPickerResult(USinger? Singer);

/// <summary>歌手选择弹窗。取消时不返回选择结果。</summary>
public class SingerPickerViewModel : PopupViewModelBase, IDisposable
{
    [Reactive] public ObservableCollectionExtended<USinger> Singers { get; set; } = [];
    [Reactive] public bool IsLoading { get; set; } = true;

    /// <summary>选中歌手命令：触发关闭并返回该歌手。</summary>
    public ReactiveCommand<USinger, Unit> SelectSingerCommand { get; }

    /// <summary>关闭弹窗并返回清空歌手的结果。</summary>
    public ReactiveCommand<Unit, Unit> ClearSingerCommand { get; }

    /// <summary>取消命令：返回 null。</summary>
    public ReactiveCommand<Unit, Unit> CancelCommand { get; }

    public SingerPickerViewModel()
    {
        SelectSingerCommand = ReactiveCommand.Create<USinger>(singer =>
        {
            if (SingerManager.Inst.Singers.TryGetValue(singer.Id, out USinger? current)) RaiseClose(new SingerPickerResult(current));
        });

        ClearSingerCommand = ReactiveCommand.Create(() => { RaiseClose(new SingerPickerResult(null)); });
        CancelCommand = ReactiveCommand.Create(() => { RaiseClose(null); });

        Services.SingerPlugins.SingerDiscoveryService.Instance.Changed += LoadSingers;
        LoadSingers();
    }

    /// <summary>在 UI 线程读取已完成的目录，避免后台枚举可变字典。</summary>
    private void LoadSingers()
    {
        Singers.Load(SingerListHelper.GetOrderedSingers());
        IsLoading = false;
    }

    public void Dispose()
    {
        Services.SingerPlugins.SingerDiscoveryService.Instance.Changed -= LoadSingers;
        SelectSingerCommand.Dispose();
        ClearSingerCommand.Dispose();
        CancelCommand.Dispose();
    }

    public override void RequestBack()
    {
        RaiseClose(null);
    }
}
