using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using LinkPocket.Views;
using Xunit;

namespace LinkPocket.App.Tests;

/// <summary>
/// 滚动条交汇角的底色：默认 ScrollViewer 模板在右下角画一块系统灰白（SystemColors.ControlBrush），
/// 主题里的滚动条却是透明的——这块白会与周围底色割裂。角块 Fill 必须跟随 ScrollViewer 背景。
/// </summary>
public class ScrollViewerCornerTests
{
    [Fact]
    public Task 角块跟随背景色而不是系统灰()
        => StaPump.RunAsync(async () =>
        {
            var viewer = new ScrollViewer
            {
                Width = 240,
                Height = 140,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new Border { Width = 900, Height = 700 },
            };
            ScrollViewerCorner.SetMatchBackground(viewer, true);

            var window = new Window
            {
                Width = 260,
                Height = 180,
                Left = -32000,
                Top = -32000,
                WindowStyle = WindowStyle.None,
                ShowInTaskbar = false,
                ShowActivated = false,
                Content = viewer,
            };
            window.Show();
            await Task.Yield();
            StaPump.PumpFor(50);

            try
            {
                var root = Assert.IsAssignableFrom<Panel>(VisualTreeHelper.GetChild(viewer, 0));
                var corner = root.Children.OfType<Rectangle>().FirstOrDefault();
                Assert.NotNull(corner);

                // Background 为空 → 角块透明，露出与滚动条相同的底色
                Assert.Null(corner!.Fill);

                viewer.Background = Brushes.MistyRose;
                StaPump.PumpFor(20);
                var brush = Assert.IsType<SolidColorBrush>(corner.Fill);
                Assert.Equal(Brushes.MistyRose.Color, brush.Color);
            }
            finally
            {
                window.Close();
            }
        });
}