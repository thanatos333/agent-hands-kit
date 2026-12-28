#pragma once
#include <ColorCount.generated.h>
#include <ColorTrack.generated.h>
#include <ColorMoments.generated.h>

// Count and tracking dispatches share one input texture on the session's
// immediate context. Output buffers and pending readbacks remain independent.
struct ColorRegion {
    ComPtr<ID3D11Texture2D> texture;
    ComPtr<ID3D11ShaderResourceView> view;
    UINT width = 0, height = 0, smallUses = 0, peakW = 0, peakH = 0;

    HRESULT ensure(ID3D11Device* device, UINT w, UINT h) {
        bool fits = view && w <= width && h <= height;
        if (fits && UINT64(w) * h * 4 <= UINT64(width) * height) {
            if (w > peakW) peakW = w;
            if (h > peakH) peakH = h;
            if (++smallUses < 32) return S_OK;
            w = peakW;
            h = peakH;
            if (UINT64(w) * h * 4 <= UINT64(width) * height) fits = false;
        }
        smallUses = peakW = peakH = 0;
        if (fits) return S_OK;
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = w;
        desc.Height = h;
        desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
        desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        desc.BindFlags = D3D11_BIND_SHADER_RESOURCE;
        view.Reset();
        TRY(device->CreateTexture2D(&desc, nullptr, texture.ReleaseAndGetAddressOf()));
        TRY(device->CreateShaderResourceView(texture.Get(), nullptr, &view));
        width = w;
        height = h;
        return S_OK;
    }
};

struct ColorCounter {
    const UINT capacity;
    ColorRegion& input;
    const bool moments;
    explicit ColorCounter(ColorRegion& shared, UINT points = 0, bool summary = false)
        : capacity(points), input(shared), moments(summary) {}
    ComPtr<ID3D11ComputeShader> shader;
    ComPtr<ID3D11Buffer> options, result, staging;
    ComPtr<ID3D11UnorderedAccessView> uav;
    ComPtr<ID3D11DeviceContext4> commands;
    ComPtr<ID3D11Fence> fence;
    UINT64 serial = 0;
    HANDLE ready = nullptr;
    bool pending = false;
    ~ColorCounter() { if (ready) CloseHandle(ready); }

    static LONGLONG now() {
        LARGE_INTEGER t{};
        QueryPerformanceCounter(&t);
        return t.QuadPart;
    }

    // A timed-out submission retains the event until it signals. A later
    // request never interprets that submission's staging data as its own.
    HRESULT waitForReadback(LONGLONG deadline) {
        LARGE_INTEGER hz{};
        QueryPerformanceFrequency(&hz);
        auto left = deadline - now();
        DWORD ms = left <= 0 ? 0 : left > hz.QuadPart ? 1000 : DWORD((left * 1000) / hz.QuadPart);
        DWORD resultCode = WaitForSingleObject(ready, ms);
        if (resultCode == WAIT_TIMEOUT) return S_FALSE;
        if (resultCode != WAIT_OBJECT_0) return HRESULT_FROM_WIN32(GetLastError());
        pending = false;
        return now() < deadline ? S_OK : S_FALSE;
    }

    HRESULT init(ID3D11Device* device) {
        D3D11_BUFFER_DESC b{};
        b.ByteWidth = 32;
        b.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
        TRY(device->CreateBuffer(&b, nullptr, &options));
        b.ByteWidth = (1 + capacity) * sizeof(UINT);
        b.BindFlags = D3D11_BIND_UNORDERED_ACCESS;
        TRY(device->CreateBuffer(&b, nullptr, &result));
        D3D11_UNORDERED_ACCESS_VIEW_DESC view{};
        view.Format = DXGI_FORMAT_R32_UINT;
        view.ViewDimension = D3D11_UAV_DIMENSION_BUFFER;
        view.Buffer.NumElements = 1 + capacity;
        TRY(device->CreateUnorderedAccessView(result.Get(), &view, &uav));
        b.BindFlags = 0;
        b.Usage = D3D11_USAGE_STAGING;
        b.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        TRY(device->CreateBuffer(&b, nullptr, &staging));
        if (moments) return device->CreateComputeShader(momentCode, sizeof(momentCode), nullptr, &shader);
        if (capacity) return device->CreateComputeShader(trackCode, sizeof(trackCode), nullptr, &shader);
        return device->CreateComputeShader(colorCode, sizeof(colorCode), nullptr, &shader);
    }

    HRESULT score(ID3D11Device* device, ID3D11DeviceContext* ctx, ID3D11Texture2D* frame,
                  UINT x, UINT y, UINT w, UINT h, int rgb, int tol, UINT* hits, LONGLONG deadline = 0) {
        if (deadline) {
            if (now() >= deadline) return S_FALSE;
            if (!fence) {
                ComPtr<ID3D11Device5> gpu;
                TRY(device->QueryInterface(IID_PPV_ARGS(&gpu)));
                TRY(ctx->QueryInterface(IID_PPV_ARGS(&commands)));
                TRY(gpu->CreateFence(0, D3D11_FENCE_FLAG_NONE, IID_PPV_ARGS(&fence)));
            }
            if (!ready) {
                ready = CreateEventW(nullptr, FALSE, FALSE, nullptr);
                if (!ready) return HRESULT_FROM_WIN32(GetLastError());
            }
            if (pending) {
                TRY(device->GetDeviceRemovedReason());
                DWORD state = WaitForSingleObject(ready, 0);
                if (state == WAIT_TIMEOUT) return S_FALSE;
                if (state != WAIT_OBJECT_0) return HRESULT_FROM_WIN32(GetLastError());
                pending = false;
            }
        }
        if (!shader) TRY(init(device));
        TRY(input.ensure(device, w, h));
        D3D11_BOX box{x, y, 0, x+w, y+h, 1};
        ctx->CopySubresourceRegion(input.texture.Get(), 0, 0, 0, 0, frame, 0, &box);
        int params[8]{int(w), int(h), tol, int(capacity), (rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255, 0};
        ctx->UpdateSubresource(options.Get(), 0, nullptr, params, 0, 0);
        UINT zero[4]{};
        ctx->ClearUnorderedAccessViewUint(uav.Get(), zero);
        ctx->CSSetShader(shader.Get(), nullptr, 0);
        ctx->CSSetConstantBuffers(0, 1, options.GetAddressOf());
        ctx->CSSetShaderResources(0, 1, input.view.GetAddressOf());
        ctx->CSSetUnorderedAccessViews(0, 1, uav.GetAddressOf(), nullptr);
        ctx->Dispatch((w + 15) / 16, (h + 15) / 16, 1);
        ID3D11ShaderResourceView* noSrv = nullptr;
        ID3D11UnorderedAccessView* noUav = nullptr;
        ctx->CSSetShaderResources(0, 1, &noSrv);
        ctx->CSSetUnorderedAccessViews(0, 1, &noUav, nullptr);
        ctx->CopyResource(staging.Get(), result.Get());
        if (deadline) {
            TRY(commands->Signal(fence.Get(), ++serial));
            ctx->Flush();
            TRY(fence->SetEventOnCompletion(serial, ready));
            pending = true;
            HRESULT status = waitForReadback(deadline);
            if (status != S_OK) return status;
        }
        D3D11_MAPPED_SUBRESOURCE map{};
        HRESULT mapped = ctx->Map(staging.Get(), 0, D3D11_MAP_READ, deadline ? D3D11_MAP_FLAG_DO_NOT_WAIT : 0, &map);
        // Some drivers finish CPU-side staging after the GPU fence. Yield
        // between nonblocking polls and never extend the original deadline.
        if (deadline && mapped == DXGI_ERROR_WAS_STILL_DRAWING) {
            for (int attempt = 0; attempt < 128 && mapped == DXGI_ERROR_WAS_STILL_DRAWING; ++attempt) {
                SwitchToThread();
                if (now() >= deadline) return S_FALSE;
                mapped = ctx->Map(staging.Get(), 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &map);
            }
            if (mapped == DXGI_ERROR_WAS_STILL_DRAWING) return S_FALSE;
        }
        TRY(mapped);
        const UINT total = *static_cast<const UINT*>(map.pData);
        std::memcpy(hits, map.pData, (1 + (moments ? capacity : (total <= capacity ? total : 0))) * sizeof(UINT));
        ctx->Unmap(staging.Get(), 0);
        return deadline && now() >= deadline ? S_FALSE : S_OK;
    }
};
