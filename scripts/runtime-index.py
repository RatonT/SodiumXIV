"""Collect only the release metadata used by the plugin. Run from repo root."""
import hashlib
import io
import json
import sys
import urllib.request
import zipfile
import re
import subprocess
from pathlib import Path

def api(path):
    return json.loads(subprocess.check_output(["gh", "api", "repos/" + path]))

def collect(repo, prefix, names):
    tag = api(repo + "/releases/latest")["tag_name"]
    if not re.fullmatch(r"v?[0-9]+(?:[.][0-9]+){1,3}", tag):
        raise ValueError(tag)
    tree = api(f"{repo}/git/trees/{tag}?recursive=1")
    entries = {item["path"]: item for item in tree["tree"] if item["type"] == "blob"}
    files = {}
    for name in names:
        item = entries[prefix + name]
        if not re.fullmatch("[0-9a-f]{40}", item["sha"]) or not 10000 < item["size"] < 268435456:
            raise ValueError(name)
        files[name] = {k: item[k] for k in ("sha", "size")}
    return {"tag": tag, "files": files}

LW = "hbyunjoe/FFXIV-Lightwarden"
NR = "FirstMelody/SodiumNR"
MODELS = "FirstMelody/SodiumXIV"
NATIVE = "RankFTW/rhi-repo"
EFFECTS = "Bloom Diffusion DoF Finish Grade Halation Lens LensFlare Light MotionBlur Tonemap".split()
RESOURCES = ["Lightwarden.addon64", "reshade-shaders/Textures/Lightwarden_LUT.png",
             "reshade-shaders/Textures/Lightwarden_LensDirt.png"] + [
    f"reshade-shaders/Shaders/Lightwarden_{name}.fx" for name in EFFECTS]


def version(tag):
    if not re.fullmatch(r"v?\d+(?:\.\d+){1,3}", tag):
        raise ValueError(tag)
    parts = tuple(map(int, tag.lstrip("v").split(".")))
    return parts + (0,) * (4 - len(parts))


def digest(data):
    return {"sha": hashlib.sha256(data).hexdigest(), "size": len(data)}


def asset(release, name):
    item = next(a for a in release["assets"] if a["name"] == name)
    check = item.get("digest") or ""
    if not re.fullmatch(r"sha256:[0-9a-f]{64}", check) or not 0 < item["size"] <= 512 * 1024**2:
        raise ValueError(name)
    return {"sha": check[7:], "size": item["size"]}


def download(repo, release, name):
    expected = asset(release, name)
    url = f"https://github.com/{repo}/releases/download/{release['tag_name']}/{name}"
    with urllib.request.urlopen(url, timeout=90) as response:
        data = response.read(expected["size"] + 1)
    if digest(data) != expected:
        raise ValueError(name)
    return data


def unpack(data, prefix, names):
    files = {}
    with zipfile.ZipFile(io.BytesIO(data)) as z:
        for name in names:
            item = z.getinfo(prefix + name)
            if not 0 < item.file_size <= 512 * 1024**2:
                raise ValueError(name)
            files[Path(name).name] = digest(z.read(item))
    return files


def light(current):
    release = api(LW + "/releases/latest")
    tag = release["tag_name"]
    if version(tag) <= version(current["tag"]):
        return current
    v = tag.removeprefix("v")
    if not re.fullmatch(r"v\d+\.\d+\.\d+(?:\.\d+)?", tag):
        raise ValueError(tag)
    name = f"Lightwarden-{v}.zip"
    files = {key: asset(release, key) for key in (name, "latest.zip")}
    files.update(unpack(download(LW, release, name), f"Lightwarden-{v}/game folder/", RESOURCES))
    with zipfile.ZipFile(io.BytesIO(download(LW, release, "latest.zip"))) as z:
        if json.loads(z.read("Lightwarden.json"))["AssemblyVersion"] != v:
            raise ValueError("Lightwarden renderer and plugin versions differ")
    # Only drive renderers with a compatible shared-memory layout.
    source = download(LW, release, f"Lightwarden-{v}-plugin-source.zip")
    with zipfile.ZipFile(io.BytesIO(source)) as z:
        layout = digest(z.read("plugin/SharedLayout.g.cs").replace(b"\r\n", b"\n"))["sha"]
    if layout != current["layout"]:
        raise ValueError("New Lightwarden layout requires a panel update")
    return {"tag": tag, "layout": layout, "files": files}


def bridge(current):
    releases = api(NR + "/releases?per_page=30")
    for r in releases:
        tag = r["tag_name"]
        if r["draft"] or r["prerelease"] or not re.fullmatch(r"v\d+\.\d+\.\d+", tag):
            continue
        if version(tag) > version(current["tag"]):
            current = {"tag": tag, "files": {"SodiumNR.dll": asset(r, "SodiumNR.dll")}}
    return current


def native(current):
    releases = api(NATIVE + "/releases?per_page=100")
    for r in releases:
        found = re.fullmatch(r"dlssnr-(\d+\.\d+\.\d+)-nvidia", r["tag_name"])
        if not found or r["draft"] or r["prerelease"] or version(found[1]) <= version(current["tag"]):
            continue
        name = f"nvngx_dlssnr_{found[1]}-nvidia.zip"
        files = {name: asset(r, name)}
        files.update(unpack(download(NATIVE, r, name), "", ["nvngx_dlssnr.dll"]))
        current = {"tag": "v" + found[1], "files": files}
    return current


def fp16(current):
    for r in api(MODELS + "/releases?per_page=100"):
        if r["draft"] or r["prerelease"] or not re.fullmatch(r"v\d+\.\d+\.\d+", r["tag_name"]):
            continue
        for a in r["assets"]:
            found = re.fullmatch(r"nvngx_dlssnr-fp16-(\d+\.\d+\.\d+)-unsigned.dll", a["name"])
            if not found or version(found[1]) <= version(current["tag"]):
                continue
            files = {key: asset(r, key) for key in (a["name"], "SodiumNR-Notices.txt")}
            current = {"tag": "v" + found[1], "release": r["tag_name"], "files": files}
    return current


def main():
    path = Path("runtimes.json")
    index = json.loads(path.read_text(encoding="utf-8"))
    sources = {
        "NVIDIA/DLSS": lambda _: collect("NVIDIA/DLSS", "lib/Windows_x86_64/rel/", ["nvngx_dlss.dll"]),
        "GPUOpen-LibrariesAndSDKs/FidelityFX-SDK": lambda _: collect("GPUOpen-LibrariesAndSDKs/FidelityFX-SDK", "Kits/FidelityFX/signedbin/", ["amd_fidelityfx_framegeneration_dx12.dll", "amd_fidelityfx_loader_dx12.dll", "amd_fidelityfx_upscaler_dx12.dll"]),
        "intel/xess": lambda _: collect("intel/xess", "bin/", ["libxess.dll", "libxess_fg.dll", "libxell.dll"]),
        NR: bridge, NATIVE: native, MODELS: fp16, LW: light,
    }
    for repo, refresh in sources.items():
        try:
            candidate = refresh(index[repo])
            if version(candidate["tag"]) >= version(index[repo]["tag"]):
                index[repo] = candidate
        except Exception as e:
            print(f"::warning::Keeping {repo} at {index[repo]['tag']} ({e})", file=sys.stderr)
    path.write_text(json.dumps(index, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
