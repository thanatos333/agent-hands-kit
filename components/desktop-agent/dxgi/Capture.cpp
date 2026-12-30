#include <d3d11_4.h>
#include <dxgi1_2.h>
#include <dxgi1_4.h>
#include <wrl/client.h>
#include <new>
#include <cstring>

using Microsoft::WRL::ComPtr;
#define API extern "C" __declspec(dllexport)
#define TRY(expr) do { HRESULT hr_ = (expr); if (FAILED(hr_)) return hr_; } while (false)

#include "ColorCounter.h"

struct Slot {
    ComPtr<ID3D11Texture2D> texture;
    HANDLE done = nullptr;
    ~Slot() { if (done) CloseHandle(done); }
    UINT width = 0, height = 0;
};

// All D3D calls stay on the watcher thread.
struct Session {
    LARGE_INTEGER present{};
    UINT accumulated = 0, metadata = 0;
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext4> asyncContext;
    ComPtr<ID3D11Fence> fence;
    UINT64 sequence = 0;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<IDXGIOutputDuplication> duplication;
    ComPtr<ID3D11Texture2D> frame, staging;
    Slot slots[3];
    ColorRegion input;
    ColorCounter counter{input};
    ColorCounter tracker{input, 4096};
    ColorCounter summary{input, 3, true};
    RECT bounds{};
    RECT staged{};
    UINT width = 0, height = 0;
        bool acquired = false;
        // Why the last ahkAcquire returned what it did (REVIEW.md low 14): S_FALSE alone cannot
        // tell a timeout from a cursor-only or protected-content update.
        int lastAcquire = 0; // 0 new desktop image, 1 timeout, 2 cursor-only, 3 protected content masked out

        HRESULT open(IDXGIAdapter3** queryOnly = nullptr) {
        ComPtr<IDXGIFactory1> factory;
        TRY(CreateDXGIFactory1(IID_PPV_ARGS(&factory)));
        for (UINT a = 0; ; ++a) {
            ComPtr<IDXGIAdapter1> adapter;
            TRY(factory->EnumAdapters1(a, &adapter));
            for (UINT i = 0; ; ++i) {
                ComPtr<IDXGIOutput> output;
                HRESULT hr = adapter->EnumOutputs(i, &output);
                if (hr == DXGI_ERROR_NOT_FOUND) break;
                TRY(hr);
                DXGI_OUTPUT_DESC desc{};
                TRY(output->GetDesc(&desc));
                bounds = desc.DesktopCoordinates;
                if (!desc.AttachedToDesktop || bounds.left || bounds.top) continue;
                if (queryOnly) return adapter.CopyTo(queryOnly);
                if (desc.Rotation != DXGI_MODE_ROTATION_IDENTITY) return DXGI_ERROR_UNSUPPORTED;
                ComPtr<IDXGIOutput1> one;
                TRY(output.As(&one));
                TRY(D3D11CreateDevice(adapter.Get(), D3D_DRIVER_TYPE_UNKNOWN, nullptr, 0,
                    nullptr, 0, D3D11_SDK_VERSION, &device, nullptr, &context));
                return one->DuplicateOutput(device.Get(), &duplication);
            }
        }
    }

    void release() {
        staged = {};
        frame.Reset();
        if (acquired) duplication->ReleaseFrame();
        acquired = false;
    }
    ~Session() { release(); }
};

API HRESULT ahkOpen(Session** result) {
    auto s = new(std::nothrow) Session;
    if (!s) return E_OUTOFMEMORY;
    HRESULT hr = s->open();
    if (FAILED(hr)) delete s;
    else *result = s;
    return hr;
}
API void ahkClose(Session* s) { delete s; }
// Query process usage on the primary adapter without opening another duplication.
API HRESULT ahkVideoMemory(UINT64* local, UINT64* nonlocal) {
    if (!local || !nonlocal) return E_INVALIDARG;
    Session probe;
    ComPtr<IDXGIAdapter3> adapter;
    TRY(probe.open(adapter.GetAddressOf()));
    DXGI_QUERY_VIDEO_MEMORY_INFO info{};
    TRY(adapter->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &info));
    *local = info.CurrentUsage;
    TRY(adapter->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_NON_LOCAL, &info));
    *nonlocal = info.CurrentUsage;
    return S_OK;
}
API void ahkRelease(Session* s) { s->release(); }

// Exercise the tracking shader without acquiring or retaining a desktop frame.
API HRESULT ahkPrepareTrack(Session* s) {
    if (!s || s->acquired) return E_INVALIDARG;
    D3D11_TEXTURE2D_DESC desc{};
    desc.Width = desc.Height = desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
    desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    const UINT pixel = 0xff00ff00;
    D3D11_SUBRESOURCE_DATA data{&pixel, sizeof(pixel), 0};
    ComPtr<ID3D11Texture2D> sample;
    TRY(s->device->CreateTexture2D(&desc, &data, &sample));
    UINT hits[4097]{};
    if (s->tracker.capacity >= 4097) return E_INVALIDARG;
    TRY(s->tracker.score(s->device.Get(), s->context.Get(), sample.Get(),
        0, 0, 1, 1, 0x00ff00, 0, hits));
    return hits[0] == 1 && hits[1] == 0 ? S_OK : E_FAIL;
}

// Installation smoke check. No desktop capture. A 2x2 block spans two
// thread groups, then an isolated pixel makes the fast path ambiguous.
API HRESULT ahkCheckMoments() {
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> ctx;
    TRY(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, 0, nullptr, 0,
        D3D11_SDK_VERSION, &device, nullptr, &ctx));
    D3D11_TEXTURE2D_DESC desc{};
    desc.Width = 17;
    desc.Height = 3;
    desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
    desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    UINT pixels[51]{};
    pixels[15] = pixels[16] = pixels[32] = pixels[33] = 0xff00ff00;
    ColorRegion region;
    ColorCounter summary{region, 3, true};
    for (UINT extra = 0; extra <= 1; ++extra) {
        if (extra) pixels[34] = 0xff00ff00;
        D3D11_SUBRESOURCE_DATA data{pixels, 17 * sizeof(UINT), 0};
        ComPtr<ID3D11Texture2D> texture;
        TRY(device->CreateTexture2D(&desc, &data, &texture));
        UINT result[4]{};
        TRY(summary.score(device.Get(), ctx.Get(), texture.Get(), 0, 0, 17, 3, 0x00ff00, 0, result));
        if (result[0] != 4 + extra || result[1] != 62 || result[2] != 2 + 2 * extra ||
            result[3] != 1 + extra) return E_FAIL;
    }
    return S_OK;
}

API HRESULT ahkColor(Session* s, int x, int y, int w, int h, int rgb, int tol, UINT* hits) {
    if (!s->frame || !hits || x < 0 || y < 0 || w <= 0 || h <= 0 ||
        w > s->bounds.right - x || h > s->bounds.bottom - y) return E_INVALIDARG;
    return s->counter.score(s->device.Get(), s->context.Get(), s->frame.Get(), x, y, w, h, rgb, tol, hits);
}

// Four uints: area, sumX, sumY, component root count. Never use
// the sums until the caller has checked the worst-case overflow bound.
API HRESULT ahkMoments(Session* s, int x, int y, int w, int h, int rgb, int tol,
                       UINT* output, UINT length, LONGLONG deadline) {
    if (!s || !s->frame || !output || length != 4 || x < 0 || y < 0 ||
        w <= 0 || h <= 0 || w > s->bounds.right - x || h > s->bounds.bottom - y) return E_INVALIDARG;
    return s->summary.score(s->device.Get(), s->context.Get(), s->frame.Get(), x, y, w, h, rgb, tol, output, deadline);
}

API HRESULT ahkTrackUntil(Session* s, int x, int y, int w, int h, int rgb, int tol, UINT* output, UINT length, LONGLONG deadline) {
    if (!s->frame || !output || length <= s->tracker.capacity || x < 0 || y < 0 ||
        w <= 0 || h <= 0 || w > s->bounds.right - x || h > s->bounds.bottom - y) return E_INVALIDARG;
    return s->tracker.score(s->device.Get(), s->context.Get(), s->frame.Get(), x, y, w, h, rgb, tol, output, deadline);
}

API HRESULT ahkTrack(Session* s, int x, int y, int w, int h, int rgb, int tol, UINT* output, UINT length) {
    return ahkTrackUntil(s, x, y, w, h, rgb, tol, output, length, 0);
}

API HRESULT ahkAcquire(Session* s, UINT waitMs) {
    DXGI_OUTDUPL_FRAME_INFO info{};
    ComPtr<IDXGIResource> resource;
        s->lastAcquire = 1;
        HRESULT hr = s->duplication->AcquireNextFrame(waitMs, &info, &resource);
        if (hr == DXGI_ERROR_WAIT_TIMEOUT) return S_FALSE;
        s->lastAcquire = -1;
        TRY(hr);
        s->acquired = true;
        // A cursor-only notification is not a new desktop image.
        if (!info.LastPresentTime.QuadPart) { s->lastAcquire = 2; return S_FALSE; }
        if (info.ProtectedContentMaskedOut) { s->lastAcquire = 3; return S_FALSE; }
        s->lastAcquire = 0;
    s->metadata = info.TotalMetadataBufferSize;
    s->present = info.LastPresentTime;
    s->accumulated = info.AccumulatedFrames;
    return resource.As(&s->frame);
}

// Return S_OK only with affirmative evidence of an untouched region.
// A capped stack buffer avoids allocation. Missing/large metadata forces scoring.
API HRESULT ahkUnchanged(Session* s, int x, int y, int w, int h) {
    if (!s || !s->frame || !s->metadata || s->accumulated != 1 || x < 0 || y < 0 ||
        w <= 0 || h <= 0 || w > s->bounds.right - x || h > s->bounds.bottom - y) return S_FALSE;
    DXGI_OUTDUPL_MOVE_RECT moves[128];
    RECT dirty[192];
    UINT m = 0, d = 0;
    if (s->metadata > sizeof(moves)+sizeof(dirty)) return S_FALSE;
    TRY(s->duplication->GetFrameMoveRects(static_cast<UINT>(sizeof(moves)), moves, &m));
    TRY(s->duplication->GetFrameDirtyRects(static_cast<UINT>(sizeof(dirty)), dirty, &d));
    if (m > sizeof(moves) || d > sizeof(dirty) || m % sizeof(moves[0]) ||
        d % sizeof(dirty[0]) || m+d != s->metadata) return S_FALSE;
    auto touches = [=](const RECT& r) {
        return r.right <= r.left || r.bottom <= r.top ||
            (r.left < x+w && x < r.right && r.top < y+h && y < r.bottom);
    };
    for (size_t i = 0; i < m/sizeof(moves[0]); ++i) {
        const auto& r = moves[i].DestinationRect;
        const auto& p = moves[i].SourcePoint;
        if (touches(r) || touches(RECT{p.x,p.y,p.x+(r.right-r.left),p.y+(r.bottom-r.top)}))
            return S_FALSE;
    }
    for (size_t i = 0; i < d/sizeof(dirty[0]); ++i)
        if (touches(dirty[i])) return S_FALSE;
    return S_OK;
}

API HRESULT ahkAcquireKind(Session* s, int* kind) {
    if (!s || !kind) return E_INVALIDARG;
    *kind = s->lastAcquire;
    return S_OK;
}

API HRESULT ahkFrameTiming(Session* s, LONGLONG* present, UINT* accumulated) {
    if (!s || !s->frame || !present || !accumulated) return E_INVALIDARG;
    *present = s->present.QuadPart;
    *accumulated = s->accumulated;
    return S_OK;
}

static HRESULT readPixels(Session* s, ID3D11Texture2D* texture, UINT width, UINT height,
                          BYTE* dst, int stride, UINT flags) {
    if (!dst || stride <= 0 || UINT(stride / 4) < width) return E_INVALIDARG;
    D3D11_MAPPED_SUBRESOURCE map{};
    HRESULT hr = s->context->Map(texture, 0, D3D11_MAP_READ, flags, &map);
    if (flags && hr == DXGI_ERROR_WAS_STILL_DRAWING) {
        // Some drivers defer the initial Map even after the copy fence.
        // Yield once before falling back to a later watcher tick.
        SwitchToThread();
        hr = s->context->Map(texture, 0, D3D11_MAP_READ, flags, &map);
    }
    TRY(hr);
    for (UINT row = 0; row < height; ++row)
        std::memcpy(dst + size_t(row)*stride, static_cast<BYTE*>(map.pData) + size_t(row)*map.RowPitch, width*4);
    s->context->Unmap(texture, 0);
    return S_OK;
}

// Queue the verification crop before dispatch. The next blocking shader
// readback also drains this copy on the same immediate context.
API HRESULT ahkPrefetch(Session* s, int x, int y, int w, int h) {
    if (!s || !s->frame || x < 0 || y < 0 || w <= 0 || h <= 0 || w > s->bounds.right - x ||
        h > s->bounds.bottom - y) return E_INVALIDARG;
    RECT requested{x, y, x+w, y+h};
    if (s->staged.left == x && s->staged.top == y &&
        s->staged.right == requested.right && s->staged.bottom == requested.bottom) return S_OK;
    s->staged = {};
    UINT width = UINT(w), height = UINT(h);
    if (!s->staging || width > s->width || height > s->height) {
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = width;
        desc.Height = height;
        desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
        desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        desc.Usage = D3D11_USAGE_STAGING;
        desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        TRY(s->device->CreateTexture2D(&desc, nullptr, s->staging.ReleaseAndGetAddressOf()));
        s->width = width;
        s->height = height;
    }
    D3D11_BOX box{UINT(x), UINT(y), 0, UINT(x+w), UINT(y+h), 1};
    s->context->CopySubresourceRegion(s->staging.Get(), 0, 0, 0, 0, s->frame.Get(), 0, &box);
    s->staged = requested;
    return S_OK;
}

API HRESULT ahkCopy(Session* s, int x, int y, int w, int h, BYTE* dst, int stride) {
    if (!dst || stride / 4 < w) return E_INVALIDARG;
    TRY(ahkPrefetch(s, x, y, w, h));
    return readPixels(s, s->staging.Get(), UINT(w), UINT(h), dst, stride, 0);
}

API HRESULT ahkSubmit(Session* s, UINT index, int x, int y, int w, int h) {
    if (index >= 3 || !s->frame || x < 0 || y < 0 || w <= 0 || h <= 0 ||
        w > s->bounds.right - x || h > s->bounds.bottom - y) return E_INVALIDARG;
    auto& slot = s->slots[index];
    if (!s->fence) {
        ComPtr<ID3D11Device5> device5;
        TRY(s->device.As(&device5));
        TRY(s->context.As(&s->asyncContext));
        TRY(device5->CreateFence(0, D3D11_FENCE_FLAG_NONE, IID_PPV_ARGS(&s->fence)));
    }
    if (!slot.done) {
        slot.done = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        if (!slot.done) return HRESULT_FROM_WIN32(GetLastError());
    }
    if (!ResetEvent(slot.done)) return HRESULT_FROM_WIN32(GetLastError());
    if (!slot.texture || slot.width != UINT(w) || slot.height != UINT(h)) {
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = UINT(w);
        desc.Height = UINT(h);
        desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
        desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        desc.Usage = D3D11_USAGE_STAGING;
        desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        TRY(s->device->CreateTexture2D(&desc, nullptr, slot.texture.ReleaseAndGetAddressOf()));
        slot.width = desc.Width;
        slot.height = desc.Height;
    }
    D3D11_BOX box{UINT(x), UINT(y), 0, UINT(x+w), UINT(y+h), 1};
    s->context->CopySubresourceRegion(slot.texture.Get(), 0, 0, 0, 0, s->frame.Get(), 0, &box);
    TRY(s->asyncContext->Signal(s->fence.Get(), ++s->sequence));
    s->context->Flush();
    return s->fence->SetEventOnCompletion(s->sequence, slot.done);
}

API HRESULT ahkPoll(Session* s, UINT index, UINT waitMs) {
    if (index >= 3 || !s->slots[index].done || waitMs > 1) return E_INVALIDARG;
    DWORD status = WaitForSingleObject(s->slots[index].done, waitMs);
    if (status == WAIT_TIMEOUT) return S_FALSE;
    if (status != WAIT_OBJECT_0) return HRESULT_FROM_WIN32(GetLastError());
    return S_OK;
}

API HRESULT ahkRead(Session* s, UINT index, int w, int h, BYTE* dst, int stride) {
    if (index >= 3) return E_INVALIDARG;
    auto& slot = s->slots[index];
    if (!slot.texture || slot.width != UINT(w) || slot.height != UINT(h)) return E_INVALIDARG;
    return readPixels(s, slot.texture.Get(), slot.width, slot.height, dst, stride, D3D11_MAP_FLAG_DO_NOT_WAIT);
}
