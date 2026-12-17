//#r "DouyinPlayer/DouyinPlayer.Core.dll"
#nullable enable
using System.Windows;
using DouyinPlayer.Core.Bootstrap;
using DouyinPlayer.Core.MfpBridge;

[DisplayName("抖音")]
[JsonObject(MemberSerialization = MemberSerialization.OptIn)]
public sealed class DouyinPlayerPlugin : PluginBase, IMfpHostBridge
{
    public override int Order => 10;
    private PluginController? controller;
    private readonly string[] actions = { "DouyinPlayer::OpenWindow", "DouyinPlayer::NextVideo", "DouyinPlayer::PrevVideo", "DouyinPlayer::ToggleFavorite" };

    public override UIElement CreateView()
    {
        CoreBootstrap.EnsureInitialized();
        controller ??= new PluginController(this);
        return controller.CreatePluginTabView();
    }

    protected override void OnInitialize()
    {
        CoreBootstrap.EnsureInitialized();
        // The host reorders a bound ObservableCollection on DisplayName changes.
        // Route only this container's notifications through the WPF dispatcher.
        if (Parent is Stylet.PropertyChangedBase container)
            container.PropertyChangedDispatcher = Stylet.Execute.OnUIThread;
        controller ??= new PluginController(this);
        controller.Initialize();
        CancellationToken.Register(() =>
        {
            foreach (var action in actions) UnregisterAction(action);
        });
        RegisterAction(actions[0], controller.OpenOrActivatePlayerWindow);
        RegisterAction(actions[1], () => controller?.Navigate(1));
        RegisterAction(actions[2], () => controller?.Navigate(-1));
        RegisterAction(actions[3], () => controller?.ToggleFavoriteCurrent());
    }

    protected override void OnDispose()
    {
        controller?.Dispose();
        controller = null;
    }

    public void Send(MediaPathChangedMessage msg) => PublishMessage(msg);
    public void Send(MediaDurationChangedMessage msg) => PublishMessage(msg);
    public void Send(MediaPlayingChangedMessage msg) => PublishMessage(msg);
    public void Send(MediaPositionChangedMessage msg) => PublishMessage(msg);
    public void Send(MediaSpeedChangedMessage msg) => PublishMessage(msg);
    public void Send(MediaResetMessage msg) => PublishMessage(msg);
    public void Send(MediaPlayPauseMessage msg) => PublishMessage(msg);
    public void Send(ChangeScriptMessage msg) => PublishMessage(msg);
    public bool RunAction(string name, double? value)
    {
        if (!AvailableActions.Contains(name)) return false;
        if (value.HasValue) InvokeAction<double>(name,value.Value);
        else InvokeAction(name);
        return true;
    }
    public string[] Properties => AvailableProperties.ToArray();
    public T? Read<T>(string name, DeviceAxis? axis = null)
    {
        if (!AvailableProperties.Contains(name)) return default;
        try { return axis == null ? ReadProperty<T>(name) : ReadProperty<DeviceAxis,T>(name,axis); }
        catch (KeyNotFoundException) { return default; }
    }

    protected override void HandleMessage(PostScriptSearchMessage message) => controller?.Receive(message);
    protected override void HandleMessage(ScriptChangedMessage message) => controller?.Receive(message);
    protected override void HandleMessage(MediaPlayPauseMessage message) => controller?.Receive(message);
    protected override void HandleMessage(MediaSeekMessage message) => controller?.Receive(message);
    protected override void HandleMessage(MediaChangeSpeedMessage message) => controller?.Receive(message);
}
