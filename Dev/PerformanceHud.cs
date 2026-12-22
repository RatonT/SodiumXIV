using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ManagedFontAtlas;

namespace FramePerfect;

public sealed partial class Plugin
{
    private readonly GpuLoad gpuLoad=new();
    private IFontHandle? outputRateFont;
    private void InitOutputRateFont(){
        // Rasterize just the output counter at its target size. Scaling the
        // whole ImGui window stretches the normal glyphs and blurs the label.
        outputRateFont=pi.UiBuilder.FontAtlas?.NewDelegateFontHandle(static build=>build.OnPreBuild(static tk=>
            tk.AddDalamudDefaultFont(MathF.Round(Dalamud.Interface.UiBuilder.DefaultFontSizePx*1.2f),
                [32,32,48,57,'F','F','P','P','S','S','实','实','际','际',0])));
    }
    private void DrawOutputRate(FrameGeneration output,float em){
        if(output.WaitingForXeScene){ImGui.TextColored(Warn,FrameGeneration.XeSceneWaitLabel);return;}
        if(output.ComboHud.Length==0){ImGui.TextColored(Mint,"联合输出采样中");return;}
        float y=ImGui.GetCursorPosY(),height;
        using(outputRateFont?.Push()){
            height=ImGui.GetTextLineHeight();
            ImGui.TextColored(Mint,output.ActualRate);
        }
        ImGui.SameLine();
        ImGui.SetCursorPosY(MathF.Round(y+MathF.Max(0,height-em)*.5f));
        ImGui.TextColored(Mint,"·");
        ImGui.SameLine();
        ImGui.TextColored(Mint,output.Rate);
    }
    private string gpuText="GPU --",gpuHint="";
    private readonly float[] graph=new float[512];
    private readonly Vector2[] graphPoints=new Vector2[512];
    private int graphCount;
    private long nextHud, nextScale;
    private bool resetHud, hudLogged;
    private string hudFps="-- FPS", hudTiming="采样中", hudScale="", hudReflex="";
    private string nativeRate="原生 -- FPS", extraRate="";
    private float graphMax=16.67f;
    private static readonly Vector4 Mint=new(.39f,.93f,.76f,1);
    private static readonly Vector4 Subtle=new(.72f,.8f,.9f,1);
    private void SetHud(bool value)
    {
        quality.ShowPerformance=value;
        quality.Save();
        nextHud=0;
    }
    private void HudSettings()
    {
        var dtr=quality.ShowDtr;
        if(Switch("服务器信息栏",ref dtr))SetDtr(dtr);
        var show=quality.ShowPerformance;
        if(Switch("性能浮窗",ref show)) SetHud(show);
        if(!show) return;
        ImGui.SameLine();
        var compact=quality.CompactPerformance;
        if(Switch("精简",ref compact)){quality.CompactPerformance=compact;quality.Save();}
        ImGui.SameLine();
        if(ImGui.Button("重置位置"))resetHud=true;
        if(ImGui.IsItemHovered())ImGui.SetTooltip("打开设置时可拖动浮窗");
    }
    private void UpdateHud()
    {
        var now=Environment.TickCount64;
        if(now<nextHud)return;
        nextHud=now+250;
        UpdateScaleAndLatency();
        var load=gpuLoad.Read(fg is {AdapterReady:true}?fg.AdapterLuid:0);
        gpuText=load==null?"GPU --":$"GPU {load.Percent}%{(load.Board?"":" · 进程")}";
        gpuHint=fg is {GpuCap:>0,Combined:true,Paused:false}?$"GPU 保护 · 原帧上限 {fg.GpuCap:F1} FPS":load is {High:true,Percent:>=96}&&fg is {InWorld:true,Paused:false,GenerationBehind:true}
            &&(fg.Combined||fg.Enabled)&&FrameGeneration.GameForeground()
            ?"GPU 满载，建议降比例或关补帧":"";
        float avg=0,p99=0;
        graphCount=pacing?.History.Read(graph,out avg,out p99)??0;
        if(graphCount<2)
        {
            hudFps="-- FPS";
            hudTiming=pacing?.HookOk==true?"采样中":"无呈现数据";
        }
        else
        {
            hudFps=$"{1000/avg:F0} FPS";
            hudTiming=$"{avg:F2} ms   P99 {p99:F1} ms";
            graphMax=Math.Max(8.33f,MathF.Ceiling(p99/4)*4);
            if(!hudLogged && graphCount>8 && graphCount*avg>=990)
            {
                Write($"性能浮窗 · {hudFps} · {hudTiming} · {graphCount} 帧");
                hudLogged=true;
            }
        }
        nativeRate="原生 "+hudFps;
        extraRate=fg is {Enabled:true} && fg.Rate.Length>0?"额外提交  "+fg.Rate:"";
    }

    // The quality page needs these labels without starting GPU telemetry
    // or collecting and sorting the frame history for a hidden HUD.
    private void UpdateScaleAndLatency()
    {
        var now=Environment.TickCount64;
        if(now<nextScale)return;
        nextScale=now+250;
        var s=dlss?.Status;
        hudScale=s is {EvalsPerSecond:>0,OutputH:>0,RenderH:>0}
            ? $"DLSS  {s.RenderW}×{s.RenderH}  {100.0*s.RenderH/s.OutputH:F0}%"
            : "DLSS  --";
        if(fg is {DlssPending:true}&&(nrRouted||!quality.ForceXeSS))hudScale="DLSS 等待输入";
        else if(fg is {UseXe:true} or {NeedsXeAttention:true})hudScale=fg.XeActive?(fg.Fsr4DlssActive?$"{fg.ActiveUpscalerName} · Jitter":fg.ActiveUpscalerName):fg.SpatialGameInput?"游戏 FSR":$"{fg.ActiveUpscalerName} 未接管";
        hudReflex=fg!=null&&(fg.WantsXeLL||fg.WantsStreamline||fg.Radeon&&quality.AntiLag2)?fg.LatencyLabel:
            fg?.Rtx!=true?"插件低延迟关":quality.Reflex==ReflexMode.Off?"Reflex 关":
            pacing?.LastSleepStatus is {Result:0,LowLatency:true}
                ? (quality.Reflex==ReflexMode.Boost?"Reflex +":"Reflex 开") : "Reflex --";
    }
    private void DrawHud()
    {
        if(!quality.ShowPerformance)return;
        UpdateHud();
        var em=ImGui.GetTextLineHeight();
        var origin=ImGui.GetMainViewport().WorkPos + new Vector2(em);
        ImGui.SetNextWindowPos(origin,resetHud?ImGuiCond.Always:ImGuiCond.FirstUseEver);
        resetHud=false;
        ImGui.SetNextWindowBgAlpha(.82f);
        var flags=ImGuiWindowFlags.NoDecoration|ImGuiWindowFlags.AlwaysAutoResize|
            ImGuiWindowFlags.NoFocusOnAppearing|ImGuiWindowFlags.NoNav|ImGuiWindowFlags.NoDocking;
        if(!visible) flags|=ImGuiWindowFlags.NoInputs|ImGuiWindowFlags.NoMove;
        ImGui.PushStyleColor(ImGuiCol.WindowBg,new Vector4(.035f,.06f,.095f,1));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding,em*.38f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding,new Vector2(.7f*em,.48f*em));
        try
        {
            var draw=ImGui.Begin("帧率###SodiumXIV.Performance",flags);
            try
            {
                if(!draw)return;
                var combo=fg?.Combined==true;
                ImGui.TextColored(Mint,combo?nativeRate:hudFps);
                if(combo)ImGui.SameLine();else ImGui.SameLine(em*5);
                ImGui.TextUnformatted(hudTiming);
                ImGui.SameLine();
                ImGui.TextColored(gpuHint.Length>0?Warn:Subtle,gpuText);
                if(gpuHint.Length>0)ImGui.TextColored(Warn,gpuHint);
                if(fg?.Paused==true)ImGui.TextColored(Subtle,fg.Recovering?"正在恢复补帧":"后台暂停");
                else if(fg?.WaitingForWorld==true)ImGui.TextColored(Subtle,"进入游戏后补帧");
                else if(combo)DrawOutputRate(fg!,em);
                else if(fg is {Enabled:true} && extraRate.Length>0)ImGui.TextColored(Mint,extraRate);
                if(quality.CompactPerformance)return;
                var size=new Vector2(em*16.2f,em*1.55f);
                var a=ImGui.GetCursorScreenPos();
                var b=a+size;
                var list=ImGui.GetWindowDrawList();
                var ink=ImGui.GetColorU32(Mint);
                list.AddRectFilled(a,b,ImGui.GetColorU32(new Vector4(.16f,.25f,.34f,.55f)),3);
                var amber=ImGui.GetColorU32(new Vector4(1,.66f,.23f,1));
                HudGraph.Draw(list,graph.AsSpan(0,graphCount),graphPoints,graphMax,a,size,ink,amber);
                ImGui.Dummy(size);
                ImGui.TextColored(Subtle,hudScale);
                ImGui.SameLine(em*11);
                ImGui.TextColored(Subtle,hudReflex);
            }
            finally { ImGui.End(); }
        }
        finally { ImGui.PopStyleVar(2);ImGui.PopStyleColor(); }
    }
}
