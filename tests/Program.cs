using FramePerfect;
using System.IO.Compression;

static void Check(bool ok,string reason)
{
    if(!ok)throw new InvalidOperationException(reason);
}
{
    string? Probe(int version)=>NvidiaDriver.CompatibilityError(true,()=>version,_=>{});
    var old=Probe(12070);
    Check(old!=null&&old.Contains("12.7")&&old.Contains("R580")&&old.Contains("FSR FG"),"RTX 3050 old driver");
    Check(Probe(12090)!=null&&Probe(13000)==null&&Probe(13010)==null&&Probe(14000)==null,"CUDA driver floor");
    Check(Probe(0)==null&&Probe(-1)==null&&Probe(1)==null,"unknown CUDA version leaves SDK checks intact");
    Check(NvidiaDriver.CompatibilityError(false,()=>throw new Exception("unexpected CUDA query"),_=>{})==null,"official runtime");
    Console.WriteLine("PASS NVIDIA compatibility driver preflight");
}
{
    int[] widths=[1920,1477,1280,1130,960,835,640];
    var uiPair=new XeUiPair();
    bool Bind(nint color,nint depth=0,nint back=1,nint swapDepth=2,bool full=true)=>
        uiPair.Match(back,swapDepth,color,depth,depth!=0,full);
    Check(!Bind(3)&&Bind(3,2)&&!Bind(3,2),"#8 one offscreen pair");
    Check(!Bind(1)&&!Bind(1,2)&&!Bind(3)&&!Bind(4,2),"#8 direct and mismatched colour");
    Check(!Bind(3)&&!Bind(3,4)&&!Bind(3)&&!Bind(3,2,back:5),"#8 depth and swap identity");
    Check(!Bind(3)&&!Bind(3,4,swapDepth:4)&&!Bind(3,full:false)&&!Bind(3,2),"#8 replaced depth and small target");
    Check(!Bind(3)&&!Bind(0,full:false)&&!Bind(3,2),"#8 unbind");
    Check(!Bind(3),"#8 colour");
    uiPair=default;
    Check(!Bind(3,2),"#8 candidate cannot survive Present");
    uiPair=default;
    // At 100% the game binds the scene depth (6) for UI instead of the swap chain depth (2).
    bool Native(nint color,nint depth=0,nint scene=6)=>uiPair.Match(1,2,color,depth,depth!=0,true,scene);
    Check(!Native(3)&&Native(3,6)&&!Native(3,6),"#8 native UI uses scene depth");
    Check(!Native(3)&&Native(3,2)&&!Native(3)&&!Native(3,7),"#8 native accepts only known depths");
    Check(!Native(3)&&!Native(3,6,scene:7)&&!Native(3)&&!Native(4,6),"#8 native replaced depth and colour");
    // Same order as the UI, but an FP16 scene pass or a scaled scene depth.
    Check(UiDepth.Scene(6,1920,1080,1920,1080,true)==6&&UiDepth.Scene(6,1920,1080,1920,1080,false)==0&&
        UiDepth.Scene(6,1476,830,1920,1080,true)==0,"#8 scene depth only at native scale");
    Check(!Native(3,scene:0)&&!Native(3,6,scene:0),"#8 FP16 scene pass is not UI");
    Check(!UiDepth.Matches(0,0,0)&&UiDepth.Matches(2,2,0)&&!UiDepth.Matches(6,2,0),"#8 missing depth never matches");
    Console.WriteLine("PASS #8 offscreen scene and UI depth identity");
    for(int i=1;i<=7;i++){
        var xe=XeScale.From(i,75,true,0);
        Check(xe.Quality==107-i&&Math.Abs(xe.Ratio*1920-widths[i-1])<1,"XeSS SDK preset");
    }
    Check(XeScale.From(99,float.NaN,true,float.NaN)==XeScale.Default,"bad XeSS settings");
    Check(XeScale.From(8,80,true,2) is {Quality:105,Sharpness:1},"custom");
    Check(XeScale.From(8,80,false,0).Quality==102,"dynamic minimum");
    var scaleOverride=new XeScaleOverride();
    float input=.85f;byte dyn=1;
    var locked=XeScale.From(5,75,true,.5f);
    bool Apply(XeScale value,long now=0,nint ptr=1)=>scaleOverride.Update(ptr,ref input,ref dyn,value,now);
    Check(!Apply(XeScale.Default)&&Apply(locked)&&input==.5f&&dyn==0,"override");
    Check(!Apply(locked with{Sharpness=.8f},3400),"sharpness-only rebuild");
    input=.75f;
    Check(!Apply(locked,1000)&&Apply(locked,3500),"game change debounce");
    Check(Apply(XeScale.Default)&&input==.75f&&dyn==1,"restore last game setting");
    Check(Apply(locked),"reaquire");
    input=.9f;
    Check(Apply(XeScale.Default)&&input==.9f&&dyn==1,"external override preserved");
    Check(Apply(locked)&&!Apply(XeScale.Default,5000,2)&&input==.5f,"never write stale owner");
    Check(XeScale.SmallPass(3840,2160,1920,1080,480,270)&&XeScale.SmallPass(3840,2160,1920,1080,960,540)&&
        !XeScale.SmallPass(3840,2160,1920,1080,1920,1080)&&!XeScale.SmallPass(3840,2160,1920,1080,512,512)&&
        !XeScale.SmallPass(3840,2160,3840,2160,960,540)&&!XeScale.SmallPass(3840,2160,0,0,1,1),
        "XeSS #4 bounded auxiliary colour pass");
    foreach(var (sw,sh) in new (uint,uint)[]{(1973,1110),(2259,1271),(2954,1662),(1280,720)}){
        uint x=3840,y=2160;
        Check(!XeScale.SmallPass(3840,2160,x,y,960,540),"#8 raw display metadata hides the intermediate");
        Check(XeScale.SpatialSize(3840,2160,(ushort)sh,sw/3840f,ref x,ref y,3840,2160,3840,2160,out var paired)&&
            paired&&x==sw&&y==sh&&XeScale.SmallPass(3840,2160,x,y,960,540)&&
            XeScale.SmallPass(3840,2160,x,y,sw/4,sh/4),"#8 4K display storage and active viewport");
        Check(XeScale.SpatialSize(3840,2160,(ushort)sh,sw/3840f,ref x,ref y,sw,sh,sw,sh,out paired)&&paired,
            "#8 active pair at submission");
        Check(XeScale.SpatialSize(3840,2160,(ushort)sh,sw/3840f,ref x,ref y,3840,2160,sw,sh,out paired)&&!paired,
            "#8 reject mixed resource sizes");
        Check(XeScale.SpatialSize(3840,2160,(ushort)(sh+8),sw/3840f,ref x,ref y,3840,2160,3840,2160,out paired)&&!paired,
            "#8 reject stale applied height");
        x+=12;
        Check(XeScale.SpatialSize(3840,2160,(ushort)sh,sw/3840f,ref x,ref y,3840,2160,3840,2160,out paired)&&!paired,
            "#8 reject unrelated aspect");
    }
    Console.WriteLine("PASS XeSS #8 active rect, quarter-display allocation and depth/motion validation");
    uint w=1920,h=1080;
    Check(!XeScale.SceneSize(1920,1080,1080,.5f,ref w,ref h),"no scaled backbuffer");
    Check(XeScale.SceneSize(1920,1080,720,.66f,ref w,ref h)&&w==1280&&h==720,"applied subrect");
    w=1080;h=1920;
    Check(XeScale.SceneSize(1080,1920,1920,.9f,ref w,ref h,972,1728,972,1728)&&w==972&&h==1728,
        "XeSS #4 uses the matched depth and motion pair when RTM still reports the display");
    w=2560;h=1440;
    Check(XeScale.SceneSize(2560,1440,1108,1/1.3f,ref w,ref h,1969,1108,1969,1108)&&w==1969&&h==1108,
        "XeSS prefers the actual width over independent aspect rounding");
    w=1920;h=1080;
    Check(!XeScale.SceneSize(1920,1080,1080,.9f,ref w,ref h,1728,972,1920,1080)&&
          !XeScale.SceneSize(1920,1080,1080,.9f,ref w,ref h,960,972,960,972),"XeSS rejects mismatched scene metadata");
    Check(XeScale.SceneSize(1920,1080,720,.9f,ref w,ref h,1728,972,1728,972)&&w==1280&&h==720,
        "XeSS keeps the active dynamic subrect within a larger allocation");
    Console.WriteLine("PASS XeSS spatial presets, dynamic bounds, CAS, restore, ownership and scene dimensions");
}
{
    // The player's 59.816% custom scale resolves to GraphicsConfig 4 (Balanced).
    // The original selection precedes our state observation by 322/108 ms.
    var policy=new PoseDlss();
    (byte,byte) game=(2,1),photo=(2,0);
    Check(!policy.Rebuild(0,false,true,4,null,game),"startup");
    Check(PoseDlss.NeedsMode(0,4,true)&&!PoseDlss.NeedsMode(1,4,true)&&
        !PoseDlss.NeedsMode(0,4,false)&&!PoseDlss.NeedsMode(0,1,true)&&
        !PoseDlss.NeedsMode(0,0,true),"respect DLAA, normal play and game default");
    foreach(var (mode,ngx) in new (byte,int)[]{(1,5),(3,2),(4,1),(5,0),(6,3)})
        Check(PoseDlss.Ngx(mode)==ngx,"NGX mapping");
    policy.Selected(0,4,1,true,1000);
    Check(!policy.Rebuild(1322,true,true,4,game,photo)&&!policy.Rebuild(1900,true,true,4,photo,photo),"duplicate entry");
    policy.Rebuild(117200,true,true,4,photo,photo);
    policy.Selected(1,4,1,true,117292);
    Check(!policy.Rebuild(117400,false,true,4,photo,game)&&!policy.Rebuild(118000,false,true,4,game,game),"duplicate exit");
    Check(!policy.Rebuild(120000,true,true,4,game,photo),"defer until native selection");
    policy.Selected(0,4,1,true,120040);
    Check(!policy.Rebuild(120600,true,true,4,photo,photo),"late selection");
    foreach(var (ok,ngx,age) in new[]{(true,5,100),(false,1,100),(true,1,3000)}){
        policy.Selected(0,4,ngx,ok,130000-age);
        Check(!policy.Rebuild(130000,true,true,4,game,photo)&&policy.Rebuild(130500,true,true,4,photo,photo)&&
              !policy.Rebuild(131000,true,true,4,photo,photo),"one fallback on mismatch, failure or stale result");
    }
    Check(!policy.Rebuild(140000,true,false,0,photo,game),"game default");
    Check(policy.Rebuild(141000,true,true,4,photo,(1,0)),"upscaler switch");
    Check(!policy.Rebuild(150000,false,true,4,game,photo)&&policy.Rebuild(150501,false,true,4,photo,photo),"non-pose transition");
    policy.Rebuild(160000,true,true,4,game,photo);
    policy.Applied();
    Check(!policy.Rebuild(160501,true,true,4,photo,photo),"explicit setting already applied");
    Console.WriteLine("PASS GPose DLSS selection, entry, exit, fallback and manual changes");
}
{
    // #14, 23:05:43. The game selected Quality 7 ms before the framework
    // noticed entry, then again 1 and 222 ms later. No GPose involved.
    // #16: the RTM still holds the lobby's full-size range at this point, so a
    // matching selection must not suppress the target-only refresh.
    var policy=new PoseDlss();
    (byte,byte) lobby=(2,0),game=(2,1);
    (uint,uint) screen=(2560,1440);
    policy.Selected(1,3,2,true,993,screen);
    Check(!policy.Rebuild(1000,false,true,3,lobby,game,screen),"#14 login transition");
    policy.Selected(1,3,2,true,1001,screen);
    policy.Selected(1,3,2,true,1222,screen);
    Check(policy.Rebuild(1535,false,true,3,game,game,screen)&&!policy.ReusedOnEntry,"#16 refresh the lobby range on entry");
    Check(!policy.Rebuild(1600,false,true,3,game,game,screen)&&!policy.ReusedOnEntry,"#16 refresh only once");
    foreach(var (mode,ngx) in new (byte,int)[]{(3,2),(4,1),(5,0),(6,3)}){
        var scaled=new PoseDlss();
        scaled.Selected(1,mode,ngx,true,997,screen);
        Check(!scaled.Rebuild(1000,false,true,mode,lobby,game,screen)&&
              scaled.Rebuild(1500,false,true,mode,game,game,screen)&&!scaled.ReusedOnEntry,"#16 scaled presets");
    }
    // The other five entries used native DLAA. The selector can have stayed
    // unchanged for minutes. Do not extend that exception to scaled presets.
    foreach(var (native,full,success,same,reuse) in new[]{
        (true,true,true,true,true),(true,false,true,true,false),(false,true,true,true,false),
        (true,true,false,true,false),(true,true,true,false,false)}){
        var dlaa=new PoseDlss();
        dlaa.Selected(0,1,5,success,0,screen,full);
        Check(!dlaa.Rebuild(120000,false,true,1,lobby,game,screen,native),"#14 DLAA wait");
        Check(dlaa.Rebuild(120501,false,true,1,game,game,same?screen:(3840u,2160u),native)!=reuse&&
              dlaa.ReusedOnEntry==reuse,"#14 DLAA must be native, successful and unchanged");
    }
    foreach(var (dynamicFlag,ngx,ok,at) in new[]{(0,2,true,5001),(1,5,true,5001),(1,2,false,5001),(1,2,true,1000)}){
        var mismatch=new PoseDlss();
        mismatch.Selected(1,3,2,true,4990,screen);
        mismatch.Rebuild(5000,false,true,3,lobby,game,screen);
        mismatch.Selected((byte)dynamicFlag,3,ngx,ok,at,screen);
        Check(mismatch.Rebuild(5500,false,true,3,game,game,screen)&&
              !mismatch.Rebuild(5600,false,true,3,game,game,screen),"#14 one fallback on stale or invalid selection");
    }
    Console.WriteLine("PASS #14 DLAA and #16 scaled login, failed selection, resize and stale mode fallback");
}
{
    var idle=new NrIdleRelease();
    Check(idle.Update(false,false,100)&&idle.Due==5100,"NR idle deadline");
    Check(idle.Update(false,false,800)&&idle.Due==5100,"NR timer cannot drift");
    Check(idle.Update(false,true,900)&&idle.Due==900,"NR pressure trim");
    idle.Complete(900,0,910);
    Check(idle.Due==1160,"NR defer pending GPU fence");
    Check(!idle.Update(true,true,920)&&idle.Due==0,"NR re-enable");
    idle.Complete(1160,1,1170);
    Check(idle.Due==0,"stale NR release");
    foreach(int result in new[]{1,2,-1}){
        idle.Update(false,false,1300);
        idle.Complete(6300,result,6300);
        Check(!idle.Update(false,true,6500)&&idle.Due<0,"NR final result");
        idle.Update(true,false,7000);
    }
    Console.WriteLine("PASS NR idle, pressure, re-enable and old host");
    var reference=new MemoryStream();
    int attempts=0;
    var retry=NrStopRetry.Run(()=>++attempts==2,reference);
    Check(NrStopRetry.Status.Length>0 && reference.CanRead,"hold SR module during NR stop");
    retry.GetAwaiter().GetResult();
    Check(attempts==2 && NrStopRetry.Status=="" && !reference.CanRead,"NR stop retry recovery");
    reference=new MemoryStream();
    attempts=0;
    NrStopRetry.Run(()=>{attempts++;return false;},reference).GetAwaiter().GetResult();
    Check(attempts==3 && NrStopRetry.Status.Contains("重启") && !reference.CanRead,"NR stop retries bounded");
    Console.WriteLine("PASS NR delayed teardown, module ownership and persistent failure");
}

{
    (string,float,float,bool)[] keys=[("NRSkinStructure",-1,2,false),("NRMVecScaleX",-2,2,false),("NRDepthMode",0,2,true)];
    var sample=NrPreset.Parse("[RenoDX.DLSS5]\nNRSkinStructure=1.04\nNRMVecScaleX=0.746\nNRRuntimePath=bad.dll\n[Other]\nNRMVecScaleX=0",keys);
    Check(sample.Count==2 && sample["NRSkinStructure"]==1.04f && sample["NRMVecScaleX"]==.746f,"NR imports");
    (string,float,float,bool)[] bounds=[("NRPreset",0,3,true),("NRStyle",0,2,true),("NRCodecMode",0,5,true),
        ("NRSourceEncoding",0,5,true),("NRLinearUnitNits",0,10000,false),("NRPaperWhiteScale",.005f,16,false),
        ("NRNeuralFloorGuard",0,1,true),("NRDisplayPedestal",0,3,true),("NRHookPoint",0,2,true),
        ("NRFollowInputRes",0,1,true),("NRResolutionScale",.33f,1,false)];
    {
        var preset=NrPreset.Classic();
        var values=NrPreset.Parse(NrPreset.Export(preset.Select(x=>(x.Key,x.Value))),bounds);
        Check(values.Count==bounds.Length && values["NRPreset"]==1 && values["NRStyle"]==0 &&
            values["NRCodecMode"]==0 && values["NRSourceEncoding"]==2 && values["NRLinearUnitNits"]==80 &&
            values["NRPaperWhiteScale"]==1 && values["NRNeuralFloorGuard"]==0 && values["NRDisplayPedestal"]==3 &&
            values["NRHookPoint"]==0 && values["NRFollowInputRes"]==0 && values["NRResolutionScale"]==1,"classic");
    }
    Check(NrPreset.Parse("LWPRESET1:abc",bounds).Count==0,"reject LW in NR");
    Check(NrPreset.Parse("[RenoDX.DLSS5]\nNRHookPoint=2\nNRStyle=1",bounds).Count==1,"foreign route");
    foreach(var bad in new[]{"NRHookPoint=1","NRStyle=1\nNRStyle=2","NRHookPoint=3\nNRFollowInputRes=0\nNRResolutionScale=1"}){
        try{NrPreset.Parse("[SodiumNR]\n"+bad,bounds);throw new Exception("invalid routing accepted");}
        catch(InvalidDataException){}
    }
    foreach(var bad in new[]{"NRDepthMode=1.2","NRMVecScaleX=NaN","NRSkinStructure=3"}){
        try {NrPreset.Parse("[SodiumNR]\nNRDepthMode=1\n"+bad,keys);throw new Exception("NR invalid preset accepted");}
        catch(InvalidDataException){}
    }
    Console.WriteLine("PASS NR preset ranges and section isolation");
}

for(int reload=0;reload<32;reload++){
    var nrRecovery=new NrCreateRecovery();
    nrRecovery.Created(10);
    nrRecovery.Observe(10);
    Check(!nrRecovery.TakeRequest(true),"normal create");
    nrRecovery.Observe(11);
    nrRecovery.Released(11);
    Check(!nrRecovery.TakeRequest(true),"released before tick");
    nrRecovery.Observe(12);
    nrRecovery.Created(12);
    Check(!nrRecovery.TakeRequest(true),"late create");
    nrRecovery.Released(12);
    nrRecovery.Observe(12);
    Check(!nrRecovery.TakeRequest(false) && nrRecovery.TakeRequest(true),"missed create on reload");
    for(int i=0;i<200;i++){
        nrRecovery.Observe(13);
        Check(!nrRecovery.TakeRequest(true),"bounded DLSS recovery");
    }
}
Console.WriteLine("PASS NR creation recovery: 32 cycles");
CongestionTests.Run();
DlssSrTests.Run();
LightwardenTests.Run();
NrInstallerTests.Run().GetAwaiter().GetResult();
var nrSample=new NrResolution();
void NrLine(string text)=>nrSample.Observe("21:30:00:000 [1] | INFO | DLSS5 Generic: "+text);
NrLine("frame contract path=inline in=1533x806 out=1920x1009 hdr=1");
NrLine("NR working resolution initialized on first evaluation: 1920x1009");
NrLine("NR cost: gpu_ms=25.88 frame_ms=36.47");
Check(nrSample.Input=="1533×806"&&nrSample.Output=="1920×1009"&&nrSample.Work==nrSample.Output&&nrSample.Cost==25.88f,"NR work vs DLSS input");
NrLine("NR working resolution reduced (1920x1009 -> 1533x806); the decode stage upscales");
Check(nrSample.Work=="1533×806","DX11 reduced resolution log punctuation");
NrLine("NR working resolution initialized on first evaluation: 1440x757");
Check(nrSample.Work=="1440×757"&&nrSample.Cost==null,"discard previous NR cost");
NrLine("NR effective settings: enabled=1 path=pre-SR resolution_scale=1 follow_input=1");
Check(nrSample.Order==1&&nrSample.Work=="1440×757","order independent of resolution");
NrLine("NR effective settings: enabled=1 path=after resolution_scale=1 follow_input=0");
Check(nrSample.Order==0&&nrSample.Work=="","invalidate work on route change");
NrLine("NR effective settings: enabled=0 disable_release=0");
NrLine("NR cost: gpu_ms=27.2");
Check(nrSample.Enabled==false&&nrSample.Cost==null,"disabled NR");
NrLine("NR working resolution initialized on first evaluation: 0x99999");
Check(nrSample.Work=="","invalid work size");
Console.WriteLine("PASS NR work size, telemetry and disabled state");

var nrDir=Directory.CreateTempSubdirectory("SodiumNR-");
try{
    void Asset(string name,string contents="")=>File.WriteAllText(Path.Combine(nrDir.FullName,name),contents);
    Asset("renodx-dlss5.addon64");
    Asset("nvngx_dlssnr.dll");
    Asset("ReShade.ini","[RenoDX.DLSS5]\nDX11Source=native\nNeuralUplift=0");
    Check(NrIdentity.Detect(nrDir.FullName)=="","respect disabled addon");
    Asset("ReShade.ini","[RenoDX.DLSS5]\nDX11Source=native\nNeuralUplift=1");
    Check(NrIdentity.Detect(nrDir.FullName)=="auto","local NR detection");
    Asset("dlss5-bridge.addon64");
    Check(NrIdentity.Detect(nrDir.FullName)=="","avoid competing bridge");
    Asset("SodiumNR.profile","fp16");
    Check(NrIdentity.Detect(nrDir.FullName)=="fp16","explicit managed profile");
}finally{nrDir.Delete(true);}
var identity=("fp16",(nint)17,(nint)19);
Check(NrIdentity.Matches(identity,"fp16",17,19),"same NR provider");
Check(!NrIdentity.Matches(identity,"native",17,19)&&!NrIdentity.Matches(identity,"fp16",18,19)&&
    !NrIdentity.Matches(identity,"fp16",17,20)&&!NrIdentity.Matches(("fp16",17,0),"fp16",17,0),"stale NR provider");
Console.WriteLine("PASS NR handoff identity");
var cameraTrack=new CameraContinuity();
for(int i=0;i<=360;i++)
    Check(!cameraTrack.Observe(System.Numerics.Matrix4x4.CreateRotationY(i*MathF.PI/180)),"smooth camera pan");
Check(cameraTrack.Observe(System.Numerics.Matrix4x4.CreateRotationY(MathF.PI)),"camera cut");
Check(!cameraTrack.Observe(System.Numerics.Matrix4x4.CreateRotationY(MathF.PI)),"single reset");
Check(cameraTrack.Observe(System.Numerics.Matrix4x4.CreateTranslation(100,0,0)*System.Numerics.Matrix4x4.CreateRotationY(MathF.PI)),"teleport");
var timing=new PresentHistory();
for(int i=1;i<=100;i++)timing.Add(i/10f);
float[] sourceFrames=new float[128];
Check(timing.Read(sourceFrames,out _,out float p95Source,out float p99Source)==100&&
    p95Source==9.5f&&p99Source==9.9f,"source percentiles");
var pressure=new QueuePressure();
pressure.Observe(true,30,14,1000);
Check(pressure.Cap==0,"single busy window");
pressure.Observe(true,30,12,1000);
Check(pressure.Limit(0) is >29 and <30 && pressure.Limit(27)==27,"bounded FSR input");
for(int i=0;i<4;i++)pressure.Observe(true,29,0,1000);
Check(pressure.Cap>30,"recover capacity");
pressure.Observe(false,30,14,1000);
Check(pressure.Cap==0,"other engine");
// Reproduce the 1533x806 CUDA XeFG x2 run without queue rejects.
var reserve=pressure.Gpu;
reserve.Observe(true,32,1012,99,34.48f);
Check(reserve.Cap==0,"isolated GPU spike");
reserve.Observe(true,31,1005,98,34.18f);
Check(reserve.Cap is >29 and <30&&pressure.Limit(0)==reserve.Cap&&pressure.Limit(28)==28,"GPU reserve and manual limit");
float initial=reserve.Cap;
for(int i=0;i<60;i++)reserve.Observe(true,29,1000,98,34);
Check(reserve.Cap==initial,"no feedback ratchet");
for(int i=0;i<2;i++)reserve.Observe(true,29,1000,50,1.06f);
Check(reserve.Cap==0,"NR off recovers despite capped source");
for(int i=0;i<8;i++){
    reserve.Observe(true,31,1000,67,35);
    reserve.Observe(true,31,1000,99,10);
    reserve.Observe(true,26,1000,99,45);
}
Check(reserve.Cap==0,"CPU limited, fast worker and low floor");
for(int i=0;i<4;i++)reserve.Observe(true,31,1000,-1,34);
Check(reserve.Cap>0,"missing PDH sustained backlog");
pressure.Reset();
Check(reserve.Cap==0,"focus change clears GPU cap");
Console.WriteLine("PASS GPU reserve, floor, manual cap, steady overload and recovery");
// CUDA XeFG x2, 21:44:53–21:45:03. Replay GPU and input-reuse samples
// against 1s windows with rounded completion counts (logs round rates).
(int completed,int gpu,float service)[] overlapTrace=[
    (28,97,39.82f),(29,97,37.85f),(27,90,27.76f),(27,87,4.11f),
    (30,97,36.41f),(29,97,37.96f),(27,97,25.29f),(27,95,1.57f),
    (30,97,35.56f),(29,97,37.51f),(26,89,34.51f)];
int transitions=0;
foreach(var sample in overlapTrace){
    var before=reserve.Cap;
    reserve.Observe(true,sample.completed,1000,sample.gpu,sample.service);
    if(reserve.Cap!=before)transitions++;
}
Console.WriteLine($"GPU reserve replay transitions: {transitions}");
Check(transitions==1&&reserve.Cap==27,"stable cap while GPU stays busy");
for(int i=0;i<3;i++)reserve.Observe(true,27,1000,80,6);
Check(reserve.Cap>27&&reserve.Cap<28.5f,"gradual GPU recovery");
for(int i=0;i<3;i++)reserve.Observe(true,28,1000,82,7);
Check(reserve.Cap==0,"release after persistent headroom");
for(int i=0;i<4;i++)reserve.Observe(true,31,1000,-1,34);
for(int i=0;i<5;i++)reserve.Observe(true,29,1000,-1,3);
Check(reserve.Cap>0,"avoid early release without GPU counters");
for(int i=0;i<7;i++)reserve.Observe(true,29,1000,-1,3);
Check(reserve.Cap==0,"eventual recovery without GPU counters");

var placement=new ReflexPlacement();
for(int i=0;i<3;i++)placement.Report(false,100);
Check(!placement.TryEarly(349)&&placement.TryEarly(350),"Reflex hold");
placement.Report(true,350);
placement.Report(false,351);
placement.Report(false,352);
placement.Report(true,353);
placement.Report(false,354);
Check(placement.TryEarly(355),"intermittent misses do not disable early Reflex");
placement.Reset();
Check(placement.TryEarly(200),"resume");
Console.WriteLine("PASS queue pressure, recovery and Reflex hysteresis");

var offscreen=new SceneTarget();
Check(!offscreen.Match(1,false,true,false,false),"scene color");
Check(!offscreen.Match(2,false,false,false,false),"small target");
Check(!offscreen.Match(1,false,true,false,false),"full size again");
Check(!offscreen.Match(1,false,true,true,false),"foreign depth");
Check(!offscreen.Match(3,false,true,true,true),"wrong color");
Check(offscreen.Match(1,false,true,true,true),"offscreen with swap depth");
offscreen=default;
Check(!offscreen.Match(1,false,true,true,true),"new frame must rearm");
offscreen.Match(1,false,true,false,false);
offscreen.Match(2,true,true,false,false);
Check(!offscreen.Match(1,false,true,true,true),"direct path priority");
Console.WriteLine("PASS offscreen target ordering, depth and frame identity");
var recovery=new HudRouter();
for(int frame=0;frame<5;frame++){
    var probe=new HudProbe{Armed=true};
    probe.Target(true,true,false);
    probe.Scene.Match(2,true,true,false,false);
    Check(!probe.Scene.Match(1,false,true,true,true,recovery.Enabled),"no previous frame candidate");
    probe.Scene.Match(1,false,true,false,false);
    Check(!probe.Scene.Match(1,false,true,true,false,recovery.Enabled),"reject foreign depth during recovery");
    Check(!probe.Scene.Match(3,false,true,true,true,recovery.Enabled),"reject unrelated texture during recovery");
    Check(!probe.Scene.Match(1,false,false,true,true,recovery.Enabled),"reject small target during recovery");
    var saved=probe.Scene.Match(1,false,true,true,true,recovery.Enabled);
    Check(saved==(frame>=3),"late capture only after three missed pairs");
    probe.LateCapture=saved;
    recovery.Complete(probe,saved);
}
recovery.Complete(new HudProbe{Armed=true,Color=true,Depth=true},true);
Check(!recovery.Enabled,"normal backbuffer resets recovery");
Console.WriteLine("PASS late HUD recovery and direct path reset");
var route=new HudRouter();
route.Begin(1,1920,1080,2,1,false);
var activeProbe=new HudProbe{Armed=true};
for(int frame=0;frame<30;frame++)route.Complete(activeProbe,true);
Check(route.Locked==HudRoute.Direct&&!route.CheckOffscreen&&!route.CheckBound,"stable direct fast path");
for(int frame=0;frame<2;frame++)route.Complete(activeProbe,false);
Check(route.Locked==HudRoute.Direct,"ignore transient misses");
route.Complete(activeProbe,false);
Check(route.CheckBound&&route.CheckOffscreen&&route.CheckDraw,"unlock and verify actual binding and draw state");
Check(!route.CheckDifference,"bound verification precedes GPU fallback");
Check(activeProbe.TryCheckBinding()&&!activeProbe.TryCheckBinding(),"one binding check per input");
for(int frame=0;frame<12;frame++)route.Complete(activeProbe,false);
Check(!route.CheckBound&&!route.CheckDraw,"bound and draw probe cooldown");
for(int frame=0;frame<60;frame++)route.Complete(activeProbe,false);
Check(route.CheckBound,"retry after cooldown");
activeProbe.BoundCapture=true;
for(int frame=0;frame<30;frame++)route.Complete(activeProbe,true);
Check(route.Locked==HudRoute.Bound&&route.CheckBound,"learn bound route");
route.Begin(1,2560,1440,2,1,false);
Check(route.Locked==HudRoute.None&&!route.CheckBound,"forget route on resize");
for(int frame=0;frame<6;frame++)route.Complete(default,false);
Check(route.CheckDifference,"recover when the game hook is absent");
var pending=new HudProbe{Difference=true,Result=-10};
for(int frame=0;frame<32;frame++)route.Complete(pending,true);
Check(route.CheckDifference&&route.Locked==HudRoute.None,"unverified candidate must not lock");
for(int frame=0;frame<30;frame++)route.Complete(new HudProbe{Difference=true,Result=1},true);
Check(route.Locked==HudRoute.Difference,"lock only confirmed GPU candidates");
for(int frame=0;frame<30;frame++)route.Complete(new HudProbe{DrawCapture=true,Result=1},true);
Check(route.Locked==HudRoute.Draw&&route.CheckDraw&&!route.CheckDifference,"draw path skips extra super-resolution copy");
route.Complete(new HudProbe{Armed=true},true);
Check(!route.CheckDifference&&!route.CheckDraw,"direct match supersedes candidates");
Console.WriteLine("PASS HUD route lock, miss threshold, retry budget and resize reset");
var hudWindow=new HudWindow();
var hudProbe=new HudProbe{Armed=true,Scene=default,Offscreen=false};
Check(hudProbe.Reason=="超分后无目标切换","no command");
hudProbe.Target(true,true,false);
for(int i=0;i<99;i++)hudWindow.Add(hudProbe,false);
var hudText=hudWindow.Finish();
Check(hudText.Contains("0/99")&&hudText.Contains("颜色 99 / 匹配 0")&&hudText.Contains("颜色后未绑定同目标深度"),"missing depth diagnosis");
hudProbe.Target(true,true,true);
hudProbe.Result=-4;
hudWindow.Add(hudProbe,false);
Check(hudWindow.Finish().Contains("尺寸或格式不匹配"),"native rejection");
hudProbe.Result=1;
hudWindow.Add(hudProbe,true);
Check(hudWindow.Finish()=="游戏 UI 前底图 1/1"&&hudWindow.Finish()=="","no stale HUD samples");
Console.WriteLine("PASS HUD target sequence, failed copy, 0/99 and recovery");
Check(FrameBoundary.Matches([1,2],[1,2],null),"native entry");
Check(FrameBoundary.Matches([3,4],[1,2],[3,4]),"disabled entry after reload");
Check(!FrameBoundary.Matches([3,5],[1,2],[3,4]),"unknown hook must not match");
var routing=new FrameBoundary();
Check(routing.Update(1,true),"first frame");
for(int i=0;i<10000;i++){
    Check(!routing.Enter(2),"foreign thread");
    bool early=routing.Enter(1);
    Check(early==(i>=8)&&early!=routing.Update(1,true),"one wait per frame");
}
Check(routing.Enter(1)&&!routing.Enter(1)&&!routing.Update(1,true),"skipped update");
Check(routing.Update(1,true)&&!routing.Active,"missing loop");
Check(routing.Update(2,false)&&!routing.Enter(2),"opt out");
for(int i=0;i<9;i++){
    Check(!routing.Enter(2)&&routing.Update(2,true),"re-arm");
}
Check(routing.Enter(2)&&!routing.Update(2,false)&&!routing.Enter(2),"disable after early wait");
Console.WriteLine("PASS early wait pairing, missing ticks, thread changes and opt-out");
var history=new PresentHistory();
var scratch=new float[512];
var fixture=new List<float>();
var random=new Random(17);
for(int i=0;i<5000;i++){
    float ms=random.Next(1,28);
    fixture.Add(ms);
    history.Add(ms);
    if(i%37!=0)continue;
    float sum=0;
    var expected=new List<float>();
    for(int j=i;j>=0&&sum<1000&&expected.Count<512;j--){
        sum+=fixture[j];
        expected.Add(fixture[j]);
    }
    expected.Reverse();
    int n=history.Read(scratch,out float mean,out float p99);
    Check(expected.SequenceEqual(scratch.Take(n)),"sequence");
    Check(Math.Abs(mean-expected.Average())<.001,"mean");
    Check(p99==expected.Order().ElementAt((int)Math.Ceiling(n*.99)-1),"p99");
}
foreach(var invalid in new[]{0f,float.NaN,float.PositiveInfinity,-1f,1000f}){
    history.Add(11);
    history.Add(invalid);
    Check(history.Read(scratch,out _,out _)==0,"gap reset");
}
for(int i=0;i<1025;i++)history.Add(1);
Check(history.Read(scratch,out _,out _)==512,"ring capacity");
Console.WriteLine("PASS rolling history, order, mean, P99 and discontinuities");

var life=new CallbackLifetime();
static void Sample(PresentHistory h,CallbackLifetime callbacks,float[] buffer){
    for(int i=0;i<100000;i++){
        using var lease=callbacks.Enter();
        h.Add(8);
        if(i%30==0)h.Read(buffer,out _,out _);
    }
}
Sample(history,life,scratch);
long start=GC.GetAllocatedBytesForCurrentThread();
Sample(history,life,scratch);
long allocated=GC.GetAllocatedBytesForCurrentThread()-start;
Check(allocated==0,"allocations: "+allocated);
Console.WriteLine($"PASS 100000 samples including callback leases and 3334 HUD reads: {allocated} B allocated");

{
    var closed=new CallbackLifetime();
    int releases=0;
    closed.Close(()=>releases++);
    using(var late=closed.Enter())Check(!late.Entered,"late callback admitted");
    Check(releases==1,$"late callback repeated cleanup {releases} times");
}
for(int i=0;i<200;i++){
    var owner=new CallbackLifetime();
    int disposed=0;
    var leases=Enumerable.Range(0,16).Select(_=>owner.Enter()).ToArray();
    owner.Close(()=>Interlocked.Increment(ref disposed));
    using(var late=owner.Enter())Check(!late.Entered,"admitted while draining");
    Check(disposed==0,"premature cleanup");
    Parallel.ForEach(leases,lease=>lease.Dispose());
    owner.Close(()=>Interlocked.Increment(ref disposed));
    Check(disposed==1,"cleanup count");
}
Console.WriteLine("PASS concurrent callback teardown, 200 rounds");
for(int i=0;i<1000;i++){
    var owner=new CallbackLifetime();
    int active=0,disposed=0;
    void Close()=>owner.Close(()=>{
        Check(Volatile.Read(ref active)==0,"callback still active");
        Interlocked.Increment(ref disposed);
    });
    Parallel.For(0,32,j=>{
        if(j is 8 or 16){Close();return;}
        using var lease=owner.Enter();
        if(!lease.Entered)return;
        Interlocked.Increment(ref active);
        Check(Volatile.Read(ref disposed)==0,"admitted after disposal");
        Interlocked.Decrement(ref active);
    });
    Check(disposed==1,"racing cleanup count");
}
Console.WriteLine("PASS late entry and concurrent close, 1000 rounds");

{
    var messages=new List<string>();
    var cleanup=new Teardown(messages.Add);
    int good=0;
    cleanup.Run(()=>throw new InvalidOperationException("disable failed"));
    cleanup.Release(new TestResource(()=>throw new InvalidOperationException("dispose failed")));
    cleanup.Release(null);
    cleanup.Release(new TestResource(()=>good++));
    Check(good==1&&messages.Count==2,"one fault stopped teardown");
    new Teardown(_=>throw new IOException()).Release(new TestResource(()=>throw new IOException()));
    Console.WriteLine("PASS independent cleanup after failure, including failed logger");
}

var directory=Directory.CreateTempSubdirectory("sodium-tests-");
try{
    using(var file=new FileLog(directory.FullName)){
        Parallel.For(0,1000,i=>file.Enqueue($"record-{i}"));
        file.Warn("tail");
    }
    string[] lines=File.ReadAllLines(Path.Combine(directory.FullName,"startup.log"));
    Check(lines.Length==1001&&lines[^1].EndsWith("tail"),"shutdown drain");
    Check(lines.Take(1000).Select(l=>l.Split("record-")[1]).Distinct().Count()==1000,"lost records");
    using(var failed=new FileLog(Path.Combine(directory.FullName,"startup.log"))){
        failed.Info("cannot write to a file as directory");
        failed.Dispose();
        Check(failed.Failure!=null,"log failure was hidden");
    }
    Console.WriteLine("PASS multi-producer logs, shutdown drain and inaccessible path");

    string root=Path.Combine(directory.FullName,"pluginConfigs","SodiumXIV");
    Directory.CreateDirectory(root);
    File.WriteAllText(Path.Combine(directory.FullName,"dalamud.log"),
        "2026-12-16 23:58:06.520 +08:00 [INF] [Chat] [LocalPlugin] SodiumXIV PRIVATE_CHAT\n"+
        "2026-12-16 23:58:07.520 +08:00 [INF] [LocalPlugin] 正在卸载 SodiumXIV\n"+
        "2026-12-16 23:58:08.520 +08:00 [WRN] [GameInteropProvider] SodiumXIV is leaking 2 hooks!\n"+
        "2026-12-16 23:58:09.520 +08:00 [ERR] [Other] PRIVATE_OTHER\n");
    File.WriteAllText(Path.Combine(root,"other.ini"),"PRIVATE_CONFIG");
    File.WriteAllText(Path.Combine(root,"startup.log.old"),"previous session token=PRIVATE_OLD");
    File.WriteAllText(Path.Combine(root,"startup.log"),"STALE\n"+new string('a',1100000)+
        "\nDLSS selected\nC:\\Users\\PRIVATE_HOME\\game\\log.txt\ntoken=PRIVATE_KEY\nprivate@example.com\n");
    using var open=File.Open(Path.Combine(root,"startup.log"),FileMode.Open,FileAccess.ReadWrite,FileShare.ReadWrite);
    Check(ModuleInventory.Identify("dxgi.dll","游戏目录","ReShade64.dll")=="ReShade"&&
        ModuleInventory.Identify("DXGI.dll","Windows","")=="系统组件"&&
        ModuleInventory.Identify("dxgi.dll","游戏目录","")=="可能的代理"&&
        ModuleInventory.Identify("graphics-hook64.dll","其他","")=="叠加层/录制候选"&&
        ModuleInventory.Identify("NvCamera.dll","其他","NVIDIA App")=="NVIDIA 摄影/滤镜候选"&&
        ModuleInventory.Identify("nvspcap64.dll","Windows","NVIDIA App")=="NVIDIA 叠加层/录制候选"&&
        ModuleInventory.Identify("nvapi64.dll","Windows","")=="图形运行库/驱动","module classification");
    var bridge=Directory.CreateDirectory(Path.Combine(root,"FSR")).FullName;
    string manifest=Path.Combine(bridge,"bridge.sha256");
    File.WriteAllText(manifest,"../other");
    Check(ModuleInventory.CheckBridge(bridge,[])=="清单无效","invalid bridge pointer");
    byte[] content=[1,2,3];
    var digest=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content));
    string dll=Path.Combine(bridge,digest+".dll");
    File.WriteAllText(manifest,digest);
    Check(ModuleInventory.CheckBridge(bridge,[])=="目标缺失","missing bridge");
    File.WriteAllBytes(dll,content);
    Check(ModuleInventory.CheckBridge(bridge,[dll]).Contains("SHA256 匹配 · 目标路径已加载 True"),"valid bridge");
    File.WriteAllText(dll,"PRIVATE_BINARY");
    var archive=DiagnosticArchive.Create(root,@"路径 \\server\PRIVATE_SHARE\file","Mode=Dlaa","ExamplePlugin",[8.25f,9.5f],"age_ms,gpu_percent\n30,97",default);
    using(var zip=ZipFile.OpenRead(archive)){
        string Read(string key){
            using var reader=new StreamReader(zip.GetEntry(key)!.Open());
            return reader.ReadToEnd();
        }
        var text=string.Join("\n",zip.Entries.Select(e=>Read(e.FullName)));
        Check(zip.Entries.Count==9&&Read("startup.previous.log").Contains("previous session")&&Read("plugins.txt")=="ExamplePlugin"&&!text.Contains("PRIVATE_")&&!text.Contains("STALE")&&!text.Contains("private@example"),"report privacy");
        Check(Read("report.txt").Contains("SHA256 不匹配")&&Read("modules.txt").Contains("原始文件名")&&
            Read("timeline.csv").Contains("30,97"),"module or timeline data missing");
        Check(text.Contains("DLSS selected")&&text.Contains("正在卸载")&&text.Contains("leaking 2 hooks"),"missing log events");
        Check(Read("frames.csv").Contains("2,9.5000"),"report frame timing");
    }
    try{
        DiagnosticArchive.Create(root,"","","",[],"",new CancellationToken(true));
        throw new Exception("cancelled report exported");
    }catch(OperationCanceledException){}
    Check(Directory.GetFiles(Path.GetDirectoryName(archive)!).Length==1,"unfinished diagnostic file");
    var gameDir=directory.CreateSubdirectory("game-logs").FullName;
    string GameFile(string name)=>Path.Combine(gameDir,name);
    File.WriteAllText(GameFile("ReShade.ini"),"[GENERAL]\nPresetPath=PRIVATE_PRESET\n[ADDON]\nAddonPath=..\\PRIVATE_DIR\n"+
        "DisabledAddons=Lightwarden@Lightwarden.addon64,Generic Depth,SodiumXIV Light Controls@SodiumLightControl.addon64\n"+
        "Other=PRIVATE_VALUE\n[USER]\nDisabledAddons=PRIVATE_OTHER\n");
    File.WriteAllText(GameFile("ReShade.log"),"Loading add-on from 'D:\\PRIVATE_PATH\\Lightwarden.addon64' failed 126\n"+
        new string('x',300000)+"PRIVATE_MIDDLE"+new string('y',300000)+"\nEnd of log\npassword=PRIVATE_PASSWORD\n");
    File.WriteAllText(GameFile("SodiumLight.ini"),"[ADDON]\nDisabledAddons=KeepUI\n");
    File.WriteAllText(GameFile("SodiumLight.log"),"SodiumLight: DX11 effects active\nprivate@example.com");
    File.WriteAllText(GameFile("SodiumLightPreset.ini"),"PRIVATE_LOOK");
    string ExportLight()=>DiagnosticArchive.Create(root,"","","",[],"",default,gameDir);
    using(var zip=ZipFile.OpenRead(ExportLight())){
        string Read(string name){using var r=new StreamReader(zip.GetEntry(name)!.Open());return r.ReadToEnd();}
        string cfg=Read("ReShade.addons.ini"),log=Read("ReShade.log"),summary=Read("report.txt");
        Check(cfg.Contains("Lightwarden@Lightwarden.addon64")&&cfg.Contains("Controls@SodiumLightControl.addon64")&&
            Read("SodiumLight.addons.ini").Contains("KeepUI")&&Read("SodiumLight.log").Contains("effects active"),"add-on names or logs lost");
        Check(log.Contains("Lightwarden.addon64' failed 126")&&log.Contains("End of log")&&summary.Contains("首尾")&&
            summary.Contains("Lightwarden.addon64 · 游戏目录")&&summary.Contains("SodiumLightControl.addon64 · 游戏目录"),"incomplete LW diagnostics");
        var all=string.Join("\n",zip.Entries.Select(e=>Read(e.FullName)));
        Check(!all.Contains("PRIVATE_")&&!all.Contains("private@example"),"host diagnostic privacy");
    }
    File.Delete(GameFile("ReShade.log"));
    using(var locked=File.Open(GameFile("SodiumLight.log"),FileMode.Open,FileAccess.ReadWrite,FileShare.None))
    using(var zip=ZipFile.OpenRead(ExportLight())){
        using var r=new StreamReader(zip.GetEntry("report.txt")!.Open());
        string summary=r.ReadToEnd();
        Check(summary.Contains("ReShade.log · 未找到")&&summary.Contains("SodiumLight.log · 无法读取")&&
            zip.GetEntry("ReShade.log")==null&&zip.GetEntry("ReShade.addons.ini")!=null,"missing/locked host diagnostics");
    }
    Console.WriteLine("PASS host logs, split windows, redacted add-on keys, missing and locked files");
    Console.WriteLine("PASS ZIP contents, locked log tail, host filtering, redaction and cancellation");
}finally{directory.Delete(true);}
await Fsr4Tests.Run();

namespace FramePerfect
{
    internal sealed class TestResource(Action dispose): IDisposable
    {
        public void Dispose()=>dispose();
    }

    internal static class Plugin
    {
        internal static StubLog? PluginLog=>null;
    }
    internal sealed class StubLog
    {
        internal void Warning(string message){}
        internal void Error(string message){}
    }
}
