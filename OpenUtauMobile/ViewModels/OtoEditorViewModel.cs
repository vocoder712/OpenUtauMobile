using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;
using Serilog;

namespace OpenUtauMobile.ViewModels;

/// <summary>UTAU 声库的 Oto 参数编辑页。</summary>
public sealed class OtoEditorViewModel : NavigateViewModelBase, IDisposable
{
    private readonly USinger singer;
    private readonly UOto[] allOtos;
    private UOto? tracked;

    /// <summary>页面标题。</summary>
    public string Title => "编辑 Oto";

    /// <summary>当前筛选后的条目。</summary>
    public ObservableCollection<UOto> Otos { get; } = [];

    /// <summary>搜索文本，按别名或文件名过滤。</summary>
    [Reactive] public string SearchText { get; set; } = string.Empty;

    /// <summary>当前选中的条目。</summary>
    [Reactive] public UOto? SelectedOto { get; set; }

    /// <summary>列表计数提示，空结果时给出说明。</summary>
    [Reactive] public string ResultSummary { get; private set; } = string.Empty;

    /// <summary>是否有未保存的修改。</summary>
    [Reactive] public bool IsDirty { get; private set; }

    /// <summary>返回上一页；有修改时先保存。</summary>
    public ReactiveCommand<Unit, Unit> BackCommand { get; }

    /// <summary>保存到 oto.ini。</summary>
    public ReactiveCommand<Unit, Unit> SaveCommand { get; }

    /// <summary>试听当前条目。</summary>
    public ReactiveCommand<Unit, Unit> PreviewCommand { get; }

    public OtoEditorViewModel(MainViewModel navigator, USinger singer) : base(navigator)
    {
        this.singer = singer;
        // 经典声库的 oto 是懒加载的，先确保解析完成再取列表。
        try
        {
            singer.EnsureLoaded();
        }
        catch (Exception exception)
        {
            Log.Warning(exception, "加载声库 oto 失败 {Singer}", singer.Name);
        }
        allOtos = [.. singer.Otos ?? []];
        BackCommand = ReactiveCommand.Create(OnBack);
        SaveCommand = ReactiveCommand.Create(Save, this.WhenAnyValue(model => model.IsDirty));
        PreviewCommand = ReactiveCommand.Create(() =>
        {
            if (SelectedOto != null)
            {
                Services.OtoPreviewPlayer.Play(SelectedOto);
            }
        });
        this.WhenAnyValue(model => model.SearchText).Subscribe(_ => ApplyFilter());
        this.WhenAnyValue(model => model.SelectedOto).Subscribe(TrackSelected);
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        string key = SearchText?.Trim() ?? string.Empty;
        Otos.Clear();
        foreach (UOto oto in allOtos)
        {
            if (key.Length == 0 || Matches(oto, key))
            {
                Otos.Add(oto);
            }
        }
        if (SelectedOto == null || !Otos.Contains(SelectedOto))
        {
            SelectedOto = Otos.FirstOrDefault();
        }
        ResultSummary = Otos.Count == 0
            ? (allOtos.Length == 0 ? "该声库没有解析到 oto 条目" : "没有匹配的条目，试试音素名（如 a、ka）")
            : $"共 {Otos.Count} 条";
    }

    /// <summary>按别名、音素、文件名和检索词匹配，忽略大小写。</summary>
    private static bool Matches(UOto oto, string key)
    {
        if (oto.Alias.Contains(key, StringComparison.OrdinalIgnoreCase) ||
            oto.Phonetic.Contains(key, StringComparison.OrdinalIgnoreCase) ||
            oto.DisplayFile.Contains(key, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        foreach (string term in oto.SearchTerms ?? [])
        {
            if (term.Contains(key, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>只跟踪当前条目的属性变化，避免整库订阅。</summary>
    private void TrackSelected(UOto? oto)
    {
        if (tracked != null)
        {
            tracked.PropertyChanged -= OnOtoChanged;
        }
        tracked = oto;
        if (tracked != null)
        {
            tracked.PropertyChanged += OnOtoChanged;
        }
    }

    private void OnOtoChanged(object? sender, PropertyChangedEventArgs e)
    {
        IsDirty = true;
    }

    private void Save()
    {
        try
        {
            singer.Save();
            IsDirty = false;
            DocManager.Inst.ExecuteCmd(new OtoChangedNotification());
        }
        catch (Exception exception)
        {
            Log.Error(exception, "保存 oto 失败 {Singer}", singer.Name);
            DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(exception));
        }
    }

    private void OnBack()
    {
        if (IsDirty)
        {
            Save();
        }
        Navigator.NavigateBack(this);
    }

    /// <summary>释放订阅。</summary>
    public void Dispose()
    {
        TrackSelected(null);
        BackCommand.Dispose();
        SaveCommand.Dispose();
        PreviewCommand.Dispose();
    }
}
