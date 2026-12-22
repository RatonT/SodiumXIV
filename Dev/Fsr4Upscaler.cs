using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.D3D11_BIND_FLAG;
using static TerraFX.Interop.DirectX.D3D11_CREATE_DEVICE_FLAG;
using static TerraFX.Interop.DirectX.D3D11_RESOURCE_MISC_FLAG;
using static TerraFX.Interop.DirectX.D3D11_RTV_DIMENSION;
using static TerraFX.Interop.DirectX.D3D_SRV_DIMENSION;
using static TerraFX.Interop.DirectX.D3D11_UAV_DIMENSION;
using static TerraFX.Interop.DirectX.D3D11_USAGE;
using static TerraFX.Interop.DirectX.D3D12_COMMAND_LIST_TYPE;
using static TerraFX.Interop.DirectX.D3D12_FENCE_FLAGS;
using static TerraFX.Interop.DirectX.D3D12_RESOURCE_BARRIER_TYPE;
using static TerraFX.Interop.DirectX.D3D12_RESOURCE_STATES;
using static TerraFX.Interop.DirectX.D3D_FEATURE_LEVEL;
using static TerraFX.Interop.DirectX.DirectX;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;

namespace FramePerfect;

/// <summary>
/// Pure-C# D3D11 -> D3D12 -> AMD FidelityFX FSR 4 (Upscaler 4.x) backend.
/// Mirrors Dev/Xe/Xe.cpp's shared-texture, bidirectional-fence, non-stalling
/// pipeline using TerraFX.Interop.DirectX and AMD's signed FidelityFX SDK v2.4.0 DLLs.
/// </summary>
internal sealed unsafe class Fsr4Upscaler(Action<string> log) : IDisposable
{
    internal const string LoaderDll = "amd_fidelityfx_loader_dx12.dll";
    internal const string UpscalerDll = "amd_fidelityfx_upscaler_dx12.dll";
    private const uint LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR = 0x00000100;
    private const uint LOAD_LIBRARY_SEARCH_DEFAULT_DIRS = 0x00001000;
    private const uint GENERIC_ALL = 0x10000000;
    private const uint DXGI_SHARED_RESOURCE_READ = 0x80000000;
    private const uint DXGI_SHARED_RESOURCE_WRITE = 1;

    private const ulong FFX_API_QUERY_DESC_TYPE_GET_PROVIDER_VERSION = 6UL;
    private const ulong FFX_API_CREATE_CONTEXT_DESC_TYPE_BACKEND_DX12 = 0x00000002UL;
    private const ulong FFX_API_CREATE_CONTEXT_DESC_TYPE_UPSCALE = 0x00010000UL;
    private const ulong FFX_API_DISPATCH_DESC_TYPE_UPSCALE = 0x00010001UL;
    private const ulong FFX_API_CREATE_CONTEXT_DESC_TYPE_UPSCALE_VERSION = 0x0001000BUL;
    private const uint FFX_UPSCALER_VERSION = (4u << 22) | (1u << 12) | 2u;

    private const uint FFX_UPSCALE_ENABLE_HIGH_DYNAMIC_RANGE = 1u << 0;
    private const uint FFX_UPSCALE_ENABLE_DEPTH_INVERTED = 1u << 3;
    private const uint FFX_UPSCALE_ENABLE_AUTO_EXPOSURE = 1u << 5;
    private const uint FFX_UPSCALE_ENABLE_DYNAMIC_RESOLUTION = 1u << 6;
    private const uint FFX_UPSCALE_ENABLE_NON_LINEAR_COLORSPACE = 1u << 8;
    private const uint FFX_UPSCALE_FLAG_NON_LINEAR_COLOR_SRGB = 1u << 1;

    private const uint FFX_API_RESOURCE_STATE_UNORDERED_ACCESS = 1u << 1;
    private const uint FFX_API_RESOURCE_STATE_COMPUTE_READ = 1u << 2;
    private const uint FFX_API_RESOURCE_USAGE_READ_ONLY = 0u;
    private const uint FFX_API_RESOURCE_USAGE_UAV = 1u << 1;
    private const uint FFX_API_RESOURCE_TYPE_TEXTURE2D = 2u;

    private const uint FFX_API_SURFACE_FORMAT_R16G16B16A16_FLOAT = 4u;
    private const uint FFX_API_SURFACE_FORMAT_R16G16_FLOAT = 18u;
    private const uint FFX_API_SURFACE_FORMAT_R32_FLOAT = 28u;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint LoadLibraryExW(string lpLibFileName, nint hFile, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeLibrary(nint hLibModule);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateEventW(nint attrs, bool manualReset, bool initialState, nint name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(nint handle, uint ms);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct ffxApiHeader { public ulong type; public ffxApiHeader* pNext; }

    [StructLayout(LayoutKind.Sequential)]
    private struct FfxApiDimensions2D { public uint width, height; }

    [StructLayout(LayoutKind.Sequential)]
    private struct FfxApiFloatCoords2D { public float x, y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct FfxApiResourceDescription
    {
        public uint type, format, width, height, depth, mipCount, flags, usage;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FfxApiResource
    {
        public void* resource;
        public FfxApiResourceDescription description;
        public uint state;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ffxQueryGetProviderVersion
    {
        public ffxApiHeader header;
        public ulong versionId;
        public byte* versionName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ffxCreateBackendDX12Desc
    {
        public ffxApiHeader header;
        public void* device;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ffxCreateContextDescUpscale
    {
        public ffxApiHeader header;
        public uint flags;
        public FfxApiDimensions2D maxRenderSize;
        public FfxApiDimensions2D maxUpscaleSize;
        public delegate* unmanaged[Cdecl]<uint, char*, void> fpMessage;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ffxCreateContextDescUpscaleVersion
    {
        public ffxApiHeader header;
        public uint version;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ffxDispatchDescUpscale
    {
        public ffxApiHeader header;
        public void* commandList;
        public FfxApiResource color;
        public FfxApiResource depth;
        public FfxApiResource motionVectors;
        public FfxApiResource exposure;
        public FfxApiResource reactive;
        public FfxApiResource transparencyAndComposition;
        public FfxApiResource output;
        public FfxApiFloatCoords2D jitterOffset;
        public FfxApiFloatCoords2D motionVectorScale;
        public FfxApiDimensions2D renderSize;
        public FfxApiDimensions2D upscaleSize;
        public byte enableSharpening;
        public float sharpness;
        public float frameTimeDelta;
        public float preExposure;
        public byte reset;
        public float cameraNear;
        public float cameraFar;
        public float cameraFovAngleVertical;
        public float viewSpaceToMetersFactor;
        public uint flags;
    }

    private readonly record struct Layout(uint W, uint H, DXGI_FORMAT Color, DXGI_FORMAT Output);

    private static FfxApiResource Wrap2D(ID3D12Resource* res, uint w, uint h, uint ffxFmt, uint state, bool uav) => new()
    {
        resource = res,
        state = state,
        description = new FfxApiResourceDescription
        {
            type = FFX_API_RESOURCE_TYPE_TEXTURE2D,
            format = ffxFmt,
            width = w,
            height = h,
            depth = 1,
            mipCount = 1,
            flags = 0,
            usage = uav ? FFX_API_RESOURCE_USAGE_UAV : FFX_API_RESOURCE_USAGE_READ_ONLY,
        },
    };

    private static bool AllowedFormat(DXGI_FORMAT f) =>
        f is DXGI_FORMAT_R16G16B16A16_FLOAT or DXGI_FORMAT_R11G11B10_FLOAT
            or DXGI_FORMAT_R8G8B8A8_UNORM or DXGI_FORMAT_R10G10B10A2_UNORM
            or DXGI_FORMAT_B8G8R8A8_UNORM or DXGI_FORMAT_B8G8R8X8_UNORM;

    private static bool IsLdr(DXGI_FORMAT f) =>
        f is DXGI_FORMAT_R8G8B8A8_UNORM or DXGI_FORMAT_B8G8R8A8_UNORM
            or DXGI_FORMAT_B8G8R8X8_UNORM or DXGI_FORMAT_R10G10B10A2_UNORM;

    private static DXGI_FORMAT EasuFormat(DXGI_FORMAT f) => f switch
    {
        DXGI_FORMAT_R16G16B16A16_TYPELESS => DXGI_FORMAT_R16G16B16A16_FLOAT,
        DXGI_FORMAT_R10G10B10A2_TYPELESS => DXGI_FORMAT_R10G10B10A2_UNORM,
        DXGI_FORMAT_R8G8B8A8_TYPELESS or DXGI_FORMAT_R8G8B8A8_UNORM_SRGB => DXGI_FORMAT_R8G8B8A8_UNORM,
        DXGI_FORMAT_B8G8R8A8_TYPELESS or DXGI_FORMAT_B8G8R8A8_UNORM_SRGB => DXGI_FORMAT_B8G8R8A8_UNORM,
        DXGI_FORMAT_B8G8R8X8_TYPELESS or DXGI_FORMAT_B8G8R8X8_UNORM_SRGB => DXGI_FORMAT_B8G8R8X8_UNORM,
        _ => f,
    };

    private static bool SceneOrigin(D3D11_VIEWPORT vp) =>
        vp.TopLeftX == vp.TopLeftY && (vp.TopLeftX == 0f || vp.TopLeftX == 0.5f);

    private static bool SceneView(D3D11_VIEWPORT vp, uint w, uint h) =>
        SceneOrigin(vp) && vp.Width == w && vp.Height == h;

    private static D3D12_RESOURCE_BARRIER Transition(ID3D12Resource* res, D3D12_RESOURCE_STATES before, D3D12_RESOURCE_STATES after)
    {
        var b = new D3D12_RESOURCE_BARRIER { Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION };
        b.Transition.pResource = res;
        b.Transition.Subresource = 0;
        b.Transition.StateBefore = before;
        b.Transition.StateAfter = after;
        return b;
    }

    private sealed class Session
    {
        public readonly Layout Size;
        public readonly string Dir;
        public readonly Action<string> Log;
        public readonly ManualResetEventSlim Stop = new(false);

        public ID3D11Device5* Dev11;
        public ID3D11DeviceContext4* Ctx11;
        public ID3D12Device* Dev12;
        public ID3D12CommandQueue* Queue12;
        public ID3D12GraphicsCommandList* Cmd12;
        public readonly ID3D12CommandAllocator*[] Alloc = new ID3D12CommandAllocator*[3];
        public ID3D12Fence* Timeline12;
        public ID3D11Fence* Sync11;

        public readonly ID3D11Texture2D*[] ImgTex11 = new ID3D11Texture2D*[4];
        public readonly ID3D12Resource*[] ImgRes12 = new ID3D12Resource*[4];
        public readonly ID3D11ShaderResourceView*[] ImgSrv = new ID3D11ShaderResourceView*[4];
        public readonly ID3D11UnorderedAccessView*[] ImgUav = new ID3D11UnorderedAccessView*[4];

        public ID3D11Texture2D* SrcTex;
        public ID3D11Texture2D* DepthTex;
        public ID3D11Texture2D* DestTex;
        public ID3D11CommandList* PrepareList;
        public ID3D11CommandList* FinishList;

        public nint UpscalerMod;
        public nint LoaderMod;
        public void* FfxCtx;
        public delegate* unmanaged[Cdecl]<void**, ffxApiHeader*, void*, uint> FfxCreate;
        public delegate* unmanaged[Cdecl]<void**, void*, uint> FfxDestroy;
        public delegate* unmanaged[Cdecl]<void**, ffxApiHeader*, uint> FfxQuery;
        public delegate* unmanaged[Cdecl]<void**, ffxApiHeader*, uint> FfxDispatch;

        public volatile int Status = 1; // 1 = initializing, 0 = ready, <0 = error
        public volatile string ProviderVersion = "";
        public ulong Frame;
        public uint PrevW, PrevH;
        public bool Discontinuity = true;
        public bool LdrInput;
        public long LastTick;

        public Session(string dir, Layout size, ID3D11Device5* dev11, ID3D11DeviceContext4* ctx11, Action<string> log)
        {
            Dir = dir;
            Size = size;
            Dev11 = dev11;
            Ctx11 = ctx11;
            Log = log;
            Dev11->AddRef();
            Ctx11->AddRef();
            LdrInput = IsLdr(size.Color);
        }

        public void Start()
        {
            var thread = new Thread(Worker) { IsBackground = true, Name = "SodiumXIV-FSR4" };
            thread.Start();
        }

        private void Worker()
        {
            try { Status = Init(); }
            catch (Exception e)
            {
                Log($"FSR 4 · 初始化异常 · {e.Message}");
                Status = -900;
            }
            Stop.Wait();
            Cleanup();
            Stop.Dispose();
        }

        private int Init()
        {
            string upscalerPath = Path.Combine(Dir, UpscalerDll);
            string loaderPath = Path.Combine(Dir, LoaderDll);
            UpscalerMod = LoadLibraryExW(upscalerPath, 0, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
            LoaderMod = LoadLibraryExW(loaderPath, 0, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
            if (LoaderMod == 0 || UpscalerMod == 0) return -1101;

            FfxCreate = (delegate* unmanaged[Cdecl]<void**, ffxApiHeader*, void*, uint>)NativeLibrary.GetExport(LoaderMod, "ffxCreateContext");
            FfxDestroy = (delegate* unmanaged[Cdecl]<void**, void*, uint>)NativeLibrary.GetExport(LoaderMod, "ffxDestroyContext");
            FfxQuery = (delegate* unmanaged[Cdecl]<void**, ffxApiHeader*, uint>)NativeLibrary.GetExport(LoaderMod, "ffxQuery");
            FfxDispatch = (delegate* unmanaged[Cdecl]<void**, ffxApiHeader*, uint>)NativeLibrary.GetExport(LoaderMod, "ffxDispatch");

            IDXGIDevice* dxgi = null;
            IDXGIAdapter* adapter = null;
            try
            {
                var iidDxgi = IID.IID_IDXGIDevice;
                if (Dev11->QueryInterface(&iidDxgi, (void**)&dxgi).FAILED) return -1102;
                if (dxgi->GetAdapter(&adapter).FAILED) return -1103;
                var iidD12 = IID.IID_ID3D12Device;
                ID3D12Device* d12 = null;
                if (D3D12CreateDevice((IUnknown*)adapter, D3D_FEATURE_LEVEL_12_0, &iidD12, (void**)&d12).FAILED) return -1104;
                Dev12 = d12;
            }
            finally
            {
                if (adapter != null) adapter->Release();
                if (dxgi != null) dxgi->Release();
            }

            var qDesc = new D3D12_COMMAND_QUEUE_DESC { Type = D3D12_COMMAND_LIST_TYPE_DIRECT };
            var iidQ = IID.IID_ID3D12CommandQueue;
            ID3D12CommandQueue* q12 = null;
            if (Dev12->CreateCommandQueue(&qDesc, &iidQ, (void**)&q12).FAILED) return -1105;
            Queue12 = q12;

            var iidFence12 = IID.IID_ID3D12Fence;
            ID3D12Fence* f12 = null;
            if (Dev12->CreateFence(0, D3D12_FENCE_FLAG_SHARED, &iidFence12, (void**)&f12).FAILED) return -1106;
            Timeline12 = f12;

            HANDLE handle = default;
            if (Dev12->CreateSharedHandle((ID3D12DeviceChild*)Timeline12, null, GENERIC_ALL, null, &handle).FAILED) return -1107;
            var iidFence11 = IID.IID_ID3D11Fence;
            ID3D11Fence* f11 = null;
            HRESULT hrFence = Dev11->OpenSharedFence(handle, &iidFence11, (void**)&f11);
            CloseHandle((nint)handle.Value);
            if (hrFence.FAILED) return -1108;
            Sync11 = f11;

            var iidAlloc = IID.IID_ID3D12CommandAllocator;
            for (int i = 0; i < 3; i++)
            {
                ID3D12CommandAllocator* a = null;
                if (Dev12->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, &iidAlloc, (void**)&a).FAILED) return -1109;
                Alloc[i] = a;
            }
            var iidCmd = IID.IID_ID3D12GraphicsCommandList;
            ID3D12GraphicsCommandList* c12 = null;
            if (Dev12->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, Alloc[0], null, &iidCmd, (void**)&c12).FAILED) return -1110;
            Cmd12 = c12;
            if (Cmd12->Close().FAILED) return -1111;

            // Create FidelityFX Upscaler context (automatically picks FSR 4.1.2 on RDNA 4)
            var backend = new ffxCreateBackendDX12Desc
            {
                header = new ffxApiHeader { type = FFX_API_CREATE_CONTEXT_DESC_TYPE_BACKEND_DX12 },
                device = Dev12,
            };
            var apiVer = new ffxCreateContextDescUpscaleVersion
            {
                header = new ffxApiHeader { type = FFX_API_CREATE_CONTEXT_DESC_TYPE_UPSCALE_VERSION, pNext = &backend.header },
                version = FFX_UPSCALER_VERSION,
            };
            uint flags = FFX_UPSCALE_ENABLE_DEPTH_INVERTED | FFX_UPSCALE_ENABLE_AUTO_EXPOSURE | FFX_UPSCALE_ENABLE_DYNAMIC_RESOLUTION;
            flags |= LdrInput ? FFX_UPSCALE_ENABLE_NON_LINEAR_COLORSPACE : FFX_UPSCALE_ENABLE_HIGH_DYNAMIC_RANGE;

            var createDesc = new ffxCreateContextDescUpscale
            {
                header = new ffxApiHeader { type = FFX_API_CREATE_CONTEXT_DESC_TYPE_UPSCALE, pNext = &apiVer.header },
                flags = flags,
                maxRenderSize = new FfxApiDimensions2D { width = Size.W, height = Size.H },
                maxUpscaleSize = new FfxApiDimensions2D { width = Size.W, height = Size.H },
                fpMessage = null,
            };
            void* ctx = null;
            uint ffxRc = FfxCreate(&ctx, &createDesc.header, null);
            if (ffxRc != 0 || ctx == null)
            {
                Log($"FSR · ffxCreateContext 失败 (rc={ffxRc})");
                return ffxRc == 3 ? -1002 : -(1200 + (int)ffxRc);
            }
            FfxCtx = ctx;

            var qProv = new ffxQueryGetProviderVersion
            {
                header = new ffxApiHeader { type = FFX_API_QUERY_DESC_TYPE_GET_PROVIDER_VERSION },
            };
            if (FfxQuery(&ctx, &qProv.header) == 0 && qProv.versionName != null)
                ProviderVersion = Marshal.PtrToStringAnsi((nint)qProv.versionName) ?? "";

            // Allocate 4 shared D3D11 <-> D3D12 textures at full display capacity
            DXGI_FORMAT* fmts = stackalloc DXGI_FORMAT[4]
            {
                DXGI_FORMAT_R16G16B16A16_FLOAT,
                DXGI_FORMAT_R16G16_FLOAT,
                DXGI_FORMAT_R32_FLOAT,
                DXGI_FORMAT_R16G16B16A16_FLOAT,
            };
            var d = new D3D11_TEXTURE2D_DESC
            {
                Width = Size.W,
                Height = Size.H,
                MipLevels = 1,
                ArraySize = 1,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
                Usage = D3D11_USAGE_DEFAULT,
                BindFlags = (uint)(D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS),
                MiscFlags = (uint)(D3D11_RESOURCE_MISC_SHARED | D3D11_RESOURCE_MISC_SHARED_NTHANDLE),
            };
            var iidRes1 = IID.IID_IDXGIResource1;
            var iidRes12 = IID.IID_ID3D12Resource;
            for (int i = 0; i < 4; i++)
            {
                d.Format = fmts[i];
                ID3D11Texture2D* t11 = null;
                if (Dev11->CreateTexture2D(&d, null, &t11).FAILED) return -1120;
                ImgTex11[i] = t11;
                ID3D11ShaderResourceView* srv = null;
                if (Dev11->CreateShaderResourceView((ID3D11Resource*)t11, null, &srv).FAILED) return -1121;
                ImgSrv[i] = srv;
                ID3D11UnorderedAccessView* uav = null;
                if (Dev11->CreateUnorderedAccessView((ID3D11Resource*)t11, null, &uav).FAILED) return -1122;
                ImgUav[i] = uav;

                IDXGIResource1* dxgiRes = null;
                if (t11->QueryInterface(&iidRes1, (void**)&dxgiRes).FAILED) return -1123;
                HANDLE sh = default;
                HRESULT hSh = dxgiRes->CreateSharedHandle(null, DXGI_SHARED_RESOURCE_READ | DXGI_SHARED_RESOURCE_WRITE, null, &sh);
                dxgiRes->Release();
                if (hSh.FAILED) return -1124;

                ID3D12Resource* r12 = null;
                HRESULT hOpen = Dev12->OpenSharedHandle(sh, &iidRes12, (void**)&r12);
                CloseHandle((nint)sh.Value);
                if (hOpen.FAILED) return -1125;
                ImgRes12[i] = r12;
            }

            // Output staging texture (with BGRA uint packing support, matching Xe.cpp)
            bool bgra = Size.Output is DXGI_FORMAT_B8G8R8A8_UNORM or DXGI_FORMAT_B8G8R8X8_UNORM;
            d.MiscFlags = 0;
            d.Format = !bgra ? Size.Output :
                Size.Output == DXGI_FORMAT_B8G8R8A8_UNORM ? DXGI_FORMAT_B8G8R8A8_TYPELESS : DXGI_FORMAT_B8G8R8X8_TYPELESS;
            ID3D11Texture2D* destTex = null;
            if (Dev11->CreateTexture2D(&d, null, &destTex).FAILED) return -1130;
            DestTex = destTex;

            d.Format = Size.Color;
            d.BindFlags = (uint)D3D11_BIND_SHADER_RESOURCE;
            ID3D11Texture2D* srcTex = null;
            if (Dev11->CreateTexture2D(&d, null, &srcTex).FAILED) return -1131;
            SrcTex = srcTex;

            d.Format = DXGI_FORMAT_R24G8_TYPELESS;
            ID3D11Texture2D* depthTex = null;
            if (Dev11->CreateTexture2D(&d, null, &depthTex).FAILED) return -1132;
            DepthTex = depthTex;

            ID3D11ShaderResourceView* colorView = null;
            ID3D11ShaderResourceView* zView = null;
            ID3D11UnorderedAccessView* outUav = null;
            ID3D11DeviceContext* deferred = null;
            ID3D11ComputeShader* csPrep = null;
            ID3D11ComputeShader* csFinish = null;
            try
            {
                if (Dev11->CreateShaderResourceView((ID3D11Resource*)SrcTex, null, &colorView).FAILED) return -1133;
                var vd = new D3D11_SHADER_RESOURCE_VIEW_DESC
                {
                    Format = DXGI_FORMAT_R24_UNORM_X8_TYPELESS,
                    ViewDimension = D3D_SRV_DIMENSION_TEXTURE2D,
                };
                vd.Texture2D.MipLevels = 1;
                if (Dev11->CreateShaderResourceView((ID3D11Resource*)DepthTex, &vd, &zView).FAILED) return -1134;

                var packed = new D3D11_UNORDERED_ACCESS_VIEW_DESC
                {
                    Format = DXGI_FORMAT_R32_UINT,
                    ViewDimension = D3D11_UAV_DIMENSION_TEXTURE2D,
                };
                if (Dev11->CreateUnorderedAccessView((ID3D11Resource*)DestTex, bgra ? &packed : null, &outUav).FAILED) return -1135;

                if (Dev11->CreateDeferredContext(0, &deferred).FAILED) return -1136;

                string prepHlsl = "Texture2D<float4> c:register(t0);Texture2D<float> z:register(t1);RWTexture2D<float4> o:register(u0);RWTexture2D<float> d:register(u1);[numthreads(8,8,1)] void main(uint3 p:SV_DispatchThreadID){o[p.xy]=c[p.xy];d[p.xy]=z[p.xy];}";
                string storeHeader = bgra
                    ? "RWTexture2D<uint> o:register(u0);uint enc(float3 c){uint3 v=uint3(saturate(c)*255+.5);return 0xff000000|v.r<<16|v.g<<8|v.b;}"
                    : "RWTexture2D<float4> o:register(u0);float4 enc(float3 c){return float4(c,1);}";
                string finishHlsl = storeHeader + "Texture2D<float4> c:register(t0);[numthreads(8,8,1)] void main(uint3 p:SV_DispatchThreadID){o[p.xy]=enc(c[p.xy].rgb);}";

                byte[] prepBc = D3DUtil.CompileCompute(prepHlsl);
                byte[] finishBc = D3DUtil.CompileCompute(finishHlsl);
                fixed (byte* p = prepBc)
                    if (Dev11->CreateComputeShader(p, (nuint)prepBc.Length, null, &csPrep).FAILED) return -1137;
                fixed (byte* p = finishBc)
                    if (Dev11->CreateComputeShader(p, (nuint)finishBc.Length, null, &csFinish).FAILED) return -1138;

                // Record prepare command list
                deferred->CSSetShader(csPrep, null, 0);
                ID3D11ShaderResourceView** prepSrvs = stackalloc ID3D11ShaderResourceView*[2] { colorView, zView };
                ID3D11UnorderedAccessView** prepUavs = stackalloc ID3D11UnorderedAccessView*[2] { ImgUav[0], ImgUav[2] };
                deferred->CSSetShaderResources(0, 2, prepSrvs);
                deferred->CSSetUnorderedAccessViews(0, 2, prepUavs, null);
                deferred->Dispatch((Size.W + 7) / 8, (Size.H + 7) / 8, 1);
                ID3D11CommandList* pList = null;
                if (deferred->FinishCommandList(0, &pList).FAILED) return -1139;
                PrepareList = pList;

                // Record finish command list
                deferred->CSSetShader(csFinish, null, 0);
                ID3D11ShaderResourceView* finSrv = ImgSrv[3];
                deferred->CSSetShaderResources(0, 1, &finSrv);
                deferred->CSSetUnorderedAccessViews(0, 1, &outUav, null);
                deferred->Dispatch((Size.W + 7) / 8, (Size.H + 7) / 8, 1);
                ID3D11CommandList* fList = null;
                if (deferred->FinishCommandList(0, &fList).FAILED) return -1140;
                FinishList = fList;
            }
            finally
            {
                if (csFinish != null) csFinish->Release();
                if (csPrep != null) csPrep->Release();
                if (deferred != null) deferred->Release();
                if (outUav != null) outUav->Release();
                if (zView != null) zView->Release();
                if (colorView != null) colorView->Release();
            }

            Log($"FSR {ProviderVersion} 就绪 · {Size.W}×{Size.H} · 输入 {Size.Color} · 输出 {Size.Output} · {(LdrInput ? "LDR" : "HDR")}");
            return 0;
        }

        public int Run(ID3D11Texture2D* color, ID3D11Texture2D* depth, ID3D11Texture2D* velocity, ID3D11Texture2D* target,
            uint w, uint h, float jx, float jy, float mx, float my, bool reset, float strength)
        {
            if (Frame >= 3 && Timeline12->GetCompletedValue() < (Frame - 2) * 2)
            {
                Discontinuity = true;
                return 2;
            }

            long now = Stopwatch.GetTimestamp();
            float dt = LastTick == 0 || reset ? 16.67f : Math.Clamp((float)((now - LastTick) * 1000.0 / Stopwatch.Frequency), 1.0f, 100.0f);
            LastTick = now;

            var alloc = Alloc[Frame % 3];
            if (alloc->Reset().FAILED) return -1301;
            if (Cmd12->Reset(alloc, null).FAILED) return -1302;

            D3D12_RESOURCE_BARRIER* b = stackalloc D3D12_RESOURCE_BARRIER[4];
            for (int i = 0; i < 4; i++)
                b[i] = Transition(ImgRes12[i], D3D12_RESOURCE_STATE_COMMON,
                    i == 3 ? D3D12_RESOURCE_STATE_UNORDERED_ACCESS : D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
            Cmd12->ResourceBarrier(4, b);

            bool doReset = reset || Discontinuity || PrevW != w || PrevH != h;
            var d = new ffxDispatchDescUpscale
            {
                header = new ffxApiHeader { type = FFX_API_DISPATCH_DESC_TYPE_UPSCALE },
                commandList = Cmd12,
                color = Wrap2D(ImgRes12[0], Size.W, Size.H, FFX_API_SURFACE_FORMAT_R16G16B16A16_FLOAT, FFX_API_RESOURCE_STATE_COMPUTE_READ, false),
                depth = Wrap2D(ImgRes12[2], Size.W, Size.H, FFX_API_SURFACE_FORMAT_R32_FLOAT, FFX_API_RESOURCE_STATE_COMPUTE_READ, false),
                motionVectors = Wrap2D(ImgRes12[1], Size.W, Size.H, FFX_API_SURFACE_FORMAT_R16G16_FLOAT, FFX_API_RESOURCE_STATE_COMPUTE_READ, false),
                output = Wrap2D(ImgRes12[3], Size.W, Size.H, FFX_API_SURFACE_FORMAT_R16G16B16A16_FLOAT, FFX_API_RESOURCE_STATE_UNORDERED_ACCESS, true),
                jitterOffset = new FfxApiFloatCoords2D { x = jx, y = jy },
                motionVectorScale = new FfxApiFloatCoords2D { x = mx, y = my },
                renderSize = new FfxApiDimensions2D { width = w, height = h },
                upscaleSize = new FfxApiDimensions2D { width = Size.W, height = Size.H },
                enableSharpening = (byte)(strength > 0.001f ? 1 : 0),
                sharpness = Math.Clamp(strength, 0f, 1f),
                frameTimeDelta = dt,
                preExposure = 1.0f,
                reset = (byte)(doReset ? 1 : 0),
                cameraNear = 0.1f,
                cameraFar = 1000.0f,
                cameraFovAngleVertical = 1.0f,
                viewSpaceToMetersFactor = 1.0f,
                flags = LdrInput ? FFX_UPSCALE_FLAG_NON_LINEAR_COLOR_SRGB : 0u,
            };
            void* ctx = FfxCtx;
            uint rc = FfxDispatch(&ctx, &d.header);
            if (rc != 0) return -(1400 + (int)rc);

            for (int i = 0; i < 4; i++)
                (b[i].Transition.StateBefore, b[i].Transition.StateAfter) = (b[i].Transition.StateAfter, b[i].Transition.StateBefore);
            Cmd12->ResourceBarrier(4, b);
            if (Cmd12->Close().FAILED) return -1303;

            // D3D11 -> D3D12 copy & prepare
            var box = new D3D11_BOX { left = 0, top = 0, front = 0, right = w, bottom = h, back = 1 };
            Ctx11->CopySubresourceRegion((ID3D11Resource*)SrcTex, 0, 0, 0, 0, (ID3D11Resource*)color, 0, &box);
            D3D11_TEXTURE2D_DESC zd = default;
            depth->GetDesc(&zd);
            if (zd.Width == Size.W && zd.Height == Size.H && zd.MipLevels == 1)
                Ctx11->CopyResource((ID3D11Resource*)DepthTex, (ID3D11Resource*)depth);
            else
                Ctx11->CopySubresourceRegion((ID3D11Resource*)DepthTex, 0, 0, 0, 0, (ID3D11Resource*)depth, 0, zd.Width == w && zd.Height == h ? null : &box);
            Ctx11->CopySubresourceRegion((ID3D11Resource*)ImgTex11[1], 0, 0, 0, 0, (ID3D11Resource*)velocity, 0, &box);
            Ctx11->ExecuteCommandList(PrepareList, 1);

            ulong value = (Frame + 1) * 2;
            if (Ctx11->Signal(Sync11, value - 1).FAILED) return -1304;
            Ctx11->Flush();

            if (Queue12->Wait(Timeline12, value - 1).FAILED) return -1305;
            ID3D12CommandList* cmdList = (ID3D12CommandList*)Cmd12;
            Queue12->ExecuteCommandLists(1, &cmdList);
            if (Queue12->Signal(Timeline12, value).FAILED) return -1306;
            Frame++;

            if (Ctx11->Wait(Sync11, value).FAILED) return -1307;
            Ctx11->ExecuteCommandList(FinishList, 1);
            Ctx11->CopyResource((ID3D11Resource*)target, (ID3D11Resource*)DestTex);

            PrevW = w;
            PrevH = h;
            Discontinuity = false;
            return 0;
        }

        private void Cleanup()
        {
            if (Frame > 0 && Timeline12 != null && Timeline12->GetCompletedValue() < Frame * 2)
            {
                nint ev = CreateEventW(0, false, false, 0);
                if (ev != 0)
                {
                    if (Timeline12->SetEventOnCompletion(Frame * 2, new HANDLE((void*)ev)).SUCCEEDED)
                        WaitForSingleObject(ev, 5000);
                    CloseHandle(ev);
                }
            }

            if (FfxCtx != null && FfxDestroy != null)
            {
                void* ctx = FfxCtx;
                FfxDestroy(&ctx, null);
                FfxCtx = null;
            }
            if (FinishList != null) { FinishList->Release(); FinishList = null; }
            if (PrepareList != null) { PrepareList->Release(); PrepareList = null; }
            if (DepthTex != null) { DepthTex->Release(); DepthTex = null; }
            if (SrcTex != null) { SrcTex->Release(); SrcTex = null; }
            if (DestTex != null) { DestTex->Release(); DestTex = null; }
            for (int i = 0; i < 4; i++)
            {
                if (ImgUav[i] != null) { ImgUav[i]->Release(); ImgUav[i] = null; }
                if (ImgSrv[i] != null) { ImgSrv[i]->Release(); ImgSrv[i] = null; }
                if (ImgRes12[i] != null) { ImgRes12[i]->Release(); ImgRes12[i] = null; }
                if (ImgTex11[i] != null) { ImgTex11[i]->Release(); ImgTex11[i] = null; }
            }
            if (Cmd12 != null) { Cmd12->Release(); Cmd12 = null; }
            for (int i = 0; i < 3; i++)
                if (Alloc[i] != null) { Alloc[i]->Release(); Alloc[i] = null; }
            if (Sync11 != null) { Sync11->Release(); Sync11 = null; }
            if (Timeline12 != null) { Timeline12->Release(); Timeline12 = null; }
            if (Queue12 != null) { Queue12->Release(); Queue12 = null; }
            if (Dev12 != null) { Dev12->Release(); Dev12 = null; }
            if (Ctx11 != null) { Ctx11->Release(); Ctx11 = null; }
            if (Dev11 != null) { Dev11->Release(); Dev11 = null; }
            if (LoaderMod != 0) { FreeLibrary(LoaderMod); LoaderMod = 0; }
            if (UpscalerMod != 0) { FreeLibrary(UpscalerMod); UpscalerMod = 0; }
        }
    }

    // Managed-owned pre-FSR scene snapshot (zero reliance on Xe.dll's internal EasuFrame layout)
    private ID3D11Texture2D* snapTex;
    private uint snapW, snapH, snapCapW, snapCapH;
    private DXGI_FORMAT snapFmt;
    private nint snapOutput, snapDepth, snapMotion;

    private Session? session;
    public string ActiveVersion => session?.ProviderVersion ?? "";

    public void ResetSnapshot(bool release)
    {
        snapOutput = snapDepth = snapMotion = 0;
        if (release && snapTex != null)
        {
            snapTex->Release();
            snapTex = null;
            snapCapW = snapCapH = 0;
            snapFmt = DXGI_FORMAT_UNKNOWN;
        }
    }

    /// <summary>
    /// Called immediately after Xe.dll's captureFsr/captureEasu/captureChain confirms t0
    /// on the immediate context is FFXIV's pre-upscale scene texture.
    /// </summary>
    public void CaptureSnapshot(nint d3d11Context, ID3D11Texture2D* back, ID3D11Texture2D* depth, ID3D11Texture2D* motion, uint w, uint h)
    {
        ResetSnapshot(false);
        if (d3d11Context == 0 || back == null || depth == null || motion == null || w < 128 || h < 72) return;
        var ctx = (ID3D11DeviceContext*)d3d11Context;
        ID3D11ShaderResourceView* srv = null;
        ID3D11Resource* res = null;
        ID3D11Texture2D* color = null;
        ID3D11Device* dev = null;
        ID3D11DeviceContext* ownerCtx = null;
        try
        {
            ctx->CSGetShaderResources(0, 1, &srv);
            if (srv == null) return;
            D3D11_SHADER_RESOURCE_VIEW_DESC sd = default;
            srv->GetDesc(&sd);
            var fmt = EasuFormat(sd.Format);
            if (sd.ViewDimension != D3D_SRV_DIMENSION_TEXTURE2D || sd.Texture2D.MostDetailedMip != 0 || !AllowedFormat(fmt)) return;
            srv->GetResource(&res);
            if (res == null || res == (ID3D11Resource*)back || res == (ID3D11Resource*)depth || res == (ID3D11Resource*)motion) return;
            var iidTex = IID.IID_ID3D11Texture2D;
            if (res->QueryInterface(&iidTex, (void**)&color).FAILED || color == null) return;

            D3D11_TEXTURE2D_DESC cd = default;
            color->GetDesc(&cd);
            if (cd.Width < w || cd.Height < h || cd.SampleDesc.Count != 1 || cd.ArraySize != 1) return;

            back->GetDevice(&dev);
            if (dev == null) return;
            ID3D11Device* prevDev = null;
            if (snapTex != null) snapTex->GetDevice(&prevDev);
            try
            {
                if (snapTex == null || prevDev != dev || snapCapW < w || snapCapH < h || snapFmt != fmt)
                {
                    if (snapTex != null) { snapTex->Release(); snapTex = null; }
                    var desc = new D3D11_TEXTURE2D_DESC
                    {
                        Width = w,
                        Height = h,
                        MipLevels = 1,
                        ArraySize = 1,
                        Format = fmt,
                        SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
                        Usage = D3D11_USAGE_DEFAULT,
                        BindFlags = (uint)D3D11_BIND_SHADER_RESOURCE,
                    };
                    ID3D11Texture2D* created = null;
                    if (dev->CreateTexture2D(&desc, null, &created).FAILED) return;
                    snapTex = created;
                    snapCapW = w;
                    snapCapH = h;
                    snapFmt = fmt;
                }
            }
            finally { if (prevDev != null) prevDev->Release(); }

            dev->GetImmediateContext(&ownerCtx);
            if (ownerCtx == null) return;
            var box = new D3D11_BOX { left = 0, top = 0, front = 0, right = w, bottom = h, back = 1 };
            ownerCtx->CopySubresourceRegion((ID3D11Resource*)snapTex, 0, 0, 0, 0, (ID3D11Resource*)color, 0, &box);
            snapW = w;
            snapH = h;
            snapOutput = (nint)back;
            snapDepth = (nint)depth;
            snapMotion = (nint)motion;
        }
        finally
        {
            if (ownerCtx != null) ownerCtx->Release();
            if (dev != null) dev->Release();
            if (color != null) color->Release();
            if (res != null) res->Release();
            if (srv != null) srv->Release();
        }
    }

    private static bool SingleOutput(ID3D11DeviceContext* ctx, out ID3D11RenderTargetView* first, out ID3D11DepthStencilView* depth)
    {
        ID3D11RenderTargetView** rtvs = stackalloc ID3D11RenderTargetView*[8];
        for (int i = 0; i < 8; i++) rtvs[i] = null;
        ID3D11DepthStencilView* dsv = null;
        ctx->OMGetRenderTargets(8, rtvs, &dsv);
        first = rtvs[0];
        depth = dsv;
        bool single = true;
        for (int i = 1; i < 8; i++)
        {
            if (rtvs[i] != null)
            {
                rtvs[i]->Release();
                single = false;
            }
        }
        return single;
    }

    public int ApplyOffscreen(string dir, ID3D11Texture2D* depth, ID3D11Texture2D* motion, ID3D11Texture2D* back,
        ID3D11Texture2D* color, ID3D11Texture2D* uiDepth, uint w, uint h, int cut, float sharpness)
    {
        if (back == null || color == null || uiDepth == null || depth == null || motion == null ||
            color == back || color == depth || color == motion || color == uiDepth) return 3;

        ID3D11Device* dev = null;
        ID3D11DeviceContext* ctx = null;
        ID3D11RenderTargetView* rtv = null;
        ID3D11DepthStencilView* dsv = null;
        ID3D11Resource* bound = null;
        try
        {
            back->GetDevice(&dev);
            if (dev == null) return 3;
            D3D11_TEXTURE2D_DESC b = default, o = default, d = default;
            back->GetDesc(&b); color->GetDesc(&o); uiDepth->GetDesc(&d);
            if (o.Width != b.Width || o.Height != b.Height || d.Width != b.Width || d.Height != b.Height) return 3;
            dev->GetImmediateContext(&ctx);
            if (ctx == null || !SingleOutput(ctx, out rtv, out dsv) || rtv == null || dsv != null) return 3;
            rtv->GetResource(&bound);
            if (bound != (ID3D11Resource*)color) return 3;
            D3D11_RENDER_TARGET_VIEW_DESC vd = default;
            rtv->GetDesc(&vd);
            if (vd.ViewDimension != D3D11_RTV_DIMENSION_TEXTURE2D || vd.Texture2D.MipSlice != 0) return 3;
            var outFmt = EasuFormat(vd.Format);
            if (!AllowedFormat(outFmt)) return 3;
            uint vpCount = 1;
            D3D11_VIEWPORT vp = default;
            ctx->RSGetViewports(&vpCount, &vp);
            if (vpCount != 1 || !SceneView(vp, o.Width, o.Height)) return 3;

            bool aa = w == o.Width && h == o.Height;
            if (!aa)
            {
                if (snapOutput == 0) return 5;
                bool match = snapTex != null && snapOutput == (nint)back && snapDepth == (nint)depth && snapMotion == (nint)motion && snapW == w && snapH == h;
                ResetSnapshot(false);
                if (!match) return 3;
                return DispatchDirect(dir, snapTex, depth, motion, color, w, h, 0, 0, w, h, cut, sharpness, snapFmt, outFmt);
            }
            return DispatchDirect(dir, color, depth, motion, color, w, h, 0, 0, w, h, cut, sharpness, outFmt, outFmt);
        }
        finally
        {
            if (bound != null) bound->Release();
            if (dsv != null) dsv->Release();
            if (rtv != null) rtv->Release();
            if (ctx != null) ctx->Release();
            if (dev != null) dev->Release();
        }
    }

    public int ApplyEasu(string dir, ID3D11Texture2D* depth, ID3D11Texture2D* motion, ID3D11Texture2D* back,
        uint w, uint h, int cut, float sharpness)
    {
        if (snapOutput == 0 || snapTex == null) return 3;
        bool match = snapOutput == (nint)back && snapDepth == (nint)depth && snapMotion == (nint)motion && snapW == w && snapH == h;
        ResetSnapshot(false);
        if (!match) return 3;

        ID3D11Device* dev = null;
        ID3D11DeviceContext* ctx = null;
        ID3D11RenderTargetView* rtv = null;
        ID3D11DepthStencilView* dsv = null;
        ID3D11Resource* bound = null;
        try
        {
            back->GetDevice(&dev);
            if (dev == null) return 3;
            dev->GetImmediateContext(&ctx);
            if (ctx == null || !SingleOutput(ctx, out rtv, out dsv) || rtv == null || dsv != null) return 3;
            rtv->GetResource(&bound);
            if (bound != (ID3D11Resource*)back) return 3;
            return DispatchDirect(dir, snapTex, depth, motion, back, w, h, 0, 0, w, h, cut, sharpness, snapFmt);
        }
        finally
        {
            if (bound != null) bound->Release();
            if (dsv != null) dsv->Release();
            if (rtv != null) rtv->Release();
            if (ctx != null) ctx->Release();
            if (dev != null) dev->Release();
        }
    }

    public int ReplaceSpatial(string dir, ID3D11Texture2D* depth, ID3D11Texture2D* motion, ID3D11Texture2D* expected,
        uint w, uint h, int cut, float sharpness,
        ID3D11Texture2D* priorTarget, ID3D11ShaderResourceView* priorInput, D3D11_VIEWPORT priorVp, DXGI_FORMAT priorFmt,
        ID3D11Texture2D* sceneTarget, D3D11_VIEWPORT sceneVp, DXGI_FORMAT sceneFmt,
        nint trailOutput, nint trailPending, bool paired)
    {
        if (depth == null || motion == null || expected == null) return 3;
        if (trailOutput != 0 && trailOutput != (nint)expected) return 3;

        ID3D11Device* dev = null;
        ID3D11DeviceContext* ctx = null;
        ID3D11RenderTargetView* rtv = null;
        ID3D11DepthStencilView* boundDepth = null;
        ID3D11Resource* target = null;
        ID3D11ShaderResourceView* first = null;
        ID3D11Resource* source = null;
        ID3D11ShaderResourceView* matchedView = null;
        try
        {
            expected->GetDevice(&dev);
            if (dev == null) return 3;
            dev->GetImmediateContext(&ctx);
            if (ctx == null) return 3;
            ctx->OMGetRenderTargets(1, &rtv, &boundDepth);
            if (rtv == null) return 3;
            rtv->GetResource(&target);
            if (target != (ID3D11Resource*)expected) return 3;

            D3D11_TEXTURE2D_DESC o = default;
            expected->GetDesc(&o);
            if (w == 0 || h == 0 || w > o.Width || h > o.Height) return 3;
            if (w == o.Width && h == o.Height)
                return DispatchDirect(dir, expected, depth, motion, expected, w, h, 0, 0, w, h, cut, sharpness);

            ctx->PSGetShaderResources(0, 1, &first);
            if (first != null) first->GetResource(&source);

            bool otherBound = false, sceneBound = false;
            if (boundDepth == null && priorTarget != null)
            {
                if (source == (ID3D11Resource*)priorTarget)
                {
                    matchedView = priorInput;
                    if (matchedView != null) matchedView->AddRef();
                }
                else
                {
                    ID3D11ShaderResourceView** slots = stackalloc ID3D11ShaderResourceView*[7];
                    for (int i = 0; i < 7; i++) slots[i] = null;
                    ctx->PSGetShaderResources(1, 7, slots);
                    for (int i = 0; i < 7; i++)
                    {
                        var item = slots[i];
                        if (item == null) continue;
                        otherBound = true;
                        if (matchedView == null)
                        {
                            ID3D11Resource* r = null;
                            item->GetResource(&r);
                            if (r == (ID3D11Resource*)priorTarget)
                            {
                                matchedView = priorInput != null ? priorInput : item;
                                matchedView->AddRef();
                            }
                            else if (sceneTarget != null && r == (ID3D11Resource*)sceneTarget)
                                sceneBound = true;
                            if (r != null) r->Release();
                        }
                        item->Release();
                    }
                }
            }

            // Try matchedView, then PS slot 0 directly
            for (int pass = 0; pass < 2; pass++)
            {
                var cand = pass == 0 ? matchedView : first;
                if (cand == null) continue;
                D3D11_SHADER_RESOURCE_VIEW_DESC sd = default;
                cand->GetDesc(&sd);
                var fmt = EasuFormat(sd.Format);
                if (sd.ViewDimension != D3D_SRV_DIMENSION_TEXTURE2D || sd.Texture2D.MostDetailedMip != 0 || !AllowedFormat(fmt)) continue;
                ID3D11Resource* r = null;
                ID3D11Texture2D* col = null;
                try
                {
                    cand->GetResource(&r);
                    if (r == null || r == (ID3D11Resource*)expected || r == (ID3D11Resource*)depth || r == (ID3D11Resource*)motion) continue;
                    var iidTex = IID.IID_ID3D11Texture2D;
                    if (r->QueryInterface(&iidTex, (void**)&col).FAILED || col == null) continue;
                    D3D11_TEXTURE2D_DESC cd = default;
                    col->GetDesc(&cd);
                    if (cd.Width == w && cd.Height == h && cd.SampleDesc.Count == 1 && cd.ArraySize == 1)
                        return DispatchDirect(dir, col, depth, motion, expected, w, h, 0, 0, w, h, cut, sharpness, fmt);
                }
                finally
                {
                    if (col != null) col->Release();
                    if (r != null) r->Release();
                }
            }

            if (boundDepth != null) return 3;
            uint vpCount = 1;
            D3D11_VIEWPORT current = default;
            ctx->RSGetViewports(&vpCount, &current);
            bool full = vpCount == 1 && SceneView(current, o.Width, o.Height) && (paired || current.TopLeftX == 0f);
            if (!full && !(paired && vpCount == 1 && SceneView(current, w, h))) return 3;

            bool useTracked = paired && sceneTarget != null && trailPending == 0;
            var candTarget = useTracked ? sceneTarget : priorTarget;
            var candVp = useTracked ? sceneVp : priorVp;
            var candFmt = EasuFormat(useTracked ? sceneFmt : priorFmt);
            if (paired && candTarget != null && candTarget != expected && candTarget != depth && candTarget != motion &&
                AllowedFormat(candFmt) &&
                ((first == null && !otherBound) || source == (ID3D11Resource*)candTarget ||
                 (!useTracked && matchedView != null && priorInput == null) || (useTracked && sceneBound)))
            {
                D3D11_TEXTURE2D_DESC cd = default, zd = default;
                candTarget->GetDesc(&cd);
                depth->GetDesc(&zd);
                if (SceneView(candVp, w, h) &&
                    ((cd.Width == w && cd.Height == h) || (cd.Width == o.Width && cd.Height == o.Height) ||
                     (cd.Width == zd.Width && cd.Height == zd.Height)))
                    return DispatchDirect(dir, candTarget, depth, motion, expected, w, h, 0, 0, w, h, cut, sharpness, candFmt);
            }

            return full ? 5 : 3;
        }
        finally
        {
            if (matchedView != null) matchedView->Release();
            if (source != null) source->Release();
            if (first != null) first->Release();
            if (target != null) target->Release();
            if (boundDepth != null) boundDepth->Release();
            if (rtv != null) rtv->Release();
            if (ctx != null) ctx->Release();
            if (dev != null) dev->Release();
        }
    }

    public int DispatchDirect(string dir, ID3D11Texture2D* color, ID3D11Texture2D* depth, ID3D11Texture2D* motion, ID3D11Texture2D* dst,
        uint w, uint h, float jx, float jy, float mx, float my, int cut, float sharpness,
        DXGI_FORMAT colorViewFmt = DXGI_FORMAT_UNKNOWN, DXGI_FORMAT dstViewFmt = DXGI_FORMAT_UNKNOWN)
    {
        if (string.IsNullOrEmpty(dir) || color == null || depth == null || motion == null || dst == null) return -2;
        if (!float.IsFinite(mx) || !float.IsFinite(my) || !float.IsFinite(jx) || !float.IsFinite(jy)) return -2;

        D3D11_TEXTURE2D_DESC c = default, d = default, v = default, o = default;
        color->GetDesc(&c); depth->GetDesc(&d); motion->GetDesc(&v); dst->GetDesc(&o);
        var cf = EasuFormat(colorViewFmt != DXGI_FORMAT_UNKNOWN ? colorViewFmt : c.Format);
        var of = EasuFormat(dstViewFmt != DXGI_FORMAT_UNKNOWN ? dstViewFmt : o.Format);
        if (!AllowedFormat(cf) || !AllowedFormat(of) || o.MipLevels != 1 ||
            v.Format != DXGI_FORMAT_R16G16_FLOAT ||
            (d.Format != DXGI_FORMAT_R24G8_TYPELESS && d.Format != DXGI_FORMAT_D24_UNORM_S8_UINT)) return -3;
        if (w < 128 || h < 72 || o.Width > 7680 || o.Height > 4320 || MathF.Abs(jx) > 0.501f || MathF.Abs(jy) > 0.501f) return -4;
        if (c.SampleDesc.Count != 1 || c.ArraySize != 1 || c.Width < w || c.Height < h ||
            d.SampleDesc.Count != 1 || d.ArraySize != 1 || d.Width < w || d.Height < h ||
            v.SampleDesc.Count != 1 || v.ArraySize != 1 || v.Width < w || v.Height < h ||
            o.SampleDesc.Count != 1 || o.ArraySize != 1 || o.Width < w || o.Height < h) return -5;

        ID3D11Device* dev = null;
        ID3D11Device5* dev5 = null;
        ID3D11DeviceContext* rawCtx = null;
        ID3D11DeviceContext4* ctx4 = null;
        try
        {
            dst->GetDevice(&dev);
            if (dev == null) return -6;
            var iidDev5 = IID.IID_ID3D11Device5;
            if (dev->QueryInterface(&iidDev5, (void**)&dev5).FAILED || dev5 == null) return -6;

            var layout = new Layout(o.Width, o.Height, cf, of);
            if (session != null && (session.Size != layout || session.Dev11 != dev5 || !string.Equals(session.Dir, dir, StringComparison.OrdinalIgnoreCase)))
                ReleaseSession();

            if (session == null)
            {
                if ((dev->GetCreationFlags() & (uint)D3D11_CREATE_DEVICE_SINGLETHREADED) != 0) return -7;
                dev->GetImmediateContext(&rawCtx);
                if (rawCtx == null) return -8;
                var iidCtx4 = IID.IID_ID3D11DeviceContext4;
                if (rawCtx->QueryInterface(&iidCtx4, (void**)&ctx4).FAILED || ctx4 == null) return -8;
                session = new Session(dir, layout, dev5, ctx4, log);
                session.Start();
                return 1;
            }

            int status = session.Status;
            if (status != 0) return status;
            int rc = session.Run(color, depth, motion, dst, w, h, jx, jy, mx, my, cut != 0, sharpness);
            if (rc < 0) session.Status = rc;
            return rc;
        }
        finally
        {
            if (ctx4 != null) ctx4->Release();
            if (rawCtx != null) rawCtx->Release();
            if (dev5 != null) dev5->Release();
            if (dev != null) dev->Release();
        }
    }

    public void ReleaseSession()
    {
        var current = session;
        session = null;
        current?.Stop.Set();
    }

    public void Dispose()
    {
        ReleaseSession();
        ResetSnapshot(true);
    }
}
