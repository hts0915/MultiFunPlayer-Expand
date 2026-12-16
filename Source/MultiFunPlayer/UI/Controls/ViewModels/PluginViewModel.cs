using MultiFunPlayer.Common;
using MultiFunPlayer.Plugin;
using MultiFunPlayer.UI.Controls.Views;
using PropertyChanged;
using Stylet;
using Stylet.Xaml;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;

namespace MultiFunPlayer.UI.Controls.ViewModels;

internal sealed class LeftPanelTabItem : PropertyChangedBase
{
    private readonly Func<UIElement> _builtInViewFactory;
    private UIElement _builtInView;

    public PluginContainer PluginContainer { get; }
    public string DisplayName => PluginContainer?.DisplayName ?? _builtInDisplayName;
    public int Order => PluginContainer?.Order ?? _builtInOrder;

    public UIElement View
    {
        get
        {
            if (PluginContainer != null)
                return PluginContainer.View;

            return _builtInView ??= _builtInViewFactory?.Invoke();
        }
    }

    private readonly string _builtInDisplayName;
    private readonly int _builtInOrder;

    private LeftPanelTabItem(PluginContainer container)
    {
        PluginContainer = container;
        container.PropertyChanged += HandlePluginContainerPropertyChanged;
    }

    private LeftPanelTabItem(string displayName, int order, Func<UIElement> viewFactory)
    {
        _builtInDisplayName = displayName;
        _builtInOrder = order;
        _builtInViewFactory = viewFactory;
    }

    public static LeftPanelTabItem FromPlugin(PluginContainer container) => new(container);
    public static LeftPanelTabItem FromBuiltIn(string displayName, int order, Func<UIElement> viewFactory)
        => new(displayName, order, viewFactory);

    public void Detach()
    {
        if (PluginContainer != null)
            PluginContainer.PropertyChanged -= HandlePluginContainerPropertyChanged;
    }

    private void HandlePluginContainerPropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PluginContainer.View))
            NotifyOfPropertyChange(nameof(View));
        else if (e.PropertyName == nameof(PluginContainer.DisplayName))
            NotifyOfPropertyChange(nameof(DisplayName));
    }
}

internal sealed class PluginViewModel : Conductor<PluginContainer>.Collection.OneActive, IHandle<SettingsMessage>
{
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

    private readonly IReadOnlyObservableConcurrentCollection<PluginContainer> _source;
    private readonly Dictionary<PluginContainer, LeftPanelTabItem> _pluginTabMap = [];
    private readonly LeftPanelTabItem _audioReactiveTab;
    private readonly LeftPanelTabItem _gameSkeletonTab;
    private readonly ScreenRecognition.RecognitionPanel _recognition;
    private readonly LeftPanelTabItem _recognitionTab;

    // 插件面板标题栏的展开/收起状态。媒体源、输出目标那些同类属性都会存进配置，
    // 这里原来漏了 —— 所以插件（例如预设脚本）每次启动都是收起状态。
    public bool ContentVisible { get; set; } = true;

    public ObservableCollection<LeftPanelTabItem> TabItems { get; } = [];
    public LeftPanelTabItem SelectedTabItem { get; set; }

    public PluginViewModel(
        StyletIoC.IContainer container,
        IPluginManager pluginManager,
        AudioReactiveViewModel audioReactive,
        GameSkeletonViewModel gameSkeleton,
        IEventAggregator eventAggregator)
    {
        _recognition = new ScreenRecognition.RecognitionPanel(container);
        _recognitionTab = LeftPanelTabItem.FromBuiltIn("屏幕识别", -100, _recognition.CreateView);
        _audioReactiveTab = LeftPanelTabItem.FromBuiltIn("音频律动", order: 200, () =>
        {
            var view = new AudioReactiveView { DataContext = audioReactive };
            Stylet.Xaml.View.SetActionTarget(view, audioReactive);
            return view;
        });

        _gameSkeletonTab = LeftPanelTabItem.FromBuiltIn("游戏骨架", order: 250, () =>
        {
            var view = new GameSkeletonView { DataContext = gameSkeleton };
            Stylet.Xaml.View.SetActionTarget(view, gameSkeleton);
            return view;
        });

        _source = pluginManager.Containers;
        _source.CollectionChanged += OnSourceCollectionChanged;

        eventAggregator.Subscribe(this);

        OnSourceCollectionChanged(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    public void OnSelectedTabItemChanged()
    {
        if (SelectedTabItem?.PluginContainer is { } container && ActiveItem != container)
            ActivateItem(container);
    }

    public void Handle(SettingsMessage message)
    {
        if (message.Action == SettingsAction.Saving)
        {
            message.Settings["PluginContentVisible"] = ContentVisible;
            message.Settings["ScreenRecognitionLayers"] = _recognition.Layers;
            message.Settings["ScreenFollow"] = Newtonsoft.Json.Linq.JObject.FromObject(_recognition.Follow.Settings);
        }
        else if (message.Action == SettingsAction.Loading)
        {
            if (message.Settings.TryGetValue<bool>("PluginContentVisible", out var contentVisible))
                ContentVisible = contentVisible;
            if (message.Settings.TryGetValue<int>("ScreenRecognitionLayers", out var layers))
                _recognition.Layers = layers;
            if (message.Settings["ScreenFollow"] is Newtonsoft.Json.Linq.JObject follow)
                _recognition.Follow.Load(follow);
        }
    }

    [SuppressPropertyChangedWarnings]
    private void OnSourceCollectionChanged(object sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems?.Count > 1 || e.NewItems?.Count > 1)
            throw new NotSupportedException();

        var oldItem = e.OldItems?.Cast<PluginContainer>().FirstOrDefault();
        var newItem = e.NewItems?.Cast<PluginContainer>().FirstOrDefault();
        var newIndex = MapIndex(e.NewStartingIndex);

        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add:
                AddItem(newItem, newIndex);
                break;
            case NotifyCollectionChangedAction.Remove:
                RemoveItem(oldItem);
                break;
            case NotifyCollectionChangedAction.Replace:
                RemoveItem(oldItem);
                AddItem(newItem, newIndex == -1 ? MapIndex(_source.IndexOf(newItem)) : newIndex);
                break;
            case NotifyCollectionChangedAction.Move:
                RemoveItem(oldItem);
                AddItem(newItem, newIndex);
                break;
            case NotifyCollectionChangedAction.Reset:
                // ⚠️ 必须遍历快照：RemoveItem 会修改 Items 本身，
                //    直接 foreach (var item in Items) 会在关闭程序（PluginManager.Dispose → Clear）
                //    时抛 "Collection was modified; enumeration operation may not execute"。
                foreach(var item in Items.ToArray())
                    RemoveItem(item);
                if (Items.Count != 0)
                    throw new UnreachableException();

                Logger.Info("插件标签页：源 {0} 个（{1}）", _source.Count,
                    string.Join("、", _source.Select(x => $"{x.DisplayName}@{(x.View == null ? "无视图" : "有视图")}")));

                foreach(var item in _source)
                    AddItem(item, -1);

                // 按插件自报的 Order 重排（否则顺序 = 目录扫描顺序，"谁先被扫到谁排第一"）
                SortItems();
                ApplyDefaultActiveItem();

                Logger.Info("插件标签页：显示 {0} 个（{1}）", Items.Count,
                    string.Join("、", Items.Select(x => x.DisplayName)));
                break;
        }
    }

    /// <summary>
    /// 标签页实际显示的顺序。
    /// 注意：插件容器**必须留在宿主的 Items 里** —— 它是 Stylet 的 Conductor 集合，
    /// 从 Items 里移除会触发 CloseItem/Dispose（插件被销毁、标签退回文件名），
    /// 所以排序只作用于这个投影集合，绝不动 Items。
    /// </summary>
    public ObservableCollection<PluginContainer> SortedItems { get; } = [];

    /// <summary>
    /// 按插件自报的 Order 排序标签页（Order 相同则按显示名）。
    /// 插件是按目录扫描顺序加载的，不排序的话"谁先被扫到谁在最前面"。
    /// </summary>
    private void SortItems()
    {
        var sorted = Items.OrderBy(x => x.Order)
                          .ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
                          .ToList();

        Logger.Info("插件标签排序：{0}", string.Join("、", sorted.Select(x => $"{x.DisplayName}({x.Order})")));

        for (var i = 0; i < sorted.Count; i++)
        {
            var item = sorted[i];
            var current = SortedItems.IndexOf(item);
            if (current == i)
                continue;

            if (current == -1)
                SortedItems.Insert(i, item);
            else
                SortedItems.Move(current, i);
        }

        while (SortedItems.Count > sorted.Count)
            SortedItems.RemoveAt(SortedItems.Count - 1);

        // 同步左侧栏的外部插件与三个内置标签页。
        var desiredTabs = new List<LeftPanelTabItem>(sorted.Count + 3);
        foreach (var plugin in sorted)
        {
            if (!_pluginTabMap.TryGetValue(plugin, out var wrapper))
            {
                wrapper = LeftPanelTabItem.FromPlugin(plugin);
                _pluginTabMap[plugin] = wrapper;
            }
            desiredTabs.Add(wrapper);
        }
        desiredTabs.Add(_recognitionTab);
        desiredTabs.Add(_audioReactiveTab);
        desiredTabs.Add(_gameSkeletonTab);
        desiredTabs.Sort((a, b) =>
        {
            var cmp = a.Order.CompareTo(b.Order);
            return cmp != 0 ? cmp : string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
        });

        for (var i = 0; i < desiredTabs.Count; i++)
        {
            var tab = desiredTabs[i];
            var current = TabItems.IndexOf(tab);
            if (current == i)
                continue;

            if (current == -1)
                TabItems.Insert(i, tab);
            else
                TabItems.Move(current, i);
        }

        while (TabItems.Count > desiredTabs.Count)
            TabItems.RemoveAt(TabItems.Count - 1);

        if (SelectedTabItem == null && TabItems.Count > 0)
            SelectedTabItem = TabItems[0];
    }

    private void AddItem(PluginContainer item, int index)
    {
        item.PropertyChanged -= OnContainerPropertyChanged;
        item.PropertyChanged += OnContainerPropertyChanged;

        // 这里**不能**要求 View 已经就绪：插件的 View 是"标签页被激活"时才创建的，
        // 没视图就不给标签 ⇒ 没标签就不能激活 ⇒ 永远没视图（插件加载成功却在界面上看不到）。
        if (!Items.Contains(item))
            AddItemUnchecked(item, index);
    }

    private void AddItemUnchecked(PluginContainer item, int index)
    {
        if (index == -1)
            Items.Add(item);
        else
            Items.Insert(index++, item);

        SortItems();

        if (ActiveItem == null)
            ActivateItem(item);
    }

    private void RemoveItem(PluginContainer item)
    {
        item.PropertyChanged -= OnContainerPropertyChanged;
        if (_pluginTabMap.Remove(item, out var tab))
            tab.Detach();
        if (Items.Contains(item))
            RemoveItemUnchecked(item);

        SortItems();
    }

    private void RemoveItemUnchecked(PluginContainer item)
    {
        CloseItem(item);
    }

    private int MapIndex(int index)
    {
        if (index == -1)
            return -1;

        while (--index >= 0)
        {
            var ourIndex = Items.IndexOf(_source[index]);
            if (ourIndex >= 0)
                return ourIndex + 1;
        }

        return 0;
    }

    [SuppressPropertyChangedWarnings]
    private void OnContainerPropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PluginContainer.View))
        {
            var container = (PluginContainer)sender;
            Logger.Info("插件视图变化：{0}（视图：{1}）", container.DisplayName, container.View == null ? "空" : "已有");

            // 只做"补加"：视图变空只代表插件被停用/重编译，这时把标签页删掉会连锁触发
            // CloseItem → Dispose，把整个插件容器销毁掉（原来就是这样把标签页全弄没的）。
            if (container.View != null && !Items.Contains(container))
                AddItemUnchecked(container, MapIndex(_source.IndexOf(container)));
        }
        else if (e.PropertyName == nameof(PluginContainer.DisplayName))
        {
            // 插件是懒编译的：实例（以及它自报的 Order）要等插件真正编译出来才读得到。
            // 所以插件实例就绪时再排一次序，否则初始排序只能退化成按显示名排（那样 Ayva 又跑到前面）。
            SortItems();
            ApplyDefaultActiveItem();
            OnPropertyChanged(nameof(Items));
        }
    }

    private bool _defaultActiveItemApplied;

    /// <summary>
    /// 把默认选中的标签页设为排序后的第一个（只做一次）。
    /// 必须等所有插件都编译出实例（Order 已知）再定，否则会先选中"临时第一名"。
    /// </summary>
    private void ApplyDefaultActiveItem()
    {
        if (_defaultActiveItemApplied)
            return;

        if (Items.Count == 0)
        {
            if (SelectedTabItem == null && TabItems.Count > 0)
                SelectedTabItem = TabItems[0];
            return;
        }

        if (Items.Any(x => x.Order == int.MaxValue))
            return;

        _defaultActiveItemApplied = true;

        var first = SortedItems.Count > 0 ? SortedItems[0] : Items[0];
        if (ActiveItem != first)
            ActiveItem = first;

        if (TabItems.Count > 0 && SelectedTabItem != TabItems[0])
            SelectedTabItem = TabItems[0];
    }

    /// <summary>按插件文件名（不含扩展名，如 ScriptPreset / AyvaRandom）展开并切换到对应插件标签页，让界面与 AI 操作同步。</summary>
    public void ActivatePluginByFileName(string fileNameWithoutExtension)
    {
        if (string.IsNullOrWhiteSpace(fileNameWithoutExtension))
            return;

        Execute.OnUIThread(() =>
        {
            var match = Items.FirstOrDefault(x =>
                System.IO.Path.GetFileNameWithoutExtension(x.File.Name)
                    .Equals(fileNameWithoutExtension, StringComparison.OrdinalIgnoreCase));
            if (match == null)
                return;

            ContentVisible = true;
            if (ActiveItem != match)
                ActiveItem = match;

            if (_pluginTabMap.TryGetValue(match, out var tab) && SelectedTabItem != tab)
                SelectedTabItem = tab;
        });
    }
}
