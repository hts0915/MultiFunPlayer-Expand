using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace MultiFunPlayer.UI.Controls.Views;

internal partial class AudioReactiveView : UserControl
{
    public static readonly DependencyProperty StatusContentProperty =
        DependencyProperty.Register(nameof(StatusContent), typeof(object),
            typeof(AudioReactiveView), new FrameworkPropertyMetadata(null));

    public object StatusContent
    {
        get => GetValue(StatusContentProperty);
        set => SetValue(StatusContentProperty, value);
    }

    public static readonly DependencyProperty StatusForegroundProperty =
        DependencyProperty.Register(nameof(StatusForeground), typeof(Brush),
            typeof(AudioReactiveView), new FrameworkPropertyMetadata(SystemColors.ControlTextBrush));

    public Brush StatusForeground
    {
        get => (Brush)GetValue(StatusForegroundProperty);
        set => SetValue(StatusForegroundProperty, value);
    }

    public AudioReactiveView()
    {
        InitializeComponent();

        // 复用 PluginView 统一标签页状态副标题绑定（View.StatusContent / View.StatusForeground）
        SetBinding(StatusContentProperty, new Binding("TabStatusContent") { Mode = BindingMode.OneWay });
        SetBinding(StatusForegroundProperty, new Binding("TabStatusForeground") { Mode = BindingMode.OneWay });
    }
}
