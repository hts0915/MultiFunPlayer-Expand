namespace DouyinPlayer.Core.MfpBridge;

public interface IMfpHostBridge
{
    void Send(MediaPathChangedMessage message);
    void Send(MediaDurationChangedMessage message);
    void Send(MediaPlayingChangedMessage message);
    void Send(MediaPositionChangedMessage message);
    void Send(MediaSpeedChangedMessage message);
    void Send(MediaResetMessage message);
    void Send(MediaPlayPauseMessage message);
    void Send(ChangeScriptMessage message);
    bool RunAction(string name, double? value = null);
    string[] Properties { get; }
    T? Read<T>(string name, DeviceAxis? axis = null);
}
