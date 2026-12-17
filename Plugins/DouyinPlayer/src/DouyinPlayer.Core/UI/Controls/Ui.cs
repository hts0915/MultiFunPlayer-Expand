using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace DouyinPlayer.Core.UI;

internal static class Ui
{
    internal static SolidColorBrush Brush(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }
    internal static void Theme(FrameworkElement control) =>
        control.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/DouyinPlayer.Core;component/UI/Themes/DouyinDarkTheme.xaml", UriKind.Relative) });
    internal static Button Button(string text, Action onClick)
    {
        var b = new Button { Content = text };
        b.Click += (_, _) => onClick();
        return b;
    }
    internal static BitmapImage? Image(string? path)
    {
        if (path == null) return null;
        try
        {
            using var file = File.OpenRead(path);
            var img = new BitmapImage();
            img.BeginInit();
            img.StreamSource = file;
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.EndInit();
            img.Freeze();
            return img;
        }
        catch (Exception e) when (e is IOException or NotSupportedException or UnauthorizedAccessException) { return null; }
    }
    internal static string Time(double seconds) => TimeSpan.FromSeconds(Math.Max(0, seconds)).ToString(seconds >= 3600 ? @"hh\:mm\:ss" : @"mm\:ss");
    internal static Window Dialog(Window owner, string title, Panel body)
    {
        var dialog = new Window
        {
            Title = title,
            Owner = owner,
            Width = 480,
            Height = 410,
            MinWidth = 360,
            MinHeight = 240,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brush("#14151B"),
            Foreground = Brushes.White,
            FontFamily = new("Microsoft YaHei UI"),
            Content = new ScrollViewer { Content = body, Padding = new(18), VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
        };
        Theme(dialog);
        return dialog;
    }
    internal static string? FolderPicker(Window owner)
    {
        var picker = new OpenFolderDialog { Title = "选择本地视频目录" };
        return picker.ShowDialog(owner) == true ? picker.FolderName : null;
    }
    internal static void AddMenu(this ContextMenu menu, string title, Action action)
    {
        var item = new MenuItem { Header = title };
        item.Click += (_, _) => action();
        menu.Items.Add(item);
    }
}
