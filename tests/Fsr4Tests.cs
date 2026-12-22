using FramePerfect;

internal static class Fsr4Tests
{
    private static void Check(bool ok,string reason){
        if(!ok)throw new InvalidOperationException("Fsr4Tests: "+reason);
    }

    internal static void Run(){
        Check(Fsr4Route.WantFsr4(true,true,true),"Radeon + opt-in + Xe route activates FSR");
        Check(!Fsr4Route.WantFsr4(false,true,true),"non-Radeon never selects FSR");
        Check(!Fsr4Route.WantFsr4(true,false,true),"Radeon default stays XeSS");
        Check(!Fsr4Route.WantFsr4(true,true,false),"inactive Xe route never selects FSR");

        Check(Fsr4Route.DisplayName(false,"4.1.2")=="XeSS","XeSS display name");
        Check(Fsr4Route.DisplayName(true,"")=="FSR 4 / 3.1","pending FSR provider name");
        Check(Fsr4Route.DisplayName(true,"4.1.2")=="FSR 4.1.2","FSR 4 provider version");
        Check(Fsr4Route.DisplayName(true,"3.1.5")=="FSR 3.1.5","FSR 3.1 fallback version");

        Check(Fsr4Route.PresetEngineLabel(false,true,"4.1.2",false)=="XeSS","non-Radeon preset label");
        Check(Fsr4Route.PresetEngineLabel(true,false,"",true)=="XeSS AA","Radeon XeSS AA preset label");
        Check(Fsr4Route.PresetEngineLabel(true,true,"",false)=="FSR 4 / 3.1","Radeon pending FSR preset label");
        Check(Fsr4Route.PresetEngineLabel(true,true,"4.1.2",true)=="FSR 4.1.2 AA","Radeon FSR 4 AA preset label");
        Check(Fsr4Route.PresetEngineLabel(true,true,"3.1.5",true)=="FSR 3.1.5 AA","Radeon FSR 3.1 AA preset label");

        var amd=GitHubMetadata.Embedded["GPUOpen-LibrariesAndSDKs/FidelityFX-SDK"];
        Check(amd.Files.ContainsKey("amd_fidelityfx_framegeneration_dx12.dll"),"embedded index contains FSR FG");
        Check(amd.Files.ContainsKey("amd_fidelityfx_loader_dx12.dll"),"embedded index contains FSR loader");
        Check(amd.Files.ContainsKey("amd_fidelityfx_upscaler_dx12.dll"),"embedded index contains FSR upscaler");
        Check(amd.Files["amd_fidelityfx_loader_dx12.dll"].Size is >=10000 and <100000,"FSR loader size under 100 KB accepted");

        // A stale cached/remote runtimes.json without the new FSR SR keys must fall back to Embedded.
        var dir=Directory.CreateTempSubdirectory("sodium-fsr4-index-");
        try{
            var cacheDir=Directory.CreateDirectory(Path.Combine(dir.FullName,"update-cache"));
            var root=Path.Combine(dir.FullName,"FSR4");
            string stale="{\"NVIDIA/DLSS\":{\"tag\":\"v310.5.3\",\"files\":{\"nvngx_dlss.dll\":{\"sha\":\"0123456789abcdef0123456789abcdef01234567\",\"size\":50000000}}},"+
                "\"GPUOpen-LibrariesAndSDKs/FidelityFX-SDK\":{\"tag\":\""+amd.Tag+"\",\"files\":{\"amd_fidelityfx_framegeneration_dx12.dll\":{\"sha\":\"0123456789abcdef0123456789abcdef01234567\",\"size\":29000000}}},"+
                "\"intel/xess\":{\"tag\":\"v2.1.1\",\"files\":{\"libxess.dll\":{\"sha\":\"0123456789abcdef0123456789abcdef01234567\",\"size\":70000000}}}}";
            File.WriteAllText(Path.Combine(cacheDir.FullName,"runtimes.json"),stale);
            using var http=new HttpClient();
            var (data,offline)=GitHubMetadata.Get(http,root,"GPUOpen-LibrariesAndSDKs/FidelityFX-SDK",CancellationToken.None).GetAwaiter().GetResult();
            Check(offline&&data.Files.ContainsKey("amd_fidelityfx_loader_dx12.dll")&&
                data.Files.ContainsKey("amd_fidelityfx_upscaler_dx12.dll"),
                "stale remote index falls back to embedded FSR SR entries");
        }finally{dir.Delete(true);}

        Console.WriteLine("PASS FSR 4/3.1 routing, dynamic provider labels and runtime index");
    }
}
