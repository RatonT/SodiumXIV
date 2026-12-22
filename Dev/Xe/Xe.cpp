#include <windows.h>
#include <d3d11_4.h>
#include <d3d12.h>
#include <d3dcompiler.h>
#include <dxgi1_6.h>
#include <wrl/client.h>
#include <algorithm>
#include <atomic>
#include <memory>
#include <cmath>
#include <cstring>
#include <cwchar>
#include <string>
#include <thread>
#include "../obj/XeSS/inc/xess/xess_d3d12.h"
// Combo.cpp unity-builds Bridge.cpp (which includes FFXIVRender's older ffx_api.h)
// together with Xe.cpp. Guard the v2.4.0 upscaler headers so FpXe.dll and Test.exe
// build with full FSR 4/3.1 support while Combo.cpp avoids duplicate ffx_api definitions.
#ifndef FFX_API_CREATE_CONTEXT_DESC_TYPE_BACKEND_DX12
#define XE_FSR_UPSCALE 1
#include "../obj/XeSS/inc/ffx/api/include/dx12/ffx_api_dx12.h"
#include "../obj/XeSS/inc/ffx/upscalers/include/ffx_upscale.h"
#else
#define XE_FSR_UPSCALE 0
#endif
using Microsoft::WRL::ComPtr;
#define API extern "C" __declspec(dllexport)
#define HR(call) do{auto code=(call);if(FAILED(code))return -__LINE__;}while(0)
#define XE(call) do{auto code=(call);if(code<0)return -1000+int(code);}while(0)
API int adapterInfo(IDXGISwapChain* chain,DXGI_ADAPTER_DESC* info){
    ComPtr<IDXGIDevice> dev;ComPtr<IDXGIAdapter> gpu;
    if(!chain||!info)return -1;
    HR(chain->GetDevice(IID_PPV_ARGS(&dev)));HR(dev->GetAdapter(&gpu));HR(gpu->GetDesc(info));return 0;
}
struct SharedImage {
    ComPtr<ID3D11Texture2D> tex;
    ComPtr<ID3D12Resource> res;
    ComPtr<ID3D11ShaderResourceView> srv;
    ComPtr<ID3D11UnorderedAccessView> uav;
};
struct Layout{
    UINT W,H,w,h;
    DXGI_FORMAT color,out;
    xess_quality_settings_t quality;
    bool fsr;
    bool operator==(const Layout&)const=default;
};
struct XeCamera {
    float nearPlane=0.1f,farPlane=1000.f,fovY=1.f;
};
static thread_local XeCamera frameCam{};
API void setXeCameraV1(float nearPlane,float farPlane,float fovY){
    frameCam={};
    if(std::isfinite(nearPlane)&&nearPlane>1e-4f&&nearPlane<100.f)frameCam.nearPlane=nearPlane;
    if(std::isfinite(farPlane)&&farPlane>frameCam.nearPlane&&farPlane<=1e6f)frameCam.farPlane=farPlane;
    if(std::isfinite(fovY)&&fovY>0.05f&&fovY<3.10f)frameCam.fovY=fovY;
}
static bool isFsrLoaderPath(const wchar_t* path){
    if(!path)return false;
    const wchar_t* s1=wcsrchr(path,L'\\');
    const wchar_t* s2=wcsrchr(path,L'/');
    const wchar_t* base=s1&&s2?(s1>s2?s1+1:s2+1):s1?s1+1:s2?s2+1:path;
    return _wcsicmp(base,L"amd_fidelityfx_loader_dx12.dll")==0;
}
static bool isLdrColor(DXGI_FORMAT c){
    return c==DXGI_FORMAT_R8G8B8A8_UNORM||c==DXGI_FORMAT_B8G8R8A8_UNORM||
        c==DXGI_FORMAT_B8G8R8X8_UNORM||c==DXGI_FORMAT_R10G10B10A2_UNORM;
}
struct Xe{
    Layout size{};
    ComPtr<ID3D11Device5> dev;
    ComPtr<ID3D11DeviceContext4> ctx;
    ComPtr<ID3D12Device> gpu;
    ComPtr<ID3D12CommandQueue> queue;
    ComPtr<ID3D12GraphicsCommandList> cmd;
    ComPtr<ID3D12CommandAllocator> slot[3];
    ComPtr<ID3D12Fence> timeline;
    ComPtr<ID3D11Fence> sync;
    SharedImage image[4];
    ComPtr<ID3D11Texture2D> src,z,dest;
    ComPtr<ID3D11CommandList> prepare,finish,sharpen;
    ComPtr<ID3D11Buffer> casParams;
    float uploaded=-1;
    HMODULE dll{};
    xess_context_handle_t model{};
    decltype(&xessD3D12Execute) execute{};
    decltype(&xessDestroyContext) destroy{};
    decltype(&xessSetVelocityScale) setScale{};
#if XE_FSR_UPSCALE
    HMODULE ffxUpscaler{};
    ffxContext ffxCtx{};
    PfnFfxDestroyContext ffxDestroy{};
    PfnFfxDispatch ffxDispatch{};
#endif
    char providerVersion[32]{};
    LARGE_INTEGER qpcFreq{},lastQpc{};
    UINT64 frame{};
    UINT prevW{},prevH{};
    float vx{},vy{};
    bool discontinuity=true;
    std::atomic<int> status{1};
    std::wstring path;
    ~Xe(){
        if(frame&&timeline&&timeline->GetCompletedValue()<frame*2){
            HANDLE ev=CreateEventW(nullptr,FALSE,FALSE,nullptr);
            if(ev&&SUCCEEDED(timeline->SetEventOnCompletion(frame*2,ev)))WaitForSingleObject(ev,INFINITE);
            if(ev)CloseHandle(ev);
        }
#if XE_FSR_UPSCALE
        if(ffxCtx&&ffxDestroy)ffxDestroy(&ffxCtx,nullptr);
#endif
        if(model&&destroy)destroy(model);
        if(dll)FreeLibrary(dll);
#if XE_FSR_UPSCALE
        if(ffxUpscaler)FreeLibrary(ffxUpscaler);
#endif
    }
    int init(){
        decltype(&xessD3D12CreateContext) create{};
        decltype(&xessD3D12Init) setup{};
#if XE_FSR_UPSCALE
        PfnFfxCreateContext ffxCreate{};
        PfnFfxQuery ffxQuery{};
#endif
        if(size.fsr){
#if XE_FSR_UPSCALE
            auto sep=path.find_last_of(L"\\/");
            std::wstring up=(sep==std::wstring::npos?L"":path.substr(0,sep+1))+L"amd_fidelityfx_upscaler_dx12.dll";
            ffxUpscaler=LoadLibraryExW(up.c_str(),nullptr,LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR|LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
            dll=LoadLibraryExW(path.c_str(),nullptr,LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR|LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
            if(!ffxUpscaler||!dll)return -__LINE__;
            ffxCreate=reinterpret_cast<PfnFfxCreateContext>(GetProcAddress(dll,"ffxCreateContext"));
            ffxDestroy=reinterpret_cast<PfnFfxDestroyContext>(GetProcAddress(dll,"ffxDestroyContext"));
            ffxQuery=reinterpret_cast<PfnFfxQuery>(GetProcAddress(dll,"ffxQuery"));
            ffxDispatch=reinterpret_cast<PfnFfxDispatch>(GetProcAddress(dll,"ffxDispatch"));
            if(!ffxCreate||!ffxDestroy||!ffxQuery||!ffxDispatch)return -__LINE__;
#else
            return -1002;
#endif
        }else{
            dll=LoadLibraryExW(path.c_str(),nullptr,LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR|LOAD_LIBRARY_SEARCH_SYSTEM32);
            if(!dll)return -__LINE__;
#define FN(v,f) v=reinterpret_cast<decltype(v)>(GetProcAddress(dll,#f));if(!v)return -__LINE__
            FN(create,xessD3D12CreateContext);FN(setup,xessD3D12Init);FN(execute,xessD3D12Execute);
            FN(destroy,xessDestroyContext);FN(setScale,xessSetVelocityScale);
#undef FN
        }
        ComPtr<IDXGIDevice> dx;ComPtr<IDXGIAdapter> adapter;
        HR(dev.As(&dx));HR(dx->GetAdapter(&adapter));
        HR(D3D12CreateDevice(adapter.Get(),D3D_FEATURE_LEVEL_12_0,IID_PPV_ARGS(&gpu)));
        D3D12_COMMAND_QUEUE_DESC q{};HR(gpu->CreateCommandQueue(&q,IID_PPV_ARGS(&queue)));
        HR(gpu->CreateFence(0,D3D12_FENCE_FLAG_SHARED,IID_PPV_ARGS(&timeline)));
        HANDLE handle{};
        HR(gpu->CreateSharedHandle(timeline.Get(),nullptr,GENERIC_ALL,nullptr,&handle));
        auto hr=dev->OpenSharedFence(handle,IID_PPV_ARGS(&sync));CloseHandle(handle);HR(hr);
        for(auto& a:slot)HR(gpu->CreateCommandAllocator(q.Type,IID_PPV_ARGS(&a)));
        HR(gpu->CreateCommandList(0,q.Type,slot[0].Get(),nullptr,IID_PPV_ARGS(&cmd)));HR(cmd->Close());
        auto [W,H,w,h,color,out,quality,fsr]=size;
        if(fsr){
#if XE_FSR_UPSCALE
            ffxCreateBackendDX12Desc backend{};
            backend.header.type=FFX_API_CREATE_CONTEXT_DESC_TYPE_BACKEND_DX12;
            backend.device=gpu.Get();
            ffxCreateContextDescUpscaleVersion apiVer{};
            apiVer.header.type=FFX_API_CREATE_CONTEXT_DESC_TYPE_UPSCALE_VERSION;
            apiVer.header.pNext=&backend.header;
            apiVer.version=FFX_UPSCALER_VERSION;
            ffxCreateContextDescUpscale settings{};
            settings.header.type=FFX_API_CREATE_CONTEXT_DESC_TYPE_UPSCALE;
            settings.header.pNext=&apiVer.header;
            settings.flags=FFX_UPSCALE_ENABLE_DEPTH_INVERTED|FFX_UPSCALE_ENABLE_AUTO_EXPOSURE|FFX_UPSCALE_ENABLE_DYNAMIC_RESOLUTION|
                (isLdrColor(color)?FFX_UPSCALE_ENABLE_NON_LINEAR_COLORSPACE:FFX_UPSCALE_ENABLE_HIGH_DYNAMIC_RANGE);
            settings.maxRenderSize={W,H};
            settings.maxUpscaleSize={W,H};
            ffxReturnCode_t rc=ffxCreate(&ffxCtx,&settings.header,nullptr);
            if(rc==FFX_API_RETURN_PROVIDER_NO_SUPPORT_NEW_DESCTYPE||rc==FFX_API_RETURN_ERROR_UNKNOWN_DESCTYPE){
                settings.header.pNext=&backend.header;
                rc=ffxCreate(&ffxCtx,&settings.header,nullptr);
            }
            if(rc!=FFX_API_RETURN_OK||!ffxCtx)return rc==FFX_API_RETURN_NO_PROVIDER?-1002:-(1200+int(rc));
            ffxQueryGetProviderVersion pv{};
            pv.header.type=FFX_API_QUERY_DESC_TYPE_GET_PROVIDER_VERSION;
            if(ffxQuery(&ffxCtx,&pv.header)==FFX_API_RETURN_OK&&pv.versionName){
                size_t len=std::min(std::strlen(pv.versionName),sizeof(providerVersion)-1);
                std::memcpy(providerVersion,pv.versionName,len);
                providerVersion[len]='\0';
            }
            QueryPerformanceFrequency(&qpcFreq);
#else
            return -1002;
#endif
        }else{
            XE(create(gpu.Get(),&model));
            xess_d3d12_init_params_t settings{};
            settings.outputResolution={W,H};
            settings.qualitySetting=quality;
            settings.initFlags=XESS_INIT_FLAG_INVERTED_DEPTH;
            if(color==DXGI_FORMAT_R8G8B8A8_UNORM||color==DXGI_FORMAT_B8G8R8A8_UNORM||color==DXGI_FORMAT_B8G8R8X8_UNORM)
                settings.initFlags|=XESS_INIT_FLAG_LDR_INPUT_COLOR;
            XE(setup(model,&settings));
        }
        DXGI_FORMAT formats[]={DXGI_FORMAT_R16G16B16A16_FLOAT,DXGI_FORMAT_R16G16_FLOAT,DXGI_FORMAT_R32_FLOAT,DXGI_FORMAT_R16G16B16A16_FLOAT};
        D3D11_TEXTURE2D_DESC d{};d.Width=w;d.Height=h;d.ArraySize=d.MipLevels=d.SampleDesc.Count=1;
        d.BindFlags=D3D11_BIND_SHADER_RESOURCE|D3D11_BIND_UNORDERED_ACCESS;
        d.MiscFlags=D3D11_RESOURCE_MISC_SHARED_NTHANDLE|D3D11_RESOURCE_MISC_SHARED;
        for(int i=0;i<4;i++){
            auto& a=image[i];d.Format=formats[i];if(i==3){d.Width=W;d.Height=H;}
            HR(dev->CreateTexture2D(&d,nullptr,&a.tex));
            HR(dev->CreateShaderResourceView(a.tex.Get(),nullptr,&a.srv));
            HR(dev->CreateUnorderedAccessView(a.tex.Get(),nullptr,&a.uav));
            ComPtr<IDXGIResource1> dxgi;HR(a.tex.As(&dxgi));
            HR(dxgi->CreateSharedHandle(nullptr,DXGI_SHARED_RESOURCE_READ|DXGI_SHARED_RESOURCE_WRITE,nullptr,&handle));
            hr=gpu->OpenSharedHandle(handle,IID_PPV_ARGS(&a.res));CloseHandle(handle);HR(hr);
        }
        // Typed BGRA stores are optional in D3D11. Pack BGRA through a uint view
        // of a typeless texture, which still copies to the game's typed target.
        const bool bgra=out==DXGI_FORMAT_B8G8R8A8_UNORM||out==DXGI_FORMAT_B8G8R8X8_UNORM;
        d.MiscFlags=0;d.Format=!bgra?out:out==DXGI_FORMAT_B8G8R8A8_UNORM?DXGI_FORMAT_B8G8R8A8_TYPELESS:DXGI_FORMAT_B8G8R8X8_TYPELESS;
        HR(dev->CreateTexture2D(&d,nullptr,&dest));
        d.Width=w;d.Height=h;d.Format=color;d.BindFlags=D3D11_BIND_SHADER_RESOURCE;
        HR(dev->CreateTexture2D(&d,nullptr,&src));d.Format=DXGI_FORMAT_R24G8_TYPELESS;
        HR(dev->CreateTexture2D(&d,nullptr,&z));
        ComPtr<ID3D11ShaderResourceView> colorView,zView;
        HR(dev->CreateShaderResourceView(src.Get(),nullptr,&colorView));
        D3D11_SHADER_RESOURCE_VIEW_DESC vd{};vd.Format=DXGI_FORMAT_R24_UNORM_X8_TYPELESS;
        vd.ViewDimension=D3D11_SRV_DIMENSION_TEXTURE2D;vd.Texture2D.MipLevels=1;
        HR(dev->CreateShaderResourceView(z.Get(),&vd,&zView));
        D3D11_UNORDERED_ACCESS_VIEW_DESC packed{};packed.Format=DXGI_FORMAT_R32_UINT;packed.ViewDimension=D3D11_UAV_DIMENSION_TEXTURE2D;
        ComPtr<ID3D11UnorderedAccessView> result;HR(dev->CreateUnorderedAccessView(dest.Get(),bgra?&packed:nullptr,&result));
        ComPtr<ID3D11DeviceContext> deferred;HR(dev->CreateDeferredContext(0,&deferred));
        const char* store=bgra?
            "RWTexture2D<uint> o:register(u0);uint enc(float3 c){uint3 v=uint3(saturate(c)*255+.5);return 0xff000000|v.r<<16|v.g<<8|v.b;}":
            "RWTexture2D<float4> o:register(u0);float4 enc(float3 c){return float4(c,1);}";
        const char* shaders[]={
            "Texture2D<float4> c:register(t0);Texture2D<float> z:register(t1);RWTexture2D<float4> o:register(u0);RWTexture2D<float> d:register(u1);[numthreads(8,8,1)] void main(uint3 p:SV_DispatchThreadID){o[p.xy]=c[p.xy];d[p.xy]=z[p.xy];}",
            "Texture2D<float4> c:register(t0);[numthreads(8,8,1)] void main(uint3 p:SV_DispatchThreadID){o[p.xy]=enc(c[p.xy].rgb);}",
            // Same CAS curve as Sharpener.cs, fused into the existing XeSS
            // output conversion. Never retain an application back buffer.
            R"(
            Texture2D<float4> c:register(t0);
            cbuffer Settings:register(b0){float strength;float pad;uint W;uint H;};
            float3 L(int2 p){return c.Load(int3(clamp(p,int2(0,0),int2(W-1,H-1)),0)).rgb;}
            [numthreads(8,8,1)] void main(uint3 id:SV_DispatchThreadID){
                if(id.x>=W||id.y>=H)return;
                int2 p=id.xy;
                float3 b=L(p+int2(0,-1)),d=L(p+int2(-1,0)),e=L(p),f=L(p+int2(1,0)),h=L(p+int2(0,1));
                float3 a=L(p-1),g=L(p+int2(-1,1)),j=L(p+int2(1,-1)),i=L(p+1);
                float3 mn=saturate(min(min(b,h),min(e,min(d,f))));
                float3 mx=saturate(max(max(b,h),max(e,max(d,f))));
                mn+=saturate(min(mn,min(min(a,i),min(j,g))));
                mx+=saturate(max(mx,max(max(a,i),max(j,g))));
                float3 weight=-sqrt(max(1e-5,saturate(min(mn,2-mx)/max(mx,1e-5))))/(8-3*strength);
                float3 result=max(0,(e+(b+d+f+h)*weight)/(1+4*weight));
                o[p]=enc(lerp(e,result,saturate(2*strength)));
            })"};
        for(int i=0;i<3;i++){
            if(i==2){
                D3D11_BUFFER_DESC cb{};cb.ByteWidth=16;cb.BindFlags=D3D11_BIND_CONSTANT_BUFFER;
                HR(dev->CreateBuffer(&cb,nullptr,&casParams));
                deferred->CSSetConstantBuffers(0,1,casParams.GetAddressOf());
            }
            ComPtr<ID3DBlob> blob;ComPtr<ID3D11ComputeShader> shader;
            const std::string hlsl=std::string(i?store:"")+shaders[i];
            HR(D3DCompile(hlsl.data(),hlsl.size(),nullptr,nullptr,nullptr,"main","cs_5_0",0,0,&blob,nullptr));
            HR(dev->CreateComputeShader(blob->GetBufferPointer(),blob->GetBufferSize(),nullptr,&shader));
            deferred->CSSetShader(shader.Get(),nullptr,0);
            ID3D11ShaderResourceView* in[]={i?image[3].srv.Get():colorView.Get(),zView.Get()};
            ID3D11UnorderedAccessView* target[]={i?result.Get():image[0].uav.Get(),image[2].uav.Get()};
            deferred->CSSetShaderResources(0,i?1:2,in);deferred->CSSetUnorderedAccessViews(0,i?1:2,target,nullptr);
            deferred->Dispatch(((i?W:w)+7)/8,((i?H:h)+7)/8,1);
            HR(deferred->FinishCommandList(FALSE,(i==2?sharpen:i?finish:prepare).GetAddressOf()));
        }
        return 0;
    }
    int run(ID3D11Texture2D* color,ID3D11Texture2D* depth,ID3D11Texture2D* velocity,ID3D11Texture2D* target,
            UINT w,UINT h,float jx,float jy,float mx,float my,bool reset,float strength){
        if(frame>=3&&timeline->GetCompletedValue()<(frame-2)*2){discontinuity=true;return 2;}
        auto& a=slot[frame%3];HR(a->Reset());HR(cmd->Reset(a.Get(),nullptr));
        if(!size.fsr&&(mx!=vx||my!=vy)){XE(setScale(model,mx,my));vx=mx;vy=my;}
        D3D12_RESOURCE_BARRIER barriers[4]{};
        for(int i=0;i<4;i++){
            barriers[i].Transition={image[i].res.Get(),0,D3D12_RESOURCE_STATE_COMMON,
                i==3?D3D12_RESOURCE_STATE_UNORDERED_ACCESS:D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE};
        }
        cmd->ResourceBarrier(4,barriers);
        const bool doReset=reset||discontinuity||prevW!=w||prevH!=h;
        if(size.fsr){
#if XE_FSR_UPSCALE
            LARGE_INTEGER now{};QueryPerformanceCounter(&now);
            float dt=16.67f;
            if(lastQpc.QuadPart&&qpcFreq.QuadPart&&!doReset)
                dt=std::clamp(float(double(now.QuadPart-lastQpc.QuadPart)*1000.0/double(qpcFreq.QuadPart)),1.f,100.f);
            lastQpc=now;
            ffxDispatchDescUpscale fd{};
            fd.header.type=FFX_API_DISPATCH_DESC_TYPE_UPSCALE;
            fd.commandList=cmd.Get();
            fd.color=ffxApiGetResourceDX12(image[0].res.Get(),FFX_API_RESOURCE_STATE_COMPUTE_READ);
            fd.motionVectors=ffxApiGetResourceDX12(image[1].res.Get(),FFX_API_RESOURCE_STATE_COMPUTE_READ);
            fd.depth=ffxApiGetResourceDX12(image[2].res.Get(),FFX_API_RESOURCE_STATE_COMPUTE_READ);
            fd.output=ffxApiGetResourceDX12(image[3].res.Get(),FFX_API_RESOURCE_STATE_UNORDERED_ACCESS);
            fd.jitterOffset={jx,jy};
            fd.motionVectorScale={mx,my};
            fd.renderSize={w,h};
            fd.upscaleSize={size.W,size.H};
            fd.enableSharpening=strength>0.001f;
            fd.sharpness=std::clamp(strength,0.f,1.f);
            fd.frameTimeDelta=dt;
            fd.preExposure=1.f;
            fd.reset=doReset;
            fd.cameraNear=frameCam.nearPlane;
            fd.cameraFar=frameCam.farPlane;
            fd.cameraFovAngleVertical=frameCam.fovY;
            fd.viewSpaceToMetersFactor=1.f;
            fd.flags=isLdrColor(size.color)?FFX_UPSCALE_FLAG_NON_LINEAR_COLOR_SRGB:0u;
            if(ffxReturnCode_t rc=ffxDispatch(&ffxCtx,&fd.header);rc!=FFX_API_RETURN_OK)return -(1400+int(rc));
#else
            return -1002;
#endif
        }else{
            xess_d3d12_execute_params_t p{};
            p.pColorTexture=image[0].res.Get();p.pVelocityTexture=image[1].res.Get();
            p.pDepthTexture=image[2].res.Get();p.pOutputTexture=image[3].res.Get();
            p.inputWidth=w;p.inputHeight=h;p.jitterOffsetX=jx;p.jitterOffsetY=jy;
            p.exposureScale=1.f;p.resetHistory=doReset;
            XE(execute(model,cmd.Get(),&p));
        }
        for(auto& b:barriers)std::swap(b.Transition.StateBefore,b.Transition.StateAfter);
        cmd->ResourceBarrier(4,barriers);HR(cmd->Close());
        D3D11_BOX box{0,0,0,w,h,1};
        ctx->CopySubresourceRegion(src.Get(),0,0,0,0,color,0,&box);
        D3D11_TEXTURE2D_DESC zd{};depth->GetDesc(&zd);
        if(zd.Width==size.w&&zd.Height==size.h&&zd.MipLevels==1)ctx->CopyResource(z.Get(),depth);
        else ctx->CopySubresourceRegion(z.Get(),0,0,0,0,depth,0,zd.Width==w&&zd.Height==h?nullptr:&box);
        ctx->CopySubresourceRegion(image[1].tex.Get(),0,0,0,0,velocity,0,&box);
        ctx->ExecuteCommandList(prepare.Get(),TRUE);
        const auto value=(frame+1)*2;
        HR(ctx->Signal(sync.Get(),value-1));ctx->Flush();
        HR(queue->Wait(timeline.Get(),value-1));
        ID3D12CommandList* list[]={cmd.Get()};queue->ExecuteCommandLists(1,list);
        HR(queue->Signal(timeline.Get(),value));++frame;
        HR(ctx->Wait(sync.Get(),value));
        const bool useCas=!size.fsr&&strength>0;
        if(useCas&&strength!=uploaded){
            struct Params{float strength,pad;UINT w,h;} params{strength,0,size.W,size.H};
            ctx->UpdateSubresource(casParams.Get(),0,nullptr,&params,0,0);
            uploaded=strength;
        }
        ctx->ExecuteCommandList(useCas?sharpen.Get():finish.Get(),TRUE);
        ctx->CopyResource(target,dest.Get());
        prevW=w;prevH=h;discontinuity=false;
        return 0;
    }
};

struct Session:Xe{
    HMODULE owner{};
    HANDLE stop=CreateEventW(nullptr,TRUE,FALSE,nullptr);
    ~Session(){if(stop)CloseHandle(stop);}
    static DWORD WINAPI worker(void* raw){
        auto s=static_cast<Session*>(raw);
        auto dll=s->owner;
        try{s->status=s->init();}catch(...){s->status=-900;}
        WaitForSingleObject(s->stop,INFINITE);
        delete s;
        if(dll)FreeLibraryAndExitThread(dll,0);
        return 0;
    }
};
API void closeXe(Session* s){if(s)SetEvent(s->stop);}
API int xeProviderVersionV1(Session* s,char* buf,int cap){
    if(!s||!buf||cap<=0||s->status.load()!=0)return 0;
    int n=int(std::strlen(s->providerVersion));
    if(n>=cap)n=cap-1;
    if(n>0)std::memcpy(buf,s->providerVersion,n);
    buf[n]='\0';
    return n;
}
static DXGI_FORMAT typedFormat(DXGI_FORMAT f){
    switch(f){
        case DXGI_FORMAT_R16G16B16A16_TYPELESS:return DXGI_FORMAT_R16G16B16A16_FLOAT;
        case DXGI_FORMAT_R10G10B10A2_TYPELESS:return DXGI_FORMAT_R10G10B10A2_UNORM;
        case DXGI_FORMAT_R8G8B8A8_TYPELESS:return DXGI_FORMAT_R8G8B8A8_UNORM;
        case DXGI_FORMAT_B8G8R8A8_TYPELESS:return DXGI_FORMAT_B8G8R8A8_UNORM;
        case DXGI_FORMAT_B8G8R8X8_TYPELESS:return DXGI_FORMAT_B8G8R8X8_UNORM;
        default:return f;
    }
}
static bool allowed(DXGI_FORMAT f){
    return f==DXGI_FORMAT_R16G16B16A16_FLOAT||f==DXGI_FORMAT_R11G11B10_FLOAT||f==DXGI_FORMAT_R8G8B8A8_UNORM||f==DXGI_FORMAT_R10G10B10A2_UNORM||
        f==DXGI_FORMAT_B8G8R8A8_UNORM||f==DXGI_FORMAT_B8G8R8X8_UNORM;
}
static int dispatchXe(Session** ref,const wchar_t* path,ID3D11Texture2D* color,ID3D11Texture2D* z,ID3D11Texture2D* motion,ID3D11Texture2D* dst,
    UINT w,UINT h,float jx,float jy,float mx,float my,int cut,int preset,float strength,
    DXGI_FORMAT viewFormat=DXGI_FORMAT_UNKNOWN,DXGI_FORMAT outputView=DXGI_FORMAT_UNKNOWN){
    try{
        if(!ref||!path||!color||!z||!motion||!dst||!std::isfinite(mx)||!std::isfinite(my)||!std::isfinite(jx)||!std::isfinite(jy))return -2;
        D3D11_TEXTURE2D_DESC c{},d{},v{},o{};
        color->GetDesc(&c);z->GetDesc(&d);motion->GetDesc(&v);dst->GetDesc(&o);
        // A typeless input must be copied into its bound SRV's compatible
        // typed format.
        if(viewFormat!=DXGI_FORMAT_UNKNOWN)c.Format=viewFormat;
        if(outputView!=DXGI_FORMAT_UNKNOWN)o.Format=outputView;
        c.Format=typedFormat(c.Format);
        o.Format=typedFormat(o.Format);
        if(!allowed(c.Format)||!allowed(o.Format)||o.MipLevels!=1||v.Format!=DXGI_FORMAT_R16G16_FLOAT||
           (d.Format!=DXGI_FORMAT_R24G8_TYPELESS&&d.Format!=DXGI_FORMAT_D24_UNORM_S8_UINT))return -3;
        if(w<128||h<72||o.Width>7680||o.Height>4320||std::abs(jx)>.501f||std::abs(jy)>.501f)return -4;
        for(auto& desc:{c,d,v,o})if(desc.SampleDesc.Count!=1||desc.ArraySize!=1||desc.Width<w||desc.Height<h)return -5;
        ComPtr<ID3D11Device> dev;dst->GetDevice(&dev);
        for(auto* t:{color,z,motion}){ComPtr<ID3D11Device> a;t->GetDevice(&a);if(a.Get()!=dev.Get())return -6;}
        const bool fsr=isFsrLoaderPath(path);
        // Dynamic subrect changes must not recreate the temporal history every frame.
        auto quality=fsr?XESS_QUALITY_SETTING_AA:
            (*ref)?(*ref)->size.quality:
            (w==o.Width&&h==o.Height?XESS_QUALITY_SETTING_AA:
             w*100>=o.Width*63?XESS_QUALITY_SETTING_ULTRA_QUALITY:
             w*100>=o.Width*55?XESS_QUALITY_SETTING_QUALITY:
             w*100>=o.Width*43?XESS_QUALITY_SETTING_PERFORMANCE:XESS_QUALITY_SETTING_ULTRA_PERFORMANCE);
        if(!fsr&&preset>=XESS_QUALITY_SETTING_ULTRA_PERFORMANCE&&preset<=XESS_QUALITY_SETTING_AA)
            quality=static_cast<xess_quality_settings_t>(preset);
        Layout layout{o.Width,o.Height,o.Width,o.Height,c.Format,o.Format,quality,fsr};
        ComPtr<ID3D11Device5> current;HR(dev.As(&current));
        if(*ref&&((*ref)->size!=layout||(*ref)->dev.Get()!=current.Get())){closeXe(*ref);*ref=nullptr;}
        if(!*ref){
            if(dev->GetCreationFlags()&D3D11_CREATE_DEVICE_SINGLETHREADED)return -7;
            auto s=std::make_unique<Session>();
            s->path=path;s->size=layout;s->dev=current;
            ComPtr<ID3D11DeviceContext> ctx;dev->GetImmediateContext(&ctx);HR(ctx.As(&s->ctx));
            if(!s->stop)return -8;
#ifndef XE_TEST
            if(!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,reinterpret_cast<LPCWSTR>(&Session::worker),&s->owner))return -9;
#endif
            auto thread=CreateThread(nullptr,0,Session::worker,s.get(),0,nullptr);
            if(!thread){if(s->owner)FreeLibrary(s->owner);return -10;}
            CloseHandle(thread);*ref=s.release();return 1;
        }
        auto& s=**ref;
        if(int code=s.status.load())return code;
        int code=s.run(color,z,motion,dst,w,h,jx,jy,mx,my,cut!=0,strength);
        if(code<0)s.status=code;
        return code;
    }catch(...){return -900;}
}

API int applyXe(Session** ref,const wchar_t* path,ID3D11Texture2D* color,ID3D11Texture2D* z,ID3D11Texture2D* motion,ID3D11Texture2D* dst,
    UINT w,UINT h,float jx,float jy,float mx,float my,int cut){
    return dispatchXe(ref,path,color,z,motion,dst,w,h,jx,jy,mx,my,cut,0,0);
}

// The game's spatial output can have a separate final sharpening pass.
// Remember only the immediately preceding offscreen target and its input.
// Managed storage is two zeroed pointers, cleared on consumption or interruption.
struct SpatialPass {
    ID3D11Texture2D* target;
    ID3D11ShaderResourceView* input;
};
// V5 also records the viewport BEFORE the game binds the final output.
// Keep the original two-pointer ABI intact for existing callers.
struct SpatialPassV2:SpatialPass {
    D3D11_VIEWPORT viewport{};
    DXGI_FORMAT format{};
};
// Return false for multiple outputs, including sparse slots. OMGetRenderTargets
// adds one reference per non-null view, even when a pass is rejected.
static bool singleOutput(ID3D11DeviceContext* ctx,ComPtr<ID3D11RenderTargetView>& first,
                         ComPtr<ID3D11DepthStencilView>& depth){
    ID3D11RenderTargetView* targets[D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT]{};
    ctx->OMGetRenderTargets(D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT,targets,&depth);
    first.Attach(targets[0]);
    bool single=true;
    for(UINT i=1;i<D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT;++i)
        if(targets[i]){targets[i]->Release();single=false;}
    return single;
}
// Optional diagnostics. Store values only, never retain a view or expose a GPU address.
struct SpatialStep {
    const char* reason=nullptr;
    UINT width=0,height=0,format=0;
};
static_assert(sizeof(SpatialStep)==24);
static void observe(SpatialPass* pass,ID3D11Texture2D* back,SpatialPassV2* detail,
                    ID3D11Texture2D* sceneDepth=nullptr,SpatialStep* step=nullptr){
    if(detail){detail->viewport={};detail->format=DXGI_FORMAT_UNKNOWN;}
    if(!pass)return;
    if(pass->input)pass->input->Release();
    if(pass->target)pass->target->Release();
    *pass={};
    if(!back)return;
    ComPtr<ID3D11Device> dev;back->GetDevice(&dev);
    ComPtr<ID3D11DeviceContext> ctx;dev->GetImmediateContext(&ctx);
    ComPtr<ID3D11RenderTargetView> rtv;
    ComPtr<ID3D11DepthStencilView> depth;
    auto reject=[&](const char* reason){if(step)step->reason=reason;};
    if(!singleOutput(ctx.Get(),rtv,depth))return reject("multiple RTVs");
    if(!rtv)return reject(depth?"depth only":"empty OM");
    if(depth){
        // A colour pass can leave the game's DSV bound. Never accept an
        // arbitrary depth attachment (e.g. a shadow or character preview).
        if(!sceneDepth)return reject("unexpected DSV");
        ComPtr<ID3D11Resource> bound;
        depth->GetResource(&bound);
        if(bound.Get()!=sceneDepth)return reject("foreign DSV");
    }
    ComPtr<ID3D11Resource> resource;rtv->GetResource(&resource);
    ComPtr<ID3D11Texture2D> target;
    if(resource.Get()==back)return reject("backbuffer");
    if(FAILED(resource.As(&target)))return reject("not Texture2D");
    D3D11_TEXTURE2D_DESC d{},o{};target->GetDesc(&d);back->GetDesc(&o);
    if(step){step->width=d.Width;step->height=d.Height;step->format=d.Format;}
    if(d.SampleDesc.Count!=1||d.ArraySize!=1||d.MipLevels!=1)return reject("samples/array/mips");
    if(!(d.BindFlags&D3D11_BIND_SHADER_RESOURCE))return reject("no SRV flag");
    if(detail){
        D3D11_RENDER_TARGET_VIEW_DESC rd{};rtv->GetDesc(&rd);
        UINT count=1;ctx->RSGetViewports(&count,&detail->viewport);
        if(count==1&&rd.ViewDimension==D3D11_RTV_DIMENSION_TEXTURE2D&&!rd.Texture2D.MipSlice&&allowed(rd.Format))
            detail->format=rd.Format;
        if(step){
            step->format=rd.Format;
            if(count!=1)step->reason="viewport count";
            else if(detail->format==DXGI_FORMAT_UNKNOWN)step->reason="RTV format/view";
        }
    }
    pass->target=target.Detach();
    if(d.Width!=o.Width||d.Height!=o.Height)return;
    if(detail&&detail->format!=DXGI_FORMAT_UNKNOWN&&detail->viewport.Width<o.Width&&detail->viewport.Height<o.Height)return;
    ComPtr<ID3D11ShaderResourceView> view;ctx->PSGetShaderResources(0,1,&view);
    if(!view)return;
    ComPtr<ID3D11Resource> source;view->GetResource(&source);
    if(source.Get()!=back)pass->input=view.Detach();
}
API void observeSpatial(SpatialPass* pass,ID3D11Texture2D* back){observe(pass,back,nullptr);}
API void observeSpatialV2(SpatialPassV2* pass,ID3D11Texture2D* back){observe(pass,back,pass);}
// V6 keeps one pre-scale target through a bounded chain of small colour
// passes. The hook runs BEFORE each bind. Match the announced texture
// against the actual RTV at the next bind, never by dimensions alone.
struct SpatialTrail {
    SpatialPassV2 prior{},scene{};
    ID3D11Texture2D* pending=nullptr;
    ID3D11Texture2D* output=nullptr; // identity only, never retain a swap-chain buffer
    UINT hops=0;
    D3D11_VIEWPORT current{};
    UINT count=0;
};
static_assert(sizeof(SpatialTrail)==144);
static bool sceneOrigin(const D3D11_VIEWPORT& vp){
    return vp.TopLeftX==vp.TopLeftY&&(vp.TopLeftX==0||vp.TopLeftX==.5f);
}
static bool sceneView(const D3D11_VIEWPORT& vp,UINT w,UINT h){
    return sceneOrigin(vp)&&vp.Width==w&&vp.Height==h;
}
static bool smallView(const SpatialPassV2& pass,UINT w,UINT h){
    const auto& vp=pass.viewport;
    return pass.target&&pass.format!=DXGI_FORMAT_UNKNOWN&&sceneOrigin(vp)&&
        vp.Width>=1&&vp.Height>=1&&vp.Width*2<=w+2&&vp.Height*2<=h+2&&
        std::abs(vp.Width*h-vp.Height*w)<=3.f*std::max(w,h);
}
// The optional unbind is allowed only AFTER the last auxiliary RTV was
// verified. A subsequent output bind must still find an empty OM stage.
API void observeSpatialV5(SpatialTrail* t,ID3D11Texture2D* back,ID3D11Texture2D* next,UINT w,UINT h,
                          ID3D11Texture2D* sceneDepth,int resume,SpatialStep* step){
    if(step)*step={};
    if(!t)return;
    if(resume&&back&&!next&&!t->pending&&t->output==back&&t->scene.target&&
       t->hops&&sceneView(t->scene.viewport,w,h)&&smallView(t->prior,w,h)){
        ComPtr<ID3D11Device> dev;back->GetDevice(&dev);
        ComPtr<ID3D11DeviceContext> ctx;dev->GetImmediateContext(&ctx);
        ComPtr<ID3D11RenderTargetView> rtv;
        ComPtr<ID3D11DepthStencilView> depth;
        if(singleOutput(ctx.Get(),rtv,depth)&&!rtv&&!depth){
            if(step)step->reason="resume";
            return;
        }
    }
    observe(&t->prior,back,&t->prior,next&&!t->pending?sceneDepth:nullptr,step);
    // Before the output bind, surface the observed viewport for diagnostics.
    t->current=t->prior.viewport;t->count=0;
    const bool linked=back&&t->output==back&&t->pending&&t->pending==t->prior.target&&smallView(t->prior,w,h)&&
        sceneView(t->scene.viewport,w,h);
    if(step&&!step->reason){
        if(resume)step->reason="resume rejected";
        else if(t->pending){
            step->reason=t->output!=back?"output changed":t->pending!=t->prior.target?"RTV mismatch":
                !smallView(t->prior,w,h)?"aux viewport":!linked?"scene viewport changed":
                next&&t->hops>=6?"hop limit":"linked";
        }else step->reason=!next?"direct":sceneView(t->prior.viewport,w,h)?"scene":"not scene viewport";
    }
    t->output=back;
    if(t->pending){t->pending->Release();t->pending=nullptr;}
    if(!linked||(next&&t->hops>=6)){
        observeSpatialV2(&t->scene,nullptr);
        t->hops=0;
    }
    if(!back||!next)return;
    if(!t->scene.target&&t->prior.target&&t->prior.format!=DXGI_FORMAT_UNKNOWN&&sceneView(t->prior.viewport,w,h)){
        t->scene=t->prior;
        t->prior={}; // transfer both COM references
    }
    // Only the final observation belongs in the direct-input slot.
    observeSpatialV2(&t->prior,nullptr);
    if(!t->scene.target)return;
    if(next==back||next==t->scene.target){
        if(step)step->reason="aliases scene/output";
        observeSpatialV2(&t->scene,nullptr);t->hops=0;return;
    }
    next->AddRef();t->pending=next;++t->hops;
}
API void observeSpatialV4(SpatialTrail* t,ID3D11Texture2D* back,ID3D11Texture2D* next,UINT w,UINT h,
                          ID3D11Texture2D* sceneDepth,int resume){
    observeSpatialV5(t,back,next,w,h,sceneDepth,resume,nullptr);
}
API void observeSpatialV3(SpatialTrail* t,ID3D11Texture2D* back,ID3D11Texture2D* next,UINT w,UINT h){
    observeSpatialV4(t,back,next,w,h,nullptr,0);
}
// A game-rendered frame can still feed FG when the pre-scale colour is
// unavailable. Validate the actual output, viewport, depth and motion first.
// Only static strings cross the call boundary, consumed before unloading Xe.
struct SpatialProbe {const char* reason=nullptr;int slot=-1;};
static const char* spatialRejection(ID3D11Device* dev,ID3D11Texture2D* depth,
                          ID3D11Texture2D* velocity,const D3D11_TEXTURE2D_DESC& o,UINT w,UINT h,bool paired,bool allowAA=false){
    if(!allowed(o.Format)||o.SampleDesc.Count!=1||o.ArraySize!=1||o.MipLevels!=1)return "output format";
    if(w<128||h<72||((w>=o.Width||h>=o.Height)&&!(allowAA&&w==o.Width&&h==o.Height))||w*3+2<o.Width||h*3+2<o.Height||
       std::abs(INT64(w)*o.Height-INT64(h)*o.Width)>3LL*std::max(o.Width,o.Height))return "scale/aspect";
    D3D11_TEXTURE2D_DESC d{},v{};depth->GetDesc(&d);velocity->GetDesc(&v);
    if(v.Format!=DXGI_FORMAT_R16G16_FLOAT||
       (d.Format!=DXGI_FORMAT_R24G8_TYPELESS&&d.Format!=DXGI_FORMAT_D24_UNORM_S8_UINT))return "depth/motion format";
    for(auto a:{d,v}){
        if(a.SampleDesc.Count!=1)return "depth/motion samples";
        if(a.ArraySize!=1)return "depth/motion array";
        if(a.MipLevels!=1)return "depth/motion mips";
        if(a.Width==w&&a.Height==h)continue;
        // Padded buffers require a validated active rect from the game.
        // Accept output-sized storage or matching padded allocations.
        if(!paired||a.Width<w||a.Height<h||a.Width>o.Width||a.Height>o.Height||
           ((a.Width!=o.Width||a.Height!=o.Height)&&(d.Width!=v.Width||d.Height!=v.Height)))
            return "depth/motion dimensions";
    }
    for(auto t:{depth,velocity}){ComPtr<ID3D11Device> gpu;t->GetDevice(&gpu);if(gpu.Get()!=dev)return "device";}
    return nullptr;
}
#include "Easu.h"

// Called before the UI target bind. Only consume a render-sized scene,
// never pass a game-upscaled backbuffer to XeSS as low-resolution colour.
static int replaceScene(Session** s,const wchar_t* path,ID3D11Texture2D* depth,ID3D11Texture2D* velocity,
    ID3D11Texture2D* expected,UINT w,UINT h,int cut,int preset,float strength,const SpatialPass* pass,SpatialProbe* probe,const SpatialPassV2* detail,bool paired,SpatialTrail* trail=nullptr){
    if(probe)*probe={};
    auto reject=[&](const char* reason){if(probe)probe->reason=reason;return 3;};
    if(!std::isfinite(strength)||strength<0||strength>1||(preset&&(preset<100||preset>106)))return -2;
    if(!depth||!velocity||!expected)return reject("missing texture");
    if(trail&&trail->output&&trail->output!=expected)return reject("output changed");
    ComPtr<ID3D11Device> dev;expected->GetDevice(&dev);
    ComPtr<ID3D11DeviceContext> ctx;dev->GetImmediateContext(&ctx);
    ComPtr<ID3D11RenderTargetView> rtv;
    ComPtr<ID3D11DepthStencilView> boundDepth;
    ctx->OMGetRenderTargets(1,&rtv,&boundDepth);if(!rtv)return reject("missing RTV");
    ComPtr<ID3D11Resource> target;rtv->GetResource(&target);
    if(target.Get()!=expected)return reject("RTV mismatch");
    D3D11_TEXTURE2D_DESC out{};expected->GetDesc(&out);
    if(w>out.Width||h>out.Height||!h||!w)return reject("dimensions");
    if(w==out.Width&&h==out.Height)
        return dispatchXe(s,path,expected,depth,velocity,expected,w,h,0,0,float(w),float(h),cut,preset,strength);
    ComPtr<ID3D11ShaderResourceView> first,view;ctx->PSGetShaderResources(0,1,&first);
    ComPtr<ID3D11Resource> source;
    if(first)first->GetResource(&source);
    int slot=first?0:-1;
    // Prefer an exact resource match even if PS 0 contains a different input.
    // Never pick a nonzero slot by dimensions alone.
    bool otherBound=false,sceneBound=false;
    if(!boundDepth&&pass&&pass->target){
        if(pass->target==source.Get())view=pass->input;
        else{
            ID3D11ShaderResourceView* slots[7]{};
            ctx->PSGetShaderResources(1,7,slots);
            for(int i=0;i<7;i++)if(auto item=slots[i]){
                otherBound=true;
                if(!view){
                    ComPtr<ID3D11Resource> r;item->GetResource(&r);
                    if(pass->target==r.Get()){view=pass->input?pass->input:item;slot=i+1;}
                    else if(trail&&trail->scene.target==r.Get()){sceneBound=true;slot=i+1;}
                }
                item->Release();
            }
        }
    }
    // A stale or unusable intermediate must not hide a valid direct scene.
    for(auto candidate:{view.Get(),first.Get()}){
        if(!candidate)continue;
        if(probe)probe->slot=candidate==view.Get()?slot:0;
        D3D11_SHADER_RESOURCE_VIEW_DESC srv{};candidate->GetDesc(&srv);
        ComPtr<ID3D11Resource> r;candidate->GetResource(&r);
        ComPtr<ID3D11Texture2D> color;
        if(srv.ViewDimension==D3D11_SRV_DIMENSION_TEXTURE2D&&!srv.Texture2D.MostDetailedMip&&
           allowed(srv.Format)&&r.Get()!=expected&&r.Get()!=depth&&r.Get()!=velocity&&SUCCEEDED(r.As(&color))){
            D3D11_TEXTURE2D_DESC d{};color->GetDesc(&d);
            if(d.Width==w&&d.Height==h&&d.SampleDesc.Count==1&&d.ArraySize==1)
                return dispatchXe(s,path,color.Get(),depth,velocity,expected,w,h,0,0,float(w),float(h),cut,preset,strength,srv.Format);
        }
    }
    if(boundDepth)return reject("depth bound");
    if(!pass)return reject("V2");
    UINT count=1;D3D11_VIEWPORT current{};ctx->RSGetViewports(&count,&current);
    if(trail){trail->current=current;trail->count=count;}
    if(auto reason=spatialRejection(dev.Get(),depth,velocity,out,w,h,paired))return reject(reason);
    const bool tracked=trail&&paired;
    const bool full=count==1&&sceneView(current,out.Width,out.Height)&&(tracked||current.TopLeftX==0);
    // A render-sized viewport alone does not prove the game filled the
    // backbuffer. Only proceed if XeSS can replace the entire output.
    if(!full&&!(tracked&&count==1&&sceneView(current,w,h)))return reject("viewport");
    // Keep direct SRVs first. A tracked scene can survive a smaller FX
    // pass only if the game cleared its inputs or still references it.
    const auto* scene=tracked&&trail->scene.target&&!trail->pending?&trail->scene:detail;
    if(paired&&scene&&scene->target&&scene->target!=expected&&scene->target!=depth&&scene->target!=velocity&&
       scene->format!=DXGI_FORMAT_UNKNOWN&&((!first&&!otherBound)||source.Get()==scene->target||
       (scene==detail&&view&&!pass->input)||(scene!=detail&&sceneBound))){
        const auto& vp=scene->viewport;
        D3D11_TEXTURE2D_DESC c{},z{};scene->target->GetDesc(&c);depth->GetDesc(&z);
        if(sceneView(vp,w,h)&&(tracked||vp.TopLeftX==0)&&
           ((c.Width==w&&c.Height==h)||(c.Width==out.Width&&c.Height==out.Height)||
            (c.Width==z.Width&&c.Height==z.Height))){
            if(probe){
                probe->reason=scene==detail?"scene viewport":"tracked scene";
                if(scene!=detail&&sceneBound)probe->slot=slot;
            }
            return dispatchXe(s,path,scene->target,depth,velocity,expected,w,h,0,0,float(w),float(h),cut,preset,strength,scene->format);
        }
    }
    if(!full)return reject("viewport");
    if(probe)probe->reason="verified game frame";
    return 5;
}
API int replaceSpatialV6(Session** s,const wchar_t* path,ID3D11Texture2D* depth,ID3D11Texture2D* velocity,
    ID3D11Texture2D* expected,UINT w,UINT h,int cut,int preset,float strength,SpatialTrail* trail,SpatialProbe* probe,int paired){
    auto pass=trail?&trail->prior:nullptr;
    return replaceScene(s,path,depth,velocity,expected,w,h,cut,preset,strength,pass,probe,pass,paired!=0,trail);
}
API int replaceSpatialV5(Session** s,const wchar_t* path,ID3D11Texture2D* depth,ID3D11Texture2D* velocity,
    ID3D11Texture2D* expected,UINT w,UINT h,int cut,int preset,float strength,const SpatialPassV2* pass,SpatialProbe* probe,int paired){
    return replaceScene(s,path,depth,velocity,expected,w,h,cut,preset,strength,pass,probe,pass,paired!=0);
}
API int replaceSpatialV4(Session** s,const wchar_t* path,ID3D11Texture2D* depth,ID3D11Texture2D* velocity,
    ID3D11Texture2D* expected,UINT w,UINT h,int cut,int preset,float strength,const SpatialPass* pass,SpatialProbe* probe){
    return replaceScene(s,path,depth,velocity,expected,w,h,cut,preset,strength,pass,probe,nullptr,false);
}
API int replaceSpatialV3(Session** s,const wchar_t* path,ID3D11Texture2D* depth,ID3D11Texture2D* velocity,
    ID3D11Texture2D* expected,UINT w,UINT h,int cut,int preset,float strength,const SpatialPass* pass){
    return replaceSpatialV4(s,path,depth,velocity,expected,w,h,cut,preset,strength,pass,nullptr);
}
API int replaceSpatialV2(Session** s,const wchar_t* path,ID3D11Texture2D* depth,ID3D11Texture2D* velocity,
    ID3D11Texture2D* expected,UINT w,UINT h,int cut,int preset,float strength){
    return replaceSpatialV3(s,path,depth,velocity,expected,w,h,cut,preset,strength,nullptr);
}
API int replaceSpatial(Session** s,const wchar_t* path,ID3D11Texture2D* depth,ID3D11Texture2D* velocity,
    ID3D11Texture2D* expected,UINT w,UINT h,int cut){
    return replaceSpatialV2(s,path,depth,velocity,expected,w,h,cut,0,0);
}
