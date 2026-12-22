using System;
using Dalamud.Configuration;

namespace FramePerfect;

/// <summary>DLSS quality mode. Values 1..6 are the game's own GraphicsConfig+0x55 codes.</summary>
public enum DlssMode
{
    /// <summary>Don't touch anything; only observe and log (the game's dynamic behaviour).</summary>
    GameDefault = 0,
    Dlaa = 1,
    Quality = 3,
    Balanced = 4,
    Performance = 5,
    UltraPerformance = 6,
    /// <summary>Arbitrary percentage of the output resolution.</summary>
    Custom = 100,
}

/// <summary>NVSDK_NGX_DLSS_Hint_Render_Preset values passed when the DLSS feature is created.</summary>
public enum PresetOverride
{
    /// <summary>Keep what the game asks for (it hard-codes preset C).</summary>
    Game = -1,
    /// <summary>Let the loaded nvngx_dlss.dll pick its recommended model for the mode.</summary>
    NvidiaDefault = 0,
    F = 6,
    J = 10,
    K = 11,
    L = 12,
    M = 13,
}

/// <summary>What the game passes as DLSS InMVScaleX/Y.</summary>
public enum MotionVectorScale
{
    /// <summary>Keep the game's value: the display (swapchain) size, even when rendering below 100%.</summary>
    Game = 0,
    /// <summary>Use the render sub-rectangle size (correct if the game's vectors are viewport-relative).</summary>
    RenderSize = 1,
}

/// <summary>NVIDIA Reflex low-latency mode (NvAPI_D3D_SetSleepMode).</summary>
public enum ReflexMode
{
    Off = 0,
    On = 1,
    /// <summary>On, and keep GPU clocks up even when the GPU is mostly idle.</summary>
    Boost = 2,
}

public enum FrameCadence { LowLatency, Balanced, Smooth }

/// <summary>Engine used by the SM86 DLSS-G test output.</summary>
public enum DlssFgEngine { Dlss = 0, XeSS = 1 }

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    /// <summary>2 = Frame Perfect (renamed from DLSS Fix, settings carried over).</summary>
    public int Version { get; set; } = 2;

    public bool Enabled { get; set; } = true;
    public bool ForceXeSS { get; set; }
    public bool UseFsr4 { get; set; }
    public bool Fsr4DlssChannel { get; set; }
    public int XeSpatialMode { get; set; }
    public float XeSpatialPercent { get; set; } = 66.7f;
    public bool XeSpatialLock { get; set; } = true;
    public float XeSpatialSharpness { get; set; }

    public DlssMode Mode { get; set; } = DlssMode.Balanced;

    /// <summary>Used when <see cref="Mode"/> is Custom. Percent of the output height/width (33..100).</summary>
    public float CustomScalePercent { get; set; } = 66.7f;

    /// <summary>Clamp the game's dynamic-resolution range to a single size (min = max = target).</summary>
    public bool LockResolution { get; set; } = true;
    // Missing on older installs. A later manual return to game scaling must stick.
    public bool StartupScaleApplied { get; set; }

    public PresetOverride Preset { get; set; } = PresetOverride.NvidiaDefault;

    /// <summary>Diagnostic only. Test 2 (2026-11-04) showed the game's own value (display size) is the right one.</summary>
    public MotionVectorScale MvScale { get; set; } = MotionVectorScale.Game;

    /// <summary>CAS sharpening applied to the DLSS output (0 = off, 1 = strongest).</summary>
    public float Sharpness { get; set; } = 0f;

    public bool EarlyFrameWait { get; set; } = true;
    public bool AntiLag2 { get; set; } = true;
    public ReflexMode Reflex { get; set; } = ReflexMode.On;

    public bool DlssPromptSeen { get; set; }
    public string RuntimePromptKey { get; set; } = "";
    public string LightPromptVersion { get; set; } = "";
    public bool NrPromptSeen { get; set; }
    public int StreamlinePromptSeen { get; set; }
    public bool ShowPerformance { get; set; } = true;
    public bool ShowDtr { get; set; } = true;
    public bool CompactPerformance { get; set; }
    // Older saved configs already contain PreferFlip/PreferGeneration/PreferIntel.
    // Only a fresh install uses adapter-based defaults until the first Apply.
    public bool UseAutomaticOutput { get; set; }
    // Only the explicit diagnostics opt-out survives reload. Older versions
    // saved PreferFlip=false even when falling back during a mode switch.
    public bool DisableFlipForDiagnostics { get; set; }
    public bool PreferFlip { get; set; } = true;
    public bool PreferGeneration { get; set; } = true;
    public bool PreferStreamline {get;set;}
    public int CudaFlow {get;set;}=1;
    public int XeFgMultiplier {get;set;}=2;
    public int FgMultiplier {get;set;}=2;
    public bool PreferIntel { get; set; }
    public DlssFgEngine DlssEngine { get; set; } = DlssFgEngine.Dlss;
    public bool ProtectHud { get; set; } = true;
    // UI recognition: 0 auto, 1 native mask, 2 colour difference. Older configs read as auto.
    public int UiDetection { get; set; }
    // Explicit opt-outs survive updates. Older development builds also wrote null.
    public bool? SmoothNameplates { get; set; } = true;
    public int Rgb10 { get; set; } // 0 follows the monitor, 1 SDR, 2 HDR10
    public int FsrUi { get; set; } = -1; // Migrate the old shared ProtectHud switch on first read.
    public FrameCadence Cadence { get; set; } = FrameCadence.Balanced;
    public bool BalanceFsrQueue { get; set; } = true;
    public bool AllowNrRelief { get; set; }
    public bool AllowDynamicRelief { get; set; }
    public bool StopSlowGeneration { get; set; }
    public bool FollowRefresh { get; set; }
    public bool AdaptiveOutput { get; set; }
    public int OutputTarget { get; set; } = 144;
    public bool LimitOriginal { get; set; }
    public int OriginalLimit { get; set; } = 60;
    public bool LimitBackground { get; set; }
    public int BackgroundLimit { get; set; } = 30;
    public List<GraphicsPreset> GraphicsPresets { get; set; } = [];
    public GraphicsPreset? PreviousPreset { get; set; }
    public void Save() => Plugin.PluginInterface.SavePluginConfig(this);
}
