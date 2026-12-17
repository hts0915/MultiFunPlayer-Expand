using System.ComponentModel;
using System.Globalization;
using System.Windows.Data;

namespace DouyinPlayer.Core.UI;

// The additional item belongs to the view only. The host keeps its real IMediaSource
// objects, ActiveItem, connection logic and persisted settings.
internal sealed class MediaSourceTab : INotifyPropertyChanged, IDisposable
{
    internal TabControl Tabs { get; }
    public string Name => "抖音";
    public ConnectionStatus Status { get; private set; }
    public PlayerCard Card { get; }
    public event PropertyChangedEventHandler? PropertyChanged;

    readonly Binding itemsBinding, activeBinding;
    readonly DataTemplate content;
    readonly CollectionContainer sources;

    internal static bool Supports(TabControl tabs) =>
        tabs is { ItemsSource: not null, ItemTemplate: not null, ContentTemplate: not null, ContentTemplateSelector: null }
        && BindingOperations.GetBinding(tabs, ItemsControl.ItemsSourceProperty)?.Path.Path == "Items"
        && BindingOperations.GetBinding(tabs, TabControl.SelectedItemProperty)?.Path.Path == "ActiveItem";

    internal MediaSourceTab(TabControl tabs, PlayerCard card)
    {
        Tabs = tabs;
        Card = card;
        Update(card.IsPlayerOpen);
        itemsBinding = BindingOperations.GetBinding(tabs, ItemsControl.ItemsSourceProperty)!;
        activeBinding = BindingOperations.GetBinding(tabs, TabControl.SelectedItemProperty)!;
        content = tabs.ContentTemplate;
        sources = new CollectionContainer { Collection = tabs.ItemsSource };

        BindingOperations.ClearBinding(tabs, TabControl.SelectedItemProperty);
        tabs.ContentTemplate = null;
        tabs.ContentTemplateSelector = new ContentSelector(content, (DataTemplate)card.FindResource("PlayerTabContent"));
        tabs.ItemsSource = new CompositeCollection { this, sources };
        tabs.SetBinding(TabControl.SelectedItemProperty, new Binding("ActiveItem")
        {
            Mode = BindingMode.TwoWay,
            Converter = new Selection(this)
        });
    }

    internal void Update(bool open)
    {
        var status = open ? ConnectionStatus.Connected : ConnectionStatus.Disconnected;
        if (status == Status) return;
        Status = status;
        PropertyChanged?.Invoke(this, new(nameof(Status)));
    }

    sealed class ContentSelector(DataTemplate native, DataTemplate local) : DataTemplateSelector
    {
        public override DataTemplate SelectTemplate(object item, DependencyObject container) =>
            item is MediaSourceTab ? local : native;
    }

    sealed class Selection(MediaSourceTab local) : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value ?? local;
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            value == null || ReferenceEquals(value, local) ? Binding.DoNothing : value;
    }

    public void Dispose()
    {
        BindingOperations.ClearBinding(Tabs, TabControl.SelectedItemProperty);
        Tabs.ContentTemplateSelector = null;
        Tabs.ContentTemplate = content;
        Tabs.SetBinding(ItemsControl.ItemsSourceProperty, itemsBinding);
        Tabs.SetBinding(TabControl.SelectedItemProperty, activeBinding);
        sources.Collection = null;
    }
}
