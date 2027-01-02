// Tells Windows which textures and buffers must stay on the graphics card when all programs together need more memory than it has.
// Unity has no function for this.
#include <windows.h>
#include <d3d12.h>

// resource: the native pointer of a texture or a buffer of Unity with Direct3D 12.
// Returns the result of Direct3D: 0 = success.
extern "C" __declspec(dllexport) long __stdcall LoogaKeepOnCard(ID3D12Resource* resource)
{
    if (!resource) return E_POINTER;

    ID3D12Device1* device = nullptr;
    HRESULT result = resource->GetDevice(__uuidof(ID3D12Device1), (void**)&device);
    if (FAILED(result)) return result;

    ID3D12Pageable* pageable = resource;
    const D3D12_RESIDENCY_PRIORITY priority = D3D12_RESIDENCY_PRIORITY_MAXIMUM;
    result = device->SetResidencyPriority(1, &pageable, &priority);
    device->Release();
    return result;
}
