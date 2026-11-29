using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shapes;

namespace LinkPocket.Views;

/// <summary>
/// 修正默认 ScrollViewer 模板右下角的色块：两条滚动条交汇处那块 <see cref="Rectangle"/> 固定使用
/// <c>SystemColors.ControlBrush</c>（浅灰白），而主题里的滚动条是透明的——于是只剩一块与周围底色
/// 割裂的白。附加本行为后，把角块 Fill 绑回 ScrollViewer 的 <see cref="Control.Background"/>
/// （通常为 null → 透明，露出与滚动条相同的底）；模板本身不动，主题改背景时角块自动跟随。
/// </summary>
public static class ScrollViewerCorner
{
    public static readonly DependencyProperty MatchBackgroundProperty = DependencyProperty.RegisterAttached(
        "MatchBackground", typeof(bool), typeof(ScrollViewerCorner),
        new PropertyMetadata(false, OnMatchBackgroundChanged));

    public static void SetMatchBackground(DependencyObject element, bool value)
        => element.SetValue(MatchBackgroundProperty, value);

    public static bool GetMatchBackground(DependencyObject element)
        => (bool)element.GetValue(MatchBackgroundProperty);

    private static void OnMatchBackgroundChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ScrollViewer viewer) return;

        if ((bool)e.NewValue) viewer.Loaded += OnLoaded;
        else viewer.Loaded -= OnLoaded;
    }

    private static void OnLoaded(object sender, RoutedEventArgs e)
    {
        var viewer = (ScrollViewer)sender;
        viewer.Loaded -= OnLoaded;

        // 默认模板的视觉根是 Grid：内容呈现器、两条滚动条与右下角 Rectangle 都是它的直接子级。
        if (VisualTreeHelper.GetChildrenCount(viewer) == 0) return;
        if (VisualTreeHelper.GetChild(viewer, 0) is not Panel root) return;

        foreach (UIElement child in root.Children)
        {
            if (child is not Rectangle corner) continue;
            corner.SetBinding(Shape.FillProperty,
                new Binding(nameof(Control.Background)) { Source = viewer });
        }
    }
}