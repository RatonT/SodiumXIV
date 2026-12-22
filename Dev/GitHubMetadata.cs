using System.Text.Json;
using System.Text.Json.Serialization;

namespace FramePerfect;

// Keep the catalog metadata in the plugin load context. Reflection caches for
// Release and Asset would otherwise retain the assembly after a hot reload.
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive=true)]
[JsonSerializable(typeof(Dictionary<string,GitHubMetadata.Release>),TypeInfoPropertyName="Index")]
internal partial class RuntimeIndexJson : JsonSerializerContext { }

internal static class GitHubMetadata
{
    private const string Url="https://raw.githubusercontent.com/FirstMelody/SodiumXIV/main/runtimes.json";
    internal sealed record Asset(string Sha,long Size);
    internal sealed record Release(string Tag,Dictionary<string,Asset> Files,string? Layout=null,
        [property:JsonPropertyName("release")]string? ReleaseTag=null);
    private static Dictionary<string,Release> Parse(byte[] data){
        var map=JsonSerializer.Deserialize(data,RuntimeIndexJson.Default.Index)??throw new JsonException();
        foreach(var repo in new[]{"NVIDIA/DLSS","GPUOpen-LibrariesAndSDKs/FidelityFX-SDK","intel/xess"}){
            if(!map.TryGetValue(repo,out var entry)||entry?.Tag is not {Length:>0} tag||
                !Version.TryParse(tag.TrimStart('v'),out var version)||tag!="v"+version&&tag!=version.ToString()||
                entry.Files==null||entry.Files.Count==0||entry.Files.Values.Any(a=>a?.Sha is not {Length:40}||
                !a.Sha.All(Uri.IsHexDigit)||a.Size is <10000 or >268435456))throw new JsonException();
        }
        return map;
    }
    internal static readonly Dictionary<string,Release> Embedded=LoadEmbedded();
    private static Dictionary<string,Release> LoadEmbedded(){
        using var stream=typeof(GitHubMetadata).Assembly.GetManifestResourceStream("runtimes.json")!;
        using var buffer=new MemoryStream();
        stream.CopyTo(buffer);
        return Parse(buffer.ToArray());
    }
    // Do not let a malformed "higher" section evict a usable cached
    // release. The embedded catalog is the minimum for each optional source.
    private static Dictionary<string,Release> CheckedIndex(byte[] data){
        var map=Parse(data);
        var accepted=RuntimeCatalog.Read(map,RuntimeCatalog.Bundled);
        void Keep(string repo,string version){
            if(!map.TryGetValue(repo,out var entry)||entry?.Tag!="v"+version||entry.Tag==Embedded[repo].Tag)
                map[repo]=Embedded[repo];
        }
        Keep(RuntimeCatalog.BridgeRepo,accepted.Nr.Bridge.Version);
        Keep(RuntimeCatalog.NativeRepo,accepted.Nr.Native.Version);
        Keep(RuntimeCatalog.Fp16Repo,accepted.Nr.Fp16.Version);
        Keep(RuntimeCatalog.LightRepo,accepted.Light.Version);
        return map;
    }
    internal static RuntimeCatalog LocalCatalog(string dir){
        var path=Path.Combine(dir,"update-cache","runtimes.json");
        try{
            if(File.Exists(path)&&new FileInfo(path).Length<=262144)
                return RuntimeCatalog.Read(Parse(File.ReadAllBytes(path)),RuntimeCatalog.Bundled);
        }catch(Exception e) when(e is JsonException or IOException or UnauthorizedAccessException){}
        return RuntimeCatalog.Bundled;
    }
    internal static async Task<(Release Data,bool Offline)> Get(HttpClient client,string root,string repo,CancellationToken ct){
        var (map,offline)=await Index(client,root,ct);
        var entry=map[repo];
        if(Embedded.TryGetValue(repo,out var floor)&&
            (RuntimeCatalog.Older(entry.Tag.TrimStart('v'),floor.Tag.TrimStart('v'))||
             (entry.Tag==floor.Tag&&floor.Files.Keys.Any(k=>!entry.Files.ContainsKey(k)))))
            return (floor,true);
        return (entry,offline);
    }
    internal static async Task<(Dictionary<string,Release> Data,bool Offline)> Index(HttpClient client,string root,CancellationToken ct)
    {
        string dir=Path.Combine(Path.GetDirectoryName(root)!,"update-cache");
        string file=Path.Combine(dir,"runtimes.json"),retry=Path.Combine(dir,"index-retry.txt");
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        Dictionary<string,Release>? cached=null;
        try{
            Directory.CreateDirectory(dir);
            using var gate=await Acquire(Path.Combine(dir,"check.lock"),timeout.Token);
            if(File.Exists(file)&&new FileInfo(file).Length<=262144){
                try{cached=CheckedIndex(await File.ReadAllBytesAsync(file,timeout.Token));}
                catch(JsonException){}
                if(cached!=null&&DateTime.UtcNow-File.GetLastWriteTimeUtc(file)<TimeSpan.FromHours(6))
                    return (cached,false);
            }
            if(DateTime.UtcNow-File.GetLastWriteTimeUtc(retry)>=TimeSpan.FromMinutes(10)){
                // Share a short failure cooldown across all runtime checks and game processes.
                await File.WriteAllTextAsync(retry,"",timeout.Token);
                using var request=new HttpRequestMessage(HttpMethod.Get,Url);
                request.Headers.Accept.ParseAdd("application/json");
                using var response=await client.SendAsync(request,timeout.Token);
                response.EnsureSuccessStatusCode();
                var bytes=await response.Content.ReadAsByteArrayAsync(timeout.Token);
                if(bytes.Length>262144)throw new JsonException();
                var index=CheckedIndex(bytes);
                if(cached!=null)foreach(var (name,old) in cached){
                    if(old?.Tag==null)continue;
                    if(!index.TryGetValue(name,out var remote)||remote?.Tag==null||
                        RuntimeCatalog.Newer(old.Tag.TrimStart('v'),remote.Tag.TrimStart('v')))index[name]=old;
                }
                bytes=JsonSerializer.SerializeToUtf8Bytes(index,RuntimeIndexJson.Default.Index);
                await File.WriteAllBytesAsync(file+".tmp",bytes,timeout.Token);
                File.Move(file+".tmp",file,true);
                File.Delete(retry);
                return (index,false);
            }
        }catch(Exception ex) when(!ct.IsCancellationRequested&&ex is IOException or HttpRequestException or JsonException or UnauthorizedAccessException or OperationCanceledException){}
        ct.ThrowIfCancellationRequested();
        return (cached??Embedded,true);
    }
    private static async Task<FileStream> Acquire(string path,CancellationToken ct){
        while(true){
            ct.ThrowIfCancellationRequested();
            try{return new FileStream(path,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);}
            catch(IOException ex) when((ex.HResult&0xffff)==32){await Task.Delay(150,ct);}
        }
    }
}
