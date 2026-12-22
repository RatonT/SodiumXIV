using System.Runtime.InteropServices;
using Dalamud.Hooking;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using TerraFX.Interop.DirectX;

namespace FramePerfect;

internal sealed unsafe partial class FrameGeneration
{
    private const string EasuPath="shader/sm5/compute/fsr1easu.shcd";
    private delegate void DispatchCompute(nint context,uint x,uint y,uint z);
    private Hook<DispatchCompute>? easuHook;
    // An overlay can replace the immediate-context Dispatch entry after
    // login. Keep both trampolines until all callbacks have drained.
    private readonly Dictionary<nint,Hook<DispatchCompute>> dispatchHooks=new();
    private nint nextDispatch;
    private readonly CallbackLifetime easuCallbacks=new();
    private delegate* unmanaged<nint*,nint,nint,uint,uint,uint,void*,void*,void*,uint,uint,int> captureEasu;
    private delegate* unmanaged<nint,nint*,char*,void*,void*,void*,uint,uint,int,int,float,int> applyEasu;
    private delegate* unmanaged<nint*,int,void> resetEasu;
    private ResourceHandle* easuResource;
    private delegate* unmanaged<nint*,nint,nint,uint,uint,uint,void*,void*,void*,uint,uint,uint,int> captureChain;
    private delegate* unmanaged<nint*,nint,nint,uint,uint,uint,void*,void*,void*,uint,uint,uint,nint*,int> traceChain;
    private volatile nint chainTarget;
    private uint chainWidth,chainHeight;
    private enum ChainStep:uint { Idle,Prepared,Upscaled,Sharpened,Output,Auxiliary,Rebound,Ready }
    private ChainStep chainStep;
    private nint easuShader,easuFrame,easuContext;
    private int easuResult;
    // Lock order: gate -> easuGate. Dispatch never takes the output lock.
    private readonly object easuGate=new();
    private long nextEasuProbe;
    private int easuMisses;
    private volatile bool easuDisabled;
    private bool easuReported;
    private int easuDispatches,easuGrids;
    private void BindEasu(){
        BindFsrInput();
        traceChain=null;captureChain=null;captureEasu=null;applyEasu=null;resetEasu=null;
        if(!NativeLibrary.TryGetExport(xeModule,"captureEasuV1",out var capture)||
           !NativeLibrary.TryGetExport(xeModule,"applyEasuV1",out var apply)||
           !NativeLibrary.TryGetExport(xeModule,"resetEasuV1",out var reset))return;
        captureEasu=(delegate* unmanaged<nint*,nint,nint,uint,uint,uint,void*,void*,void*,uint,uint,int>)capture;
        applyEasu=(delegate* unmanaged<nint,nint*,char*,void*,void*,void*,uint,uint,int,int,float,int>)apply;
        if(NativeLibrary.TryGetExport(xeModule,"captureSpatialChainV1",out var chain))
            captureChain=(delegate* unmanaged<nint*,nint,nint,uint,uint,uint,void*,void*,void*,uint,uint,uint,int>)chain;
        if(NativeLibrary.TryGetExport(xeModule,"captureSpatialChainV2",out var trace))
            traceChain=(delegate* unmanaged<nint*,nint,nint,uint,uint,uint,void*,void*,void*,uint,uint,uint,nint*,int>)trace;
        resetEasu=(delegate* unmanaged<nint*,int,void>)reset;
    }
    private void ResetEasu(bool release){
        lock(easuGate){
            if(easuFrame!=0)
                fixed(nint* frame=&easuFrame)resetEasu(frame,release?1:0);
            fsr4?.ResetSnapshot(release);
            ResetFsrInput(release);
            chainStep=ChainStep.Idle;chainTarget=0;
            easuResult=easuDispatches=easuGrids=0;
        }
    }
    private void ReleaseEasu(){
        Volatile.Write(ref easuContext,0);
        ResetEasu(true);
        easuShader=0;easuReported=false;nextEasuProbe=0;easuMisses=0;
        if(easuResource!=null){
            var resource=easuResource;easuResource=null;
            resource->DecRef();
        }
    }
    private void StopEasu(){
        Volatile.Write(ref easuContext,0);
        nextDispatch=0;
        try{
            if(fsrHook?.IsEnabled==true)fsrHook.Disable();
            if(easuHook?.IsEnabled==true)easuHook.Disable();
        }catch(Exception e){log($"XeSS · 停用 EASU 观察失败 · {e.Message}");}
        if(easuResource!=null||easuFrame!=0||easuMisses!=0||fsrRead!=0)lock(gate)ReleaseEasu();
    }
    private static bool WantsEasu(bool want,byte channel)=>want&&channel==1;
    private static int EasuRetryDelay(int misses)=>misses switch{
        1=>500,2=>1000,3=>2000,4=>4000,_=>0
    };
    private static bool EasuGrid(uint x,uint y,uint z,uint width,uint height)=>
        z==1&&width>0&&height>0&&x==(width+15)/16&&y==(height+15)/16;

    // Called on the framework thread only. GetSync holds the game's existing
    // shader resource across frames, including when the plugin loads late.
    // A separately created shader from identical bytecode has another identity.
    private void UpdateEasu(Device* dev,long now){
        try{
            if(dev==null||disposed||!UseXe||easuDisabled||captureEasu==null||targetHook?.IsEnabled!=true){
                StopEasu();
                return;
            }
            if(dev->RequestResolutionChange!=0)lock(easuGate)InvalidateFsr();
            if(now<nextEasuProbe)return;
            nextEasuProbe=now+2000;
            // The three-pass path does not depend on Fsr1Easu.shcd being
            // loaded. A missing legacy asset must not disable Dispatch.
            if(easuResource==null&&easuMisses<5){
                if(ResourceHandle.MemberFunctionPointers.GetSync!=null&&ResourceHandle.MemberFunctionPointers.DecRef!=null)
                    easuResource=ResourceHandle.GetSync(EasuPath);
                if(easuResource==null){
                    int delay=EasuRetryDelay(++easuMisses);
                    if(delay==0){
                        if(captureChain==null)throw new InvalidOperationException("多次未找到 Fsr1Easu.shcd，可重新检测输入");
                        log("XeSS · 未找到 Fsr1Easu.shcd，保留三阶段取帧");
                    }else nextEasuProbe=now+delay;
                    if(captureChain==null)return;
                }else{
                    easuMisses=0;
                    if(!string.Equals(easuResource->FileName.ToString(),EasuPath,StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("着色器资源路径不符");
                }
            }
            var shader=easuResource==null?null:(ComputeShader*)((ShaderCodeResourceHandle*)easuResource)->Shader;
            nint identity=shader==null?0:(nint)shader->DirectXObject;
            var context=(ID3D11DeviceContext*)dev->D3D11DeviceContext;
            if((identity==0&&captureChain==null)||context==null){
                Volatile.Write(ref easuContext,0);
                if(fsrHook?.IsEnabled==true)fsrHook.Disable();
                if(easuHook?.IsEnabled==true)easuHook.Disable();
                lock(gate)ResetEasu(true);
                return;
            }
            var address=(nint)((ID3D11DeviceContext.Vtbl<ID3D11DeviceContext>*)context->lpVtbl)->Dispatch;
            if(address==0)throw new InvalidOperationException("未找到 Dispatch");
            if(!dispatchHooks.TryGetValue(address,out var selected)){
                if(dispatchHooks.Count!=0){
                    // Wait for a stable address before installing a second
                    // observer. Never build an unbounded chain of detours.
                    if(nextDispatch!=address){nextDispatch=address;nextEasuProbe=now+500;return;}
                    if(dispatchHooks.Count>=2)throw new InvalidOperationException("计算上下文反复更换");
                }
                Hook<DispatchCompute>? hook=null;
                hook=Plugin.GameInterop.HookFromAddress<DispatchCompute>(address,
                    (ctx,x,y,z)=>OnEasuDispatch(hook!,ctx,x,y,z));
                dispatchHooks.Add(address,hook);
                selected=hook;
            }
            nextDispatch=0;
            if(selected!=easuHook){
                Volatile.Write(ref easuContext,0);
                if(easuHook?.IsEnabled==true)easuHook.Disable();
                if(easuHook!=null)log("XeSS · 重新接入计算上下文");
                easuHook=selected;
            }
            if(!easuHook.IsEnabled)easuHook.Enable();
            EnableFsrInput();
            if(easuShader==identity&&Volatile.Read(ref easuContext)==(nint)context)return;
            lock(gate){
                if(disposed||!UseXe||easuDisabled)return;
                Volatile.Write(ref easuContext,0);
                ResetEasu(true);
                easuShader=identity;
                Volatile.Write(ref easuContext,(nint)context);
            }
            log(identity==0?"XeSS · 等待三阶段放大前输入":"XeSS · 已识别 Fsr1Easu.shcd，等待放大前输入");
        }catch(Exception e){
            easuDisabled=true;
            StopEasu();
            log($"XeSS · EASU 观察不可用，继续空间追踪 · {e.Message}");
        }
    }
    // #4/#8: after the first backbuffer bind the game can draw a single
    // quarter-scene effect and bind the backbuffer again before UI. Only
    // carry a completed snapshot through this exact detour. applyEasuV1
    // still rechecks output, depth, velocity, active rect and bound RTV.
    private static ChainStep ChainAfterBind(ChainStep step,bool output,bool depth,uint w,uint h,uint sceneW,uint sceneH)=>
        (step,output,depth) switch{
            (ChainStep.Sharpened,true,false)=>ChainStep.Output,
            (ChainStep.Output,false,false) when w!=0&&h!=0&&w==sceneW/4&&h==sceneH/4=>ChainStep.Auxiliary,
            (ChainStep.Auxiliary,true,false)=>ChainStep.Rebound,
            (ChainStep.Output or ChainStep.Rebound,true,true)=>ChainStep.Ready,
            _=>ChainStep.Idle
        };
    // This callback runs before the bind. Arm only the active scaled colour
    // target, then require a full colour bind and its UI depth bind in order.
    private void ChainBind(RenderCommandSetTarget* cmd){
        if(Volatile.Read(ref easuContext)==0||captureChain==null||processed)return;
        var dev=Device.Instance();
        var sc=dev==null?null:dev->SwapChain;
        var target=cmd!=null&&cmd->RenderTargetCount==1?cmd->RenderTargets[0].Value:null;
        var image=target==null?0:(nint)target->D3D11Texture2D;
        bool output=image!=0&&sc!=null&&sc->BackBuffer!=null&&image==(nint)sc->BackBuffer->D3D11Texture2D;
        lock(easuGate){
            if(processed||disposed||easuResult==1||fsrPending.Prepare!=0)return;
            chainTarget=0;
            if(chainStep!=ChainStep.Idle){
                chainStep=ChainAfterBind(chainStep,output,cmd!=null&&cmd->DepthBuffer!=null,
                    image==0?0:target->ActualWidth,image==0?0:target->ActualHeight,chainWidth,chainHeight);
                if(chainStep!=ChainStep.Idle)return;
                if(fsrTrace)legacyReject??="三阶段目标切换不匹配";
            }
            if(!output&&image!=0&&cmd->DepthBuffer==null&&dev!=null&&
               target->ActualWidth<dev->Width&&target->ActualHeight<dev->Height){
                chainTarget=image;chainWidth=target->ActualWidth;chainHeight=target->ActualHeight;
            }
        }
    }
    private static bool ChainGrid(uint x,uint y,uint z,uint w,uint h)=>
        z==1&&w>=128&&h>=72&&x==(w+7)/8&&y==(h+7)/8;
    private void OnEasuDispatch(Hook<DispatchCompute> hook,nint context,uint x,uint y,uint z){
        using var lease=easuCallbacks.Enter();
        if(!lease.Entered){hook.OriginalDisposeSafe(context,x,y,z);return;}
        if(context==Volatile.Read(ref easuContext)&&hook==easuHook&&UseXe){
            try{
                var dev=Device.Instance();
                bool grid=dev!=null&&EasuGrid(x,y,z,dev->Width,dev->Height);
                if(z==1)Interlocked.Increment(ref easuDispatches);
                bool resizing=dev!=null&&dev->RequestResolutionChange!=0;
                bool candidate=z==1&&x!=0&&y!=0&&Volatile.Read(ref fsrGrid)==DispatchKey(x,y);
                if(resizing||fsrTrace||(!Volatile.Read(ref processed)&&Volatile.Read(ref easuResult)!=1&&
                    (grid||chainTarget!=0||candidate||Volatile.Read(ref fsrPending.Prepare)!=0))){
                    lock(easuGate){
                        bool active=!disposed&&UseXe&&context==Volatile.Read(ref easuContext)&&hook==easuHook;
                        if(active&&resizing){
                            InvalidateFsr();
                            if(!processed){
                                chainStep=ChainStep.Idle;chainTarget=0;easuResult=0;
                                RejectFsr("分辨率重建");
                            }
                        }else if(active&&!processed){
                            if(grid)easuGrids++;
                            if(!ObserveFsr(dev,context,x,y,z,grid)&&chainStep<ChainStep.Output&&(grid||chainTarget!=0)){
                                bool chain=chainTarget!=0&&(chainStep==ChainStep.Idle
                                    ?ChainGrid(x,y,z,chainWidth,chainHeight)
                                    :grid&&chainStep<=ChainStep.Upscaled);
                                if(dev==null||dev->RequestResolutionChange!=0||(!grid&&!chain)||
                                   !CaptureEasu(dev,context,x,y,z,grid,chain)){
                                    if(fsrTrace&&chainStep!=ChainStep.Idle)legacyReject??=$"三阶段中断 {chainStep}";
                                    chainTarget=0;chainStep=ChainStep.Idle;
                                }
                            }
                        }
                    }
                }
            }catch(Exception e){
                Volatile.Write(ref easuContext,0);
                easuDisabled=true;easuResult=0;
                lock(easuGate){chainStep=ChainStep.Idle;chainTarget=0;}
                log($"XeSS · EASU 取帧异常，继续空间追踪 · {e.Message}");
            }
        }
        hook.Original(context,x,y,z);
    }
    private bool CaptureEasu(Device* dev,nint context,uint x,uint y,uint z,bool grid,bool chain){
        var sc=dev->SwapChain;
        var cfg=GraphicsConfig.Instance();
        var rt=RenderTargetManager.Instance();
        if(sc==null||sc->BackBuffer==null||cfg==null||cfg->GraphicsRezoUpscaleType!=1||
           rt==null||rt->DepthStencil==null||rt->Velocity==null||
           !SpatialSize(rt,dev,cfg->GraphicsRezoScale,out uint w,out uint h,out bool paired)||
           !paired||w>=dev->Width||h>=dev->Height)return false;
        fixed(nint* frame=&easuFrame){
            var back=sc->BackBuffer->D3D11Texture2D;
            var depth=rt->DepthStencil->D3D11Texture2D;
            var motion=rt->Velocity->D3D11Texture2D;
            int rc=grid&&easuShader!=0?captureEasu(frame,context,easuShader,x,y,z,back,depth,motion,w,h):0;
            if(rc==1&&UseFsr4)Fsr4.CaptureSnapshot(context,(ID3D11Texture2D*)back,(ID3D11Texture2D*)depth,(ID3D11Texture2D*)motion,w,h);
            if(rc==0&&chain&&easuResult!=1&&w==chainWidth&&h==chainHeight){
                nint reason=0;
                rc=fsrTrace&&traceChain!=null
                    ?traceChain(frame,context,chainTarget,x,y,z,back,depth,motion,w,h,(uint)chainStep,&reason)
                    :captureChain(frame,context,chainTarget,x,y,z,back,depth,motion,w,h,(uint)chainStep);
                if(reason!=0){
                    if(chainStep==ChainStep.Idle)legacyCandidate??=$"候选 #{fsrEventCount} {Marshal.PtrToStringAnsi(reason)}";
                    else legacyReject??=$"#{fsrEventCount} {chainStep} {Marshal.PtrToStringAnsi(reason)}";
                }
                if(rc==1&&chainStep==ChainStep.Idle&&UseFsr4)
                    Fsr4.CaptureSnapshot(context,(ID3D11Texture2D*)back,(ID3D11Texture2D*)depth,(ID3D11Texture2D*)motion,w,h);
                if(rc is >=1 and <=3){
                    chainStep=(ChainStep)rc;
                    return true;
                }
            }
            if(fsrTrace&&rc<0)legacyReject??=$"快照 rc={rc}";
            if(rc!=0)easuResult=rc;
            if(rc==-8){
                // Do not retry a failed full-size allocation on every frame.
                easuDisabled=true;
                Volatile.Write(ref easuContext,0);
                log("XeSS · EASU 快照分配失败，继续空间追踪");
            }
            return false;
        }
    }
}
