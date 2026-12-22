using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Dalamud.Hooking;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using GraphicsConfig = FFXIVClientStructs.FFXIV.Client.Graphics.Render.GraphicsConfig;
using RenderTargetManager = FFXIVClientStructs.FFXIV.Client.Graphics.Render.RenderTargetManager;

namespace FramePerfect;

/// <summary>
/// How the game drives DLSS (reverse engineered from ffxiv_dx11.exe 2026.10.16):
///
///  * When GraphicsConfig.GraphicsRezoUpscaleType (+0x54) == 2 (DLSS), dynamic resolution is forced on,
///    whatever the "dynamic resolution" option says.
///  * The DLSS quality mode comes from a hidden byte GraphicsConfig+0x55
///    (0 auto, 1 DLAA, 2 UltraQuality, 3 Quality, 4 Balanced, 5 Performance, 6 UltraPerformance).
///    "Auto" picks Performance at 4K, Quality at 1440p, DLAA below 1080p.
///  * DlssManager::SelectMode asks NGX for the optimal / dynamic-min / dynamic-max render size of that mode.
///  * RenderTargetManager calls a callback (RTM+0x730) to get that range: height max = NGX max,
///    height min = NGX min. Its controller (RTM+0x700..0x714) then walks the height between those bounds
///    in 9/18-line steps based on GPU time vs the frame budget, but only while the camera moves.
///    That is why zooming the camera makes the resolution drop.
///  * The DLSS feature is created with InWidth/InHeight = optimal and the preset hint hard-coded to C (3).
///
/// Fix: force the mode byte, then report min = max = optimal to the render target manager so its
/// controller can never leave the chosen size. Optionally override the preset hint at feature creation.
/// </summary>
internal sealed unsafe class DlssController : IDisposable
{
    // RVA 0x374590  bool DlssManager::SelectMode(DlssManager*, uint2* displaySize, bool)
    private const string SigSelectMode = "40 57 41 56 48 83 EC 38 F6 81 81 01 00 00 01 4C 8B F2 48 8B F9 75 1B E8 ?? ?? ?? ??";

    // RVA 0x352350  bool RtmDlssRange(uint2* displaySize, uint2* optimal, uint2* min, uint2* max) (pointer stored at RTM+0x730)
    private const string SigRangeCallback = "48 89 5C 24 08 48 89 74 24 10 48 89 7C 24 18 41 56 48 83 EC 20 48 8B 05 ?? ?? ?? ?? 49 8B F9 49 8B F0";

    // The dynamic-resolution controller dispatches the same RTM notification
    // on a pending dynamic update or when leaving dynamic resolution. Its
    // handler requests a target-only update (+7B), not ResizeBuffers (+7A).
    private const string SigRtmRefresh = "80 7A 45 00 75 09 80 BB 08 07 00 00 00 75 5A 41 80 F8 02 74 06 80 7A 44 00 74 27 80 7A 45 00 74 1B 80 7A 48 00 75 42 0F B7 83 00 07 00 00";
    private const string SigRtmSubmit = "48 89 86 20 07 00 00 48 8B 05 ?? ?? ?? ?? C6 40 7B 01 B0 01";

    // RVA 0x374CB0  bool DlssManager::CreateFeature(DlssManager*)
    private const string SigCreateFeature = "40 56 48 83 EC 20 F6 81 81 01 00 00 01 48 8B F1 75 08 32 C0 48 83 C4 20";

    // RVA 0x375640  bool DlssEvaluate(DlssEvalArgs*) - runs on the render thread every frame DLSS is used
    private const string SigEvaluate = "40 55 53 48 8D AC 24 58 FF FF FF 48 81 EC A8 01 00 00 48 8B 05 ?? ?? ?? ?? 48 8B D9";

    // RenderManager::Init DLSS allocation block (resolves GameAlloc & DlssManager::ctor)
    private const string SigDlssAllocSite = "48 8B 05 ?? ?? ?? ?? 8B 90 84 00 00 00 C1 EA 0C F6 C2 01 74 3D 45 33 C0 33 D2 B9 88 01 00 00 E8 ?? ?? ?? ?? 48 85 C0 74 0A 48 8B C8 E8 ?? ?? ?? ?? EB 03 49 8B C7 48 89 87 20 42 00 00";

    // DlssManager::Cleanup(DlssManager*) - must skip NGX shutdown when using virtual Radeon DLSS
    private const string SigCleanup = "48 89 5C 24 10 48 89 6C 24 18 56 57 41 56 48 83 EC 20 0F B6 81 81 01 00 00 33 ED 48 8B D9 A8 01 74 7C";

    // GraphicsConfig
    private const int CfgDepthOfField = 0x26;
    private const int CfgRadialBlur = 0x28;
    private const int CfgDynEnable = 0x44;
    private const int CfgDynActive = 0x45;
    private const int CfgDynRefresh = 0x48;
    private const int CfgDynThreshold = 0x49;
    private const int CfgRezoScale = 0x4C; // float, 3D resolution scale slider / 100
    private const int CfgUpscaleType = 0x54; // 1 = FSR, 2 = DLSS
    private const int CfgDlssMode = 0x55;

    // DlssManager (0x188 bytes)
    private const int DlssDisplay = 0xA0;
    private const int DlssOptimal = 0xA8;
    private const int DlssMin = 0xB0;
    private const int DlssMax = 0xB8;
    private const int DlssPerfQuality = 0xC0;
    private const int DlssPreset = 0xC4;
    private const int DlssUseRezoScale = 0x180;
    private const int DlssFlags = 0x181;

    // RenderTargetManager
    private const int RtmAppliedH = 0x700;
    private const int RtmTargetH = 0x702;
    private const int RtmMaxH = 0x704;
    private const int RtmMinH = 0x706;
    private const int RtmWasDynamic = 0x708;
    private const int RtmGpuMs = 0x70C;
    private const int RtmFrameAvg = 0x710;
    private const int RtmScale = 0x71C;
    private const int RtmScaleX = 0x720;
    private const int RtmScaleY = 0x724;

    // DlssManager committed copy of the 0xA0 block (compared every SelectMode; a mismatch recreates the feature)
    private const int DlssCommittedDisplay = 0xCC;

    // DlssEvalArgs (built at DlssManager+0xF8 by 0x374050, copied into the render command)
    private const int EvalOutputTexture = 0x08; // Kernel::Texture* of the DLSS output
    private const int EvalJitter = 0x28; // float2, from camera+0x278
    private const int EvalMvScale = 0x30; // float2, the game uses Device width/height (display size)
    private const int EvalDlss = 0x38;
    private const int EvalSubrect = 0x48; // uint2 render size (RTM+0x428)
    private const int EvalReset = 0x50; // byte

    // Kernel::Device
    private const int DevRequestResolutionChange = 0x7A;
    private const int DevWidth = 0x8C;
    private const int DevHeight = 0x90;

    private delegate byte SelectModeDelegate(nint dlss, uint* displaySize, byte flag);
    private delegate byte RangeCallbackDelegate(uint* displaySize, uint* optimal, uint* min, uint* max);
    private delegate byte CreateFeatureDelegate(nint dlss);
    private delegate byte EvaluateDelegate(nint args);
    private delegate void CleanupDelegate(nint dlss);

    private readonly Configuration config;
    private readonly FileLog log;

    private readonly Hook<SelectModeDelegate>? selectHook;
    private readonly Hook<RangeCallbackDelegate>? rangeHook;
    private readonly Hook<CreateFeatureDelegate>? createHook;
    private readonly Hook<EvaluateDelegate>? evalHook;
    private readonly Hook<CleanupDelegate>? cleanupHook;

    private delegate* unmanaged[Cdecl]<nuint, nuint, uint, nint> gameAlloc;
    private delegate* unmanaged[Cdecl]<nint, nint> dlssCtor;
    private nint rangeCallbackAddress;
    private nint* dlssOwnerGlobal;
    private int dlssManagerOffset;
    private bool spoofedCapability;
    private volatile bool virtualDlssActive;
    private nint virtualDlssPtr;

    internal bool VirtualDlssSupported => HooksOk && cleanupHook != null && gameAlloc != null && dlssCtor != null && rangeCallbackAddress != 0 && dlssOwnerGlobal != null && dlssManagerOffset != 0;
    internal bool VirtualDlssActive => virtualDlssActive;
    private byte* DlssOwner() => dlssOwnerGlobal != null ? (byte*)(*dlssOwnerGlobal) : null;

    private nint dlssManager;
    private byte? originalModeByte;
    internal bool KeepOnReload;
    internal int SavedMode => originalModeByte.HasValue ? originalModeByte.Value : -1;
    internal void Resume(int savedMode)
    {
        if(!HooksOk)return;
        originalModeByte=savedMode is >=0 and <=255 ? (byte)savedMode : null;
        pendingApply=forceRecreate=false;
        log.Info("DLSS retained on automatic reload");
    }
    private string lastSelectLine = string.Empty;
    private string lastRangeLine = string.Empty;
    private volatile bool pendingApply = true;
    private long nextStats;
    private long lastApplyRequest = -1001;
    private (byte, byte)? lastWatch;
    private readonly PoseDlss poseDlss=new();
    private readonly bool targetRefreshVerified;
    private long? verifyApplyAt;
    private bool forceRecreate = true;
    private volatile bool recoverNrCreate;

    public void RecoverNrCreate()
    {
        if (!HooksOk) return;
        recoverNrCreate = true;
        RequestHistoryReset("SodiumNR capture create flags");
        ApplyNow("SodiumNR capture create flags");
    }
    private readonly Sharpener sharpener;
    private string pendingApplyReason = "startup";
    private volatile bool historyResetPending;
    private string historyResetReason = string.Empty;


    // Shares the active frame generation backend with Present.
    public FramePacing? Pacing { get; set; }

    public string SharpenState => this.sharpener.State;


    private readonly CallbackLifetime callbacks=new();
    private long frames, sampledFrames;
    internal long SuccessfulFrames=>Interlocked.Read(ref frames);
    private long sampleTime=Stopwatch.GetTimestamp();
    private uint curW,curH,outW,outH;
    private int ngxMode;
    private DlssStatus status=new();

    public bool HooksOk { get; }

    public DlssStatus Status => Volatile.Read(ref status);

    public DlssController(Configuration config, FileLog log)
    {
        this.config = config;
        this.log = log;

        using var process=Process.GetCurrentProcess();
        var module = process.MainModule!;
        log.Info($"==== SodiumXIV start | exe={module.FileName} base=0x{module.BaseAddress:X} game={ReadGameVersion(module.FileName)}");
        this.sharpener = new Sharpener(log);

        this.selectHook = this.TryHook<SelectModeDelegate>("DlssManager::SelectMode", SigSelectMode, this.SelectModeDetour, module.BaseAddress);
        this.rangeHook = this.TryHook<RangeCallbackDelegate>("RTM DLSS range callback", SigRangeCallback, this.RangeDetour, module.BaseAddress);
        this.createHook = this.TryHook<CreateFeatureDelegate>("DlssManager::CreateFeature", SigCreateFeature, this.CreateFeatureDetour, module.BaseAddress);
        this.evalHook = this.TryHook<EvaluateDelegate>("DLSS evaluate", SigEvaluate, this.EvaluateDetour, module.BaseAddress);

        HooksOk=selectHook!=null && rangeHook!=null && createHook!=null && evalHook!=null;
        if(!HooksOk){
            pendingApply=false;
            CloseHooks();
            log.Warn("DLSS 兼容性检查失败，未启用任何 DLSS Hook");
            return;
        }
        try{
            if (Plugin.SigScanner.TryScanText(SigRangeCallback, out var rangeAddr))
            {
                rangeCallbackAddress = rangeAddr;
                if (*(byte*)(rangeAddr + 0x15) == 0x48 && *(byte*)(rangeAddr + 0x16) == 0x8B && *(byte*)(rangeAddr + 0x17) == 0x05 &&
                    *(byte*)(rangeAddr + 0x25) == 0x48 && *(byte*)(rangeAddr + 0x26) == 0x8B && *(byte*)(rangeAddr + 0x27) == 0x98)
                {
                    int off = *(int*)(rangeAddr + 0x28);
                    if (off is >= 0x100 and <= 0x20000)
                    {
                        dlssOwnerGlobal = (nint*)(rangeAddr + 0x1C + *(int*)(rangeAddr + 0x18));
                        dlssManagerOffset = off;
                    }
                }
            }
            if (dlssOwnerGlobal != null && Plugin.SigScanner.TryScanText(SigDlssAllocSite, out var allocSite) &&
                *(byte*)(allocSite + 0x1F) == 0xE8 && *(byte*)(allocSite + 0x2C) == 0xE8)
            {
                nint allocFn = allocSite + 0x24 + *(int*)(allocSite + 0x20);
                nint ctorFn = allocSite + 0x31 + *(int*)(allocSite + 0x2D);
                gameAlloc = (delegate* unmanaged[Cdecl]<nuint, nuint, uint, nint>)allocFn;
                dlssCtor = (delegate* unmanaged[Cdecl]<nint, nint>)ctorFn;
                cleanupHook = TryHook<CleanupDelegate>("DlssManager::Cleanup", SigCleanup, this.CleanupDetour, module.BaseAddress);
                if (cleanupHook != null)
                    log.Info($"FSR 4 虚拟 DLSS 通道就绪 · owner=+0x{(nint)dlssOwnerGlobal - module.BaseAddress:X}+0x{dlssManagerOffset:X} alloc=+0x{allocFn - module.BaseAddress:X} ctor=+0x{ctorFn - module.BaseAddress:X}");
            }
        }catch(Exception e){log.Warn("FSR 4 虚拟 DLSS 扫描跳过 · "+e.Message);}
        pendingApply=forceRecreate=config.Enabled;
        try{
            targetRefreshVerified=Plugin.SigScanner.TryScanText(SigRtmRefresh,out _) &&
                Plugin.SigScanner.TryScanText(SigRtmSubmit,out _);
        }catch(Exception e){log.Warn("RTM 入口检查失败 · "+e.Message);}
        if(!targetRefreshVerified)log.Warn("未识别 RTM 局部刷新，DLSS 设置等待游戏重新选档");
        this.LogConfig("startup");

        try{
            selectHook!.Enable();
            rangeHook!.Enable();
            createHook!.Enable();
            evalHook!.Enable();
            cleanupHook?.Enable();
        }catch(Exception e){
            HooksOk=false;
            pendingApply=false;
            CloseHooks();
            log.Error("DLSS 初始化已回滚 · "+e.Message);
        }
    }

    private void CloseHooks()
    {
        var cleanup=new Teardown(log.Warn);
        if(evalHook!=null)cleanup.Run(evalHook.Disable);
        if(createHook!=null)cleanup.Run(createHook.Disable);
        if(rangeHook!=null)cleanup.Run(rangeHook.Disable);
        if(selectHook!=null)cleanup.Run(selectHook.Disable);
        if(cleanupHook!=null)cleanup.Run(cleanupHook.Disable);
        callbacks.Close(()=>{
            cleanup.Release(evalHook);
            cleanup.Release(createHook);
            cleanup.Release(rangeHook);
            cleanup.Release(selectHook);
            cleanup.Release(cleanupHook);
            cleanup.Release(sharpener);
        });
    }

    internal bool EnsureVirtualDlss()
    {
        if (!VirtualDlssSupported) return false;
        var dev = Device.Instance();
        var owner = DlssOwner();
        var rtm = (byte*)RenderTargetManager.Instance();
        if (dev == null || owner == null || rtm == null) return false;

        if (!dev->IsDlssSupported)
        {
            dev->CapabilityFlags |= 0x1000u;
            spoofedCapability = true;
        }
        nint existing = *(nint*)(owner + dlssManagerOffset);
        if (existing == 0)
        {
            nint mem = gameAlloc(0x188, 0, 0);
            if (mem == 0) return false;
            dlssCtor(mem);
            *(nint*)(owner + dlssManagerOffset) = mem;
            existing = mem;
            log.Info($"FSR 4 · 已初始化虚拟 DlssManager (owner=0x{(nint)owner:X}, dlss=0x{mem:X})");
        }
        else if (virtualDlssPtr != existing)
        {
            log.Info($"FSR 4 · 复用 DlssManager (owner=0x{(nint)owner:X}, dlss=0x{existing:X})");
        }
        virtualDlssPtr = existing;
        dlssManager = existing;
        if (*(nint*)(rtm + 0x730) == 0)
        {
            *(nint*)(rtm + 0x730) = rangeCallbackAddress;
            log.Info("FSR 4 · 已挂接 RTM DLSS 范围回调");
        }
        if (!virtualDlssActive)
        {
            virtualDlssActive = true;
            log.Info("FSR 4 · 已激活虚拟 DLSS 通道（原生 Halton Jitter + HDR 输入）");
        }
        return true;
    }

    internal void DisableVirtualDlss()
    {
        if (!virtualDlssActive && !spoofedCapability) return;
        virtualDlssActive = false;
        try
        {
            var dev = Device.Instance();
            if (spoofedCapability && dev != null)
            {
                dev->CapabilityFlags &= ~0x1000u;
                spoofedCapability = false;
            }
            var owner = DlssOwner();
            if (owner != null && virtualDlssPtr != 0 && *(nint*)(owner + dlssManagerOffset) == virtualDlssPtr)
            {
                *(byte*)(virtualDlssPtr + DlssFlags) &= 0xFC;
                *(ulong*)(virtualDlssPtr + 0x98) = 0;
            }
        }
        catch (Exception e) { log.Warn("FSR 4 · 停用虚拟 DLSS 通道异常 · " + e.Message); }
    }

    private void CleanupDetour(nint dlss)
    {
        using var lease = callbacks.Enter();
        if (!lease.Entered) { cleanupHook!.OriginalDisposeSafe(dlss); return; }
        // Never let Cleanup call into NVIDIA NGX when our virtual Radeon DlssManager has no NGX handles.
        if (dlss != 0 && (dlss == virtualDlssPtr || (*(nint*)(dlss + 0x158) == 0 && *(nint*)(dlss + 0x160) == 0)))
        {
            *(byte*)(dlss + DlssFlags) &= 0xFC;
            *(ulong*)(dlss + 0x98) = 0;
        }
        cleanupHook!.Original(dlss);
    }

    private Hook<T>? TryHook<T>(string name, string sig, T detour, nint moduleBase) where T : Delegate
    {
        try
        {
            if (!Plugin.SigScanner.TryScanText(sig, out var address))
            {
                this.log.Error($"hook {name}: signature NOT found");
                return null;
            }

            var hook = Plugin.GameInterop.HookFromAddress(address, detour);
            this.log.Info($"hook {name}: found at ffxiv_dx11.exe+0x{address - moduleBase:X}");
            return hook;
        }
        catch (Exception e)
        {
            this.log.Error($"hook {name}: failed: {e.Message}");
            return null;
        }
    }

    // ------------------------------------------------------------------ hooks

    private byte SelectModeDetour(nint dlss, uint* displaySize, byte flag)
    {
        using var lease=callbacks.Enter();
        if(!lease.Entered)return selectHook!.OriginalDisposeSafe(dlss,displaySize,flag);
        this.dlssManager = dlss;
        if (virtualDlssActive && dlss != 0 && displaySize != null && displaySize[0] >= 128 && displaySize[1] >= 72)
        {
            uint dw = displaySize[0], dh = displaySize[1];
            var xe = XeScale.From(config.XeSpatialMode, config.XeSpatialPercent, config.XeSpatialLock, config.XeSpatialSharpness);
            float ratio = xe.Mode == 0 ? 1.0f : Math.Clamp(xe.Ratio, 1f / 3f, 1f);
            uint optW = Math.Clamp((uint)MathF.Round(dw * ratio), 128u, dw);
            uint optH = Math.Clamp((uint)MathF.Round(dh * ratio), 72u, dh);
            if (optW < dw && (optW & 1) != 0) optW--;
            if (optH < dh && (optH & 1) != 0) optH--;
            uint minW = xe.Locked ? optW : Math.Max(128u, (optW * 2 / 3) & ~1u);
            uint minH = xe.Locked ? optH : Math.Max(72u, (optH * 2 / 3) & ~1u);
            uint maxW = optW, maxH = optH;
            int perfQ = ratio >= 0.99f ? 5 : ratio >= 0.63f ? 2 : ratio >= 0.55f ? 1 : ratio >= 0.43f ? 0 : 3;

            bool changed = *(uint*)(dlss + DlssCommittedDisplay) != dw || *(uint*)(dlss + DlssCommittedDisplay + 4) != dh ||
                           *(uint*)(dlss + DlssCommittedDisplay + 8) != optW || *(uint*)(dlss + DlssCommittedDisplay + 12) != optH;

            *(uint*)(dlss + DlssDisplay) = dw; *(uint*)(dlss + DlssDisplay + 4) = dh;
            *(uint*)(dlss + DlssOptimal) = optW; *(uint*)(dlss + DlssOptimal + 4) = optH;
            *(uint*)(dlss + DlssMin) = minW; *(uint*)(dlss + DlssMin + 4) = minH;
            *(uint*)(dlss + DlssMax) = maxW; *(uint*)(dlss + DlssMax + 4) = maxH;
            *(int*)(dlss + DlssPerfQuality) = perfQ;
            *(ulong*)(dlss + DlssPreset) = 3;

            // Mirror the 0x2C-byte committed block at +0xCC so RtmDlssRange reads +0xD4/+0xDC/+0xE4 directly.
            Buffer.MemoryCopy((void*)(dlss + DlssDisplay), (void*)(dlss + DlssCommittedDisplay), 0x2C, 0x2C);
            // BuildEvalArgs (0x373D60) dereferences [dlss+0x168/0x170/0x178]; never arm featureReady until the
            // target-rebuild pass (0x35DC2C) has bound all three textures to our virtual DlssManager.
            bool texturesReady = *(nint*)(dlss + 0x168) != 0 && *(nint*)(dlss + 0x170) != 0 && *(nint*)(dlss + 0x178) != 0;
            byte flags = *(byte*)(dlss + DlssFlags);
            if (texturesReady)
            {
                *(ulong*)(dlss + 0x98) = 1; // non-zero mode count required by BuildEvalArgs (0x373D82)
                flags = (byte)((flags & ~0x30) | 0x03 | (changed ? 0x08 : 0)); // initialized+featureReady, reset on size change
            }
            else
            {
                *(ulong*)(dlss + 0x98) = 0;
                flags = (byte)((flags & ~0x22) | 0x11); // initialized+needsCreate; wait for 0x35DC2C target bind
            }
            *(byte*)(dlss + DlssFlags) = flags;

            Pacing?.Generation?.Rebuild?.Selected(true, dlss, optW, optH, dw, dh, perfQ);
            var line = $"VirtualDLSS SelectMode -> ok | display={dw}x{dh} render={optW}x{optH} ({ratio:P1}, lock={xe.Locked}, tex={texturesReady}, f={flag}) mode={PerfQualityName(perfQ)}";
            if (line != this.lastSelectLine) { this.lastSelectLine = line; this.log.Enqueue(line); }
            return 1;
        }
        var rebuild=Pacing?.Generation?.Rebuild;
        var cfg = (byte*)GraphicsConfig.Instance();
        var active = this.config.Enabled && this.config.Mode != DlssMode.GameDefault && cfg != null && cfg[CfgUpscaleType] == 2;

        var swappedScale = false;
        var swappedDynamic = false;
        byte dynamicBefore=cfg!=null?cfg[CfgDynActive]:(byte)0;
        byte requestedMode=0;
        var savedScale = 0f;
        byte modeBefore = cfg != null ? cfg[CfgDlssMode] : (byte)0;

        try
        {
            if (cfg != null && this.originalModeByte.HasValue && !active)
            {
                // plugin disabled / game-default mode: hand the game its own value back
                cfg[CfgDlssMode] = this.originalModeByte.Value;
                *(byte*)(dlss + DlssUseRezoScale) = 0;
            }

            if (!pendingApply && (this.recoverNrCreate || (this.forceRecreate && this.config.Enabled)) && cfg != null && cfg[CfgUpscaleType] == 2)
            {
                // Same trick the game uses in its own failure path: invalidate the committed block so
                // SelectMode sees a change, releases the feature and creates it again (with our preset).
                this.forceRecreate = false;
                this.recoverNrCreate = false;
                *(uint*)(dlss + DlssCommittedDisplay) = 0xFFFFFFFF;
                this.log.Enqueue("forcing DLSS feature re-creation (startup / preset / NR)");
            }

            if (active)
            {
                this.originalModeByte ??= cfg[CfgDlssMode];
                requestedMode=this.EffectiveModeCode();
                cfg[CfgDlssMode] = requestedMode;
                var custom = this.config.Mode == DlssMode.Custom;
                *(byte*)(dlss + DlssUseRezoScale) = (byte)(custom ? 1 : 0);
                if (custom)
                {
                    savedScale = *(float*)(cfg + CfgRezoScale);
                    *(float*)(cfg + CfgRezoScale) = this.CustomScale;
                    swappedScale = true;
                }
                // Resolve the live GPose flag before the framework tick. A failed
                // state query must still let the game's selection run.
                swappedDynamic=dynamicBefore==0&&PoseDlss.NeedsMode(dynamicBefore,requestedMode,Plugin.ClientState.IsGPosing);
            }
        }
        catch (Exception e)
        {
            this.log.Error($"SelectMode pre: {e}");
        }

        byte result;
        try
        {
            // With this flag clear the game bypasses the mode byte and picks DLAA.
            // Expose the requested mode only during this query, not during rendering.
            if(swappedDynamic)cfg[CfgDynActive]=1;
            result = this.selectHook!.Original(dlss, displaySize, flag);
        }
        finally
        {
            if(swappedDynamic)cfg[CfgDynActive]=dynamicBefore;
            if (swappedScale)
                *(float*)(cfg + CfgRezoScale) = savedScale;
        }

        try
        {
            var display=displaySize!=null?displaySize:(uint*)(dlss+DlssDisplay);
            uint w=*(uint*)(dlss+DlssOptimal),h=*(uint*)(dlss+DlssOptimal+4);
            int ngx=*(int*)(dlss+DlssPerfQuality);
            rebuild?.Selected(result!=0,dlss,w,h,display[0],display[1],ngx);
            poseDlss.Selected(dynamicBefore,requestedMode,ngx,active&&result!=0&&w!=0&&h!=0,
                Environment.TickCount64,(display[0],display[1]),w==display[0]&&h==display[1]);
            var line = $"SelectMode -> {(result != 0 ? "ok" : "FAILED")} | display={Dim(displaySize)} cfgMode {modeBefore}->{(cfg != null ? cfg[CfgDlssMode] : 0)} " +
                       $"| NGX mode={PerfQualityName(*(int*)(dlss + DlssPerfQuality))} optimal={Dim((uint*)(dlss + DlssOptimal))} " +
                       $"min={Dim((uint*)(dlss + DlssMin))} max={Dim((uint*)(dlss + DlssMax))} useRezoScale={*(byte*)(dlss + DlssUseRezoScale)} " +
                       $"flags=0x{*(byte*)(dlss + DlssFlags):X2}" + (swappedDynamic?" (GPose)":active ? string.Empty : " (pass-through)");
            if (line != this.lastSelectLine)
            {
                this.lastSelectLine = line;
                this.log.Enqueue(line);
            }

            if (result == 0 && active)
                this.log.Enqueue("WARNING: DLSS SelectMode failed while forcing a mode; the game may fall back to FSR.");
        }
        catch
        {
            // logging only
        }

        return result;
    }

    private byte RangeDetour(uint* displaySize, uint* optimal, uint* min, uint* max)
    {
        using var lease=callbacks.Enter();
        if(!lease.Entered)return rangeHook!.OriginalDisposeSafe(displaySize,optimal,min,max);
        var request=Pacing?.Generation?.Rebuild;
        var result = this.rangeHook!.Original(displaySize, optimal, min, max);

        try
        {
            var origMin = Dim(min);
            var origMax = Dim(max);
            var locked = false;

            bool lockRes = virtualDlssActive
                ? config.XeSpatialLock
                : (this.config.Enabled && this.config.Mode != DlssMode.GameDefault && this.config.LockResolution);
            if (result != 0 && lockRes && optimal[0] != 0 && optimal[1] != 0)
            {
                // The RTM derives width = display.W * height / display.H. Make sure that never exceeds the width
                // the DLSS feature was created with.
                var h = optimal[1];
                if (displaySize[1] != 0)
                {
                    while (h > 1 && (ulong)displaySize[0] * h / displaySize[1] > optimal[0])
                        h--;
                }

                min[0] = max[0] = optimal[0];
                min[1] = max[1] = h;
                locked = true;
            }

            if(result!=0&&request is { AwaitingRange:true }&&displaySize!=null&&optimal!=null)
                request.RangeResolved(displaySize[0],displaySize[1],optimal[0],optimal[1]);

            // On first switch from FSR -> virtual DLSS at the same height, RTM may skip target rebuild;
            // request a target-only refresh (+0x7B) so 0x35DC2C binds [dlss+0x168/0x170/0x178] and 0x35E148 arms DLSS.
            if (result != 0 && virtualDlssActive && virtualDlssPtr != 0 && targetRefreshVerified &&
                (*(nint*)(virtualDlssPtr + 0x168) == 0 || *(nint*)(virtualDlssPtr + 0x170) == 0 || *(nint*)(virtualDlssPtr + 0x178) == 0))
            {
                var dev = (byte*)Device.Instance();
                if (dev != null && dev[DevRequestResolutionChange] == 0 && dev[0x7B] == 0)
                    dev[0x7B] = 1;
            }

            // outputs are uninitialised stack memory when the callback fails (FSR), so don't print them then
            var line = result == 0
                ? $"RTM range -> no DLSS (FSR or DLSS unavailable) | display={Dim(displaySize)}"
                : $"RTM range -> ok | display={Dim(displaySize)} optimal={Dim(optimal)} NGX min={origMin} max={origMax}" +
                  (locked ? $" => LOCKED min=max={Dim(max)}" : " (game dynamic range)");
            if (line != this.lastRangeLine)
            {
                this.lastRangeLine = line;
                this.log.Enqueue(line);
            }
        }
        catch
        {
            // logging only
        }

        return result;
    }

    private byte CreateFeatureDetour(nint dlss)
    {
        using var lease=callbacks.Enter();
        if(!lease.Entered)return createHook!.OriginalDisposeSafe(dlss);
        if (virtualDlssActive && dlss != 0)
        {
            bool texturesReady = *(nint*)(dlss + 0x168) != 0 && *(nint*)(dlss + 0x170) != 0 && *(nint*)(dlss + 0x178) != 0;
            if (texturesReady)
            {
                *(byte*)(dlss + DlssFlags) = (byte)((*(byte*)(dlss + DlssFlags) & ~0x30) | 0x03);
                *(ulong*)(dlss + 0x98) = 1;
            }
            else
            {
                *(byte*)(dlss + DlssFlags) = (byte)((*(byte*)(dlss + DlssFlags) & ~0x32) | 0x01);
                *(ulong*)(dlss + 0x98) = 0;
            }
            return 1;
        }
        var originalPreset = *(int*)(dlss + DlssPreset);
        var swapped = false;
        if (this.config.Enabled && this.config.Preset != PresetOverride.Game)
        {
            *(int*)(dlss + DlssPreset) = (int)this.config.Preset;
            swapped = true;
        }

        try
        {
            this.log.Enqueue($"CreateFeature: render={Dim((uint*)(dlss + DlssOptimal))} output={Dim((uint*)(dlss + DlssDisplay))} " +
                             $"mode={PerfQualityName(*(int*)(dlss + DlssPerfQuality))} preset {PresetName(originalPreset)} -> {PresetName(*(int*)(dlss + DlssPreset))}");
            return this.createHook!.Original(dlss);
        }
        finally
        {
            if (swapped)
                *(int*)(dlss + DlssPreset) = originalPreset;
        }
    }

    /// <summary>Set the DLSS Reset flag on the next evaluate: DLSS drops its history for one frame, and the
    /// RenoDX DLSS5 addon treats it as a scene cut (Neural Rendering history and stabilizer start over).</summary>
    public void RequestHistoryReset(string reason)
    {
        this.historyResetReason = reason;
        this.historyResetPending = true;
    }

    [ThreadStatic] internal static bool InGameDlss;

    private byte EvaluateDetour(nint args)
    {
        using var lease=callbacks.Enter();
        if(!lease.Entered)return evalHook!.OriginalDisposeSafe(args);
        float gmx = 0, gmy = 0;
        if (this.historyResetPending)
        {
            this.historyResetPending = false;
            try
            {
                *(byte*)(args + EvalReset) = 1;
                this.log.Enqueue($"forced DLSS history reset ({this.historyResetReason}); DLSS 5 sees it as a scene cut");
            }
            catch
            {
                // never block the frame
            }
        }

        try
        {
            gmx = *(float*)(args + EvalMvScale);
            gmy = *(float*)(args + EvalMvScale + 4);
            if (this.config.Enabled && this.config.MvScale == MotionVectorScale.RenderSize)
            {
                var sw = *(uint*)(args + EvalSubrect);
                var sh = *(uint*)(args + EvalSubrect + 4);
                if (sw != 0 && sh != 0)
                {
                    // keep the game's sign convention, only change the magnitude
                    *(float*)(args + EvalMvScale) = gmx < 0 ? -sw : sw;
                    *(float*)(args + EvalMvScale + 4) = gmy < 0 ? -sh : sh;
                }
            }
        }
        catch
        {
            // never block the frame
        }

        var replaced = this.Pacing?.Generation?.ReplaceDlss(args, EvalOutputTexture, EvalSubrect,
            EvalJitter, EvalMvScale, EvalReset) == true;
        byte result = 1;
        if (!replaced)
        {
            if (virtualDlssActive)
            {
                // Never fall through to NVIDIA NGX on Radeon! During the ~130ms async FSR 4 init,
                // keep the output valid without touching NGX.
                try
                {
                    var srcTex = *(Texture**)args;
                    var dstTex = *(Texture**)(args + EvalOutputTexture);
                    if (srcTex != null && dstTex != null && srcTex->D3D11Texture2D != null && dstTex->D3D11Texture2D != null)
                    {
                        var s = (TerraFX.Interop.DirectX.ID3D11Texture2D*)srcTex->D3D11Texture2D;
                        var d = (TerraFX.Interop.DirectX.ID3D11Texture2D*)dstTex->D3D11Texture2D;
                        TerraFX.Interop.DirectX.D3D11_TEXTURE2D_DESC sd = default, dd = default;
                        s->GetDesc(&sd); d->GetDesc(&dd);
                        if (sd.Format == dd.Format && sd.Width == dd.Width && sd.Height == dd.Height)
                        {
                            TerraFX.Interop.DirectX.ID3D11Device* d11 = null;
                            TerraFX.Interop.DirectX.ID3D11DeviceContext* c11 = null;
                            d->GetDevice(&d11);
                            if (d11 != null)
                            {
                                d11->GetImmediateContext(&c11);
                                if (c11 != null) { c11->CopyResource((TerraFX.Interop.DirectX.ID3D11Resource*)d, (TerraFX.Interop.DirectX.ID3D11Resource*)s); c11->Release(); }
                                d11->Release();
                            }
                        }
                    }
                }
                catch { }
            }
            else
            {
                var previous = InGameDlss;
                InGameDlss = true;
                try { result = this.evalHook!.Original(args); }
                finally { InGameDlss = previous; }
            }
        }

        if (result != 0 && this.Pacing?.Generation?.UseFsr4 != true)
        {
            var output = *(nint*)(args + EvalOutputTexture);
            try
            {
                // called every frame so the strength can glide to 0 as well as up
                this.sharpener.Apply(output, this.config.Enabled ? this.config.Sharpness : 0f);
            }
            catch (Exception e)
            {
                this.log.Enqueue($"sharpen exception: {e.Message}");
            }

        }

        try
        {
            var w = *(uint*)(args + EvalSubrect);
            var h = *(uint*)(args + EvalSubrect + 4);
            var jx = *(float*)(args + EvalJitter);
            var jy = *(float*)(args + EvalJitter + 4);
            var reset = *(byte*)(args + EvalReset);
            var umx = *(float*)(args + EvalMvScale);
            var umy = *(float*)(args + EvalMvScale + 4);
            if(result!=0) this.Pacing?.Generation?.Capture(w,h,jx,jy,umx,umy,reset,*(nint*)(args+EvalOutputTexture));
            var dlss = *(nint*)(args + EvalDlss);
            uint ow = 0, oh = 0;
            if (dlss != 0)
            {
                ow = *(uint*)(dlss + DlssDisplay);
                oh = *(uint*)(dlss + DlssDisplay + 4);
            }

            if(result!=0){
                curW=w;curH=h;outW=ow;outH=oh;
                ngxMode=dlss==0?-1:*(int*)(dlss+DlssPerfQuality);
                Interlocked.Increment(ref frames);
            }
        }
        catch
        {
            // statistics only
        }

        return result;
    }

    // ------------------------------------------------------------------ framework tick

    internal void RelieveDynamicResolution()
    {
        if(!HooksOk||!config.Enabled||config.LockResolution||config.Mode==DlssMode.GameDefault||
           pendingApply||verifyApplyAt.HasValue||forceRecreate||!FrameGeneration.GameForeground())return;
        var cfg=(byte*)GraphicsConfig.Instance();
        var rtm=(byte*)RenderTargetManager.Instance();
        var device=(byte*)Device.Instance();
        var live=Status;
        if(cfg==null||cfg[CfgUpscaleType]!=2||cfg[CfgDynActive]!=1||rtm==null||device==null||
           device[DevRequestResolutionChange]!=0||live.EvalsPerSecond<=0||live.OutputH!=*(uint*)(device+DevHeight))return;
        ushort applied=*(ushort*)(rtm+RtmAppliedH);
        ushort hint=FrameBudget.ScaleHint(live.OutputH,live.RenderH,applied,*(ushort*)(rtm+RtmTargetH),
            *(ushort*)(rtm+RtmMinH),*(ushort*)(rtm+RtmMaxH));
        if(hint==0)return;
        // Leave the mode, min/max, GPose and all user settings untouched.
        if(Interlocked.CompareExchange(ref *(ushort*)(rtm+RtmTargetH),hint,applied)==applied)
            log.Info($"GPU pressure: DLSS dynamic target {applied} -> {hint}");
    }

    public void Update(bool gpose)
    {
        // Spatial scaling also needs the worker barrier when NGX hooks are absent.
        var output=Pacing?.Generation;
        if (!HooksOk&&!pendingApply&&output?.Rebuild==null)return;
        // The DLSS mode is only re-selected when the render targets are rebuilt, so watch for the
        // situations where the game would otherwise keep a stale size (lobby -> in game, FSR -> DLSS).
        var cfg = (byte*)GraphicsConfig.Instance();
        if (HooksOk && cfg != null)
        {
            var watch = (cfg[CfgUpscaleType], cfg[CfgDynActive]);
            if (this.lastWatch.HasValue && this.lastWatch.Value != watch)
            {
                this.log.Info($"game state changed: upscaleType {this.lastWatch.Value.Item1}->{watch.Item1}, dynActive {this.lastWatch.Value.Item2}->{watch.Item2}");
            }
            var dev=Device.Instance();
            if(poseDlss.Rebuild(Environment.TickCount64,gpose,
                config.Enabled&&config.Mode!=DlssMode.GameDefault,EffectiveModeCode(),lastWatch,watch,
                dev==null?default:(dev->Width,dev->Height),config.Mode==DlssMode.Dlaa))
                ApplyNow("game state changed (lobby/zone or upscaler switch)");
            else if(poseDlss.ReusedOnEntry)
                log.Info("DLSS 已匹配当前画面，跳过重复入场重建");

            this.lastWatch = watch;
        }

        bool needsSelection=HooksOk&&cfg!=null&&cfg[CfgUpscaleType]==2;
        bool leftDlss=cfg!=null&&cfg[CfgUpscaleType]!=2;
        if(leftDlss)verifyApplyAt=null;
        if (pendingApply && Environment.TickCount64-lastApplyRequest>1000)
        {
            // Retire on the window thread without blocking its message pump. Both
            // manual edits and automatic zone/GPose/route changes take this path.
            verifyApplyAt=null;
            if(output?.CancelStalledRebuild(Environment.TickCount64)==true){
                pendingApply=forceRecreate=recoverNrCreate=false;
                log.Warn("DLSS rebuild cancelled before issuing the device request");
            }
            else if (output?.PrepareDlssRebuild()!=false &&
                RequestResolutionChange(pendingApplyReason,output,needsSelection))
            {
                poseDlss.Applied();
                if(needsSelection)verifyApplyAt=lastApplyRequest+3000;
            }
        }

        if (!pendingApply && this.verifyApplyAt.HasValue && Environment.TickCount64 >= this.verifyApplyAt.Value)
        {
            this.verifyApplyAt = null;
            if (output?.Rebuild is { AwaitingRange:true, Late:false } && needsSelection && FrameGeneration.GameForeground())
            {
                // A retry must never promote an internal size change to a swap-chain resize.
                var dev=Device.Instance();
                if(dev!=null&&dev->RequestResolutionChange==0&&
                   RefreshTargets((nint)cfg,(nint)RenderTargetManager.Instance(),targetRefreshVerified))
                    log.Warn("DLSS 尚未返回渲染范围，已再请求一次局部刷新");
            }
        }

        var tick=Environment.TickCount64;
        output?.ObserveRebuild(tick,pendingApply,leftDlss,Pacing?.HookOk==true);
        if(!HooksOk)return;
        if(tick>=nextStats){
            nextStats=tick+1000;
            PublishStatus();
        }
    }

    /// <summary>Re-run the game's render-target/DLSS setup after output retirement.</summary>
    public void ApplyNow(string reason)
    {
        this.pendingApplyReason = this.pendingApply && this.pendingApplyReason != reason ? $"{this.pendingApplyReason} + {reason}" : reason;
        this.pendingApply = true;
    }

    internal static bool RefreshTargets(nint config,nint targets,bool verified)
    {
        var cfg=(byte*)config;
        var rtm=(byte*)targets;
        if(!verified||cfg==null||rtm==null||cfg[CfgUpscaleType]!=2||
           cfg[CfgDynActive]>1||cfg[CfgDynRefresh]>1||rtm[RtmWasDynamic]>1)return false;
        // Leave the game in control of both heights and the active mode. It
        // consumes these flags when it queries the new min/max via RangeDetour.
        if(cfg[CfgDynActive]!=0)cfg[CfgDynRefresh]=1;
        else rtm[RtmWasDynamic]=1;
        return true;
    }

    private bool RequestResolutionChange(string reason,FrameGeneration? output=null,bool needsSelection=false)
    {
        var device = (byte*)Device.Instance();
        var cfg=(byte*)GraphicsConfig.Instance();
        var rtm=RenderTargetManager.Instance();
        if (device == null || rtm == null || cfg==null || device[DevRequestResolutionChange]!=0)
            return false;

        this.lastApplyRequest = Environment.TickCount64;
        output?.DlssRebuildIssued(lastApplyRequest,needsSelection);
        if(needsSelection&&output?.Rebuild is {} request)request.AwaitingRange=true;
        pendingApply=false;
        if(needsSelection||cfg[CfgUpscaleType]==2){
            bool notified=RefreshTargets((nint)cfg,(nint)rtm,targetRefreshVerified);
            log.Info($"DLSS 局部刷新 · {reason} · {(notified?"已通知渲染目标管理器":"等待游戏自行刷新")}");
        }else if(cfg[CfgUpscaleType]==1){
            device[DevRequestResolutionChange] = 1;
            log.Info($"Requested spatial render-target rebuild ({reason}); device size={*(uint*)(device + DevWidth)}x{*(uint*)(device + DevHeight)}");
        }
        return true;
    }

    // Only read game-owned memory during evaluation. The HUD consumes a managed snapshot.
    private void PublishStatus()
    {
        long now=Stopwatch.GetTimestamp();
        long total=Interlocked.Read(ref frames);
        long count=total-sampledFrames;
        double elapsed=Stopwatch.GetElapsedTime(sampleTime,now).TotalSeconds;
        sampleTime=now;
        sampledFrames=total;
        if(count==0 && status.EvalsPerSecond==0)return;
        Volatile.Write(ref status,new DlssStatus{
            EvalsPerSecond=count/Math.Max(.001,elapsed),
            RenderW=curW,RenderH=curH,OutputW=outW,OutputH=outH,
            NgxMode=PerfQualityName(ngxMode)
        });
    }

    // ------------------------------------------------------------------ helpers

    public float CustomScale => Math.Clamp(this.config.CustomScalePercent, 33f, 100f) / 100f;

    private byte EffectiveModeCode()
    {
        if (this.config.Mode != DlssMode.Custom)
            return (byte)this.config.Mode;

        // pick the NGX quality mode closest to the custom ratio (never UltraQuality: unsupported by DLSS 3.5+)
        var s = this.CustomScale;
        if (s >= 0.95f) return (byte)DlssMode.Dlaa;
        if (s >= 0.62f) return (byte)DlssMode.Quality;
        if (s >= 0.54f) return (byte)DlssMode.Balanced;
        if (s >= 0.42f) return (byte)DlssMode.Performance;
        return (byte)DlssMode.UltraPerformance;
    }

    public string DescribeSettings()
    {
        if (!this.config.Enabled)
            return "disabled";
        var mode = this.config.Mode == DlssMode.Custom ? $"Custom {this.config.CustomScalePercent:0.#}%" : this.config.Mode.ToString();
        return $"mode={mode} lock={(this.config.LockResolution ? "on" : "off")} preset={this.config.Preset} mv={this.config.MvScale} sharp={this.config.Sharpness:0.00}";
    }

    private void LogConfig(string reason) => this.log.Info($"settings ({reason}): {this.DescribeSettings()}");

    /// <param name="rebuild">false for settings that apply per frame (motion-vector scale).</param>
    public void OnSettingsChanged(bool rebuild = true)
    {
        this.LogConfig("changed");
        if (!rebuild)
            return;
        this.lastSelectLine = this.lastRangeLine = string.Empty;
        this.forceRecreate = true;
        this.ApplyNow("settings changed");
    }

    private static string ReadGameVersion(string exePath)
    {
        try
        {
            var ver = Path.Combine(Path.GetDirectoryName(exePath)!, "ffxivgame.ver");
            return File.Exists(ver) ? File.ReadAllText(ver).Trim() : "?";
        }
        catch
        {
            return "?";
        }
    }

    private static string Dim(uint* p) => p == null ? "null" : $"{p[0]}x{p[1]}";

    public static string PerfQualityName(int v) => v switch
    {
        0 => "Performance",
        1 => "Balanced",
        2 => "Quality",
        3 => "UltraPerformance",
        4 => "UltraQuality",
        5 => "DLAA",
        _ => $"#{v}",
    };

    private static string PresetName(int v) => v switch
    {
        0 => "Default",
        >= 1 and <= 15 => ((char)('A' + v - 1)).ToString(),
        _ => $"#{v}",
    };

    public void Dispose()
    {
        if(!HooksOk)return; // Already rolled back in the constructor.
        if (virtualDlssActive || spoofedCapability)
        {
            var cfgRestore = (byte*)GraphicsConfig.Instance();
            if (cfgRestore != null && cfgRestore[CfgUpscaleType] == 2)
                cfgRestore[CfgUpscaleType] = 1;
            DisableVirtualDlss();
        }
        CloseHooks();
        if (KeepOnReload || (!this.config.Enabled && !this.originalModeByte.HasValue)) return;
        try
        {
            var cfg = (byte*)GraphicsConfig.Instance();
            if (cfg != null && this.originalModeByte.HasValue)
                cfg[CfgDlssMode] = this.originalModeByte.Value;
            var manager = DlssOwner();
            if (manager != null && dlssManager != 0 && dlssManagerOffset != 0 && *(nint*)(manager + dlssManagerOffset) == dlssManager)
                *(byte*)(this.dlssManager + DlssUseRezoScale) = 0;
            if(Pacing?.Generation?.OutputStillOwned==true)
                log.Info("DLSS unload: output still active, leave the rebuild to the game");
            else this.RequestResolutionChange("plugin unloaded, restoring game behaviour");
        }
        catch (Exception e)
        {
            this.log.Warn($"restore on dispose failed: {e.Message}");
        }

        this.log.Info("==== SodiumXIV stopped");
    }
}

internal sealed class DlssStatus
{
    public double EvalsPerSecond { get; init; }
    public uint RenderW { get; init; }
    public uint RenderH { get; init; }
    public uint OutputW { get; init; }
    public uint OutputH { get; init; }
    public string NgxMode { get; init; } = "?";
}
