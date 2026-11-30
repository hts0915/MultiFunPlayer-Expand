using Newtonsoft.Json;

namespace MultiFunPlayer.AiControl;

internal sealed record AiControlServerOptions(
    int Port = AiControlDefaults.DefaultPort,
    bool AutoPauseVideoOnTakeover = true);

internal static class AiControlDefaults
{
    public const int DefaultPort = 12346;
    public const double DefaultBpm = 40;
    public const double MinBpm = 2;
    public const double MaxBpm = 240;
    public const double DefaultIntensity = 0.7;
    public const double DefaultTransitionSeconds = 0.5;
    public const double EnginePeriodSeconds = 0.02; // 50 Hz
}

internal readonly record struct AiStrokeAxisParameter(
    double From,
    double To,
    double Phase,
    double Eccentricity,
    string Waveform = "tempest",
    double FrequencyMultiplier = 1.0);

internal sealed record AiStrokeDescriptor(
    string Key,
    string ChineseName,
    string Category,
    IReadOnlyList<string> Axes);

internal sealed class AiWaveAxisSpec
{
    [JsonProperty("axis")] public string Axis { get; set; }
    [JsonProperty("waveform")] public string Waveform { get; set; } = "sine";
    [JsonProperty("min")] public double? Min { get; set; }
    [JsonProperty("max")] public double? Max { get; set; }
    [JsonProperty("from")] public double? From { get; set; }
    [JsonProperty("to")] public double? To { get; set; }
    [JsonProperty("value")] public double? Value { get; set; }
    [JsonProperty("phase")] public double Phase { get; set; } = 0;
    [JsonProperty("eccentricity")] public double Eccentricity { get; set; } = 0;
    [JsonProperty("frequency_multiplier")] public double FrequencyMultiplier { get; set; } = 1.0;

    public AiStrokeAxisParameter ToParameter()
    {
        if (Value.HasValue && !Min.HasValue && !Max.HasValue && !From.HasValue && !To.HasValue)
        {
            var v = Math.Clamp(Value.Value, 0, 1);
            return new AiStrokeAxisParameter(v, v, Phase, Eccentricity, "constant", Math.Clamp(FrequencyMultiplier, 0.1, 8.0));
        }

        var start = Math.Clamp(From ?? Min ?? 0.0, 0, 1);
        var end = Math.Clamp(To ?? Max ?? 1.0, 0, 1);
        var waveform = string.IsNullOrWhiteSpace(Waveform) ? "sine" : Waveform.Trim().ToLowerInvariant();
        return new AiStrokeAxisParameter(start, end, Phase, Math.Clamp(Eccentricity, -1.0, 1.0), waveform, Math.Clamp(FrequencyMultiplier, 0.1, 8.0));
    }
}

internal sealed class AiTwistOptions
{
    [JsonProperty("enabled")] public bool Enabled { get; set; }
    [JsonProperty("from")] public double From { get; set; } = 0.15;
    [JsonProperty("to")] public double To { get; set; } = 0.85;
    [JsonProperty("phase")] public double Phase { get; set; } = 0;
    [JsonProperty("eccentricity")] public double Eccentricity { get; set; } = 0;
}

internal sealed class AiPlayStrokeRequest
{
    [JsonProperty("stroke")] public string Stroke { get; set; }
    [JsonProperty("bpm")] public double? Bpm { get; set; }
    [JsonProperty("intensity")] public double? Intensity { get; set; }
    [JsonProperty("depth")] public double? Depth { get; set; }
    [JsonProperty("transition_seconds")] public double? TransitionSeconds { get; set; }
    [JsonProperty("duration_seconds")] public double? DurationSeconds { get; set; }
    [JsonProperty("vibrate")] public double? Vibrate { get; set; }
    [JsonProperty("twist")] public AiTwistOptions Twist { get; set; }
}

internal sealed class AiPlayWaveRequest
{
    [JsonProperty("name")] public string Name { get; set; }
    [JsonProperty("bpm")] public double? Bpm { get; set; }
    [JsonProperty("intensity")] public double? Intensity { get; set; }
    [JsonProperty("depth")] public double? Depth { get; set; }
    [JsonProperty("transition_seconds")] public double? TransitionSeconds { get; set; }
    [JsonProperty("duration_seconds")] public double? DurationSeconds { get; set; }
    [JsonProperty("vibrate")] public double? Vibrate { get; set; }
    [JsonProperty("axes")] public List<AiWaveAxisSpec> Axes { get; set; } = [];
}

internal sealed class AiAdjustMotionRequest
{
    [JsonProperty("bpm")] public double? Bpm { get; set; }
    [JsonProperty("bpm_delta")] public double? BpmDelta { get; set; }
    [JsonProperty("bpm_multiplier")] public double? BpmMultiplier { get; set; }
    [JsonProperty("intensity")] public double? Intensity { get; set; }
    [JsonProperty("intensity_delta")] public double? IntensityDelta { get; set; }
    [JsonProperty("depth")] public double? Depth { get; set; }
    [JsonProperty("depth_delta")] public double? DepthDelta { get; set; }
    [JsonProperty("vibrate")] public double? Vibrate { get; set; }
    [JsonProperty("twist")] public AiTwistOptions Twist { get; set; }
    [JsonProperty("transition_seconds")] public double? TransitionSeconds { get; set; }
    [JsonProperty("next_stage")] public bool SkipToNextStage { get; set; }
}

internal sealed class AiRoutineStage
{
    [JsonProperty("name")] public string Name { get; set; }
    [JsonProperty("mode")] public string Mode { get; set; }
    [JsonProperty("stroke")] public string Stroke { get; set; }
    [JsonProperty("axes")] public List<AiWaveAxisSpec> Axes { get; set; }
    [JsonProperty("preset_name")] public string PresetName { get; set; }
    [JsonProperty("pose")] public Dictionary<string, double> Pose { get; set; }
    [JsonProperty("duration_seconds")] public double? DurationSeconds { get; set; }
    [JsonProperty("transition_seconds")] public double? TransitionSeconds { get; set; }
    [JsonProperty("bpm")] public double? Bpm { get; set; }
    [JsonProperty("bpm_start")] public double? BpmStart { get; set; }
    [JsonProperty("bpm_end")] public double? BpmEnd { get; set; }
    [JsonProperty("intensity")] public double? Intensity { get; set; }
    [JsonProperty("intensity_start")] public double? IntensityStart { get; set; }
    [JsonProperty("intensity_end")] public double? IntensityEnd { get; set; }
    [JsonProperty("depth")] public double? Depth { get; set; }
    [JsonProperty("vibrate")] public double? Vibrate { get; set; }
    [JsonProperty("twist")] public AiTwistOptions Twist { get; set; }
}

internal sealed class AiRunRoutineRequest
{
    [JsonProperty("name")] public string Name { get; set; }
    [JsonProperty("loop")] public bool Loop { get; set; }
    [JsonProperty("stages")] public List<AiRoutineStage> Stages { get; set; } = [];
}

internal sealed class AiAxisPoseRequest
{
    [JsonProperty("axes")] public Dictionary<string, double> Axes { get; set; } = [];
    [JsonProperty("duration_seconds")] public double DurationSeconds { get; set; } = 1.0;
    [JsonProperty("hold_seconds")] public double? HoldSeconds { get; set; }
}

internal sealed class AiPresetInfo
{
    [JsonProperty("index")] public int Index { get; set; }
    [JsonProperty("name")] public string Name { get; set; }
    [JsonProperty("loop")] public bool Loop { get; set; }
    [JsonProperty("axes")] public List<string> Axes { get; set; } = [];
}

internal sealed class AiOutputTargetInfo
{
    [JsonProperty("identifier")] public string Identifier { get; set; }
    [JsonProperty("name")] public string Name { get; set; }
    [JsonProperty("status")] public string Status { get; set; }
}

internal sealed class AiAxisStatusInfo
{
    [JsonProperty("axis")] public string Axis { get; set; }
    [JsonProperty("friendly_name")] public string FriendlyName { get; set; }
    [JsonProperty("value")] public double Value { get; set; }
    [JsonProperty("speed_limit_enabled")] public bool SpeedLimitEnabled { get; set; }
    [JsonProperty("speed_limit")] public double SpeedLimit { get; set; }
    [JsonProperty("auto_home_enabled")] public bool AutoHomeEnabled { get; set; }
}

internal sealed class AiMediaStatusInfo
{
    [JsonProperty("is_playing")] public bool IsPlaying { get; set; }
    [JsonProperty("media_name")] public string MediaName { get; set; }
    [JsonProperty("position_seconds")] public double PositionSeconds { get; set; }
    [JsonProperty("duration_seconds")] public double DurationSeconds { get; set; }
    [JsonProperty("playback_speed")] public double PlaybackSpeed { get; set; }
    [JsonProperty("is_override_active")] public bool IsOverrideActive { get; set; }
    [JsonProperty("is_override_paused")] public bool IsOverridePaused { get; set; }
}

internal sealed class AiOrchestratorStateSnapshot
{
    [JsonProperty("active")] public bool Active { get; set; }
    [JsonProperty("paused")] public bool Paused { get; set; }
    [JsonProperty("mode")] public string Mode { get; set; } = "idle";
    [JsonProperty("motion_name")] public string MotionName { get; set; }
    [JsonProperty("motion_display_name")] public string MotionDisplayName { get; set; }
    [JsonProperty("bpm")] public double Bpm { get; set; }
    [JsonProperty("intensity")] public double Intensity { get; set; }
    [JsonProperty("depth")] public double Depth { get; set; }
    [JsonProperty("vibrate")] public double? Vibrate { get; set; }
    [JsonProperty("twist_enabled")] public bool TwistEnabled { get; set; }
    [JsonProperty("stage_index")] public int StageIndex { get; set; }
    [JsonProperty("stage_count")] public int StageCount { get; set; }
    [JsonProperty("stage_name")] public string StageName { get; set; }
    [JsonProperty("stage_elapsed_seconds")] public double StageElapsedSeconds { get; set; }
    [JsonProperty("stage_remaining_seconds")] public double? StageRemainingSeconds { get; set; }
    [JsonProperty("loop")] public bool Loop { get; set; }
    [JsonProperty("summary")] public string Summary { get; set; } = "待机";
}

internal sealed class AiStatusSnapshot
{
    [JsonProperty("ai")] public AiOrchestratorStateSnapshot Ai { get; set; } = new();
    [JsonProperty("media")] public AiMediaStatusInfo Media { get; set; } = new();
    [JsonProperty("outputs")] public List<AiOutputTargetInfo> Outputs { get; set; } = [];
    [JsonProperty("axes")] public List<AiAxisStatusInfo> Axes { get; set; } = [];
    [JsonProperty("connected_output_count")] public int ConnectedOutputCount { get; set; }
}

internal sealed class AiMotionCatalog
{
    [JsonProperty("strokes")] public List<AiStrokeDescriptor> Strokes { get; set; } = [];
    [JsonProperty("presets")] public List<AiPresetInfo> Presets { get; set; } = [];
    [JsonProperty("waveforms")] public List<string> Waveforms { get; set; } = ["tempest", "sine", "triangle", "saw", "pulse", "constant"];
    [JsonProperty("supported_axes")] public List<string> SupportedAxes { get; set; } = [];
}

internal sealed record AiCommandResult(bool Ok, string Message, object Data = null);
