using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using IconPacks.Avalonia.PhosphorIcons;
using OpenUtau.Core.Ustx;
using OpenUtauMobile.Controls;
using OpenUtauMobile.Tools;

namespace OpenUtauMobile.DesktopUI.Views
{
    /// <summary>歌手下拉项共用头像与名称布局，头像进入视口时读取。</summary>
    internal sealed class DesktopSingerItem : UserControl
    {
        private readonly AsyncAvatarImage _avatar = new() { Name = "SingerAvatarImage", Stretch = Stretch.UniformToFill };
        private readonly PackIconPhosphorIcons _placeholder = new() { Name = "SingerAvatarPlaceholder", Kind = PackIconPhosphorIconsKind.User, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        public DesktopSingerItem(USinger? singer, double portraitSize = 40)
        {
            _avatar.DataContext = singer;
            _avatar.PropertyChanged += (_, change) =>
            {
                if (change.Property == Image.SourceProperty) _placeholder.IsVisible = _avatar.Source == null;
            };
            _avatar.Width = _avatar.Height = portraitSize;
            _placeholder.Width = _placeholder.Height = portraitSize / 2;
            Grid row = new() { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 12 };
            Border portrait = new() { Width = portraitSize, Height = portraitSize, CornerRadius = new Avalonia.CornerRadius(8), ClipToBounds = true, Child = new Panel { Children = { _placeholder, _avatar } } };
            DesktopUi.Paint(portrait, Border.BackgroundProperty, "Sem.Color.SurfaceContainerHighest");
            DesktopUi.Paint(_placeholder, ForegroundProperty, "Sem.Color.OnSurfaceVariant");
            row.Children.Add(portrait);
            StackPanel text = new() { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            if (singer == null)
            {
                TextBlock empty = DesktopUi.Label("TrackSettings.Singer");
                DesktopUi.Paint(empty, TextBlock.ForegroundProperty, "Sem.Color.OnSurfaceVariant");
                text.Children.Add(empty);
            }
            else
            {
                text.Children.Add(new TextBlock { Text = singer.LocalizedName, TextTrimming = TextTrimming.CharacterEllipsis });
                TextBlock type = new() { Text = SingerTypeToLabelConverter.Instance.Convert(singer.SingerType, typeof(string), null, CultureInfo.CurrentCulture) as string, FontSize = 12 };
                DesktopUi.Paint(type, TextBlock.ForegroundProperty, "Sem.Color.OnSurfaceVariant");
                text.Children.Add(type);
            }
            Grid.SetColumn(text, 1); row.Children.Add(text);
            Content = row;
        }
    }
}
