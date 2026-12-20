using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using OpenUtau.Core.Ustx;
using OpenUtauMobile.Services.SingerPlugins;

namespace OpenUtauMobile.Controls;

/// <summary>
/// 歌手列表控件。负责展示歌手卡片，点击时触发 <see cref="SelectSingerCommand"/>。
/// 数据源通过 <see cref="Singers"/> 属性注入，命令由宿主（管理页 / 弹窗）分别绑定不同语义。
/// </summary>
public partial class SingerList : UserControl
{
    private INotifyCollectionChanged? _subscribedSingers;
    private bool _attached;
    #region 数据源
    public static readonly StyledProperty<IEnumerable<USinger>?> SingersProperty =
        AvaloniaProperty.Register<SingerList, IEnumerable<USinger>?>(nameof(Singers));
    #endregion

    public IEnumerable<USinger>? Singers
    {
        get => GetValue(SingersProperty);
        set => SetValue(SingersProperty, value);
    }

    public static readonly StyledProperty<ICommand?> SelectSingerCommandProperty =
        AvaloniaProperty.Register<SingerList, ICommand?>(nameof(SelectSingerCommand));

    public ICommand? SelectSingerCommand
    {
        get => GetValue(SelectSingerCommandProperty);
        set => SetValue(SelectSingerCommandProperty, value);
    }

    public SingerList()
    {
        InitializeComponent();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SingersProperty)
        {
            SubscribeToSingers();
            RefreshFilters();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        SubscribeToSingers();
        RefreshFilters();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        SubscribeToSingers();
        base.OnDetachedFromVisualTree(e);
    }

    private void SubscribeToSingers()
    {
        if (_subscribedSingers != null)
        {
            _subscribedSingers.CollectionChanged -= OnSingersChanged;
        }
        _subscribedSingers = _attached ? Singers as INotifyCollectionChanged : null;
        if (_subscribedSingers != null)
        {
            _subscribedSingers.CollectionChanged += OnSingersChanged;
        }
    }

    private void OnSingersChanged(object? sender, NotifyCollectionChangedEventArgs e) => RefreshFilters();

    private void OnSearchTextChanged(object? sender, TextChangedEventArgs e) => RefreshSearch();

    private void OnFilterClicked(object? sender, RoutedEventArgs e) => RefreshSearch();

    /// <summary>从完整歌手列表生成可用筛选项，并保留仍可用的选择。</summary>
    private void RefreshFilters()
    {
        IEnumerable<USinger> singers = Singers ?? [];
        SingerFavoritesFilter.IsVisible = singers.Any(singer => singer.IsFavourite);

        var registeredTypes = SingerPluginService.Registry.Snapshot.TypesByBridge;
        USingerType[] types = [.. singers.Select(singer => singer.SingerType)
            .Distinct().Where(registeredTypes.ContainsKey).Order()];
        RadioButton[] typeChips = [.. SingerFilters.Children.OfType<RadioButton>().Where(chip => chip.Tag is USingerType)];
        if (!types.SequenceEqual(typeChips.Select(chip => (USingerType)chip.Tag!)))
        {
            object? selectedType = typeChips.FirstOrDefault(chip => chip.IsChecked == true)?.Tag;
            foreach (RadioButton chip in typeChips)
            {
                SingerFilters.Children.Remove(chip);
            }
            foreach (USingerType type in types)
            {
                RadioButton chip = new() { Tag = type, Content = SingerTypePresentation.Name(type) };
                chip.Click += OnFilterClicked;
                SingerFilters.Children.Add(chip);
                if (Equals(selectedType, type))
                {
                    chip.IsChecked = true;
                }
            }
        }

        if (!SingerFilters.Children.OfType<RadioButton>().Any(chip => chip.IsVisible && chip.IsChecked == true))
        {
            SingerAllFilter.IsChecked = true;
        }
        RefreshSearch();
    }

    /// <summary>同时应用当前单选筛选项和搜索词。</summary>
    private void RefreshSearch()
    {
        bool favoritesOnly = SingerFavoritesFilter.IsChecked == true;
        object? selectedType = SingerFilters.Children.OfType<RadioButton>()
            .FirstOrDefault(chip => chip.IsChecked == true)?.Tag;
        string query = SingerSearch.Text ?? string.Empty;
        // 与桌面一致，按本地化名称、标识和作者进行不区分大小写的匹配。
        USinger[] filtered = [.. (Singers ?? []).Where(singer =>
            (!favoritesOnly || singer.IsFavourite) &&
            (selectedType is not USingerType type || singer.SingerType == type) &&
            (singer.LocalizedName + " " + singer.Id + " " + singer.Author)
                .Contains(query, StringComparison.CurrentCultureIgnoreCase))];
        SingerItemsControl.ItemsSource = filtered;
        SingerEmptyMessage.IsVisible = (query.Length > 0 || SingerAllFilter.IsChecked != true) && filtered.Length == 0;
    }
}
