using Avalonia.Controls;
using Avalonia.Interactivity;
using OpenUtauMobile.ViewModels;

namespace OpenUtauMobile.Controls
{
    public partial class AboutContent : UserControl
    {
        public AboutContent()
        {
            InitializeComponent();
        }

        /// <summary>将版本卡片的点击交给更新状态机处理。</summary>
        private async void OnVersionCardClick(object? sender, RoutedEventArgs e)
        {
            if (DataContext is AboutViewModel viewModel)
            {
                await viewModel.HandleUpdateClickAsync();
            }
        }

        /// <summary>预留规格卡片的点击入口。</summary>
        private void OnCardClick(object? sender, RoutedEventArgs e)
        {
        }
    }
}
