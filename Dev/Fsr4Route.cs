namespace FramePerfect;

/// <summary>
/// Pure routing, UI naming and safety-watchdog logic for AMD FidelityFX FSR 4/3.1
/// and the optional Radeon virtual DLSS channel. Shared between the plugin and CoreTests.
/// </summary>
internal static class Fsr4Route
{
    internal const long VirtualDlssTimeoutMs = 8000;

    internal static bool WantFsr4(bool useXe, bool rtx, bool radeon, bool preferFsr4) =>
        useXe && !rtx && radeon && preferFsr4;

    internal static bool AllowVirtualDlss(bool wantFsr4, bool wantDlssChannel, bool runtimeInstalled,
        bool virtualSupported, bool tripped) =>
        wantFsr4 && wantDlssChannel && runtimeInstalled && virtualSupported && !tripped;

    internal static string DisplayName(string? providerVersion) =>
        providerVersion is { Length: > 0 } v ? $"FSR {v}" : "FSR 4";

    internal static string PresetEngineLabel(bool rtx, bool forceXe, bool fsr4, bool fsr4Dlss, bool aa,
        string? providerVersion = null)
    {
        if (!rtx && !forceXe && fsr4)
        {
            string baseName = DisplayName(providerVersion);
            if (aa) baseName += " AA";
            return fsr4Dlss ? baseName + " · DLSS 通道" : baseName;
        }
        return aa ? "XeSS AA" : "XeSS";
    }

    internal struct VirtualDlssWatchdog
    {
        private long armedAt;
        private bool seenEval;
        internal bool Tripped { get; private set; }

        internal void OnEval() => seenEval = true;

        internal void Reset()
        {
            armedAt = 0;
            seenEval = false;
            Tripped = false;
        }

        /// <summary>
        /// Advances the watchdog while the Radeon virtual DLSS channel is active.
        /// Returns true on the transition that trips automatic fallback to the game FSR channel.
        /// </summary>
        internal bool Observe(bool active, bool inWorld, bool foreground, long nowMs)
        {
            if (!active)
            {
                armedAt = 0;
                seenEval = false;
                return false;
            }
            if (Tripped || seenEval) return false;
            if (!inWorld || !foreground)
            {
                armedAt = 0;
                return false;
            }
            if (armedAt == 0)
            {
                armedAt = nowMs;
                return false;
            }
            if (nowMs - armedAt < VirtualDlssTimeoutMs) return false;
            Tripped = true;
            return true;
        }
    }
}
