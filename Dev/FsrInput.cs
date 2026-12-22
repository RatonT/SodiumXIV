using System.Runtime.InteropServices;
using Dalamud.Hooking;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;

namespace FramePerfect;

internal sealed unsafe partial class FrameGeneration
{
    // CN 2026.11.25. Require the FSR caller and the specific recording
    // implementation. No fixed image base or dereferencing the singleton
    // between calls. Other builds keep the existing Dispatch fallbacks.
    private const string FsrCall="49 8B 8F 10 42 00 00 E8 ?? ?? ?? ?? 41 F6 87 72 44 00 00 01";
    private const string FsrEntry="40 53 55 56 57 41 55 41 56 41 57 48 83 EC 40 48 8B 71 38 48 8B D9 48 8B 69 20 4C 8B 79 30 48 3B EE";
    private delegate void RecordFsr(nint manager);
    private Hook<RecordFsr>? fsrHook;
    private bool fsrProbed,fsrEnableFailed;
    private delegate* unmanaged<nint,FsrRoute*,int> readFsr;
    private delegate* unmanaged<nint,FsrDispatch*,void> inspectFsr;
    private delegate* unmanaged<nint*,nint,FsrRoute*,void*,void*,void*,uint,uint,int> captureFsr;
    [StructLayout(LayoutKind.Sequential)]
    private struct FsrRoute {
        internal nint Prepare,Easu,Rcas,Source,Temp,Result;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct FsrDispatch {
        internal nint Shader,Src,Dst;
    }
    // Recording can run ahead. These are comparison tokens only, never COM
    // references. A pending snapshot lives only until this frame's UI/Present.
    private readonly (FsrRoute Route,long Time,uint Frame)[] fsrRoutes=new (FsrRoute,long,uint)[4];
    private uint fsrFrame;
    private int fsrCount,fsrRead;
    private long fsrGrid;
    private uint fsrWidth,fsrHeight;
    private static long DispatchKey(uint x,uint y)=>((long)x<<32)|y;
    private void ClearRecordedFsr(){
        Volatile.Write(ref fsrGrid,0);
        Array.Clear(fsrRoutes);fsrCount=0;
    }
    private void QueueFsr(FsrRoute route,uint width,uint height,long now){
        // Never match an older crop that happens to round to the same grid.
        if(fsrWidth!=width||fsrHeight!=height){
            ClearRecordedFsr();
            fsrWidth=width;fsrHeight=height;
        }
        if(fsrCount==fsrRoutes.Length)ConsumeFsr(0);
        fsrRoutes[fsrCount++]=(route,now,fsrFrame);
        Volatile.Write(ref fsrGrid,DispatchKey((width+7)/8,(height+7)/8));
    }
    private void ConsumeFsr(int index){
        int count=index+1;
        fsrCount-=count;
        if(fsrCount==0)Volatile.Write(ref fsrGrid,0);
        else Array.Copy(fsrRoutes,count,fsrRoutes,0,fsrCount);
        Array.Clear(fsrRoutes,fsrCount,count);
    }
    private void InvalidateFsr(){
        ClearRecordedFsr();
        if(processed)return;
        fsrPending=default;
        if(fsrConfirmed)easuResult=0;
        fsrConfirmed=false;
    }
    private FsrRoute fsrPending;
    private bool fsrConfirmed;
    private void BindFsrInput(){
        readFsr=null;inspectFsr=null;captureFsr=null;
        if(!NativeLibrary.TryGetExport(xeModule,"readFsrRouteV1",out var read)||
           !NativeLibrary.TryGetExport(xeModule,"inspectFsrV1",out var inspect)||
           !NativeLibrary.TryGetExport(xeModule,"captureFsrV1",out var capture))return;
        readFsr=(delegate* unmanaged<nint,FsrRoute*,int>)read;
        inspectFsr=(delegate* unmanaged<nint,FsrDispatch*,void>)inspect;
        captureFsr=(delegate* unmanaged<nint*,nint,FsrRoute*,void*,void*,void*,uint,uint,int>)capture;
    }
    private void EnableFsrInput(){
        if(readFsr==null||fsrEnableFailed)return;
        try{
            if(!fsrProbed){
                fsrProbed=true;
                if(!Plugin.SigScanner.TryScanText(FsrCall,out nint site)||
                   !Plugin.SigScanner.TryScanText(FsrEntry,out nint entry)||
                   site+12+Marshal.ReadInt32(site+8)!=entry||
                   Marshal.ReadInt32(entry+0x166)!=0x08438B48||
                   Marshal.ReadInt32(entry+0x3cc)!=0x10438B48||
                   Marshal.ReadInt32(entry+0x55e)!=0x18438B48){
                    log("XeSS · FSR 入口未通过版本校验，保留原有取帧");return;
                }
                fsrHook=Plugin.GameInterop.HookFromAddress<RecordFsr>(entry,OnRecordFsr);
            }
            if(fsrHook is { IsEnabled:false }){
                fsrHook.Enable();
                log("XeSS · 已接入游戏 FSR 命令录制");
            }
        }catch(Exception e){
            fsrEnableFailed=true;
            log($"XeSS · FSR 入口不可用，保留原有取帧 · {e.Message}");
        }
    }
    private void OnRecordFsr(nint manager){
        using var lease=easuCallbacks.Enter();
        if(!lease.Entered){fsrHook!.OriginalDisposeSafe(manager);return;}
        try{
            lock(easuGate){
                if(Volatile.Read(ref easuContext)!=0&&readFsr!=null&&fsrRead!=-3){
                    var dev=Device.Instance();
                    var rt=RenderTargetManager.Instance();
                    var cfg=GraphicsConfig.Instance();
                    if(dev==null||dev->RequestResolutionChange!=0){
                        InvalidateFsr();
                    }else if(cfg!=null&&rt!=null&&rt->DepthStencil!=null&&rt->Velocity!=null&&
                             SpatialSize(rt,dev,cfg->GraphicsRezoScale,out uint w,out uint h,out bool paired)&&
                             paired&&w<dev->Width&&h<dev->Height){
                        FsrRoute route=default;
                        fsrRead=readFsr(manager,&route);
                        if(fsrRead==1)QueueFsr(route,w,h,Environment.TickCount64);
                        else ClearRecordedFsr();
                    }else ClearRecordedFsr();
                }
            }
        }catch(Exception e){log($"XeSS · FSR 入口观察失败 · {e.Message}");}
        fsrHook!.Original(manager);
    }
    private static bool MatchesFsr(FsrRoute r,FsrDispatch d,bool prepare)=>
        prepare ? r.Prepare!=0&&d.Shader==r.Prepare&&d.Src==r.Source&&d.Dst==r.Temp
                : r.Easu!=0&&d.Shader==r.Easu&&d.Src==r.Temp&&d.Dst==r.Result;

    // Called under easuGate. Only a live Prepare + EASU pair confirms a
    // snapshot. RCAS and subsequent output/effect binds are optional.
    private bool ObserveFsr(Device* dev,nint context,uint x,uint y,uint z,bool grid){
        bool tracing=fsrTrace;
        if(!tracing&&easuResult==1)return true;
        if(inspectFsr==null)return false;
        if(!tracing&&fsrPending.Prepare==0&&
           (fsrCount==0||z!=1||DispatchKey(x,y)!=fsrGrid))return false;
        FsrDispatch d=default;
        inspectFsr(context,&d);
        int index=FindFsr(d,Environment.TickCount64);
        FsrRoute route=index>=0?fsrRoutes[index].Route:default;
        FsrRoute expected=fsrPending.Prepare!=0?fsrPending:fsrObserved.Prepare!=0?fsrObserved:
            fsrCount!=0?fsrRoutes[fsrCount-1].Route:default;
        string kind=d.Shader==0?"-":index>=0||d.Shader==expected.Prepare?"Prepare":
            d.Shader==expected.Easu?"EASU":d.Shader==expected.Rcas?"RCAS":"-";
        if(tracing){
            TraceFsr(d,x,y,z,kind);
            if(kind=="Prepare"&&fsrEventCount<=48){
                if(index>=0)expected=route;
                fsrEvents.Append($" [入口 T{FsrId(expected.Source)}→T{FsrId(expected.Temp)}→T{FsrId(expected.Result)}]");
            }
        }
        if(easuResult==1)return true;
        if(ContinueFsr(d,grid,kind=="Prepare"))return true;
        if(kind!="Prepare")return false;
        if(route.Prepare==0){RejectFsr("Prepare 读写纹理不匹配");return false;}
        var rt=RenderTargetManager.Instance();
        var cfg=GraphicsConfig.Instance();
        var sc=dev==null?null:dev->SwapChain;
        if(dev==null||dev->RequestResolutionChange!=0||sc==null||sc->BackBuffer==null||
           cfg==null||cfg->GraphicsRezoUpscaleType!=1||rt==null||rt->DepthStencil==null||rt->Velocity==null||
           !SpatialSize(rt,dev,cfg->GraphicsRezoScale,out uint w,out uint h,out bool paired)||
           !paired||w>=dev->Width||h>=dev->Height){
            RejectFsr("尺寸、深度、运动或通道未就绪");return false;
        }
        if(w!=fsrWidth||h!=fsrHeight){
            ClearRecordedFsr();RejectFsr("录制与执行尺寸变化");return false;
        }
        if(!ChainGrid(x,y,z,w,h)){RejectFsr("Prepare 调度尺寸不匹配");return false;}
        ConsumeFsr(index);
        int rc;
        fixed(nint* frame=&easuFrame)
            rc=captureFsr(frame,context,&route,sc->BackBuffer->D3D11Texture2D,
                rt->DepthStencil->D3D11Texture2D,rt->Velocity->D3D11Texture2D,w,h);
        if(rc==1){
            if(UseFsr4)Fsr4.CaptureSnapshot(context,(TerraFX.Interop.DirectX.ID3D11Texture2D*)sc->BackBuffer->D3D11Texture2D,
                (TerraFX.Interop.DirectX.ID3D11Texture2D*)rt->DepthStencil->D3D11Texture2D,
                (TerraFX.Interop.DirectX.ID3D11Texture2D*)rt->Velocity->D3D11Texture2D,w,h);
            chainStep=ChainStep.Idle;chainTarget=0;
            fsrPending=fsrObserved=route;return true;
        }
        if(tracing)RejectFsr($"Prepare 快照拒绝 rc={rc}");
        if(rc==-8){
            easuDisabled=true;Volatile.Write(ref easuContext,0);
            log("XeSS · FSR 快照分配失败，继续空间追踪");
            return true;
        }
        return false;
    }

    private FsrRoute fsrObserved;
    private int FindFsr(FsrDispatch d,long now){
        while(fsrCount!=0&&(now-fsrRoutes[0].Time>500||unchecked(fsrFrame-fsrRoutes[0].Frame)>3))
            ConsumeFsr(0);
        for(int i=0;i<fsrCount;i++)
            if(MatchesFsr(fsrRoutes[i].Route,d,true))return i;
        return -1;
    }
    private bool ContinueFsr(FsrDispatch d,bool grid,bool prepare){
        if(fsrPending.Prepare!=0){
            var pending=fsrPending;
            if(d.Shader==pending.Easu){
                fsrPending=default;
                if(grid&&MatchesFsr(pending,d,false)){
                    fsrConfirmed=true;easuResult=1;return true;
                }
                RejectFsr(grid?"EASU 读写纹理不匹配":"EASU 调度尺寸不匹配");
            }else if(grid&&easuShader!=0&&d.Shader==easuShader){
                fsrPending=default;RejectFsr("EASU 身份变化，改用兼容路径");
            }else if(prepare||d.Dst==pending.Temp){
                fsrPending=default;RejectFsr("EASU 前输入被改写或重复准备");
            }else return true;
        }
        return false;
    }

    // Sample bounded frames only. Tokens in the report are frame-local IDs.
    private volatile bool fsrTrace;
    private long nextFsrTrace;
    private int healthyFsrPath;
    internal volatile string FsrInputReport="";
    private readonly nint[] fsrIds=new nint[192];
    private readonly System.Text.StringBuilder fsrEvents=new(1024);
    private int fsrIdCount,fsrEventCount;
    private string? fsrReject,legacyReject,legacyCandidate;
    private void ResetFsrInput(bool release){
        if(!release&&fsrTrace&&fsrEventCount!=0)LogFsrTrace(null);
        fsrFrame++;
        fsrPending=fsrObserved=default;fsrConfirmed=false;
        if(release){
            ClearRecordedFsr();fsrRead=healthyFsrPath=0;nextFsrTrace=0;
        }
        fsrTrace=!release&&healthyFsrPath==0&&inspectFsr!=null&&UseXe&&currentChannel==1&&
            Environment.TickCount64>=nextFsrTrace;
        fsrReject=legacyReject=legacyCandidate=null;
        fsrEvents.Clear();fsrIdCount=fsrEventCount=0;
    }
    private int FsrId(nint id){
        if(id==0)return 0;
        for(int i=0;i<fsrIdCount;i++)if(fsrIds[i]==id)return i+1;
        if(fsrIdCount==fsrIds.Length)return -1;
        fsrIds[fsrIdCount]=id;
        return ++fsrIdCount;
    }
    private void TraceFsr(FsrDispatch d,uint x,uint y,uint z,string kind){
        if(++fsrEventCount>48)return;
        if(fsrEventCount>1)fsrEvents.Append(" | ");
        fsrEvents.Append($"#{fsrEventCount} {kind} CS{FsrId(d.Shader)} {x}×{y}×{z} t0=T{FsrId(d.Src)}→u0=T{FsrId(d.Dst)}");
    }
    private void RejectFsr(string reason){
        if(fsrTrace)fsrReject??=$"#{fsrEventCount} {reason}";
    }
    // Sample one healthy frame. A change in path or a miss re-arms the
    // following frame. Initializing/busy are neither successes nor failures.
    private void FinishFsrTrace(int rc,bool scaled){
        if(!scaled){fsrTrace=false;healthyFsrPath=-1;return;}
        if(rc is 1 or 2){fsrTrace=false;return;}
        int path=rc!=0?0:fsrConfirmed?1:easuResult==1?2:chainStep==ChainStep.Ready?3:4;
        if(healthyFsrPath!=0&&healthyFsrPath!=path){
            healthyFsrPath=0;nextFsrTrace=0;
        }
        if(!fsrTrace)return;
        LogFsrTrace(rc);
        healthyFsrPath=path;
    }
    private void LogFsrTrace(int? rc){
        lock(easuGate){
            if(!fsrTrace)return;
            fsrTrace=false;nextFsrTrace=Environment.TickCount64+10000;
            string why=fsrReject??(fsrConfirmed?(rc==0?"无":"未成功提交 UI 前快照"):fsrPending.Prepare!=0?"未见后续 EASU":
                fsrHook==null?"未接入入口":!fsrHook.IsEnabled?"入口已停用":fsrRead switch{
                    -1=>"着色器未就绪",-2=>"场景纹理未就绪",-3=>"入口布局不可读",
                    0=>"未见入口调用",_=>"未命中 Prepare"});
            string outcome=rc?.ToString()??"未提交";
            if(!rc.HasValue&&xeUiReject!=null)why=xeUiReject;
            else if(!rc.HasValue&&fsrRead==0&&spatialOptions is {Mode:1,Locked:true})
                why="100% 无需放大，等待 UI 前目标";
            outcome+=$" · 目标 后缓冲 {xeBackBinds} / 全尺寸离屏 {xeFullBinds} / 带深度 {xeDepthBinds} / 离屏配对 {xePairs}";
            FsrInputReport=$"XeSS FSR 追踪 · {DateTime.Now:HH:mm:ss} · 入口 {fsrRead} · 确认 {fsrConfirmed} · rc={outcome} · 首次拒绝 {why} · 兼容路径 {legacyReject??(chainStep==ChainStep.Ready?"已确认":legacyCandidate??"-")} · 调度 {fsrEventCount}（最多 48 条，T0 为空） · {fsrEvents}";
            log(FsrInputReport);
        }
    }
}
