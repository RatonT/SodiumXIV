using System.Diagnostics;
using System.Numerics;

using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Plugin;

namespace FramePerfect;

public sealed partial class Plugin : IDalamudPlugin
{
    private readonly Dalamud.Plugin.Services.IGameConfig config;
    private readonly IDalamudPluginInterface pi;
    private readonly Dalamud.Plugin.Services.ICommandManager commands;
    private readonly DllUpdater cache;
    private readonly FileLog log;
    private readonly LocalRuntime runtime;
    private readonly Presentation presentation;
    private readonly FullscreenTrial trial;
    private readonly string devFile;
    private readonly DateTime loadedStamp;
    private static readonly Version AssemblyVersion=typeof(Plugin).Assembly.GetName().Version!;
    private static readonly string BuildVersion=AssemblyVersion.ToString(AssemblyVersion.Revision>0?4:3);
    private const string FullscreenHandoff="SodiumXIV.FullscreenHandoff";
    private readonly Dalamud.Plugin.Services.IFramework framework;
    private string modules = "", original = "", saved = "", error = "";
    private volatile bool busy, changed;
    private volatile string message = "";
    private const string RestartKey="SodiumXIV.DlssRestart";
    private volatile bool restartNotice;
    private void Install(string? path, string version)
    {
        if (busy || cache.Busy) return;
        confirmRestore=false;
        busy = true;
        message = "正在准备 DLSS…";
        _ = Task.Run(async () =>
        {
            try {
                var source=path??await cache.Download(version);
                message="正在验证签名并备份游戏文件…";
                var result=runtime.Swap(source,version,path==null);
                message=result.Message;
                if(result.Replaced){
                    AppDomain.CurrentDomain.SetData(RestartKey,version);
                    changed=true;
                    restartNotice=true;
                }
            }
            catch(Exception e) {
                if(path==null)cache.State="";
                message = "操作失败 · " + e.Message;
            }
            finally { scanRequested=true; busy = false; }
            Write(message);
        });
    }
    private bool visible,mainCommand,legacyCommand;
    private int shuttingDown;
    private long nextScan;
    private sealed record LibrarySnapshot(string Installed,string Backup,string[] Versions,string? Modules);
    private Task<LibrarySnapshot>? scan;
    private volatile bool scanRequested;
    private static readonly string[] DisplayOptions=["ScreenMode","FullScreenWidth","FullScreenHeight","Refreshrate","ScreenWidth","ScreenHeight"];
    private string chainInfo = "";
    private long nextChainRead;
    private string[] versions = [];


    public Plugin(IDalamudPluginInterface pi, Dalamud.Plugin.Services.ICommandManager commands, Dalamud.Plugin.Services.IGameConfig config, Dalamud.Plugin.Services.IFramework framework)
    {
        this.framework=framework;
        this.config = config;
        this.pi = pi;
        this.commands = commands;
        var dir = pi.GetPluginConfigDirectory();
        catalog=GitHubMetadata.LocalCatalog(dir);
        lwSetup=new(AppContextGameDir(),dir,release:catalog.Light);
        InitLightLook(dir);
        cache = new(Path.Combine(dir, "DLSS"));
        Directory.CreateDirectory(cache.Root);
        log = new FileLog(dir);
        try{
            NativeAssets.Ensure(dir, Path.GetDirectoryName(pi.AssemblyLocation.FullName)!, Write);
            _=Task.Run(()=>{
                var bytes=RuntimeCleanup.Run(dir);
                if(bytes>0)Write($"已清理旧运行库 {bytes/1048576.0:F1} MiB");
            });
            runtime = new LocalRuntime(AppContextGameDir(),Path.Combine(dir,"LocalBackup"));
            presentation = new Presentation(Path.Combine(dir,"Presentation"), Write);
            trial = new FullscreenTrial(config,presentation,Write);
            int? resume=null;
            nint routeOwner=0;
            object? nrHandoff=null;
            devFile=pi.AssemblyLocation.FullName;
            loadedStamp=File.GetLastWriteTimeUtc(devFile);
            if(AppDomain.CurrentDomain.GetData(FullscreenHandoff) is long until){
                AppDomain.CurrentDomain.SetData(FullscreenHandoff,null);
                if(pi.IsDev && Environment.TickCount64<until){
                    if(AppDomain.CurrentDomain.GetData(FullscreenHandoff+".owned") is not false)
                        trial.Adopt(AppDomain.CurrentDomain.GetData(FullscreenHandoff+".owned") is true);
                    nrHandoff=AppDomain.CurrentDomain.GetData(FullscreenHandoff+".nr");
                    routeOwner=AppDomain.CurrentDomain.GetData(FullscreenHandoff+".route") as nint? ?? 0;
                    resume=AppDomain.CurrentDomain.GetData(FullscreenHandoff+".mode") as int?;
                }
                AppDomain.CurrentDomain.SetData(FullscreenHandoff+".nr",null);
                AppDomain.CurrentDomain.SetData(FullscreenHandoff+".route",null);
                AppDomain.CurrentDomain.SetData(FullscreenHandoff+".mode",null);
                AppDomain.CurrentDomain.SetData(FullscreenHandoff+".owned",null);
            }
            Write($"SodiumXIV {BuildVersion} · 本地运行库模式 · 禁用自动全屏切换");
            InitQuality(dir);
            changed=AppDomain.CurrentDomain.GetData(RestartKey) is string;
            if(resume.HasValue)dlss?.Resume(resume.Value);
            if(routeOwner!=0)fg?.AdoptDlssRoute(routeOwner);
            if(dlss?.HooksOk==true)ResumeNrRoute(nrHandoff);
            Refresh();
            mainCommand=commands.AddHandler("/sodium",new CommandInfo(HandleCommand){
                HelpMessage="打开设置（常用：preset / on / off / compat / hud / dtr / lw / report）"
            });
            legacyCommand=commands.AddHandler("/fpcn",new CommandInfo(HandleCommand){ShowInHelp=false});
            InitOutputRateFont();
            pi.UiBuilder.OpenMainUi += Toggle;
            pi.UiBuilder.OpenConfigUi += Toggle;
            // Frames reach the output from Draw, so it must keep running in GPose,
            // cutscenes and with the game UI hidden. Our own windows are hidden below.
            pi.UiBuilder.DisableAutomaticUiHide = true;
            pi.UiBuilder.DisableGposeUiHide = true;
            pi.UiBuilder.DisableCutsceneUiHide = true;
            pi.UiBuilder.DisableUserUiHide = true;
            pi.ActivePluginsChanged += OnActivePluginsChanged;
            framework.Update += UpdateTrial;
            pi.UiBuilder.Draw += Draw;
        }catch{
            // Dalamud cannot call Dispose on a constructor that never returned.
            Shutdown(false);
            throw;
        }
    }

    private static string AppContextGameDir() => Path.GetDirectoryName(Environment.ProcessPath!)!;
    private void Write(string line)=>log.Info(line);
    private static string Snapshot()
    {
        using var process = Process.GetCurrentProcess();
        return string.Join("\n", process.Modules.Cast<ProcessModule>()
            .Where(m => m.ModuleName.Equals(DllUpdater.DllName, StringComparison.OrdinalIgnoreCase) ||
                m.FileName.Contains(@"\NGX\models\dlss\",StringComparison.OrdinalIgnoreCase) ||
                m.FileName.Contains(@"\NGX\models\dlss_override\",StringComparison.OrdinalIgnoreCase))
            .Select(m => $"{DllUpdater.FileVersion(m.FileName)}  {m.FileName}"));
    }
    private void Refresh()=>scanRequested=true;

    private void PollLibraries()
    {
        if(scan is {IsCompleted:true} done){
            scan=null;
            if(done.IsCompletedSuccessfully){
                var data=done.Result;
                original=data.Installed;
                librariesScanned=true;
                saved=data.Backup;
                var previous=versions.ElementAtOrDefault(selectedVersion);
                versions=data.Versions;
                selectedVersion=Math.Max(0,Array.IndexOf(versions,previous));
                if(!changed&&!busy&&data.Modules is {} loaded&&modules!=loaded){
                    modules=loaded;
                    Write("进程模块 "+modules);
                }
                error="";
            }else error=done.Exception?.GetBaseException().Message??"刷新失败";
        }
        if(scan!=null||busy||presentation.Busy||(!scanRequested&&(!visible||page is not (2 or 3))))return;
        long now=Environment.TickCount64;
        if(!scanRequested&&now<nextScan)return;
        scanRequested=false;
        ReadLightwardenPlugin();
        nextScan=now+15000;
        scan=Task.Run(()=>{
            var local=Directory.GetDirectories(cache.Root).Select(p=>Path.GetFileName(p)!)
                .Where(v=>Version.TryParse(v,out var n)&&n.ToString()==v&&File.Exists(cache.PathFor(v)))
                .OrderByDescending(v=>Version.Parse(v)).ToArray();
            ScanLightwarden();
            return new LibrarySnapshot(runtime.Version,runtime.Saved,local,changed?null:Snapshot());
        });
    }

    private void Toggle() { visible = !visible; confirmRestore=false; lwConfirm=null; if (visible&&page==2) Refresh(); }
    private bool poseOpenedWindow,expandPoseWindow;
    private void UpdatePoseWindow(bool pose){
        if(inGPose==pose)return;
        inGPose=pose;
        Write(pose?"GPose · 进入":"GPose · 退出");
        expandPoseWindow=pose;
        if(pose){
            poseOpenedWindow=!visible;
            if(poseOpenedWindow){page=PresetPage;Toggle();}
        }else if(poseOpenedWindow){
            visible=false;
            poseOpenedWindow=false;
        }
    }
    private void UpdateTrial(Dalamud.Plugin.Services.IFramework _) {
        UpdatePoseWindow(ClientState.IsGPosing);
        trial.Tick();
        UpdateQuality();
        UpdateDtr(Environment.TickCount64);
        UpdateLightLook();
    }
    private void Draw()
    {
        fg?.Drawn();
        fg?.QueueOutput();
        PollCatalog();
        PollLibraries();
        if (HidePluginUi()) { HideLightingTab(); return; }
        // Keep performance overlays and installation prompts out of photos.
        if(ClientState.IsGPosing){DrawSettingsWindow();return;}
        if (visible && page==2 && Environment.TickCount64 >= nextChainRead && !presentation.Busy)
        {
            nextChainRead = Environment.TickCount64 + 5000;
            try
            {
                var current = DisplayStatus();
                if (current != chainInfo) Write("DXGI " + current);
                chainInfo = current;
            }
            catch (Exception e) { chainInfo = "DXGI 查询失败 · " + e.Message; }
        }
        DrawHud();
        if(!promptChecked&&librariesScanned&&fg is {AdapterReady:true}){
            var sl=fg.PrimaryFg;
            if(fg.Rtx&&!sl.Checked&&!sl.Busy)fg.CheckStreamline();
            if(runtimeAudit==null){
                var plan=PlanFor(fg);
                var runtimes=fg.Runtimes;
                runtimeAudit=Task.Run(()=>runtimes.Audit(plan));
            }
            if(runtimeAudit.IsCompleted&&(!fg.Rtx||sl.Checked&&(!fg.HasOptionalFg||fg.OptionalFg.Checked)))PreparePrompt(fg);
        }
        if(restartNotice)DrawRestartNotice();
        if(offerRuntimes&&fg!=null)DrawRuntimePrompt(fg.Runtimes);
        DrawSettingsWindow();
    }
    private void DrawSettingsWindow(){
        panelDrawn=false;
        if (visible)DrawWindow();
        if(!panelDrawn)HideLightingTab();
    }
    private Task? runtimeAudit;
    private string promptKey="";
    private RuntimeManager.Plan PlanFor(FrameGeneration gen){
        var mode=quality.UseAutomaticOutput&&!quality.PreferStreamline
            ? OutputMode.Flip : gen.RouteEngine(OutputSettings.SavedMode(quality));
        return RuntimeManager.Recommend(gen.Rtx,quality.ForceXeSS,quality.PreferFlip,mode);
    }
    private void PreparePrompt(FrameGeneration fg){
        promptChecked=true;
        var plan=PlanFor(fg);
        offerDlss=!quality.DlssPromptSeen&&fg.Rtx&&!quality.ForceXeSS&&DllUpdater.NeedsUpgrade(original,DllUpdater.Compatible);
        wantDlss=false; // Replacing the game's DLL is an optional upgrade.
        wantFsr=plan.Fsr&&!fg.Runtimes.Fsr.Installed;
        wantIntel=plan.XeSr&&!fg.Runtimes.XeSr.Installed;
        wantXeFg=plan.XeFg&&!fg.Runtimes.Intel.Installed;
        promptCuda=plan.Cuda;
        var sl=fg.Installer(promptCuda);
        promptFamily=promptCuda?3:sl.Compatible?2:1;
        offerStreamline=plan.Streamline&&!sl.Ready(promptCuda)&&quality.StreamlinePromptSeen!=promptFamily;
        wantStreamline=offerStreamline&&!sl.Compatible;
        // A dismissal on an older GPU must not suppress a new dependency.
        promptKey=wantFsr||wantIntel||wantXeFg?$"{fg.AdapterName}|{wantFsr}|{wantIntel}|{wantXeFg}":"";
        offerLight=lwSetup.BuiltIn&&lwStatus!=null&&!KeepLight&&!LightInstalled&&quality.LightPromptVersion!=BuildVersion;
        offerNr=fg.Rtx&&!quality.NrPromptSeen&&NrInstaller.Select(fg.AdapterName)!=NrInstaller.Variant.Unknown&&
            CheckNrFiles().State==NrInstaller.State.Missing&&!NrLoaded;
        offerRuntimes=offerNr||offerLight||offerStreamline||offerDlss||(promptKey!=""&&quality.RuntimePromptKey!=promptKey);
        if(offerLight||offerNr)CheckCatalog();
        if(promptKey=="")quality.RuntimePromptKey="";
    }
    private bool HidePluginUi()
    {
        // A collapsed window still has visible=true. Manual hide always wins,
        // including when the lighting editor can stay open in GPose/cutscenes.
        if (GameGui.GameUiHidden) return true;
        if (ClientState.IsGPosing) return !visible;
        if (visible && page==3 && fullPanel!=null) return false;
        return Condition[ConditionFlag.OccupiedInCutSceneEvent] ||
            Condition[ConditionFlag.WatchingCutscene] || Condition[ConditionFlag.WatchingCutscene78];
    }
    private bool openDiagnostics;
    private void DrawDiagnostics()
    {
        if(fg is {Paused:false} state){
            void Detail(string line){
                foreach(var part in line.Split('·',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
                    ImGui.TextWrapped(part);
            }
            if(state.Combined||state.Enabled){
                Detail(state.ScheduleStats);
                if(state.SeparateHud){Detail(state.HudReport);Detail(state.UiStatusText);Detail(state.UiSampleText);}
            }
            if(state.LayerStatus is {Length:>0} layers)Detail(layers);
            if(state.ColorReport is {Length:>0} color)Detail(color);
        }
        if(fg is {} gen){
            bool keep=gen.PendingSettings?.Flip??quality.PreferFlip;
            if(Switch("常驻 Flip",ref keep)){
                outputDraft=null;
                RequestOutput(gen,OutputSettings.Read(quality,keep?OutputMode.Flip:OutputMode.Native));
            }
            if(ImGui.IsItemHovered())ImGui.SetTooltip("关闭后恢复游戏原窗口输出");
            ImGui.SameLine();
            ImGui.TextColored(Subtle,gen.Changing?"正在切换":gen.ExclusiveOutput?"独占全屏暂停":
                gen.Paused?"后台暂停":gen.Combined||gen.Flip?"已启用":keep?"等待启动":"已关闭");
            if(keep&&!gen.ExclusiveOutput&&!gen.Changing&&!gen.Flip&&!gen.Combined){
                if(gen.Runtimes.Missing(OutputMode.Flip) is {} missing)
                    ImGui.TextWrapped("请先安装 "+missing.Description);
                else {
                    if(ImGui.SmallButton("重试 Flip"))gen.RequestMode(OutputMode.Flip);
                    if(gen.FlipStatus.Length!=0)ImGui.TextWrapped(gen.FlipStatus);
                }
            }
        }
        if(fg?.Combined==true||fg?.Flip==true)ImGui.TextWrapped("关闭「常驻 Flip」后可采样");
        else if(!presentation.Busy&&ImGui.Button("PresentMon 采样 12 秒"))presentation.Start(Environment.ProcessId,0);
        if(fg?.Enabled!=true&&fg?.Flip!=true&&fg?.Combined!=true&&!presentation.Busy){
            ImGui.SameLine();
            if(ImGui.Button(trial.Owned?"恢复无边框":"独占全屏试验（会闪屏）"))trial.Request();
        }
        ImGui.TextWrapped(trial.Status);
        ImGui.TextWrapped(presentation.Support);
        ImGui.TextWrapped(presentation.Report);
        ImGui.TextWrapped(chainInfo);
        DrawRenderDetails();
        if(fg!=null)ImGui.TextWrapped(fg.Combined?fg.ComboStatus:fg.Flip?fg.FlipStatus:fg.Status);
        ImGui.TextWrapped(modules==""?"未发现 DLSS 模块":modules);
    }

    private void DrawRestartNotice(){
        bool open=true;
        ImGui.SetNextWindowSize(new System.Numerics.Vector2(26*Em,0),ImGuiCond.Always);
        bool draw=ImGui.Begin("SodiumXIV · 请重启游戏###SodiumXIV.DlssRestart",ref open,
            ImGuiWindowFlags.AlwaysAutoResize|ImGuiWindowFlags.NoCollapse);
        try{
            if(draw){
                ImGui.TextWrapped("DLSS 已更新，请重启游戏。");
                if(Primary("我知道了"))open=false;
            }
        }finally{ImGui.End();}
        if(!open)restartNotice=false;
    }

    private bool offerRuntimes,checkedLibraries,librariesScanned,promptChecked,offerDlss,offerLight,wantLight;
    private int promptFamily;
    private bool wantDlss,wantFsr,wantIntel,wantXeFg,offerStreamline,wantStreamline,promptCuda;
    private const string ThirdPartyWarning="第三方兼容包 · 需 R580+ 驱动";
    private void DrawRuntimePrompt(RuntimeManager manager){
        ImGui.SetNextWindowSize(new System.Numerics.Vector2(30*Em,0),ImGuiCond.Always);
        bool open=true;
        bool draw=ImGui.Begin("SodiumXIV · 安装运行库###SodiumXIV.RuntimePrompt",ref open,
            ImGuiWindowFlags.AlwaysAutoResize|ImGuiWindowFlags.NoCollapse|ImGuiWindowFlags.NoFocusOnAppearing);
        try{
            if(draw){
                ImGui.TextWrapped($"当前显卡 · {fg!.AdapterName}");
                if(offerDlss){
                    Switch($"可选更新 DLSS · {original} → {DllUpdater.Compatible}（约 56 MB）",ref wantDlss);
                    if(wantDlss)ImGui.TextColored(Warn,"覆盖游戏目录 DLSS，需重启游戏");
                }
                var amd=manager.Fsr;
                var intel=manager.XeSr;
                var xeFg=manager.Intel;
                if(!amd.Installed)Switch(amd.Description,ref wantFsr);
                if(!intel.Installed&&(!fg!.Rtx||quality.ForceXeSS))Switch(intel.Description,ref wantIntel);
                if(!fg!.Rtx&&!xeFg.Installed)Switch(xeFg.Description,ref wantXeFg);
                var sl=fg!.Installer(promptCuda);
                if(offerStreamline){
                    Switch(promptCuda?sl.CudaDescription:sl.Description,ref wantStreamline);
                    if(sl.Compatible)ImGui.TextWrapped(ThirdPartyWarning);
                    if(wantStreamline)ImGui.TextWrapped("需重启游戏");
                }
                if(offerNr){
                    var variant=NrInstaller.Select(fg.AdapterName);
                    Switch("可选 · "+NrDescription(variant),ref wantNr);
                    if(wantNr&&variant==NrInstaller.Variant.Fp16)DrawNrWarning();
                }
                if(offerLight){
                    Switch($"可选 · Lightwarden {lwSetup.Version} 光照与后期",ref wantLight);
                    if(wantLight)ImGui.TextWrapped($"约 {lwSetup.Render.Size/1048576.0:F0} MiB · 需重启游戏");
                }
                ImGui.Separator();
                bool installAmd=wantFsr&&!amd.Installed,installIntel=wantIntel&&!intel.Installed;
                bool installFg=wantXeFg&&!fg.Rtx&&!xeFg.Installed;
                if((wantNr||wantLight||wantDlss||installAmd||installIntel||installFg||wantStreamline)&&!busy&&!cache.Busy&&!amd.Busy&&!intel.Busy&&!xeFg.Busy&&!sl.Busy){
                    ImGui.BeginDisabled((wantNr||wantLight)&&catalogCheck!=null||wantLight&&lwStatus==null||wantNr&&!acceptNr&&NrInstaller.Select(fg.AdapterName)==NrInstaller.Variant.Fp16);
                    if(Primary("下载并安装")){
                        if(wantNr)StartNrInstall(fg);
                        if(wantDlss)Install(null,DllUpdater.Compatible);
                        if(installAmd)amd.InstallCompatible();
                        if(installIntel)intel.InstallCompatible();
                        if(installFg)xeFg.InstallCompatible();
                        if(wantStreamline){
                            if(promptCuda)sl.InstallCuda();else sl.Install();
                        }
                        visible=true;page=2;Refresh();
                        if(wantLight){lwExpand=true;lwConfirm=lwStatus?.Mode;}
                        open=false;
                    }
                    ImGui.EndDisabled();
                    ImGui.SameLine();
                }
                if(ImGui.Button("稍后再说"))open=false;
            }
        }finally{ImGui.End();}
        if(!open){
            offerRuntimes=false;
            quality.RuntimePromptKey=promptKey;
            if(offerNr){quality.NrPromptSeen=true;acceptNr=false;}
            if(offerLight)quality.LightPromptVersion=BuildVersion;
            if(offerDlss)quality.DlssPromptSeen=true;
            if(offerStreamline)quality.StreamlinePromptSeen=promptFamily;
            quality.Save();
        }
    }

    private int selectedVersion;
    private bool confirmRestore;
    private void DrawLibrary()
    {
        Section("运行库");
        if(changed)ImGui.TextColored(Warn,"DLSS 已更换，需重启游戏");
        var manager=fg?.Runtimes;
        if(!busy&&!cache.Busy&&catalogCheck==null&&manager?.Fsr.Busy!=true&&manager?.FsrSr.Busy!=true&&manager?.Intel.Busy!=true&&manager?.XeSr.Busy!=true){
            if(!checkedLibraries&&!offerRuntimes){checkedLibraries=true;CheckLibraries(false);}
            if(Primary("检查全部"))CheckLibraries();
        }else ImGui.TextColored(Subtle,"正在处理运行库…");
        if(fg is {AdapterReady:true,Rtx:true}){
            Row("DLSS");
            ImGui.TextUnformatted(original==""?"未安装":original);
            ImGui.SameLine(Em*18);
            ImGui.TextColored(Subtle,changed?"待重启":cache.Busy?"检查中":cache.State.StartsWith("操作失败")?"检查失败":RuntimeCatalog.Newer(original,cache.LatestVersion)?"本地新版":cache.Offline?"离线清单":cache.LatestVersion==original&&original!=""?"最新":
                cache.LatestVersion!=""?"官方 "+cache.LatestVersion:"查看详情");
            if(busy)ImGui.TextWrapped(cache.State.StartsWith("正在")?cache.State:message);
            else if(message.StartsWith("操作失败"))ImGui.TextWrapped(message);
            else if(cache.State.StartsWith("操作失败"))ImGui.TextWrapped(cache.State);
        }
        if(manager!=null){
            DrawBundle(manager.Fsr,["Flip / FSR FG"]);
            if(fg is {AdapterReady:true,Radeon:true}||manager.FsrSr.Installed)DrawBundle(manager.FsrSr,["FSR Loader","FSR 超分"]);
            DrawBundle(manager.XeSr,["XeSS"]);
            if(fg is {AdapterReady:true,Rtx:false})DrawBundle(manager.Intel,["XeFG","XeLL"]);
            if(fg is {AdapterReady:true,Rtx:true}){
                DrawStreamline(fg.PrimaryFg);
                var xe=fg.Installer(true);
                if(fg.HasOptionalFg||xe.Compatible)DrawStreamline(xe,true);
            }
        }
        if((fg?.Rtx==true||saved!="")&&ImGui.CollapsingHeader("DLSS 下载、安装与恢复"))DrawDlssLibrary();
        if(fg is {AdapterReady:true,Rtx:true} gen){
            if(!nrInstalling){
                var nrState=CheckNrFiles().State;
                if(nrState is NrInstaller.State.NativeUpgrade or NrInstaller.State.Update)
                    ImGui.TextColored(Subtle,"DLSS NR 有可用更新");
                else if(nrState==NrInstaller.State.Repair)ImGui.TextColored(Warn,"DLSS NR 需要修复");
            }
            if(expandNr){ImGui.SetNextItemOpen(true);expandNr=false;}
            var nr=CheckNrFiles();
            string title=nr.State switch{
                NrInstaller.State.Newer=>$"DLSS NR · 本地新版 {nr.BridgeVersion} / {nr.ModelVersion}",
                _ when nr.Loadable=>$"DLSS NR · 桥接库 {nr.BridgeVersion} · 模型 {nr.ModelVersion}",
                _=>"DLSS NR · 神经渲染"
            };
            if(ImGui.CollapsingHeader(title+"###nrLibrary"))DrawNrDownload(gen);
        }
        if(error.Length>0)ImGui.TextWrapped(error);
        if(log.Failure is {} failure)ImGui.TextWrapped("日志写入失败 · "+failure);
        DrawLightwarden();
        DrawRuntimeStatus();
    }
    private void CheckLibraries(bool all=true)
    {
        if(fg is not {AdapterReady:true})return;
        CheckCatalog();
        if(fg.Rtx)cache.Fetch();
        if(all||fg.Runtimes.Fsr.Installed)fg.Runtimes.Fsr.Check();
        if((fg.Radeon||fg.Runtimes.FsrSr.Installed)&&(all||fg.Runtimes.FsrSr.Installed))fg.Runtimes.FsrSr.Check();
        if(all||fg.Runtimes.XeSr.Installed)fg.Runtimes.XeSr.Check();
        if(!fg.Rtx&&(all||fg.Runtimes.Intel.Installed))fg.Runtimes.Intel.Check();
        if(all){fg.CheckStreamline();refreshNr=true;lwSetup.ForgetHashes();scanRequested=true;}
    }
    private static void DrawStreamline(StreamlineInstaller sl,bool cuda=false){
        ImGui.TextWrapped(cuda?sl.CudaDescription:sl.Description);
        bool ready=sl.Ready(cuda);
        ImGui.TextWrapped(cuda&&!ready&&sl.Status.StartsWith("已校验")?"未安装":sl.Status);
        if(sl.Checked&&!ready&&!sl.Busy){
            if(sl.Compatible)ImGui.TextWrapped(ThirdPartyWarning);
            if(ImGui.SmallButton(cuda?"下载并安装 XeFG":"下载并安装 DLSSG")){
                if(cuda)sl.InstallCuda();else sl.Install();
            }
        }
    }
    private void DrawBundle(RuntimeManager.Bundle bundle,ReadOnlySpan<string> labels)
    {
        ImGui.PushID(labels[0]);
        try{
            for(int i=0;i<labels.Length;i++){
                Row(labels[i]);
                ImGui.TextUnformatted(bundle.Versions[i]);
                ImGui.SameLine(Em*18);
                ImGui.TextColored(bundle.Status is "最新" or "本地兼容版"?Mint:Subtle,bundle.Pending!=""?"待重启":
                    bundle.Status.StartsWith("失败")?"检查失败":bundle.Status);
            }
            if(bundle.Status.StartsWith("失败"))ImGui.TextWrapped(bundle.Status);
            if(!bundle.Installed){
                ImGui.TextWrapped(bundle.Description);
                if(!bundle.Busy&&ImGui.Button("下载并安装兼容版"))bundle.InstallCompatible();
                return;
            }
            if(ImGui.TreeNode("管理 "+labels[0])){
                try{
                    if(bundle.Busy)return;
                    if(bundle.Pending!=""){
                        ImGui.TextWrapped("已选择 "+Path.GetFileName(bundle.Pending)+"（重启生效）");
                        if(ImGui.Button("取消切换"))bundle.Select(bundle.Current);
                        return;
                    }
                    if(bundle.Available){
                        ImGui.TextWrapped("需重启游戏");
                        if(ImGui.Button("下载并安装新版"))bundle.Install();
                    }
                    if(bundle.Current!=bundle.Default){
                        if(ImGui.Button("恢复兼容版"))bundle.InstallCompatible();
                    }else ImGui.TextColored(Subtle,"当前使用兼容版");
                    if(!bundle.IsIntel&&bundle.Current!=bundle.Previous&&Directory.Exists(bundle.Previous)&&ImGui.Button("回退至 4.0.1.2740"))
                        bundle.Select(bundle.Previous);
                }finally{ImGui.TreePop();}
            }
        }finally{ImGui.PopID();}
    }
    private void DrawDlssLibrary()
    {
        Row("游戏目录");
        ImGui.TextUnformatted(original==""?"未安装":original);
        ImGui.SameLine();
        ImGui.TextColored(Subtle,"   首次备份  "+(saved==""?"无":saved));
        if(!busy&&!cache.Busy){
            if(Primary("检查更新"))cache.Fetch();
            ImGui.SameLine();
            var target=DllUpdater.NeedsUpgrade(DllUpdater.Compatible,cache.LatestVersion)?cache.LatestVersion:DllUpdater.Compatible;
            if(DllUpdater.NeedsUpgrade(original,target)){
                if(ImGui.Button($"备份并安装 {target}"))Install(null,target);
                ImGui.SameLine();
            }
            if(ImGui.Button("刷新本地"))Refresh();
            if(versions.Length>1 || versions.Length==1&&versions[0]!=original){
                selectedVersion=Math.Clamp(selectedVersion,0,versions.Length-1);
                Choice("本地缓存",versions,ref selectedVersion);
                var selected=versions[selectedVersion];
                if(selected!=original&&ImGui.Button("备份并安装  "+selected))Install(cache.PathFor(selected),selected);
            }
            if(saved!=""&&saved!=original){
                if(versions.Length==1&&versions[0]==original)ImGui.SameLine();
                if(ImGui.Button("恢复备份"))confirmRestore=!confirmRestore;
                if(confirmRestore){
                    if(ImGui.Button("确认恢复  "+saved)){
                        confirmRestore=false;
                        Install(runtime.Original,saved);
                    }
                    ImGui.SameLine();
                    if(ImGui.Button("取消"))confirmRestore=false;
                }
            }
        }
        if(cache.State.Length>0)ImGui.TextWrapped(cache.State);
        if(message.Length>0)ImGui.TextWrapped(message);
        if(error.Length>0)ImGui.TextWrapped(error);
        if(log.Failure is {} failure)ImGui.TextWrapped("日志写入失败 · "+failure);
        ImGui.TextColored(changed?Warn:Subtle,changed?"文件已更换，需重启游戏":"修改后需重启游戏");

    }
    private void DrawRuntimeStatus()
    {
        UpdateHud();
        Section($"工作状态    ·    v{BuildVersion}");
        if(fg==null)ImGui.TextWrapped("画面模块不可用  "+qualityInfo);
        else
        {
            ImGui.TextColored(Subtle,fg.AdapterName+"  ·  "+gpuText);
            if(gpuHint.Length>0)ImGui.TextColored(Warn,gpuHint);
            Row("超分与延迟");
            ImGui.TextUnformatted(hudScale+"   ·   "+hudReflex);
            Row("输出");
            ImGui.TextUnformatted(fg.WaitingForWorld?(fg.Combined?"Flip · 进入游戏后补帧":"原始帧 · 进入游戏后补帧"):fg.Combined?(fg.DlssActive?(fg.DlssXefg?"XeFG + Flip":"DLSSG + Flip"):fg.IntelActive?$"XeFG ×{fg.ActiveXe} + Flip":"FSR FG ×2 + Flip"):
                fg.Flip?"Flip":fg.Enabled?"FSR FG ×2":"游戏原生");
            if(!fg.WaitingForWorld&&fg.Combined)ImGui.TextWrapped(fg.ComboHud.Length>0?fg.ComboHud:fg.ComboStatus);
            else if(!fg.WaitingForWorld&&fg.Enabled)ImGui.TextWrapped(fg.Rate.Length>0?fg.Rate:"等待补帧输入");
            if(pacing?.HookOk!=true&&graphCount==0)ImGui.TextColored(Warn,"未接入游戏 Present");
            if(cleanWindow.NeedsUpdate)ImGui.TextColored(Warn,CleanWindowCompat.Warning);
            if(fg.NeedsXeAttention)ImGui.TextWrapped(fg.XeStatus);
            Row("原始帧");
            ImGui.TextUnformatted(hudFps+"   ·   "+hudTiming);
            HudSettings();
        }
        DrawReportActions();
        if(fg?.XeLLDiagnostic is {Length:>0} ll)ImGui.TextWrapped("上次异常 · "+ll);
        if(openDiagnostics){ImGui.SetNextItemOpen(true);openDiagnostics=false;}
        if(ImGui.CollapsingHeader("详细诊断与呈现测试"))DrawDiagnostics();
    }
    private void RestoreOrHandOff()
    {
        // DLSS state must also survive developer updates in borderless mode.
        if(pi.IsDev && File.Exists(devFile) && File.GetLastWriteTimeUtc(devFile)!=loadedStamp){
            AppDomain.CurrentDomain.SetData(FullscreenHandoff,Environment.TickCount64+15000);
            AppDomain.CurrentDomain.SetData(FullscreenHandoff+".owned",trial.Owned);
            if(dlss?.HooksOk==true){
                dlss.KeepOnReload=true;
                AppDomain.CurrentDomain.SetData(FullscreenHandoff+".nr",SaveNrRoute());
                AppDomain.CurrentDomain.SetData(FullscreenHandoff+".route",fg?.TransferDlssRoute());
                AppDomain.CurrentDomain.SetData(FullscreenHandoff+".mode",dlss.SavedMode);
            }
            Write("DXGI 开发版更新，保留当前显示模式");
        }else if(trial.Owned)trial.Restore();
    }

    public void Dispose()=>Shutdown(true);

    private void Shutdown(bool initialized)
    {
        if(Interlocked.Exchange(ref shuttingDown,1)!=0)return;
        var cleanup=new Teardown(log.Warn);
        cleanup.Run(()=>pi.ActivePluginsChanged -= OnActivePluginsChanged);
        cleanup.Run(()=>framework.Update -= UpdateTrial);
        cleanup.Run(()=>dtrEntry?.Remove());
        cleanup.Run(StopNameplates);
        cleanup.Run(()=>pi.UiBuilder.Draw -= Draw);
        cleanup.Run(()=>pi.UiBuilder.OpenMainUi -= Toggle);
        cleanup.Run(()=>pi.UiBuilder.OpenConfigUi -= Toggle);
        if(mainCommand)cleanup.Run(()=>commands.RemoveHandler("/sodium"));
        if(legacyCommand)cleanup.Run(()=>commands.RemoveHandler("/fpcn"));
        if(initialized)cleanup.Run(RestoreOrHandOff);
        nrCancel?.Cancel();
        nrCancel?.Dispose();
        reportCancel.Cancel();
        reportCancel.Dispose();
        cleanup.Run(DisposeLightLook);
        cleanup.Run(DisposeQuality);
        cleanup.Release(outputRateFont);
        cleanup.Release(gpuLoad);
        cleanup.Release(presentation);
        cleanup.Release(log);
    }
}
