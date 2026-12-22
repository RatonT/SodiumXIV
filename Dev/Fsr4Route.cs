namespace FramePerfect;

internal static class Fsr4Route
{
    internal static bool WantFsr4(bool radeon,bool preferFsr4,bool useXe)=>
        radeon&&preferFsr4&&useXe;

    internal static string DisplayName(bool useFsr4,string providerVersion)=>
        !useFsr4?"XeSS":
        providerVersion.Length>0?"FSR "+providerVersion:"FSR 4 / 3.1";

    internal static string PresetEngineLabel(bool radeon,bool useFsr4,string providerVersion,bool aa){
        if(!radeon||!useFsr4)return aa?"XeSS AA":"XeSS";
        string name=providerVersion.Length>0?"FSR "+providerVersion:"FSR 4 / 3.1";
        return aa?name+" AA":name;
    }
}
