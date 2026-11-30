namespace MultiFunPlayer.AiControl;

/// <summary>
/// AI 动作编排引擎对 MultiFunPlayer 宿主的抽象依赖。
/// 生产环境由 <see cref="AiControlHostBridge"/> 实现；测试环境可注入假实现，完全脱离 WPF / 串口运行单测。
/// </summary>
internal interface IAiControlHost
{
    /// <summary>用户在软件里主动开始播放视频时触发，用于「后到的覆盖先到的」自动交还控制权。</summary>
    event Action UserPlaybackStarted;

    /// <summary>把实时多轴值（轴名 → 0..1）送到轴管线（IScriptOverrideController.SetOverrideLiveValues）。</summary>
    void ApplyLiveValues(IReadOnlyDictionary<string, double> values);

    /// <summary>检查当前轴管线的实时覆盖是否仍由本引擎持有（防止覆盖已被预设/Ayva/用户手动停止接走）。</summary>
    bool IsLiveOverrideStillOwned();

    /// <summary>释放实时覆盖，将控制权交还给 MultiFunPlayer 轴管线。</summary>
    void ReleaseLiveValues();

    /// <summary>读取当前各已启用轴的实际值，用作平滑过渡起点。</summary>
    IReadOnlyDictionary<string, double> GetCurrentAxisValues();

    /// <summary>获取启用的轴名称列表。</summary>
    IReadOnlyList<string> GetEnabledAxes();

    /// <summary>获取用户已配置的 ScriptPreset 预设列表。</summary>
    IReadOnlyList<AiPresetInfo> GetPresets();

    /// <summary>AI 接管前如有需要暂停视频播放器。</summary>
    void PauseVideoIfPlaying();

    /// <summary>停掉可能正在运行的 ScriptPreset / AyvaRandom 插件，避免争抢覆盖内核。</summary>
    void StopConflictingPlugins();

    /// <summary>触发 ScriptPreset 播放指定预设。</summary>
    bool TryPlayPresetByName(string name, out string error);

    /// <summary>触发 ScriptPreset 按序号播放预设。</summary>
    bool TryPlayPresetByIndex(int index, out string error);

    /// <summary>停止 ScriptPreset。</summary>
    void StopPreset();

    /// <summary>控制 AyvaRandom 插件（start / next / stop）。</summary>
    bool TryControlAyvaRandom(string action, out string error);

    /// <summary>构建完整的系统状态快照（不含 ai 字段，由编排引擎填入）。</summary>
    AiStatusSnapshot BuildHostStatusSnapshot();
}
