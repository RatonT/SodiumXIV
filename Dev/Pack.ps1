param(
    [ValidatePattern('^v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$')]
    [string]$ReleaseTag,
    [switch]$WithSodiumLight
)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$options = @()
$package = 'SodiumXIV'
$env:PYTHONUTF8 = '1'
if ($ReleaseTag) { $WithSodiumLight = $true }
if ($WithSodiumLight) {
    python (Join-Path $root '../tools/SodiumLightPanel/build.py')
    if ($LASTEXITCODE -ne 0) { throw 'Lightwarden controller build failed' }
    & (Join-Path $root 'SodiumLight\build.cmd')
    if ($LASTEXITCODE -ne 0) { throw 'SodiumLight build failed' }
    $options += '-p:WithSodiumLight=true'
    if (!$ReleaseTag -and !$env:GITHUB_ACTIONS) { $package = 'SodiumXIV-Light' }
} else {
    & (Join-Path $root 'SodiumLight\build.cmd') controls-only
    if ($LASTEXITCODE -ne 0) { throw 'Light controls build failed' }
    $options += '-p:WithLightControls=true'
}
if ($env:DALAMUD_LIB_PATH) { $options += "-p:DalamudLibPath=$env:DALAMUD_LIB_PATH" }
else { $env:DALAMUD_HOME = Join-Path $env:APPDATA 'XIVLauncherCN\addon\Hooks\dev' }
if ($ReleaseTag) { $options += "-p:Version=$($ReleaseTag.Substring(1)).0" }
dotnet build (Join-Path $root 'SodiumXIV.csproj') -c Release @options
if ($LASTEXITCODE -ne 0) { throw '编译失败' }

$stage = Join-Path $root "bin\Release\$package"
if (Test-Path -LiteralPath $stage) {
    $directory = Get-Item -LiteralPath $stage -Force
    if ($directory.FullName -ne [IO.Path]::GetFullPath($stage) -or $directory.LinkType) { throw 'Unexpected package staging path' }
    Remove-Item -LiteralPath $directory.FullName -Recurse -Force
}
New-Item -ItemType Directory -Force $stage | Out-Null
foreach ($name in 'SodiumXIV.dll', 'SodiumXIV.json', 'SodiumXIV.deps.json') {
    Copy-Item (Join-Path $root "bin\Release\$name") $stage
}

$dllVersion = [Reflection.AssemblyName]::GetAssemblyName("$stage\SodiumXIV.dll").Version
$tag = "v$($dllVersion.ToString(3))"
$entry = Get-Content -LiteralPath "$stage\SodiumXIV.json" -Raw | ConvertFrom-Json
if ($entry.InternalName -cne 'SodiumXIV' -or $entry.AssemblyVersion -cne $dllVersion.ToString() -or
    $entry.RepoUrl -cne 'https://github.com/FirstMelody/SodiumXIV' -or ($ReleaseTag -and $ReleaseTag -cne $tag)) {
    throw 'Manifest, DLL and release tag do not agree.'
}

# Native bridges: the plugin copies these from its own folder into pluginConfigs on first load.
$native = Join-Path $root 'obj\FsrCheck'
$amd = 'amd_fidelityfx_framegeneration_dx12.dll'
if ((Get-FileHash (Join-Path $native $amd)).Hash -ne 'E6843252F58B0341A0D80F6A20BC0D840643EE95BC48C22CAC08745344577BB6') { throw 'AMD 文件校验失败' }
$fgHash = (Get-FileHash (Join-Path $native 'FpFg.dll')).Hash
$fg = Join-Path $stage 'FSR'
New-Item -ItemType Directory -Force $fg | Out-Null
Copy-Item (Join-Path $native 'FpFg.dll') (Join-Path $fg "$fgHash.dll")
Set-Content (Join-Path $fg 'bridge.sha256') $fgHash

$hostDll = Join-Path $native 'SodiumStreamlineHost.dll'
if (!(Test-Path -LiteralPath $hostDll)) { throw '请先运行 FsrCheck\BuildBridge.cmd build-only dlssg' }
$hostHash = (Get-FileHash -LiteralPath $hostDll).Hash
$hostDir = New-Item -ItemType Directory -Force (Join-Path $stage 'Streamline')
Copy-Item -LiteralPath $hostDll -Destination (Join-Path $hostDir "$hostHash.dll")
Set-Content -LiteralPath (Join-Path $hostDir 'bridge.sha256') -Value $hostHash

$xe = Join-Path $root 'obj\XeSS'
$xeDll = Join-Path $xe 'bin\libxess.dll'
if ((Get-FileHash $xeDll).Hash -ne '251659DD84A3E84DE67C886A4186E01F3ECA49B00641906FE38BB6B807E5D5B7') { throw 'XeSS 校验失败' }
$xeHash = (Get-FileHash (Join-Path $xe 'FpXe.dll')).Hash
$xeDest = Join-Path $stage 'XeSS'
New-Item -ItemType Directory -Force $xeDest | Out-Null
Copy-Item (Join-Path $xe 'LICENSE.txt') $xeDest
Copy-Item (Join-Path $xe 'FpXe.dll') (Join-Path $xeDest "$xeHash.dll")
Set-Content (Join-Path $xeDest 'bridge.sha256') $xeHash

$dlssgDll = Join-Path $root 'obj\DlssG\SodiumDlssg.dll'
if (!(Test-Path $dlssgDll)) { throw '缺少 SodiumDlssg.dll，请先运行 DlssG\Native\Build.ps1' }
$dlssgDest = Join-Path $stage 'DLSSG'
New-Item -ItemType Directory -Force $dlssgDest | Out-Null
Copy-Item $dlssgDll (Join-Path $dlssgDest 'SodiumDlssg.dll')

foreach($item in @{
    'libxess_fg.dll'='EC5E0C65E075570C6EDE72618BB666D0BE0C2E10B2EA9762C0FE8CB8E375AB27'
    'libxell.dll'='D2030DCD694FDA8F2EC7E044B13E6DB8F0B56D4BA9113A5EFAD334E3F3DED8C7'
}.GetEnumerator()){
    $path=Join-Path "$xe\bin" $item.Key
    if((Get-FileHash $path).Hash -ne $item.Value){throw "Intel runtime mismatch"}
}
Copy-Item "$root\AMD-LICENSE.md" $fg
Copy-Item "$root\XeMfg\LICENSE" "$fg\XeMFG-LICENSE.txt"
Copy-Item "$root\FsrCheck\ANTILAG-LICENSE.txt" $fg
Copy-Item "$root\..\assets\icon.png" $stage
Copy-Item "$root\..\README.md" $stage
Copy-Item "$root\..\assets\NR\SodiumNR-Notices.txt" $stage
$zip = Join-Path $root "bin\Release\$package.zip"
if ($WithSodiumLight) {
    Copy-Item "$root\obj\SodiumLight\SodiumLight-Notices.txt" $stage
    Copy-Item "$root\obj\SodiumLight\SodiumLightPanel-source.zip" $stage
    Copy-Item "$root\..\tools\SodiumLightPanel\NOTICE.txt" "$stage\Lightwarden-Notice.txt"
    Copy-Item "$root\SodiumLight\SodiumLight.md" $stage
} else {
    Copy-Item "$root\obj\SodiumLight\reshade\LICENSE.md" "$stage\ReShade-SDK-LICENSE.md"
}
$forbidden=@($amd,'amd_fidelityfx_loader_dx12.dll','amd_fidelityfx_upscaler_dx12.dll','nvngx_dlss.dll','libxess.dll','libxess_fg.dll','libxell.dll')
if(Get-ChildItem $stage -Recurse -File | Where-Object Name -In $forbidden){throw "Vendor runtime found in plugin package"}
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip -Force
& (Join-Path $root "../scripts/check-package.ps1") -Path $zip
"已打包 $zip（$([math]::Round((Get-Item $zip).Length / 1MB, 1)) MB）"

if ($package -eq 'SodiumXIV-Light') { return }
$url = "$($entry.RepoUrl)/releases/download/$tag/SodiumXIV.zip"
$entry | Add-Member -NotePropertyMembers @{
    DownloadLinkInstall = $url
    DownloadLinkUpdate = $url
    IsHide = $false
    IsTestingExclusive = $false
    LastUpdate = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
}
ConvertTo-Json -InputObject @($entry) -Depth 16 | Set-Content "$root\bin\Release\repo.json" -Encoding utf8NoBOM
