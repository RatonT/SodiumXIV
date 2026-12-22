using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FramePerfect;

internal sealed class RuntimeManager
{
    internal const string Amd="amd_fidelityfx_framegeneration_dx12.dll";
    internal const string NewHash="E6843252F58B0341A0D80F6A20BC0D840643EE95BC48C22CAC08745344577BB6";
    internal const string OldHash="02297BEEDD285E822D3A64F314CF00FAF378DCEC0EDC47FF0C4DD71B3A8C2F18";
    internal const string FsrLoaderDll="amd_fidelityfx_loader_dx12.dll";
    internal const string FsrUpscalerDll="amd_fidelityfx_upscaler_dx12.dll";
    internal const string FsrLoaderHash="E2191D3C0828BE45EB8AFFD4E3EC0378F2293ADC345B772A7170EDCF3B021ECB";
    internal const string FsrUpscalerHash="AAD4FCCCCB29084A655F9A4F9F613BD22C8C03FB4A0F8840148CC6543B4CCACE";
    private static readonly HttpClient Http=DllUpdater.CreateClient();
    internal const string XeHash="251659DD84A3E84DE67C886A4186E01F3ECA49B00641906FE38BB6B807E5D5B7";
    internal const string XeFgHash="EC5E0C65E075570C6EDE72618BB666D0BE0C2E10B2EA9762C0FE8CB8E375AB27";
    internal const string XeLlHash="D2030DCD694FDA8F2EC7E044B13E6DB8F0B56D4BA9113A5EFAD334E3F3DED8C7";
    internal readonly Bundle Fsr,FsrSr,Intel,XeSr;
    // The caller routes saved engines through the current DXGI adapter first.
    // Plain Flip (including the fallback after stopping FG) uses the FSR runtime.
    internal readonly record struct Plan(bool Fsr,bool XeSr,bool XeFg,bool Streamline,bool Cuda);
    internal static Plan Recommend(bool rtx,bool forceXe,bool flip,OutputMode routed)=>new(
        flip||routed==OutputMode.Fsr,!rtx||forceXe,!rtx&&routed==OutputMode.IntelFlip,
        rtx&&OutputSettings.IsStreamline(routed),rtx&&routed==OutputMode.CudaFlip);

    internal void Audit(Plan plan){
        if(plan.Fsr)Fsr.AuditDefault();
        if(FsrSr.Installed)FsrSr.AuditDefault();
        if(plan.XeSr)XeSr.AuditDefault();
        if(plan.XeFg)Intel.AuditDefault();
    }
    internal Bundle? Missing(OutputMode mode)=>mode switch{
        OutputMode.IntelFlip when !Intel.Installed=>Intel,
        OutputMode.Flip or OutputMode.Fsr or OutputMode.FsrFlip when !Fsr.Installed=>Fsr,
        _=>null
    };
    internal RuntimeManager(string dir)
    {
        Fsr=new(Path.Combine(dir,"FSR"),"GPUOpen-LibrariesAndSDKs/FidelityFX-SDK","Kits/FidelityFX/signedbin/",[Amd]);
        FsrSr=new(Path.Combine(dir,"FSR4"),"GPUOpen-LibrariesAndSDKs/FidelityFX-SDK","Kits/FidelityFX/signedbin/",[FsrLoaderDll,FsrUpscalerDll]);
        XeSr=new(Path.Combine(dir,"XeSS"),"intel/xess","bin/",["libxess.dll"]);
        Intel=new(Path.Combine(dir,"XeSS"),"intel/xess","bin/",["libxess_fg.dll","libxell.dll"]);
    }
    internal sealed class Bundle
    {
        private readonly string root,repo,prefix,pointer;
        private readonly string[] files;
        internal readonly string Current;
        internal volatile string[] Versions;
        internal volatile bool Installed;
        internal string Description=>!IsIntel?(files.Length==2?"FSR 4 超分（55 MiB）":"Flip / FSR FG（约 28 MB）"):
            files.Length==1?"XeSS 超分（74 MiB）":"XeFG + XeLL（22 MiB）";
        internal volatile string Status="待检查";
        internal volatile string Pending="";
        internal volatile bool Available,Busy;
        private string tag="";
        private string[] blobs=[];
        internal bool IsIntel=>repo=="intel/xess";
        private string Group=>!IsIntel?(files.Length==2?"sr":""):files.Length==1?"sr":"fg";
        internal string Default=>root;
        internal string Previous=>Path.Combine(root,"versions","4.0.1.2740");
        internal Bundle(string path,string repository,string folder,string[] names)
        {
            root=path;repo=repository;prefix=folder;files=names;
            pointer=Path.Combine(root,IsIntel?$"runtime-{Group}.txt":"runtime.txt");
            Current=root;
            try{
                // Pre-split Intel installs used one pointer for all three libraries.
                var source=IsIntel&&!File.Exists(pointer)?Path.Combine(root,"runtime.txt"):pointer;
                var saved=File.Exists(source)?File.ReadAllText(source).Trim():"default";
                if(saved!="default"){
                    var version=Version.Parse(saved).ToString();
                    var candidate=Path.Combine(root,"versions",Group,version);
                    if(!Directory.Exists(candidate))candidate=Path.Combine(root,"versions",version);
                    Validate(candidate);
                    Current=candidate;
                }
            }catch(Exception ex){Status="回退本地兼容版 · "+ex.Message;}
            Versions=ReadVersions();
            Installed=!Versions.Contains("缺失");
            if(!Installed)Status="未安装";
        }
        private string[] Pinned=>!IsIntel?(files.Length==2?[FsrLoaderHash,FsrUpscalerHash]:[NewHash]):files.Length==1?[XeHash]:[XeFgHash,XeLlHash];
        internal void AuditDefault(){
            // Versioned installs were already verified against their own manifests.
            if(!Installed||Busy||Current!=root)return;
            try{
                var hashes=Pinned;
                for(int i=0;i<files.Length;i++){
                    var file=Path.Combine(root,files[i]);
                    if(File.Exists(file)&&Hash(file)==hashes[i])continue;
                    Installed=false;
                    Status="需要修复 · "+files[i];
                    return;
                }
            }catch(IOException e){Status="检查失败 · "+e.Message;}
            catch(UnauthorizedAccessException e){Status="检查失败 · "+e.Message;}
        }
        private string[] ReadVersions()=>files.Select(f=>{
                string file=Path.Combine(Current,f);
                return File.Exists(file)?FileVersionInfo.GetVersionInfo(file).FileVersion??"未知":"缺失";
            }).ToArray();
        private static string Hash(string file){
            using var s=File.OpenRead(file);
            return Convert.ToHexString(SHA256.HashData(s));
        }
        internal string Expected(string path,string fallback)=>
            Path.GetDirectoryName(path)==root?fallback:
            File.Exists(path+".sha256")?File.ReadAllText(path+".sha256").Trim():fallback;
        private void Validate(string folder)
        {
            foreach(var name in files){
                string file=Path.Combine(folder,name);
                DllUpdater.VerifySignature(file,!IsIntel,IsIntel);
                var sha=Hash(file);
                if(sha!=Expected(file,""))throw new IOException("哈希不匹配");
                if(folder==Previous&&sha!=OldHash)throw new IOException("备份无效");
            }
        }
        internal static string Blob(string path,CancellationToken token=default)
        {
            using var input=File.OpenRead(path);
            using var sha=IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            sha.AppendData(Encoding.ASCII.GetBytes($"blob {input.Length}\0"));
            var buffer=System.Buffers.ArrayPool<byte>.Shared.Rent(65536);
            try{
                for(int n;(n=input.Read(buffer))>0;){
                    token.ThrowIfCancellationRequested();
                    sha.AppendData(buffer,0,n);
                }
            }finally{System.Buffers.ArrayPool<byte>.Shared.Return(buffer);}
            return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
        }
        private void Run(Func<Task> work)
        {
            if(Busy)return;
            Busy=true;
            _=Task.Run(async()=>{
                try{await work();}
                catch(Exception e){Status="失败 · "+e.Message;}
                finally{Busy=false;}
            });
        }
        // These folders are named for SDK releases. The legacy AMD backup
        // uses a DLL file version, which is unrelated to the SDK tag.
        private bool Ahead=>Current!=root&&Current!=Previous&&
            RuntimeCatalog.Newer(Path.GetFileName(Current),tag.TrimStart('v'));
        internal void Check()=>Run(async()=>{
            Status="检查中";Available=false;
            var (release,offline)=await GitHubMetadata.Get(Http,root,repo,CancellationToken.None);
            tag=release.Tag;
            if(!files.All(release.Files.ContainsKey)){
                Available=false;
                Status=Installed?"本地兼容版":"未安装";
                return;
            }
            blobs=files.Select(f=>release.Files[f].Sha).ToArray();
            if(Ahead){Status="本地新版";return;}
            if(offline){Status="离线清单";return;}
            Available=Installed&&files.Where((f,i)=>!File.Exists(Path.Combine(Current,f))||Blob(Path.Combine(Current,f))!=blobs[i]).Any();
            Status=!Installed?"未安装":Available?"有更新 "+tag:"最新";
        });
        internal void Select(string folder)=>Run(()=>{Activate(folder);return Task.CompletedTask;});
        private void Activate(string folder)
        {
            if(folder==root){
                if(!files.All(f=>File.Exists(Path.Combine(root,f))))throw new IOException("请先下载兼容版");
                if(IsIntel)File.WriteAllText(pointer,"default");
                else File.Delete(pointer);
            }
            else{
                Validate(folder);
                Directory.CreateDirectory(root);
                var tmp=pointer+Guid.NewGuid().ToString("N");
                File.WriteAllText(tmp,Path.GetFileName(folder));
                File.Move(tmp,pointer,true);
            }
            Pending=folder==Current?"":folder;
            Status=Pending==""?"待检查":"重启游戏后生效";
        }
        // Only consider this bundle's default and numeric legacy/split version
        // directories. Never trust a filename or a sidecar as a cache hit.
        private IEnumerable<string> CachePaths(string name){
            yield return Path.Combine(Current,name);
            if(Current!=root)yield return Path.Combine(root,name);
            var versions=Path.Combine(root,"versions");
            foreach(var parent in new[]{versions,Path.Combine(versions,Group)}.Distinct()){
                if(!Directory.Exists(parent))continue;
                foreach(var folder in Directory.EnumerateDirectories(parent))
                    if(Version.TryParse(Path.GetFileName(folder),out _)&&folder!=Current)
                        yield return Path.Combine(folder,name);
            }
        }
        private bool Reuse(string name,string target,string expected,bool gitBlob){
            foreach(var source in CachePaths(name)){
                if(!File.Exists(source))continue;
                string Digest(string file)=>gitBlob?Blob(file):Hash(file);
                if(Digest(source)!=expected)continue;
                File.Copy(source,target);
                if(Digest(target)!=expected)throw new IOException("缓存文件在复制时发生变化");
                return true;
            }
            return false;
        }
        // First install uses fixed vendor URLs and locally pinned hashes.
        // It remains available even when github.com API requests are throttled.
        internal void InstallCompatible()=>Run(()=>InstallPinned(Http));
        private async Task InstallPinned(HttpClient client){
            string revision=IsIntel?"de0fb9c1c510661c571164e1418ceca8101dab69":"v2.4.0";
            string[] hashes=Pinned;
            var temp=Path.Combine(root,"install-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            try{
                for(int i=0;i<files.Length;i++){
                    string name=files[i],target=Path.Combine(root,name);
                    if(File.Exists(target)&&Hash(target)==hashes[i])continue;
                    string path=Path.Combine(temp,name);
                    if(Reuse(name,path,hashes[i],false)){
                        DllUpdater.VerifySignature(path,!IsIntel,IsIntel);
                        continue;
                    }
                    Status=$"下载 {i+1}/{files.Length} · {name}";
                    using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(5));
                    using var response=await client.GetAsync($"https://raw.githubusercontent.com/{repo}/{revision}/{prefix}{name}",HttpCompletionOption.ResponseHeadersRead,timeout.Token);
                    response.EnsureSuccessStatusCode();
                    await using(var input=await response.Content.ReadAsStreamAsync(timeout.Token))
                    await using(var output=File.Create(path)){
                        var buffer=new byte[65536];
                        for(int n;(n=await input.ReadAsync(buffer,timeout.Token))>0;){
                            if(output.Length+n>100*1024*1024)throw new IOException("文件大小异常");
                            await output.WriteAsync(buffer.AsMemory(0,n),timeout.Token);
                            Status=$"下载 {i+1}/{files.Length} · {output.Length/1048576.0:F1} MB";
                        }
                    }
                    Status="正在校验 "+name;
                    if(Hash(path)!=hashes[i])throw new IOException(name+" SHA-256 校验失败");
                    DllUpdater.VerifySignature(path,!IsIntel,IsIntel);
                }
                foreach(var name in files){
                    string path=Path.Combine(temp,name);
                    if(File.Exists(path))File.Move(path,Path.Combine(root,name),true);
                }
                Activate(root);
                if(Current==root){
                    Versions=ReadVersions();
                    Installed=true;
                    Available=false;
                    Status="已安装兼容版";
                }
            }finally{if(Directory.Exists(temp))Directory.Delete(temp,true);}
        }
        internal void Install()=>Run(async()=>{
            if(!Available||Ahead)return;
            Status="下载及校验中";
            string dest=Path.Combine(root,"versions",Group,Version.Parse(tag.TrimStart('v')).ToString());
            if(Directory.Exists(dest)&&files.Select((f,i)=>(file:Path.Combine(dest,f),hash:blobs[i]))
                .All(item=>File.Exists(item.file)&&Blob(item.file)==item.hash&&File.Exists(item.file+".sha256")&&
                    Hash(item.file)==File.ReadAllText(item.file+".sha256").Trim())){
                Activate(dest);
                return;
            }
            if(dest==Current)throw new IOException("当前版本正在使用，请先切回兼容版");
            var temp=dest+"-"+Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(temp);
            try{
                for(int i=0;i<files.Length;i++){
                    string file=Path.Combine(temp,files[i]);
                    if(Reuse(files[i],file,blobs[i],true)){
                        File.WriteAllText(file+".sha256",Hash(file));
                        continue;
                    }
                    using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(3));
                    using var response=await Http.GetAsync($"https://raw.githubusercontent.com/{repo}/{tag}/{prefix}{files[i]}",HttpCompletionOption.ResponseHeadersRead,timeout.Token);
                    response.EnsureSuccessStatusCode();
                    await using(var output=File.Create(file))await response.Content.CopyToAsync(output,timeout.Token);
                    if(Blob(file)!=blobs[i])throw new IOException("官方文件哈希不匹配");
                    File.WriteAllText(file+".sha256",Hash(file));
                }
                Validate(temp);
                if(!Directory.Exists(dest))Directory.Move(temp,dest);
                else{
                    // Repair incomplete version caches without overwriting live files.
                    foreach(var name in files){
                        File.Move(Path.Combine(temp,name),Path.Combine(dest,name),true);
                        File.Move(Path.Combine(temp,name+".sha256"),Path.Combine(dest,name+".sha256"),true);
                    }
                }
                if(files.Where((f,i)=>Blob(Path.Combine(dest,f))!=blobs[i]).Any())throw new IOException("缓存版本不一致");
                Activate(dest);
            }finally{if(Directory.Exists(temp))Directory.Delete(temp,true);}
        });
    }
}
