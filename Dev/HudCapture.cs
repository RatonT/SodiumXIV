using Dalamud.Hooking;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
namespace FramePerfect;

internal sealed unsafe partial class FrameGeneration
{
    private Hook<ImmediateContext.Delegates.DoSetTargetCommand>? targetHook;
    private delegate* unmanaged<nint,void*,int> saveScene,saveOffscreen;
    private delegate* unmanaged<nint,void*,int,int> finishHud;
    internal volatile bool AcrylicLoaded;
    private readonly CallbackLifetime targetCallbacks=new();
    private bool afterEval,sceneBound,gotHud;
    private int hudFrames;
    private HudProbe hudProbe;
    private HudRouter hudRouter;
    private delegate* unmanaged<nint,void*,void*,int> saveBound;
    private delegate* unmanaged<nint,int,void> protectCapture;
    private delegate* unmanaged<nint,void*,int> differenceScene;
    private delegate* unmanaged<nint,void*,void*,int> probeDraw;
    private bool candidatePending,drawPending;
    private bool ProtectInput=>SeparateHud&&(DlssActive||IntelActive||!Combined||FsrUi!=1);
    private string NvLabel=>DlssXefg?"CUDA XeFG":"DLSSG";
    private readonly HudWindow hudWindow=new();
    private long nextHudLog;
    internal volatile string HudReport="";
    private void ReportHud(bool intel,long now)
    {
        string summary=hudWindow.Finish();
        if(summary.Length>0&&hudRouter.Locked!=HudRoute.None)summary+=$" · 已锁定 {hudRouter.Locked}";
        HudReport=SeparateHud&&summary.Length>0
            ? $"{summary} · {(UseXe&&!SpatialGameInput?ActiveUpscalerName:"游戏")}（{(currentChannel==2?"DLSS":currentChannel==1?"FSR":"未知")} 通道） · {(DlssActive?NvLabel:intel?"XeFG":"FSR FG")}"
            : "";
        if(HudReport.Length>0&&now>=nextHudLog){
            nextHudLog=now+30000;
            log("HUD · "+HudReport);
        }
    }
    private volatile bool protectHud=true;
    internal bool SeparateHud{
        get=>DlssActive|| (Combined&&!IntelActive?FsrUi!=3:protectHud);
        set=>protectHud=value;
    }
    internal void InitHud()
    {
        try{
            var address=(nint)ImmediateContext.MemberFunctionPointers.DoSetTargetCommand;
            if(address==0)return;
            targetHook=Plugin.GameInterop.HookFromAddress<ImmediateContext.Delegates.DoSetTargetCommand>(address,OnTarget);
            targetHook.Enable();
            log("HUD · 已接入渲染目标切换");
        }catch(Exception e){
            new Teardown(log).Release(targetHook);
            targetHook=null;
            log("HUD · "+e.Message);
        }
    }
    private static nint SceneUiDepth(Texture* target){
        var manager=RenderTargetManager.Instance();
        var depth=manager==null?null:manager->DepthStencil;
        return depth==null||target==null?0:UiDepth.Scene((nint)depth->D3D11Texture2D,depth->ActualWidth,depth->ActualHeight,
            target->ActualWidth,target->ActualHeight,target->TextureFormat is TextureFormat.B8G8R8A8_UNORM or TextureFormat.B8G8R8X8_UNORM);
    }
    private void OnTarget(ImmediateContext* ctx,RenderCommandSetTarget* cmd)
    {
        using var lease=targetCallbacks.Enter();
        if(!lease.Entered){targetHook!.OriginalDisposeSafe(ctx,cmd);return;}
        try{
            if(UseXe)ChainBind(cmd);
            if(UseXe&&cmd!=null&&(cmd->RenderTargetCount==1||
                (cmd->RenderTargetCount==0&&cmd->DepthBuffer==null&&consecutiveSpatial)))TrackScene(cmd);
            else {
                xeUiPair=default;
                if(consecutiveSpatial)lock(gate)ClearSpatialPass("多目标或深度切换");
            }
        }catch(Exception e){XeError(e.Message);}
        if(afterEval && cmd!=null && cmd->RenderTargetCount!=1)
            hudProbe.Target(false,false,false);
        if(afterEval && cmd!=null && cmd->RenderTargetCount==1){
            try{
                var dev=Device.Instance();
                var sc=dev==null?null:dev->SwapChain;
                var target=cmd->RenderTargets[0].Value;
                var depth=cmd->DepthBuffer;
                // Different game texture wrappers can refer to the same D3D resource.
                bool back=sc!=null&&sc->BackBuffer!=null&&target!=null&&
                    (target==sc->BackBuffer||target->D3D11Texture2D!=null&&target->D3D11Texture2D==sc->BackBuffer->D3D11Texture2D);
                hudProbe.Target(true,back,depth!=null);
                bool full=sc!=null&&sc->BackBuffer!=null&&target!=null&&
                    target->ActualWidth==sc->BackBuffer->ActualWidth&&target->ActualHeight==sc->BackBuffer->ActualHeight;
                bool swapDepth=full&&depth!=null&&sc->DepthStencil!=null&&(depth==sc->DepthStencil||
                    depth->D3D11Texture2D!=null&&depth->D3D11Texture2D==sc->DepthStencil->D3D11Texture2D);
                if(hudRouter.CheckOffscreen&&target!=null&&
                    hudProbe.Scene.Match((nint)target->D3D11Texture2D,back,full,depth!=null,
                        swapDepth||full&&!back&&depth!=null&&UiDepth.Matches((nint)depth->D3D11Texture2D,0,SceneUiDepth(target)),
                        hudRouter.Enabled&&sceneBound&&!hudProbe.Depth)){
                    lock(gate){
                        if(InWorld&&!disposed&&(Enabled||Combined)&&engine!=0&&saveOffscreen!=null){
                            hudProbe.Result=saveOffscreen(engine,target->D3D11Texture2D);
                            if(hudProbe.Result==1){
                                gotHud=hudProbe.Offscreen=true;
                                hudProbe.LateCapture=hudProbe.Scene.LatePair;
                                afterEval=false;
                            }
                        }
                    }
                }
                if(afterEval&&back){
                    // After DLSS the first color-only pass writes the final scene.
                    // The next depth-bound pass starts the UI / nameplate draws.
                    if(cmd->DepthBuffer==null)sceneBound=true;
                    else if(sceneBound){
                        afterEval=false;
                        lock(gate){
                            if(InWorld && !disposed && (Enabled||Combined) && engine!=0 && saveScene!=null)
                                hudProbe.Result=saveScene(engine,sc->DXGISwapChain);
                            else hudProbe.Result=-6;
                            gotHud=hudProbe.Result==1;
                        }
                    }
                }
                if(afterEval&&swapDepth&&hudRouter.CheckBound&&saveBound!=null&&
                   target->D3D11Texture2D!=null&&(back||!sceneBound)&&hudProbe.TryCheckBinding()){
                    lock(gate){
                        if(InWorld&&!disposed&&(Enabled||Combined)&&engine!=0){
                            int result=saveBound(engine,sc->DXGISwapChain,target->D3D11Texture2D);
                            if(result>0){
                                hudProbe.Result=1;
                                hudProbe.Offscreen=result==2;
                                gotHud=hudProbe.BoundCapture=true;
                                afterEval=false;
                            }else if(result<0)hudProbe.Result=result;
                        }
                    }
                }
            }catch{afterEval=false;hudProbe.Result=-7;}
        }
        targetHook!.Original(ctx,cmd);
    }
}
