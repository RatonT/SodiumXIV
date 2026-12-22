using System.Text.Json;

namespace FramePerfect;

internal static class Fsr4Tests
{
    private sealed class StaleAmdIndexHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var map = new Dictionary<string, GitHubMetadata.Release>(GitHubMetadata.Embedded);
            var amd = map["GPUOpen-LibrariesAndSDKs/FidelityFX-SDK"];
            map["GPUOpen-LibrariesAndSDKs/FidelityFX-SDK"] = amd with
            {
                Files = new Dictionary<string, GitHubMetadata.Asset>
                {
                    ["amd_fidelityfx_framegeneration_dx12.dll"] = amd.Files["amd_fidelityfx_framegeneration_dx12.dll"],
                }
            };
            return Task.FromResult(new HttpResponseMessage
            {
                Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(map))
            });
        }
    }

    internal static async Task Run()
    {
        static void Check(bool ok, string reason)
        {
            if (!ok) throw new InvalidOperationException(reason);
        }

        // 1. Engine selection matrix: FSR 4/3.1 only activates on non-RTX AMD Radeon when requested.
        Check(Fsr4Route.WantFsr4(useXe: true, rtx: false, radeon: true, preferFsr4: true), "Radeon FSR 4 opt-in");
        Check(!Fsr4Route.WantFsr4(useXe: true, rtx: false, radeon: true, preferFsr4: false), "Radeon XeSS default");
        Check(!Fsr4Route.WantFsr4(useXe: false, rtx: false, radeon: true, preferFsr4: true), "requires active SR path");
        Check(!Fsr4Route.WantFsr4(useXe: true, rtx: true, radeon: false, preferFsr4: true), "never on RTX");
        Check(!Fsr4Route.WantFsr4(useXe: true, rtx: false, radeon: false, preferFsr4: true), "never on GTX/Intel");

        // 2. Virtual DLSS gate requires every safety precondition.
        Check(Fsr4Route.AllowVirtualDlss(true, true, true, true, false), "virtual DLSS enabled when all guards pass");
        Check(!Fsr4Route.AllowVirtualDlss(false, true, true, true, false), "virtual DLSS blocked without FSR 4");
        Check(!Fsr4Route.AllowVirtualDlss(true, false, true, true, false), "virtual DLSS is opt-in");
        Check(!Fsr4Route.AllowVirtualDlss(true, true, false, true, false), "virtual DLSS requires installed runtime");
        Check(!Fsr4Route.AllowVirtualDlss(true, true, true, false, false), "virtual DLSS requires verified hooks");
        Check(!Fsr4Route.AllowVirtualDlss(true, true, true, true, true), "virtual DLSS stays off once watchdog tripped");

        // 3. Virtual DLSS safety watchdog: never trips in menus/background or after first eval; trips after timeout in-world.
        var wd = new Fsr4Route.VirtualDlssWatchdog();
        Check(!wd.Observe(active: true, inWorld: false, foreground: true, nowMs: 1000), "lobby must not arm watchdog");
        Check(!wd.Observe(active: true, inWorld: false, foreground: true, nowMs: 20000), "lobby must not trip watchdog");
        Check(!wd.Observe(active: true, inWorld: true, foreground: false, nowMs: 21000), "background must not arm watchdog");
        Check(!wd.Observe(active: true, inWorld: true, foreground: true, nowMs: 30000), "first in-world tick arms");
        Check(!wd.Observe(active: true, inWorld: true, foreground: true, nowMs: 37999), "must not trip before 8s");
        Check(wd.Observe(active: true, inWorld: true, foreground: true, nowMs: 38000) && wd.Tripped, "trips after 8s with zero evals");
        Check(!wd.Observe(active: true, inWorld: true, foreground: true, nowMs: 50000), "trip transition fires once");
        wd.Reset();
        Check(!wd.Tripped, "reset clears tripped flag");
        Check(!wd.Observe(active: true, inWorld: true, foreground: true, nowMs: 60000), "re-arms after reset");
        wd.OnEval();
        Check(!wd.Observe(active: true, inWorld: true, foreground: true, nowMs: 90000) && !wd.Tripped, "never trips after successful eval");

        // 4. Preset preview & dynamic RDNA 4 / RDNA 2-3 version naming.
        Check(Fsr4Route.DisplayName(null) == "FSR 4" && Fsr4Route.DisplayName("") == "FSR 4", "default FSR name");
        Check(Fsr4Route.DisplayName("4.1.2") == "FSR 4.1.2" && Fsr4Route.DisplayName("3.1.5") == "FSR 3.1.5", "provider version name");
        Check(Fsr4Route.PresetEngineLabel(false, false, true, false, false, "4.1.2") == "FSR 4.1.2", "RDNA4 scaled");
        Check(Fsr4Route.PresetEngineLabel(false, false, true, true, true, "4.1.2") == "FSR 4.1.2 AA · DLSS 通道", "RDNA4 AA virtual DLSS");
        Check(Fsr4Route.PresetEngineLabel(false, false, true, false, true, "3.1.5") == "FSR 3.1.5 AA", "RDNA2/3 AA label");
        Check(Fsr4Route.PresetEngineLabel(false, false, false, false, false, null) == "XeSS", "XeSS label");
        Check(Fsr4Route.PresetEngineLabel(true, true, true, true, true, "4.1.2") == "XeSS AA", "RTX forced XeSS never displays FSR");

        // 5. Embedded FidelityFX SDK runtime index includes loader + upscaler and survives stale remote index.
        var amd = GitHubMetadata.Embedded["GPUOpen-LibrariesAndSDKs/FidelityFX-SDK"];
        foreach (var file in new[] { "amd_fidelityfx_framegeneration_dx12.dll", "amd_fidelityfx_loader_dx12.dll", "amd_fidelityfx_upscaler_dx12.dll" })
            Check(amd.Files.TryGetValue(file, out var asset) && asset.Sha.Length == 40 && asset.Size > 10000, "embedded AMD asset " + file);

        var temp = Directory.CreateTempSubdirectory();
        try
        {
            using var http = new HttpClient(new StaleAmdIndexHandler());
            var root = Path.Combine(temp.FullName, "FSR4");
            var (release, offline) = await GitHubMetadata.Get(http, root, "GPUOpen-LibrariesAndSDKs/FidelityFX-SDK", CancellationToken.None);
            Check(offline && release.Files.ContainsKey("amd_fidelityfx_loader_dx12.dll") &&
                  release.Files.ContainsKey("amd_fidelityfx_upscaler_dx12.dll"), "fallback to embedded when remote lacks FSR 4 files");
        }
        finally { temp.Delete(true); }

        Console.WriteLine("PASS FSR 4/3.1 routing, virtual DLSS watchdog, RDNA2/3 labels and FidelityFX runtime index");
    }
}
