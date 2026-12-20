using System.Windows.Controls.Primitives;
using System.Windows.Media.Animation;

namespace DouyinPlayer.Core.UI;

public sealed class DouyinHeatmapSeekBar : FrameworkElement
{
    static readonly Brush[] Colors = new[] { "#33FFFFFF", "#1E88E5", "#43A047", "#FDD835", "#FB8C00", "#FE2C55" }.Select(Ui.Brush).ToArray();
    static readonly Pen Range = new(Ui.Brush("#88FFFFFF"), 1.4);
    static readonly Pen Progress = new(Brushes.White, 2);
    static readonly Pen Marker = new(Brushes.White, 1);
    static readonly DependencyProperty Expansion = DependencyProperty.Register("Expansion", typeof(double), typeof(DouyinHeatmapSeekBar), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));
    readonly ToolTip tip = new() { Placement = PlacementMode.Relative, VerticalOffset = -25 };
    Bucket[] bins = [];
    Brush[] brushes = [];
    IScriptResource? script;
    double duration, position, hover;
    internal event Action<double>? Seek;

    public DouyinHeatmapSeekBar()
    {
        Cursor = Cursors.Hand;
        tip.PlacementTarget = this;
        SizeChanged += (_, _) => Rebuild();
        MouseEnter += (_, _) => Expand(true);
        MouseLeave += (_, _) => { if (!IsMouseCaptured) Expand(false); };
        MouseMove += (_, e) => PreviewAt(e.GetPosition(this).X);
        MouseLeftButtonDown += (_, e) => { CaptureMouse(); PreviewAt(e.GetPosition(this).X); e.Handled = true; };
        MouseLeftButtonUp += (_, e) =>
        {
            if (!IsMouseCaptured) return;
            PreviewAt(e.GetPosition(this).X);
            ReleaseMouseCapture();
            if (duration > 0) Seek?.Invoke(hover * duration);
            if (!IsMouseOver) Expand(false);
            e.Handled = true;
        };
        Unloaded += (_, _) => tip.IsOpen = false;
        IsVisibleChanged += (_, _) => { if (!IsVisible) tip.IsOpen = false; };
    }
    void Expand(bool on)
    {
        BeginAnimation(Expansion, new DoubleAnimation(on ? 1 : 0, TimeSpan.FromMilliseconds(150)));
        if (!on) tip.IsOpen = false;
    }
    void PreviewAt(double x)
    {
        if (ActualWidth <= 0 || duration <= 0) return;
        hover = Math.Clamp(x / ActualWidth, 0, 1);
        var t = hover * duration;
        var label = Ui.Time(t);
        if (bins.Length > 0) label += $"   ·   {bins[Math.Min((int)(hover * bins.Length), bins.Length - 1)].Speed:0.0} 行程/秒";
        var chapter = script?.Chapters?.FirstOrDefault(c => t >= c.StartPosition && t <= c.EndPosition);
        var mark = script?.Bookmarks?.FirstOrDefault(b => Math.Abs(b.Position - t) < duration * 4 / ActualWidth);
        if (mark != null || chapter != null) label += "   ·   " + (mark?.Name ?? chapter?.Name);
        tip.Content = label;
        tip.HorizontalOffset = Math.Clamp(x - 56, 0, Math.Max(0, ActualWidth - 130));
        tip.IsOpen = true;
        InvalidateVisual();
    }
    internal void Set(IScriptResource? resource, double length)
    {
        if (ReferenceEquals(resource, script) && length == duration) return;
        script = resource;
        duration = length;
        Rebuild();
    }
    internal void ShowPosition(double seconds)
    {
        if (position == seconds) return;
        position = seconds;
        InvalidateVisual();
    }
    void Rebuild()
    {
        bins = script?.Keyframes == null ? [] : Heatmap.Build(script.Keyframes, duration, Math.Clamp((int)ActualWidth / 2, 120, 400));
        var peak = bins.Length == 0 ? 1 : Math.Max(.001, bins.Max(b => b.Speed));
        brushes = bins.Select(b => Colors[Math.Clamp((int)Math.Ceiling(b.Speed / peak * 5), 0, 5)]).ToArray();
        InvalidateVisual();
    }
    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));
        var a = (double)GetValue(Expansion);
        double height = 4 + a * (bins.Length > 0 ? 28 : 4), bottom = h - 5, top = bottom - height;
        double x = w * (IsMouseCaptured ? hover : duration > 0 ? Math.Clamp(position / duration, 0, 1) : 0);
        dc.DrawRoundedRectangle(Colors[0], null, new Rect(0, top, w, height), 2, 2);
        for (int i = 0; i < bins.Length; i++)
        {
            double bw = w / bins.Length, l = i * bw;
            dc.DrawRectangle(brushes[i], null, new Rect(l, top, bw + .2, height));
            if (a > .4) dc.DrawLine(Range, new(l, bottom - bins[i].Min * height), new(l, bottom - bins[i].Max * height - .5));
        }
        void Mark(double t)
        {
            double p = w * t / duration;
            if (p >= 0 && p <= w) dc.DrawLine(Marker, new(p, top - 2), new(p, bottom));
        }
        if (duration > 0 && a > .2)
        {
            if (script?.Chapters is { } chapters) foreach (var c in chapters) Mark(c.StartPosition);
            if (script?.Bookmarks is { } bookmarks) foreach (var b in bookmarks) Mark(b.Position);
        }
        if (bins.Length == 0) dc.DrawRoundedRectangle(Brushes.White, null, new Rect(0, top, x, height), 2, 2);
        else dc.DrawLine(Progress, new(0, bottom), new(x, bottom));
        dc.DrawLine(Progress, new(x, top), new(x, bottom));
        dc.DrawEllipse(Brushes.White, null, new(x, bottom - height / 2), 3 + 2 * a, 3 + 2 * a);
        if (IsMouseOver) dc.DrawLine(Marker, new(w * hover, top - 2), new(w * hover, bottom + 2));
    }
}

