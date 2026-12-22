using Dalamud.Bindings.ImGui;

namespace FramePerfect;

public sealed partial class Plugin
{
    private int selectedPreset=1;
    private string newPresetName="",presetMessage="";
    private bool presetWarning;
    private string? confirmPreset;
    private (GraphicsPreset Desired,GraphicsPreset Previous)? pendingPreset;
    private bool QualityEdited=>xeDraft!=SavedXe||mvScale!=(int)quality.MvScale||earlyWait!=quality.EarlyFrameWait||
        antiLag2!=quality.AntiLag2||quality.Mode!=Modes[mode]||quality.Preset!=Presets[preset]||quality.LockResolution!=fixedScale||
        quality.ForceXeSS!=(superResolution==1)||quality.UseFsr4!=(radeonSr==1)||quality.Fsr4DlssChannel!=fsr4DlssDraft||quality.Reflex!=(ReflexMode)reflexMode||
        Math.Abs(quality.Sharpness*100-sharp)>.01f||Math.Abs(quality.CustomScalePercent-scale)>.01f;

    private PresetDevice DeviceForPreset(FrameGeneration gen)=>new(gen.AdapterName,gen.Rtx,quality.PreferFlip,
        OutputSettings.CachedRefreshTarget(),gen.DisplayWidth,gen.DisplayHeight,gen.DedicatedMiB);

    private GraphicsPreset CurrentPreset(FrameGeneration gen)=>GraphicsPreset.Capture("切换前",quality,gen.SettingsMode(quality));
    private GraphicsPreset SelectedPreset(FrameGeneration gen,PresetDevice device)=>
        selectedPreset<GraphicsPreset.Names.Length?CurrentPreset(gen).BuiltIn(selectedPreset,device):
            quality.GraphicsPresets[selectedPreset-GraphicsPreset.Names.Length].ForDevice(device.Rtx,device.Flip,device.Hz);

    private void PresetStatus(string message,bool warning=false){
        presetMessage=message;
        presetWarning=warning;
    }

    private void RequestOutput(FrameGeneration gen,OutputSettings settings,
        (GraphicsPreset Desired,GraphicsPreset Previous)? change=null){
        PresetStatus(pendingPreset!=null?"已取消上一次预设切换。":"");
        pendingPreset=change;
        outputDraft=null;
        gen.StageOutput(settings,quality);
    }

    private void FinishSettings(FrameGeneration gen){
        if(gen.FinishOutput(quality) is not bool success)return;
        var change=pendingPreset;
        pendingPreset=null;
        if(!success){
            if(change!=null){
                string reason=gen.DlssError.Length!=0?gen.DlssError:gen.ComboStatus;
                PresetStatus("输出切换失败，已保留原设置。"+reason,true);
                visible=true;page=PresetPage;
            }
            return;
        }
        if(change is not {} applied){quality.Save();return;}
        var p=applied.Desired;
        quality.PreviousPreset=applied.Previous;
        if(p.AutomaticGeneration is bool enabled&&quality.PreferFlip){
            quality.UseAutomaticOutput=true;
            quality.PreferGeneration=enabled;
        }
        LoadQualityDraft(p);
        // Use the normal framework apply for DLSS history, XeSS handoff and
        // a single save of both halves of the profile.
        applyNrDlss=false;
        applyQuality=true;
        ApplyEffects(p);
    }

    private void LoadQualityDraft(GraphicsPreset p){
        mode=Array.IndexOf(Modes,p.Mode);
        preset=Array.IndexOf(Presets,p.Model);
        fixedScale=p.Locked;
        scale=p.Percent;
        sharp=p.Sharpness*100;
        mvScale=(int)p.Motion;
        xeDraft=p.Spatial;
        superResolution=p.ForceXeSS?1:0;
        radeonSr=quality.UseFsr4?1:0;
        fsr4DlssDraft=quality.Fsr4DlssChannel;
        earlyWait=p.EarlyWait;
        antiLag2=p.AntiLag;
        reflexMode=(int)p.Reflex;
    }

    private string PresetBlock(FrameGeneration gen,GraphicsPreset p,out bool library,bool resolutionOnly=false){
        library=false;
        if(!gen.AdapterReady)return "正在识别显卡…";
        if((gen.DisplayWidth==0||gen.DisplayHeight==0)&&GraphicsPreset.Names.Contains(p.Name))
            return "正在读取游戏输出分辨率…";
        if(gen.Changing||gen.PendingSettings!=null)return "正在等待输出切换完成。";
        if(trial.Owned||!resolutionOnly&&gen.ExclusiveOutput&&p.Output.Flip)return "请先退出独占全屏。";
        if(applyQuality||QualityEdited||outputDraft!=null)return "超分或补帧页有未应用的改动，请先应用或撤销。";
        if(gen.Rtx&&dlss?.HooksOk!=true)return "当前客户端无法调整 DLSS 参数。";
        if(!resolutionOnly&&EffectBlock(p.Nr!=null,p.Light!=null) is {Length:>0} block)return block;
        bool usesNr=resolutionOnly?nrRouted:p.Nr?.Enabled??nrRouted;
        if(usesNr&&p.Nr==null&&p.ForceXeSS&&!quality.ForceXeSS)return "NR 正在接管 DLSS，请先停用 NR。";
        if(!resolutionOnly&&gen.BudgetBlocked&&p.Output.Generation)return "显存保护中，暂不能开启补帧。";
        library=true;
        if(FrameGeneration.ChooseXe(p.ForceXeSS,gen.Rtx)&&!usesNr){
            if(!gen.Rtx&&gen.Radeon&&quality.UseFsr4){
                if(!gen.Runtimes.FsrSr.Installed)return "需要 FSR 4 超分运行库。";
            }else if(!gen.Runtimes.XeSr.Installed)return "需要 XeSS 超分运行库。";
        }
        if(resolutionOnly){library=false;return "";}
        var target=p.Output.Mode;
        if(!gen.KeepsFlip(target)&&gen.Runtimes.Missing(target) is {} missing)return "需要 "+missing.Description;
        if(OutputSettings.IsStreamline(target)){
            var installer=gen.Installer(p.Output.Cuda);
            if(!installer.Ready(p.Output.Cuda))return installer.Busy?"正在校验补帧运行库…":
                p.Output.Cuda?"需要 CUDA XeFG 运行库。":"需要 DLSSG 运行库。";
        }
        library=false;
        return "";
    }

    private bool PresetMatches(FrameGeneration gen,GraphicsPreset p,GraphicsPreset? current=null)=>
        gen.ActiveMode==p.Output.Mode && (current??CurrentPreset(gen))==(p with{Name="切换前",AutomaticGeneration=null})&&
        (p.AutomaticGeneration!=null)==quality.UseAutomaticOutput;

    private void StartPreset(FrameGeneration gen,GraphicsPreset p){
        if(p.RestoreResolutionOnly){ApplyResolutionOnly(gen,p);return;}
        if(gen.PendingSettings==null&&PresetMatches(gen,p)){PresetStatus("已在使用 · "+p.Name);return;}
        string reason=PresetBlock(gen,p,out _);
        if(reason!=""){PresetStatus(reason,true);visible=true;page=PresetPage;return;}
        GraphicsPreset before;
        try{
            // Read live effects only on a user action, never serialize the panel every frame.
            before=CaptureEffects(CurrentPreset(gen),p.Nr!=null,p.Light!=null);
            if(PresetMatches(gen,p,before)){PresetStatus("已在使用 · "+p.Name);return;}
            if(p.Nr is {} nr)ParseNrProfile(nr);
            if(p.Light is {} light)LoadLightProfile(light,false);
        }catch(Exception e){
            PresetStatus("无法切换预设 · "+e.Message,true);visible=true;page=PresetPage;
            return;
        }
        RequestOutput(gen,p.Output,(p,before with{
            AutomaticGeneration=quality.UseAutomaticOutput?quality.PreferGeneration:null
        }));
        PresetStatus("");
        confirmPreset=null;
    }

    // A missing FG runtime should not prevent applying (or undoing) just SR.
    // Never request a mode switch or change the automatic startup policy here.
    private void ApplyResolutionOnly(FrameGeneration gen,GraphicsPreset p){
        string reason=PresetBlock(gen,p,out _,true);
        if(reason!=""){PresetStatus(reason,true);return;}
        var before=CurrentPreset(gen);
        var next=before with{
            Mode=p.Mode,Model=p.Model,Locked=p.Locked,Percent=p.Percent,ForceXeSS=p.ForceXeSS,
            XeMode=p.XeMode,XeLocked=p.XeLocked,XePercent=p.XePercent
        };
        if(next==before){PresetStatus("已在使用这组超分设置。");return;}
        quality.PreviousPreset=before with{RestoreResolutionOnly=true};
        LoadQualityDraft(next);
        applyNrDlss=false;
        applyQuality=true;
        PresetStatus(p.RestoreResolutionOnly?"已恢复切换前的超分设置。":"已应用超分，补帧和限帧保持不变。");
    }

    private void PresetCommand(string name){
        if(name!=""&&fg is {} gen){
            int index=Array.FindIndex(GraphicsPreset.Names,n=>n.Equals(name,StringComparison.OrdinalIgnoreCase));
            if(index<0){
                int custom=quality.GraphicsPresets.FindIndex(p=>p.Name.Equals(name,StringComparison.OrdinalIgnoreCase));
                if(custom>=0)index=GraphicsPreset.Names.Length+custom;
            }
            if(index>=0){
                selectedPreset=index;
                var profile=SelectedPreset(gen,DeviceForPreset(gen));
                SelectEffects(profile);
                StartPreset(gen,profile);
                return;
            }
            PresetStatus("找不到这个预设。",true);
        }
        visible=true;page=PresetPage;
    }

    private static string PresetResolution(GraphicsPreset p,bool rtx,bool fsr4=false,bool fsr4Dlss=false,string? fsrVersion=null){
        if(!rtx||p.ForceXeSS){
            bool aa=!rtx?p.XeMode==1:p.Mode==DlssMode.Dlaa;
            return Fsr4Route.PresetEngineLabel(rtx,p.ForceXeSS,fsr4,fsr4Dlss,aa,fsrVersion);
        }
        string engine=p.Mode==DlssMode.Dlaa?"DLAA":"DLSS";
        return engine+" · "+(p.Model switch{
            PresetOverride.Game=>"跟随游戏模型",PresetOverride.NvidiaDefault=>"NVIDIA 推荐模型",_=>"Preset "+p.Model
        });
    }

    private static string PresetSize(GraphicsPreset p,PresetDevice device){
        float ratio=p.RenderRatio(device.Rtx);
        if(ratio==0)return "跟随游戏";
        if(!(device.Rtx?p.Locked:p.XeLocked))return $"动态 · 目标 {ratio*100:0.#}%";
        if(!device.HasSize)return $"{ratio*100:0.#}%";
        return $"{ratio*100:0.#}% · 约 {device.Width*ratio:0} × {device.Height*ratio:0}";
    }

    private static string PresetGeneration(OutputSettings o,bool recommended){
        string engine=o.Streamline?o.Cuda?"CUDA XeFG":"DLSSG":o.Intel?"XeFG":"FSR FG";
        if(!o.Generation)return recommended?"关闭 · 预选 "+engine:o.Flip?"关闭 · 保留 Flip":"关闭 · 游戏原生输出";
        if(!o.Flip)engine="FSR FG 兼容模式";
        int factor=!o.Flip?2:o.Streamline?o.Multiplier:o.Intel?o.XeMultiplier:2;
        string cadence=o.Cadence switch{FrameCadence.LowLatency=>"低延迟",FrameCadence.Smooth=>"流畅优先",_=>"均衡"};
        return $"{engine} {(factor==0?"自适应":$"×{factor}")} · {cadence}";
    }

    private static string PresetCap(OutputSettings o){
        string cap=o.Generation&&o.Adaptive?$"目标 {o.Target} FPS":
            o.Generation&&o.FollowRefresh?$"跟随刷新率 {o.Target} Hz":"";
        if(o.Limit)cap+=(cap.Length==0?"":" · ")+$"原帧 ≤ {o.Original} FPS";
        if(o.LimitBackground)cap+=(cap.Length==0?"":" · ")+$"后台 ≤ {o.BackgroundLimit} FPS";
        return cap.Length==0?"不限制原帧":cap;
    }

    private void DrawPresets(FrameGeneration gen){
        var device=DeviceForPreset(gen);
        var personal=quality.GraphicsPresets;
        int count=GraphicsPreset.Names.Length;
        if(selectedPreset>=count+personal.Count)selectedPreset=1;
        Section("本机推荐");
        if(!gen.AdapterReady){ImGui.TextUnformatted("正在识别显卡…");return;}
        ImGui.TextWrapped(device.Adapter);
        string memory=device.DedicatedMiB>0?$" · {device.DedicatedMiB/1024f:0.#} GiB 显存":"";
        ImGui.TextColored(Subtle,device.HasSize?$"{device.Width} × {device.Height} · {device.Hz} Hz{memory}":"正在读取游戏输出分辨率…");
        ImGui.Spacing();
        if(Segments("builtIn",GraphicsPreset.Names,ref selectedPreset)){confirmPreset=null;PresetStatus("");}
        if(personal.Count!=0){
            ImGui.SetNextItemWidth(-1);
            if(ImGui.BeginCombo("##personal",selectedPreset>=count?personal[selectedPreset-count].Name:"选择个人预设…")){
                try{
                    for(int i=0;i<personal.Count;i++)
                        if(ImGui.Selectable(personal[i].Name,selectedPreset==count+i)){
                            selectedPreset=count+i;
                            SelectEffects(personal[i]);
                            confirmPreset=null;PresetStatus("");
                        }
                }finally{ImGui.EndCombo();}
            }
        }
        bool builtIn=selectedPreset<count;
        if(builtIn&&!device.HasSize)return;
        var p=SelectedPreset(gen,device);
        var o=p.Output;
        bool matches=PresetMatches(gen,p);
        ImGui.Spacing();
        ImGui.TextColored(matches?Mint:Subtle,$"{(matches?"使用中":"预览")} · {p.Name}");
        Row("超分模型");ImGui.TextColored(Mint,PresetResolution((p.Nr?.Enabled??nrRouted)?p with{ForceXeSS=false}:p,gen.Rtx,gen.Radeon&&quality.UseFsr4,quality.Fsr4DlssChannel,gen.FsrProviderVersion));
        Row("渲染比例");ImGui.TextUnformatted(PresetSize(p,device));
        Row("补帧");ImGui.TextUnformatted(PresetGeneration(o,builtIn&&device.Gpu!=PresetGpu.OtherRtx));
        Row("帧率");ImGui.TextUnformatted(PresetCap(o));
        if(p.Nr is {} nr){Row("DLSS NR");ImGui.TextUnformatted(nr.Enabled?"开启":"关闭");}
        if(p.Light is {} light){Row("Lightwarden");ImGui.TextUnformatted(light.Enabled?"开启":"关闭");}
        if(o.Generation&&o.FollowRefresh){
            int factor=o.Streamline?o.Multiplier:o.Intel&&gen.Radeon?o.XeMultiplier:2;
            Row("预计原帧上限");
            ImGui.TextColored(Subtle,factor==0?$"{o.Target/4f:0.#}～{o.Target/2f:0.#} FPS":$"{o.Target/(float)factor:0.#} FPS");
        }
        Row("低延迟");ImGui.TextUnformatted(gen.Rtx?
            o.Generation&&o.Streamline?"Reflex · 补帧接管":p.Reflex switch{ReflexMode.Boost=>"Reflex Boost",ReflexMode.On=>"Reflex 开启",_=>"Reflex 关闭"}:
            o.Generation&&o.Intel?"XeLL":gen.Radeon&&(p.AntiLag||o.Generation&&o.Flip)?"Anti-Lag 2":p.EarlyWait?"输入前等待":"跟随游戏");
        if(builtIn){
            if(device.Gpu==PresetGpu.OtherRtx)ImGui.TextWrapped("当前显卡不支持 CUDA XeFG");
            else if(!o.Flip)ImGui.TextWrapped("需开启常驻 Flip 才能使用推荐补帧");
            if(gen.Rtx&&changed)ImGui.TextWrapped("DLSS 已更换，需重启游戏");
            else if(gen.Rtx&&DllUpdater.NeedsUpgrade(original,DllUpdater.Compatible))
                ImGui.TextWrapped("游戏 DLSS 较旧，建议在运行库页更新");
        }
        if(o.Generation&&o.Cuda)ImGui.TextWrapped(ThirdPartyWarning);
        ImGui.Spacing();
        string block=PresetBlock(gen,p,out bool library);
        ImGui.BeginDisabled(block!=""||matches);
        if(Primary("应用预设"))StartPreset(gen,p);
        ImGui.EndDisabled();
        if(builtIn){
            ImGui.SameLine();
            ImGui.BeginDisabled(matches||PresetBlock(gen,p,out _,true)!="");
            if(ImGui.Button("仅应用超分"))ApplyResolutionOnly(gen,p);
            ImGui.EndDisabled();
            if(ImGui.IsItemHovered())ImGui.SetTooltip("只改超分，不动补帧和限帧");
        }
        if(quality.PreviousPreset is {} previous){
            ImGui.SameLine();
            ImGui.BeginDisabled(gen.PendingSettings!=null);
            if(ImGui.Button(previous.RestoreResolutionOnly?"恢复超分":"恢复切换前设置"))
                StartPreset(gen,previous.ForDevice(device.Rtx,device.Flip,device.Hz));
            ImGui.EndDisabled();
        }
        if(pendingPreset is {} change){
            ImGui.TextWrapped($"正在应用 · {change.Desired.Name} · {(gen.WaitingForWorld?"等待角色进入游戏":gen.Paused?"等待切回游戏":"等待输出确认")}");
            if(ImGui.SmallButton("取消切换")){
                gen.CancelSettings(quality);
                pendingPreset=null;
                PresetStatus("预设切换已取消。");
            }
        }else if(block!=""){
            ImGui.TextWrapped(block);
            if(library&&ImGui.SmallButton("管理运行库")){page=2;Refresh();}
        }
        if(presetMessage!="")ImGui.TextColored(presetWarning?Warn:Mint,presetMessage);

        Section("个人预设");

        ImGui.BeginDisabled(gen.PendingSettings!=null||gen.Changing);
        try{
            if(Switch("保存 NR",ref includeNr))confirmPreset=null;
            ImGui.SameLine();
            if(Switch("保存 Lightwarden",ref includeLight))confirmPreset=null;
            if(includeNr||includeLight){
                var reason=EffectBlock(includeNr,includeLight);
                if(reason!="")ImGui.TextColored(Warn,reason);
            }
            ImGui.SetNextItemWidth(Math.Max(Em*5,Space-Em*8));
            if(ImGui.InputTextWithHint("##presetName","名称（最多 24 字）",ref newPresetName,100))confirmPreset=null;
            ImGui.SameLine();
            if(ImGui.Button("保存当前")){
                string name=newPresetName.Trim();
                if(!GraphicsPreset.ValidName(name))PresetStatus("名称无效（1～24 字）",true);
                else if(personal.Any(x=>x.Name.Equals(name,StringComparison.OrdinalIgnoreCase)))
                    PresetStatus("名称已存在",true);
                else SavePersonalPreset(gen,name);
            }
            if(selectedPreset>=count){
                int i=selectedPreset-count;
                var name=personal[i].Name;
                if(confirmPreset==null){
                    if(ImGui.SmallButton("用当前设置覆盖"))confirmPreset="覆盖";
                    ImGui.SameLine();
                    if(ImGui.SmallButton("删除预设"))confirmPreset="删除";
                }else{
                    ImGui.TextWrapped($"确认{confirmPreset}「{name}」？");
                    if(ImGui.SmallButton("确认")){
                        if(confirmPreset=="删除"){
                            personal.RemoveAt(i);selectedPreset=1;
                            PresetStatus("已删除 · "+name);
                            confirmPreset=null;quality.Save();
                        }else SavePersonalPreset(gen,name,i);
                    }
                    ImGui.SameLine();
                    if(ImGui.SmallButton("取消"))confirmPreset=null;
                }
            }
        }finally{ImGui.EndDisabled();}
    }
}
