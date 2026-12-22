using System.Runtime.InteropServices;
using System.Security.Cryptography;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using TerraFX.Interop.DirectX;
namespace FramePerfect;

internal sealed unsafe partial class FrameGeneration
{
    private const string IntelHash=RuntimeManager.XeHash;
    private delegate* unmanaged<void*,DXGI_ADAPTER_DESC*,int> adapterInfo;
    private delegate* unmanaged<nint*,char*,void*,void*,void*,void*,uint,uint,float,float,float,float,int,int> applyXe;
    private delegate* unmanaged<nint*,char*,void*,void*,void*,uint,uint,int,int,float,int> spatial;
    private delegate* unmanaged<nint,nint*,char*,void*,void*,void*,void*,void*,uint,uint,int,int,float,SpatialProbe*,int> applyOffscreen;
    private XeUiPair xeUiPair;
    private int xeBackBinds,xeFullBinds,xeDepthBinds,xePairs;
    private string? xeUiReject;
    private bool offscreenReported;
    [StructLayout(LayoutKind.Sequential)]
    private struct SpatialPass {
        public nint Target,Input;
        public D3D11_VIEWPORT Viewport;
        public DXGI_FORMAT Format;
    }
    private delegate* unmanaged<nint*,char*,void*,void*,void*,uint,uint,int,int,float,SpatialPass*,SpatialProbe*,int,int> spatialV5;
    [StructLayout(LayoutKind.Sequential)]
    private struct SpatialProbe {public nint Reason;public int Slot;}
    private long nextSpatialLog;
    private delegate* unmanaged<nint*,char*,void*,void*,void*,uint,uint,int,int,float,SpatialPass*,SpatialProbe*,int> spatialV4;
    [StructLayout(LayoutKind.Sequential)]
    private struct SpatialTrail {
        public SpatialPass Prior,Scene;
        public nint Pending,Output;
        public uint Hops;
        public D3D11_VIEWPORT Current;
        public uint Count;
    }
    private SpatialTrail spatialTrail;
    [StructLayout(LayoutKind.Sequential)]
    private struct SpatialStep {
        public nint Reason; // static ASCII in the loaded Xe bridge
        public uint Width,Height,Format;
    }
    private delegate* unmanaged<SpatialTrail*,void*,void*,uint,uint,void*,int,SpatialStep*,void> observeSpatialV5;
    // OnTarget runs BEFORE the bind. Retain only metadata for the tail of
    // this frame and the last lost scene, never D3D references or addresses.
    private readonly record struct SpatialEvent(int Index,string Bind,uint Width,uint Height,
        SpatialStep Step,D3D11_VIEWPORT View,uint Before,uint After){
        public override string ToString(){
            string reason=Step.Reason==0?"":Marshal.PtrToStringAnsi(Step.Reason)??"";
            string source=Step.Width==0?"":$"{Step.Width}×{Step.Height}/f{Step.Format} ";
            string view=View.Width==0?"":$" vp={View.TopLeftX},{View.TopLeftY} {View.Width}×{View.Height}";
            string dest=Width==0?Bind:$"{Bind} {Width}×{Height}";
            return $"#{Index} {source}{reason}{view} → {dest} [{Before}→{After}]";
        }
    }
    private readonly SpatialEvent[] spatialEvents=new SpatialEvent[12];
    private int spatialEventCount;
    private SpatialEvent lastLostScene;
    private bool traceSpatial;
    private void TraceSpatial(string bind,uint width,uint height,uint before,SpatialStep step,D3D11_VIEWPORT view,uint after){
        int i=spatialEventCount++;
        var item=new SpatialEvent(i+1,bind,width,height,step,view,before,after);
        spatialEvents[i%spatialEvents.Length]=item;
        if(before!=0&&after==0)lastLostScene=item;
    }
    private void LogSpatialEvents(){
        if(spatialEventCount==0)return;
        int start=Math.Max(0,spatialEventCount-spatialEvents.Length);
        if(lastLostScene.Index>0&&lastLostScene.Index<=start)log($"XeSS 场景中断 · {lastLostScene}");
        var lines=new List<string>(spatialEvents.Length);
        for(int i=start;i<spatialEventCount;i++)lines.Add(spatialEvents[i%spatialEvents.Length].ToString());
        log("XeSS 绑定顺序 · 绑定前目标 → 即将绑定 [追踪步数] · "+string.Join(" | ",lines));
    }
    private delegate* unmanaged<SpatialTrail*,void*,void*,uint,uint,void*,int,void> observeSpatialV4;
    private bool spatialUnbound;
    private nint trailDepth,trailMotion; // identity only, never dereference
    private uint trailWidth,trailHeight,trailCandidates,trailMatches;
    private string trailBreak="-";
    private D3D11_VIEWPORT candidateView;
    private delegate* unmanaged<SpatialTrail*,void*,void*,uint,uint,void> observeSpatialV3;
    private delegate* unmanaged<nint*,char*,void*,void*,void*,uint,uint,int,int,float,SpatialTrail*,SpatialProbe*,int,int> spatialV6;
    private delegate* unmanaged<SpatialPass*,void*,void> observeSpatial;
    private delegate* unmanaged<nint*,char*,void*,void*,void*,uint,uint,int,int,float,SpatialPass*,int> spatialV3;
    private bool consecutiveSpatial,capturingSpatialGame;
    private long lastGameInput;
    internal bool SpatialGameInput{
        get{
            long stamp=Interlocked.Read(ref lastGameInput);
            return stamp!=0&&Environment.TickCount64-stamp is >=0 and <500&&
                MissingXeScene&&(Enabled||Combined)&&!PlainFrames&&!Paused;
        }
    }
    private readonly XeScaleOverride spatialOverride=new();
    private XeScale spatialOptions=XeScale.Default;
    internal volatile string XeDimensions="";
    private delegate* unmanaged<nint,void> closeXe;
    private nint xeModule,xeSession,adapterSource;
    private string xePath="";
    private Task<string>? verifiedRuntime;
    private Fsr4Upscaler? fsr4;
    private Fsr4Upscaler Fsr4=>fsr4??=new(log);
    internal volatile bool UseFsr4;
    internal volatile bool Fsr4DlssActive;
    private Fsr4Route.VirtualDlssWatchdog virtualDlssWatchdog;
    private int fsr4DlssLogCount;
    private string fsr4Dir="";
    private Task<string>? verifiedFsr4;
    internal string FsrProviderVersion=>fsr4?.ActiveVersion??"";
    internal string ActiveUpscalerName=>UseFsr4?Fsr4Route.DisplayName(fsr4?.ActiveVersion):"XeSS";
    private bool routedDlss,rebuildPending;
    private long nextRoute;
    internal string RouteReason {get;private set;}="";
    // The game channel is an input source, never the user's engine selection.
    internal static bool CanRoute(bool rtx,bool hooks,bool supported,byte channel)=>
        rtx&&hooks&&supported&&channel==1;
    internal static bool RequestRebuild(long now,long next)=>now>=next;
    private nint graphicsOwner;
    private volatile bool xeUnavailable,hasAdapter;
    // Rebuilding the swap chain or retrying XeSS must never re-arm a cancelled session.
    private int autoConsumed,retryPending;
    private long nextAdapterProbe;
    private byte currentChannel;
    internal bool NeedsXeAttention=>xeUnavailable || (UseXe&&!XeActive);
    internal long AdapterLuid;
    internal int DedicatedMiB {get;private set;}
    internal bool Radeon {get;private set;}
    internal bool AdapterReady=>hasAdapter;
    internal bool DlssPending=>hasAdapter&&Rtx&&currentChannel!=2;

    internal static bool AllowsAutoFg(Configuration config) =>
        !config.ForceXeSS && config.PreferGeneration && config.PreferFlip && !config.PreferIntel;

    internal bool TakeAutoRequest(bool allowed,bool active,bool foreground)
    {
        if(!allowed||Rtx||!active||!foreground||Combined||Enabled||Flip)return false;
        return Interlocked.CompareExchange(ref autoConsumed,1,0)==0;
    }
    private volatile bool seenSpatial;
    private volatile int xeCode=int.MinValue;
    private long lastXe;
    private int lastLoggedXe;
    private uint outWidth,outHeight;
    private long xeFrames;
    internal long XeFrames=>Interlocked.Read(ref xeFrames);
    private void DescribeXe(void* texture){
        if(texture==null)return;
        D3D11_TEXTURE2D_DESC desc=default;
        ((ID3D11Texture2D*)texture)->GetDesc(&desc);
        outWidth=desc.Width;outHeight=desc.Height;
    }
    private readonly nint[] targets=new nint[128];
    private int targetCount;
    private bool scenePass,processed;
    internal volatile bool UseXe;
    internal volatile string AdapterName="正在识别渲染设备";
    internal volatile string XeStatus="等待游戏画面";
    internal bool Rtx {get;private set;}
    internal bool XeActive=>UseXe&&xeCode==0&&Environment.TickCount64-Interlocked.Read(ref lastXe)<500;
    internal static bool ChooseXe(bool manual,bool rtx)=>manual||!rtx;
    internal static bool IsRtx(uint vendor,string name)=>vendor==0x10de&&
        name.Contains("RTX",StringComparison.OrdinalIgnoreCase);
    private static void VerifyXe(string path,string hash){
        using var stream=File.OpenRead(path);
        if(Convert.ToHexString(SHA256.HashData(stream))!=hash)throw new IOException("XeSS 文件校验失败");
    }
    private void LoadXe(){
        var bridge=Path.Combine(xeDir,"bridge.sha256");
        if(!File.Exists(bridge))throw new IOException("缺少 XeSS 桥接文件 · 请把 XeSS 文件夹放到 "+xeDir);
        var hash=File.ReadAllText(bridge).Trim();
        if(hash.Length!=64||!hash.All(Uri.IsHexDigit))throw new IOException("XeSS 桥接文件无效");
        string file=Path.Combine(xeDir,hash+".dll");
        if(!File.Exists(file))throw new IOException("缺少 XeSS 桥接文件 · 请重新安装插件");
        VerifyXe(file,hash);
        xeModule=NativeLibrary.Load(file);
        try{BindXe();}
        catch{NativeLibrary.Free(xeModule);xeModule=0;throw;}
    }
    private void BindXe(){
        BindEasu();
        adapterInfo=(delegate* unmanaged<void*,DXGI_ADAPTER_DESC*,int>)NativeLibrary.GetExport(xeModule,"adapterInfo");
        applyXe=(delegate* unmanaged<nint*,char*,void*,void*,void*,void*,uint,uint,float,float,float,float,int,int>)NativeLibrary.GetExport(xeModule,"applyXe");
        spatial=(delegate* unmanaged<nint*,char*,void*,void*,void*,uint,uint,int,int,float,int>)NativeLibrary.GetExport(xeModule,"replaceSpatialV2");
        applyOffscreen=NativeLibrary.TryGetExport(xeModule,"applyOffscreenV1",out var offscreen)
            ?(delegate* unmanaged<nint,nint*,char*,void*,void*,void*,void*,void*,uint,uint,int,int,float,SpatialProbe*,int>)offscreen:null;
        spatialV6=null;observeSpatialV3=null;observeSpatialV4=null;observeSpatialV5=null;
        spatialV5=null;
        if(NativeLibrary.TryGetExport(xeModule,"observeSpatial",out var observe)&&
           NativeLibrary.TryGetExport(xeModule,"replaceSpatialV3",out var replace)){
            if(NativeLibrary.TryGetExport(xeModule,"observeSpatialV2",out var detailed)&&
               NativeLibrary.TryGetExport(xeModule,"replaceSpatialV5",out var active)){
                observe=detailed;
                if(NativeLibrary.TryGetExport(xeModule,"observeSpatialV3",out var advance)&&
                   NativeLibrary.TryGetExport(xeModule,"replaceSpatialV6",out var tracked)){
                    if(NativeLibrary.TryGetExport(xeModule,"observeSpatialV4",out var withDepth))
                        observeSpatialV4=(delegate* unmanaged<SpatialTrail*,void*,void*,uint,uint,void*,int,void>)withDepth;
                    if(observeSpatialV4!=null&&NativeLibrary.TryGetExport(xeModule,"observeSpatialV5",out var trace))
                        observeSpatialV5=(delegate* unmanaged<SpatialTrail*,void*,void*,uint,uint,void*,int,SpatialStep*,void>)trace;
                    observeSpatialV3=(delegate* unmanaged<SpatialTrail*,void*,void*,uint,uint,void>)advance;
                    spatialV6=(delegate* unmanaged<nint*,char*,void*,void*,void*,uint,uint,int,int,float,SpatialTrail*,SpatialProbe*,int,int>)tracked;
                }
                spatialV5=(delegate* unmanaged<nint*,char*,void*,void*,void*,uint,uint,int,int,float,SpatialPass*,SpatialProbe*,int,int>)active;
            }
            observeSpatial=(delegate* unmanaged<SpatialPass*,void*,void>)observe;
            spatialV3=(delegate* unmanaged<nint*,char*,void*,void*,void*,uint,uint,int,int,float,SpatialPass*,int>)replace;
            if(NativeLibrary.TryGetExport(xeModule,"replaceSpatialV4",out var report))
                spatialV4=(delegate* unmanaged<nint*,char*,void*,void*,void*,uint,uint,int,int,float,SpatialPass*,SpatialProbe*,int>)report;
        }
        closeXe=(delegate* unmanaged<nint,void>)NativeLibrary.GetExport(xeModule,"closeXe");
    }
    private void ReleaseXe(){
        offscreenReported=false;
        ReleaseEasu();
        if(xeSession!=0){closeXe(xeSession);xeSession=0;}
        fsr4?.ReleaseSession();
        fsr4DlssLogCount=0;
        xeCode=int.MinValue;lastXe=0;lastLoggedXe=0;seenSpatial=false;nextSpatialLog=0;
        Interlocked.Exchange(ref lastGameInput,0);
        ResetScene();
    }
    private void RequestRouteRebuild(ref byte resolutionChange){
        // Restore game settings on unload, but never issue a device request
        // while an old worker or layer scope is still alive.
        if(!disposed)RouteRebuildRequested=true;
        else if(!OutputStillOwned)resolutionChange=1;
    }
    private void RestoreRoute(){
        var cfg=GraphicsConfig.Instance();
        var device=Device.Instance();
        if(routedDlss&&cfg!=null&&(nint)cfg==graphicsOwner&&cfg->GraphicsRezoUpscaleType==2&&device!=null){
            cfg->GraphicsRezoUpscaleType=1;
            RequestRouteRebuild(ref device->RequestResolutionChange);
        }
        routedDlss=rebuildPending=false;nextRoute=0;
    }
    // Only transfer ownership of the temporary game setting, never a GPU object.
    internal nint TransferDlssRoute(){
        if(!routedDlss)return 0;
        routedDlss=false;
        return graphicsOwner;
    }
    internal void AdoptDlssRoute(nint owner){
        var cfg=GraphicsConfig.Instance();
        if(cfg==null||(nint)cfg!=owner||cfg->GraphicsRezoUpscaleType!=2)return;
        graphicsOwner=owner;
        routedDlss=true;
        resetInput=true;
    }
    private void ApplySpatialScale(GraphicsConfig* cfg,Device* dev,XeScale options,long now){
        if(cfg==null||dev==null)return;
        if(spatialOverride.Update((nint)cfg,ref cfg->GraphicsRezoScale,ref cfg->DynamicRezoEnable,options,now)){
            RequestRouteRebuild(ref dev->RequestResolutionChange);
            log($"XeSS · 渲染比例 {cfg->GraphicsRezoScale:P1} · 动态 {cfg->DynamicRezoEnable}");
        }
    }
    private void RestoreSpatialScale(){
        if(spatialOverride.Active)ApplySpatialScale(GraphicsConfig.Instance(),Device.Instance(),XeScale.Default,0);
    }
    private void DisposeXe(){
        RestoreSpatialScale();
        if(routedDlss)RestoreRoute();
        UseXe=false;
        UseFsr4=false;
        Fsr4DlssActive=false;
        ReleaseXe();
        fsr4?.Dispose();fsr4=null;
        if(xeModule!=0){NativeLibrary.Free(xeModule);xeModule=0;}
    }
    private void XeError(string error){
        UseXe=false;xeUnavailable=true;
        XeStatus=$"{ActiveUpscalerName} 未接管 · "+error;log(XeStatus);
    }
    internal void UpdateXe(bool manual,bool hooksOk,XeScale spatialSettings)=>
        UpdateUpscaler(manual,hooksOk,spatialSettings,false,false,null);
    internal void UpdateUpscaler(bool manual,bool hooksOk,XeScale spatialSettings,bool preferFsr4,bool wantFsr4Dlss,DlssController? dlssCtrl){
        if(disposed)return;
        if(Interlocked.Exchange(ref retryPending,0)!=0){
            // A UI request must not clear the path underneath an in-flight render callback.
            xeUnavailable=easuDisabled=false;
            virtualDlssWatchdog.Reset();
            nextAdapterProbe=0;nextRoute=0;
            hasAdapter=false;
            verifiedRuntime=null;
            verifiedFsr4=null;
            fsr4Dir="";
        }
        Device* easuDevice=null;
        try{
            // Unified output owns the foreground watchdog. A stale XeSS timestamp
            // while the game is minimized must not cancel a running session.
            if(xeUnavailable){
                RestoreSpatialScale();
                if(xeSession!=0)lock(gate)ReleaseXe();
                return;
            }
            var dev=Device.Instance();
            if(dev==null||dev->SwapChain==null||dev->SwapChain->DXGISwapChain==null)return;
            var sc=dev->SwapChain->DXGISwapChain;
            if(!hasAdapter||adapterSource!=(nint)sc){
                if(Environment.TickCount64<nextAdapterProbe)return;
                lock(gate){
                    hasAdapter=false;
                    UseXe=false;
                    ReleaseXe();
                    if(verifiedRuntime==null)xePath="";
                    if(xeModule==0)LoadXe();
                    DXGI_ADAPTER_DESC info=default;
                    if(adapterInfo(sc,&info)!=0){
                        nextAdapterProbe=Environment.TickCount64+1000;
                        AdapterName="暂未识别渲染设备，正在重试";
                        return;
                    }
                    nextAdapterProbe=0;nextRoute=0;
                    AdapterName=new string((char*)&info.Description);
                    AdapterLuid=((long)info.AdapterLuid.HighPart<<32)|info.AdapterLuid.LowPart;
                    DedicatedMiB=(int)(info.DedicatedVideoMemory>>20);
                    Radeon=info.VendorId==0x1002;
                    Rtx=IsRtx(info.VendorId,AdapterName);
                    log($"DXGI 渲染设备 · {AdapterName} · {info.VendorId:X4}:{info.DeviceId:X4} · RTX={Rtx}");
                    hasAdapter=true;adapterSource=(nint)sc;
                }
            }
            var graphics=GraphicsConfig.Instance();
            if(graphics==null)return;
            if(graphicsOwner!=(nint)graphics){
                graphicsOwner=(nint)graphics;routedDlss=rebuildPending=false;nextRoute=0;
            }
            bool want=ChooseXe(manual,Rtx);
            bool wantFsr4=Fsr4Route.WantFsr4(want,Rtx,Radeon,preferFsr4);
            if(!wantFsr4||!wantFsr4Dlss)virtualDlssWatchdog.Reset();
            bool allowRadeonDlss=Fsr4Route.AllowVirtualDlss(wantFsr4,wantFsr4Dlss,Runtimes.FsrSr.Installed,dlssCtrl?.VirtualDlssSupported==true,virtualDlssWatchdog.Tripped);
            // Preserve the user's on-disk setting. Never force NGX on unsupported hardware.
            var now=Environment.TickCount64;
            if(allowRadeonDlss){
                if(dlssCtrl!.EnsureVirtualDlss()){
                    Fsr4DlssActive=true;
                    if(graphics->GraphicsRezoUpscaleType==1){
                        routedDlss=rebuildPending=true;
                        graphics->GraphicsRezoUpscaleType=2;
                    }
                    if(rebuildPending&&graphics->GraphicsRezoUpscaleType==2&&RequestRebuild(now,nextRoute)){
                        rebuildPending=false;
                        nextRoute=now+3000;
                        RequestRouteRebuild(ref dev->RequestResolutionChange);
                        log("超分 · FSR 4 切换至游戏 DLSS 通道（原生 Jitter）");
                    }
                    if(virtualDlssWatchdog.Observe(true,InWorld,GameForeground(),now)){
                        log("FSR 4 · 虚拟 DLSS 通道超时未收到游戏帧，已自动回退至游戏 FSR 通道");
                        allowRadeonDlss=false;
                    }
                }else allowRadeonDlss=false;
            }
            if(!allowRadeonDlss&&Fsr4DlssActive){
                Fsr4DlssActive=false;
                if(routedDlss)RestoreRoute();
                dlssCtrl?.DisableVirtualDlss();
            }
            if(!allowRadeonDlss){
                if(CanRoute(Rtx,hooksOk,dev->IsDlssSupported,graphics->GraphicsRezoUpscaleType)){
                    routedDlss=rebuildPending=true;
                    graphics->GraphicsRezoUpscaleType=2;
                }
                // A settings reload may write FSR repeatedly. Keep the override,
                // and issue one deferred rebuild if the channel changed during cooldown.
                if(rebuildPending&&Rtx&&hooksOk&&dev->IsDlssSupported&&
                   graphics->GraphicsRezoUpscaleType==2&&RequestRebuild(now,nextRoute)){
                    rebuildPending=false;
                    nextRoute=now+3000;
                    RequestRouteRebuild(ref dev->RequestResolutionChange);
                    log("超分 · 覆盖游戏 FSR 设置，使用 DLSS 输入通道");
                }
                if(!Rtx&&routedDlss)RestoreRoute();
            }
            currentChannel=graphics->GraphicsRezoUpscaleType;
            string reason=allowRadeonDlss?"Radeon FSR 4 · 游戏 DLSS 通道":manual?"已选择 XeSS":!Rtx?(wantFsr4?"Radeon FSR 4 · 游戏 FSR 通道":"非 RTX 渲染设备，使用 XeSS"):
                currentChannel==2?"已选择 DLSS · 游戏 DLSS 通道":
                !hooksOk?"DLSS 接入未就绪":!dev->IsDlssSupported?"游戏未报告 DLSS 支持":"等待游戏 DLSS 通道";
            if(reason!=RouteReason){
                RouteReason=reason;
                log($"超分路由 · {reason} · 通道 {currentChannel} · RTX={Rtx}");
            }
            bool spatialRoute=want&&!Rtx&&currentChannel==1;
            if(!spatialRoute)RestoreSpatialScale();
            if(wantFsr4){
                if(!Runtimes.FsrSr.Installed){
                    RestoreSpatialScale();
                    XeStatus="需要安装 FSR 4 超分，请前往「运行库」";
                    return;
                }
                if(fsr4Dir.Length==0){
                    if(verifiedFsr4==null){
                        var dir=Runtimes.FsrSr.Current;
                        var loader=Path.Combine(dir,RuntimeManager.FsrLoaderDll);
                        var upscaler=Path.Combine(dir,RuntimeManager.FsrUpscalerDll);
                        if(!File.Exists(loader)||!File.Exists(upscaler))throw new IOException("缺少 FSR 4 运行库 · 请在运行库页安装");
                        verifiedFsr4=Task.Run(()=>{
                            VerifyXe(loader,Runtimes.FsrSr.Expected(loader,RuntimeManager.FsrLoaderHash));
                            VerifyXe(upscaler,Runtimes.FsrSr.Expected(upscaler,RuntimeManager.FsrUpscalerHash));
                            return dir;
                        });
                    }
                    if(!verifiedFsr4.IsCompleted){XeStatus="正在校验 AMD FSR 4";return;}
                    fsr4Dir=verifiedFsr4.GetAwaiter().GetResult();
                }
            }else{
                if(want&&!Runtimes.XeSr.Installed){
                    RestoreSpatialScale();
                    XeStatus="需要安装 XeSS 超分，请前往「运行库」";
                    return;
                }
                if(want&&xePath.Length==0){
                    if(verifiedRuntime==null){
                        var file=Path.Combine(Runtimes.XeSr.Current,"libxess.dll");
                        if(!File.Exists(file))throw new IOException("缺少 libxess.dll · 请在运行库页安装 Intel 组件");
                        verifiedRuntime=Task.Run(()=>{VerifyXe(file,Runtimes.XeSr.Expected(file,IntelHash));return file;});
                    }
                    if(!verifiedRuntime.IsCompleted){XeStatus="正在校验 Intel XeSS";return;}
                    xePath=verifiedRuntime.GetAwaiter().GetResult();
                }
            }
            var next=(spatialRoute||allowRadeonDlss)?spatialSettings:XeScale.Default;
            if(want!=UseXe||wantFsr4!=UseFsr4||spatialOptions!=next){
                bool sizeChanged=spatialOptions.Ratio!=next.Ratio||spatialOptions.Quality!=next.Quality||spatialOptions.Locked!=next.Locked;
                lock(gate){
                    if(want!=UseXe||wantFsr4!=UseFsr4||sizeChanged){
                        if(!allowRadeonDlss||want!=UseXe||wantFsr4!=UseFsr4)ReleaseXe();
                        resetInput=true;
                        UseFsr4=wantFsr4;
                        XeStatus=want?(wantFsr4?"等待 FSR 4 超分输入":"等待超分输入"):"使用 DLSS";
                        log("超分 · "+XeStatus);
                    }
                    spatialOptions=next;
                    UseXe=want;
                }
                if(allowRadeonDlss&&sizeChanged&&currentChannel==2)dlssCtrl?.OnSettingsChanged(true);
            }
            if(spatialRoute)ApplySpatialScale(graphics,dev,next,now);
            if(UseXe&&xeCode==0&&Environment.TickCount64-lastXe>750){
                xeCode=int.MinValue;
                XeStatus="等待新的场景帧";
            }
            if(!UseXe){
                XeStatus=currentChannel==2?"DLSS · RTX":RouteReason;
            }
            // An RTX machine can still be using FSR if the DLSS hook is unavailable.
            if(WantsEasu(want,currentChannel))easuDevice=dev;
        }catch(Exception e){XeError(e.Message);}
        finally{UpdateEasu(easuDevice,Environment.TickCount64);}
    }
    internal void CancelAutomaticFg(){
        Interlocked.Exchange(ref autoConsumed,1);
    }
    internal void RetryXe()=>Interlocked.Exchange(ref retryPending,1);
    private void ClearSpatialPass(string reason="中断",uint width=0,uint height=0){
        if(!consecutiveSpatial)return;
        if(traceSpatial)TraceSpatial(reason,width,height,spatialTrail.Hops,default,default,0);
        if(spatialTrail.Scene.Target!=0)trailBreak=reason;
        spatialUnbound=false;
        trailDepth=trailMotion=0;
        consecutiveSpatial=false;
        fixed(SpatialTrail* t=&spatialTrail){
            if(observeSpatialV3!=null)observeSpatialV3(t,null,null,0,0);
            else observeSpatial(&t->Prior,null);
        }
    }
    private void ResetScene(){
        ResetEasu(false);
        xeUiPair=default;
        xeBackBinds=xeFullBinds=xeDepthBinds=xePairs=0;
        xeUiReject=null;
        ClearSpatialPass();
        if(!processed&&lastGameInput!=0){
            Interlocked.Exchange(ref lastGameInput,0);
            resetInput=true;
        }
        targetCount=0;scenePass=processed=false;
        spatialEventCount=0;lastLostScene=default;
        traceSpatial=UseXe&&observeSpatialV5!=null&&Environment.TickCount64>=nextSpatialLog;
        trailCandidates=trailMatches=trailWidth=trailHeight=0;
        candidateView=default;
        trailBreak="-";
    }
    private void LogSpatialMiss(uint w,uint h,int? rc,SpatialProbe probe,string route){
        long now=Environment.TickCount64;
        // The cooldown may expire between ResetScene and the UI bind.
        // Keep the log slot for the next complete frame in that case.
        if(now<nextSpatialLog||(rc.HasValue&&observeSpatialV5!=null&&!traceSpatial))return;
        nextSpatialLog=now+10000;
        string reason=probe.Reason==0?"-":Marshal.PtrToStringAnsi(probe.Reason)!;
        static string Describe(void* resource){
            if(resource==null)return "-";
            D3D11_TEXTURE2D_DESC d;
            ((ID3D11Texture2D*)resource)->GetDesc(&d);
            return $"{d.Width}×{d.Height} fmt={(uint)d.Format} samples={d.SampleDesc.Count} array={d.ArraySize} mips={d.MipLevels}";
        }
        string details="";
        var rt=RenderTargetManager.Instance();
        if(rc!=null&&rt!=null&&rt->DepthStencil!=null&&rt->Velocity!=null){
            var priorSpatial=spatialTrail.Prior;
            var vp=priorSpatial.Viewport;
            details=$" · D3D11 深度 {Describe(rt->DepthStencil->D3D11Texture2D)} · 运动 {Describe(rt->Velocity->D3D11Texture2D)}"+
                $" · 上一目标 {Describe((void*)priorSpatial.Target)} · 视口 {vp.TopLeftX},{vp.TopLeftY} {vp.Width}×{vp.Height}";
            if(spatialV6!=null){
                var cur=spatialTrail.Current;
                var scene=spatialTrail.Scene;
                details+=$" · 当前视口({spatialTrail.Count}) {cur.TopLeftX},{cur.TopLeftY} {cur.Width}×{cur.Height}"+
                    $" · 跨过 {spatialTrail.Hops} 次 · 场景 {Describe((void*)scene.Target)} · 视口 {scene.Viewport.TopLeftX},{scene.Viewport.TopLeftY} {scene.Viewport.Width}×{scene.Viewport.Height}"+
                    $" · 有效深度 {rt->DepthStencil->ActualWidth}×{rt->DepthStencil->ActualHeight} · 有效运动 {rt->Velocity->ActualWidth}×{rt->Velocity->ActualHeight}"+
                    $" · 候选 {trailCandidates} 保留场景 {trailMatches} 次 尺寸 {trailWidth}×{trailHeight} · 候选前视口 {candidateView.TopLeftX},{candidateView.TopLeftY} {candidateView.Width}×{candidateView.Height} · 追踪 {trailBreak}";
            }
        }
        log($"XeSS 空间通道 · {w}×{h} → {outWidth}×{outHeight} · rc={rc?.ToString()??"未调用"} · {reason} · PS={probe.Slot} · 连续={consecutiveSpatial} · EASU={easuResult} 三阶段={chainStep} 调度 {easuDispatches} 尺寸命中 {easuGrids} · {route}{details}");
        LogSpatialEvents();
        if(!rc.HasValue)LogFsrTrace(null);
    }
    private uint lastInputWidth,lastInputHeight,lastOutputWidth,lastOutputHeight;
    private bool ReportXe(int code,uint w,uint h,bool fromSpatial){
        if(lastGameInput!=0&&!capturingSpatialGame){
            Interlocked.Exchange(ref lastGameInput,0);
            resetInput=true;
        }
        if(code==0){
            Interlocked.Increment(ref xeFrames);
            Interlocked.Exchange(ref lastXe,Environment.TickCount64);
        }
        bool changed=code!=xeCode||seenSpatial!=fromSpatial;
        if(changed||(code==0||code==3&&fromSpatial)&&
            (w!=lastInputWidth||h!=lastInputHeight||outWidth!=lastOutputWidth||outHeight!=lastOutputHeight)){
            lastInputWidth=w;lastInputHeight=h;lastOutputWidth=outWidth;lastOutputHeight=outHeight;
            XeDimensions=code==0?$"{w}×{h} → {outWidth}×{outHeight}":"";
            seenSpatial=fromSpatial;
            xeCode=code;
            string eng=ActiveUpscalerName;
            XeStatus=code switch{
                0=>$"{eng} 已接管 · {w}×{h} → {outWidth}×{outHeight} · "+(fromSpatial?"游戏 FSR 通道":"游戏 DLSS 通道"),
                1=>$"{eng} 正在初始化，暂用游戏画面",
                2=>$"{eng} 队列繁忙，暂用游戏画面",
                3 when fromSpatial=>$"未匹配缩放前的场景纹理（{w}×{h}），保留游戏画面",
                3=>"未匹配缩放前的场景纹理，保留游戏画面",
                4=>$"等待游戏调整尺寸 · 当前 {w}×{h}",
                -1001=>$"该显卡不支持 {eng}",
                -1002=>$"驱动不支持 {eng}",
                _=>$"{eng} 未接管 · 错误 {code}"
            };
            if(code!=2&&(code==0?lastLoggedXe==0:changed)){log(XeStatus);if(code==0)lastLoggedXe=1;}
        }
        return code==0;
    }
    internal bool ReplaceDlss(nint args,int output,int size,int jitter,int mv,int cut){
        if(args==0)return false;
        if(!UseXe)return false;
        lock(gate)try{
            if(disposed||!UseXe)return false;
            processed=true;
            var rt=RenderTargetManager.Instance();
            if(rt==null||rt->DepthStencil==null||rt->Velocity==null)return false;
            var src=*(Texture**)args;var dst=*(Texture**)(args+output);
            uint w=*(uint*)(args+size),h=*(uint*)(args+size+4);
            if(src==null||dst==null||src==dst||
                (!UseFsr4&&!targets.AsSpan(0,Math.Min(targetCount,targets.Length)).Contains((nint)src)))
                return ReportXe(3,w,h,false);
            float* j=(float*)(args+jitter),m=(float*)(args+mv);
            if(xeCode!=0)DescribeXe(dst->D3D11Texture2D);
            if(UseFsr4){
                if(fsr4Dir.Length==0)return ReportXe(1,w,h,false);
                int rc=Fsr4.DispatchDirect(fsr4Dir,(ID3D11Texture2D*)src->D3D11Texture2D,(ID3D11Texture2D*)rt->DepthStencil->D3D11Texture2D,
                    (ID3D11Texture2D*)rt->Velocity->D3D11Texture2D,(ID3D11Texture2D*)dst->D3D11Texture2D,w,h,j[0],j[1],m[0],m[1],*(byte*)(args+cut),spatialOptions.Sharpness);
                if(rc==0){
                    virtualDlssWatchdog.OnEval();
                    if(fsr4DlssLogCount<4){
                        fsr4DlssLogCount++;
                        log($"FSR 4 DLSS 通道帧 #{fsr4DlssLogCount} · {w}×{h} → {outWidth}×{outHeight} · Jitter=({j[0]:+0.000;-0.000},{j[1]:+0.000;-0.000}) · MV=({m[0]:0.#},{m[1]:0.#}) · reset={*(byte*)(args+cut)}");
                    }
                }
                return ReportXe(rc,w,h,false);
            }
            fixed(nint* sessionPtr=&xeSession)fixed(char* file=xePath){
                int rc=applyXe(sessionPtr,file,src->D3D11Texture2D,rt->DepthStencil->D3D11Texture2D,
                    rt->Velocity->D3D11Texture2D,dst->D3D11Texture2D,w,h,j[0],j[1],m[0],m[1],*(byte*)(args+cut));
                return ReportXe(rc,w,h,false);
            }
        }catch(Exception e){XeError(e.Message);return false;}
    }
    private static bool SpatialSize(RenderTargetManager* rt,Device* dev,float scale,out uint w,out uint h,out bool paired){
        w=rt->Resolution_Width;h=rt->Resolution_Height;
        // 0x700 is applied height. 0x702 is the next requested height.
        return XeScale.SpatialSize(dev->Width,dev->Height,*(ushort*)((byte*)rt+0x700),scale,ref w,ref h,
            rt->DepthStencil->ActualWidth,rt->DepthStencil->ActualHeight,
            rt->Velocity->ActualWidth,rt->Velocity->ActualHeight,out paired);
    }
    private bool SameSpatialInputs(RenderTargetManager* rt,uint w,uint h)=>
        trailWidth==w&&trailHeight==h&&trailDepth==(nint)rt->DepthStencil->D3D11Texture2D&&
        trailMotion==(nint)rt->Velocity->D3D11Texture2D;

    private void TrackScene(RenderCommandSetTarget* cmd){
        if(processed)return;
        bool unbind=cmd->RenderTargetCount==0;
        var target=unbind?null:cmd->RenderTargets[0].Value;
        var cfg=GraphicsConfig.Instance();
        if((!unbind&&target==null)||cfg==null||cfg->GraphicsRezoUpscaleType!=1){
            xeUiPair=default;
            if(consecutiveSpatial)lock(gate)ClearSpatialPass();
            if(target!=null&&cfg!=null&&cfg->GraphicsRezoUpscaleType==2)
                targets[targetCount++%targets.Length]=(nint)target;
            return;
        }
        var dev=Device.Instance();
        var sc=dev==null?null:dev->SwapChain;
        if(!UseXe||sc==null||sc->BackBuffer==null||sc->BackBuffer->D3D11Texture2D==null||(!unbind&&target->D3D11Texture2D==null)){
            xeUiPair=default;
            if(consecutiveSpatial)lock(gate)ClearSpatialPass();
            return;
        }
        var back=sc->BackBuffer->D3D11Texture2D;
        bool output=!unbind&&target->D3D11Texture2D==back;
        bool full=!unbind&&!output&&target->ActualWidth==dev->Width&&target->ActualHeight==dev->Height;
        var uiDepth=cmd->DepthBuffer;
        bool offscreen=xeUiPair.Match((nint)back,sc->DepthStencil==null?0:(nint)sc->DepthStencil->D3D11Texture2D,
            full?(nint)target->D3D11Texture2D:0,uiDepth==null?0:(nint)uiDepth->D3D11Texture2D,uiDepth!=null,full,
            full?SceneUiDepth(target):0);
        if(fsrTrace){
            if(output)xeBackBinds++;
            if(full)xeFullBinds++;
            if((full||output)&&uiDepth!=null)xeDepthBinds++;
            if(offscreen)xePairs++;
        }
        if(!offscreen&&(!output||uiDepth==null)){
            // OnTarget runs before the bind. Only inspect scaled colour passes.
            uint width=0,height=0;
            var manager=RenderTargetManager.Instance();
            bool active=observeSpatialV3!=null&&cmd->DepthBuffer==null&&manager!=null&&
                manager->DepthStencil!=null&&manager->Velocity!=null&&
                SpatialSize(manager,dev,cfg->GraphicsRezoScale,out width,out height,out var matched)&&matched;
            bool small=!output&&!unbind;
            if(!output&&(!active||small&&!XeScale.SmallPass(dev->Width,dev->Height,width,height,target->ActualWidth,target->ActualHeight))){
                if(consecutiveSpatial)lock(gate)ClearSpatialPass(active?"非小目标":cmd->DepthBuffer!=null?"携带深度":"输入尺寸不符",
                    unbind?0:target->ActualWidth,unbind?0:target->ActualHeight);
                return;
            }
            lock(gate){
                if(disposed||!UseXe)return;
                if(output)scenePass=true;
                if(observeSpatial==null)return;
                if(spatialTrail.Scene.Target!=0&&(!active||!SameSpatialInputs(manager,width,height)||spatialUnbound&&!output))
                    ClearSpatialPass("输入或绑定变化");
                if(unbind&&(observeSpatialV4==null||spatialTrail.Pending==0)){
                    ClearSpatialPass("未配对解绑");return;
                }
                bool hadScene=spatialTrail.Scene.Target!=0;
                uint before=spatialTrail.Hops;
                SpatialStep step=default;
                fixed(SpatialTrail* t=&spatialTrail){
                    var next=small?target->D3D11Texture2D:null;
                    if(traceSpatial&&observeSpatialV5!=null)
                        observeSpatialV5(t,back,next,width,height,active?manager->DepthStencil->D3D11Texture2D:null,spatialUnbound?1:0,&step);
                    else if(observeSpatialV4!=null)
                        observeSpatialV4(t,back,next,width,height,active?manager->DepthStencil->D3D11Texture2D:null,spatialUnbound?1:0);
                    else if(observeSpatialV3!=null)observeSpatialV3(t,back,next,width,height);
                    else if(output)observeSpatial(&t->Prior,back);
                }
                if(traceSpatial)TraceSpatial(unbind?"解绑":output?"输出":"小目标",unbind?0:target->ActualWidth,
                    unbind?0:target->ActualHeight,before,step,spatialTrail.Current,spatialTrail.Hops);
                consecutiveSpatial=true;
                spatialUnbound=unbind&&spatialTrail.Scene.Target!=0;
                if(hadScene&&spatialTrail.Scene.Target==0)trailBreak="纹理或视口不符";
                if(small){
                    trailCandidates++;
                    candidateView=spatialTrail.Current;
                    trailWidth=width;trailHeight=height;
                    if(spatialTrail.Scene.Target!=0){
                        trailDepth=(nint)manager->DepthStencil->D3D11Texture2D;
                        trailMotion=(nint)manager->Velocity->D3D11Texture2D;
                        trailMatches++;
                        trailBreak="-";
                    }
                }
            }
            return;
        }
        // An announced auxiliary target without a following colour bind
        // never proved a link to this backbuffer.
        if(spatialTrail.Pending!=0)lock(gate)ClearSpatialPass("提交前仍有待验证目标");
        if(!offscreen&&!scenePass)return;
        lock(gate)try{
            if(disposed||!UseXe)return;
            if(offscreen&&(applyOffscreen==null||dev->RequestResolutionChange!=0)){
                xeUiReject??=applyOffscreen==null?"缺少离屏接口":"正在重建";
                return;
            }
            var rt=RenderTargetManager.Instance();
            if(rt==null||rt->DepthStencil==null||rt->Velocity==null)return;
            if(!SpatialSize(rt,dev,cfg->GraphicsRezoScale,out uint w,out uint h,out bool paired)){
                if(Environment.TickCount64>=nextSpatialLog){
                    outWidth=dev->Width;outHeight=dev->Height;
                    LogSpatialMiss(w,h,null,new(){Slot=-1},$"尺寸预检失败 · 深度 {rt->DepthStencil->ActualWidth}×{rt->DepthStencil->ActualHeight} · 运动 {rt->Velocity->ActualWidth}×{rt->Velocity->ActualHeight} · 已应用高度 {*(ushort*)((byte*)rt+0x700)}");
                }
                ReportXe(3,w,h,true);return;
            }
            if(spatialOptions is {Mode:>0,Locked:true}&&
                Math.Abs(h-dev->Height*spatialOptions.Ratio)>3){
                ReportXe(4,w,h,true);return;
            }
            if(offscreen&&!paired){xeUiReject??="离屏输入未配对";return;}
            if(spatialTrail.Scene.Target!=0&&(!paired||!SameSpatialInputs(rt,w,h)))ClearSpatialPass("提交时输入变化");
            // Finish any in-flight snapshot before consuming it under gate.
            lock(easuGate)processed=true;
            var reset=xeCode==3||lastGameInput!=0||Environment.TickCount64-lastXe>100?1:0;
            fixed(nint* sessionPtr=&xeSession)fixed(char* file=xePath)fixed(SpatialTrail* t=&spatialTrail){
                var pass=&t->Prior;
                if(xeCode!=0||outWidth!=dev->Width||outHeight!=dev->Height)DescribeXe(target->D3D11Texture2D);
                var depth=rt->DepthStencil->D3D11Texture2D;
                var motion=rt->Velocity->D3D11Texture2D;
                // scenePass proves a scene was bound this frame. If a different
                // bind interrupted tracking, ClearSpatialPass already released
                // retained inputs. V3+ can still validate the game's output.
                SpatialProbe probe=new(){Slot=-1};
                // Only the new bridge supports the display-sized metadata path.
                if(observeSpatialV4==null)paired&=rt->DepthStencil->ActualWidth==w&&rt->DepthStencil->ActualHeight==h;
                int rc=3;
                bool chained=chainStep==ChainStep.Ready;
                if(offscreen){
                    rc=UseFsr4
                        ?Fsr4.ApplyOffscreen(fsr4Dir,(ID3D11Texture2D*)depth,(ID3D11Texture2D*)motion,(ID3D11Texture2D*)back,
                            (ID3D11Texture2D*)target->D3D11Texture2D,(ID3D11Texture2D*)uiDepth->D3D11Texture2D,w,h,reset,spatialOptions.Sharpness)
                        :applyOffscreen(chained||easuResult==1?easuFrame:0,sessionPtr,file,depth,motion,back,
                            target->D3D11Texture2D,uiDepth->D3D11Texture2D,w,h,reset,spatialOptions.Quality,spatialOptions.Sharpness,&probe);
                    if(rc==3){
                        // A rejected candidate cannot consume a later direct bind.
                        if(fsrTrace&&probe.Reason!=0)xeUiReject??=Marshal.PtrToStringAnsi(probe.Reason);
                        lock(easuGate)processed=false;
                        return;
                    }
                    if(rc==0&&!offscreenReported){
                        log($"{ActiveUpscalerName} · 离屏 UI 前输入 {w}×{h} → {dev->Width}×{dev->Height}");
                        offscreenReported=true;
                    }
                }else if((chained||easuResult==1)&&paired&&dev->RequestResolutionChange==0){
                    rc=UseFsr4
                        ?Fsr4.ApplyEasu(fsr4Dir,(ID3D11Texture2D*)depth,(ID3D11Texture2D*)motion,(ID3D11Texture2D*)target->D3D11Texture2D,
                            w,h,reset,spatialOptions.Sharpness)
                        :applyEasu(easuFrame,sessionPtr,file,depth,motion,target->D3D11Texture2D,
                            w,h,reset,spatialOptions.Quality,spatialOptions.Sharpness);
                    if(fsrTrace&&(rc==3||rc<0)){
                        if(fsrConfirmed)RejectFsr($"UI 提交 rc={rc}");
                        else legacyReject??=$"UI 提交 rc={rc}";
                    }
                    if(rc<0){
                        // A failed Xe/FSR session is sticky. Retire it before trying
                        // the legacy source, and never retry EASU in a loop.
                        easuDisabled=true;
                        Volatile.Write(ref easuContext,0);
                        if(xeSession!=0){closeXe(xeSession);xeSession=0;}
                        fsr4?.ReleaseSession();
                        log($"{ActiveUpscalerName} · {(fsrConfirmed?"FSR 入口":chained?"三阶段":"EASU")} 提交失败 {rc}，继续空间追踪");
                        rc=3;
                    }
                    if(rc==0&&!easuReported){
                        log($"{ActiveUpscalerName} · {(fsrConfirmed?"FSR 入口":chained?"三阶段":"EASU")} 放大前输入 {w}×{h} → {dev->Width}×{dev->Height}");
                        easuReported=true;
                    }
                }
                if(rc==3)rc=UseFsr4
                    ?Fsr4.ReplaceSpatial(fsr4Dir,(ID3D11Texture2D*)depth,(ID3D11Texture2D*)motion,(ID3D11Texture2D*)target->D3D11Texture2D,
                        w,h,reset,spatialOptions.Sharpness,(ID3D11Texture2D*)t->Prior.Target,(ID3D11ShaderResourceView*)t->Prior.Input,
                        t->Prior.Viewport,t->Prior.Format,(ID3D11Texture2D*)t->Scene.Target,t->Scene.Viewport,t->Scene.Format,
                        t->Output,t->Pending,paired)
                    :spatialV6!=null
                    ?spatialV6(sessionPtr,file,depth,motion,target->D3D11Texture2D,w,h,reset,spatialOptions.Quality,spatialOptions.Sharpness,t,&probe,paired?1:0)
                    :spatialV5!=null
                    ?spatialV5(sessionPtr,file,depth,motion,target->D3D11Texture2D,w,h,reset,spatialOptions.Quality,spatialOptions.Sharpness,pass,&probe,paired?1:0)
                    :spatialV4!=null
                    ?spatialV4(sessionPtr,file,depth,motion,target->D3D11Texture2D,w,h,reset,spatialOptions.Quality,spatialOptions.Sharpness,pass,&probe)
                    :spatialV3!=null?spatialV3(sessionPtr,file,depth,motion,target->D3D11Texture2D,w,h,reset,spatialOptions.Quality,spatialOptions.Sharpness,pass)
                    :spatial(sessionPtr,file,depth,motion,target->D3D11Texture2D,w,h,reset,spatialOptions.Quality,spatialOptions.Sharpness);
                // 5 means that only the already rendered game frame was
                // verified. Never claim a XeSS frame or rescale it again.
                if(rc==5){
                    string route=Rtx?"RTX":!InWorld?"未进入游戏":!(Enabled||Combined)?"未开启补帧":
                        Paused||PlainFrames?"补帧暂停":pendingColorChange?"颜色模式变化":
                        dev->RequestResolutionChange!=0||outWidth!=dev->Width||outHeight!=dev->Height?"尺寸变化":
                        !UiDepth.Matches((nint)uiDepth->D3D11Texture2D,sc->DepthStencil==null?0:(nint)sc->DepthStencil->D3D11Texture2D,
                            SceneUiDepth(target))?"界面深度不匹配":"";
                    capturingSpatialGame=route.Length==0;
                    LogSpatialMiss(w,h,rc,probe,capturingSpatialGame?"使用游戏画面补帧":route);
                }else if(rc==3)LogSpatialMiss(w,h,rc,probe,"无法验证游戏画面");
                FinishFsrTrace(rc,w<dev->Width&&h<dev->Height);
                if(!ReportXe(rc==5?3:rc,w,h,true)&&!capturingSpatialGame){
                    if(rc<0){UseXe=false;xeUnavailable=true;}
                    return;
                }
            }
            if(capturingSpatialGame)reset=lastGameInput==0||Environment.TickCount64-lastGameInput>100?1:0;
            Capture(w,h,0,0,w,h,(byte)reset);
            // Capture arms the HUD probe after the colour-only bind. Seed
            // that verified bind so OnTarget can save the scene before UI.
            if(offscreen&&afterEval)
                hudProbe.Scene.Match((nint)target->D3D11Texture2D,false,true,false,false);
            sceneBound=hudProbe.Color=true;
        }finally{
            capturingSpatialGame=false;
            ClearSpatialPass();
        }
    }
}
