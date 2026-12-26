// A permanent texture list for shaders that Unity compiles with ResourceDescriptorHeap (shader model 6.6, #pragma use_dxc). One GPU job can
// then read the textures of many materials.
// - Unity has several shader-visible descriptor heaps and changes between them inside a frame. Each of them gets extra places at its
//   end, and all have the same textures at the same places.
// - Such a shader needs a root signature flag that Unity does not set. Its pipeline gets a copy of the root signature with the flag, and
//   the copy is set for the jobs between the events Begin and End. All other pipelines stay as they are.
// The plugin must load before Unity makes the graphics device (import setting "Load on startup"). Loaded later, it does nothing.
// This is not an official use of the plugin interface: test again after each Unity update. The C# side (LoogaBindlessTextures) stops
// using the list when a count of LoogaBindlessStats shows a problem.
// LOOGA_BINDLESS_TESTS adds the functions of the separate test project.
#define CINTERFACE
#define COBJMACROS
#include <windows.h>
#include <dxgi.h>
#include <d3d12.h>
#include <d3d12sdklayers.h>
#include <string.h>
#include <stdlib.h>
#include <stdio.h>
#include <unordered_map>
#include "IUnityInterface.h"
#include "IUnityGraphics.h"
#include "IUnityRenderingExtensions.h"
#include "IUnityGraphicsD3D12.h"

namespace
{
    typedef ID3D12GraphicsCommandList List;
    typedef ID3D12GraphicsCommandListVtbl Table;

    enum { EventRefresh, EventBegin, EventEnd, EventForget, EventReset, EventFind, EventCount };
    enum Reason { OldHeap = 1, UnknownArgument, OtherList, NoRoot = 101, NoReader, NoCopy, NoPipeline };

    // The extra places of each heap. Place 0 stays empty: a number without a texture reads zero.
    const UINT Places = 16384;
    const UINT MaxTextures = 8192;
    // The search for the id of a texture ends here. Unity gives the ids from 1 up without large gaps. Unity 6.7 answers NULL for an id that no
    // texture has, but an id of some millions stops it (tested 2026-12-25).
    const UINT LastSearchedId = 1 << 18;
    // Smaller shader-visible heaps are not the main heaps of Unity.
    const UINT SmallestHeap = 65536;
    const long MaxHeaps = 256;
    const long MaxRoots = 8192;
    const long MaxStates = 4096;
    const UINT MaxArguments = 16;
    // More than the newest known command list has. The copy stops at the end of the memory region.
    const size_t MaxSlots = 192;
    const int MaxThreads = 64;
    const D3D12_RESOURCE_STATES ReadState =
        (D3D12_RESOURCE_STATES)(D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE | D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE);
    const D3D12_DESCRIPTOR_HEAP_TYPE ViewHeap = D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV;

    // The order is a part of the interface (LoogaBindlessTextures.cs).
    struct Stats
    {
        volatile long jobs, dropped, lastReason, heaps, oldHeaps, pipelines, pipelineFailures, changes, waiting, missing, errors, refreshes;
    };

    Stats s_Stats;
    volatile long s_Crossed;
    IUnityInterfaces* s_Interfaces;
    IUnityGraphics* s_Graphics;
    IUnityGraphicsD3D12v8* s_D3D12;
    ID3D12Device* s_Device;
    bool s_Early;
    int s_FirstEvent;
    // For all tables below.
    SRWLOCK s_Lock = SRWLOCK_INIT;

    // ---- The end of an object of Unity -------------------------------------------------------------------------------------------
    // Direct3D releases the private data of an object together with the object. The tables below then forget its address: a later object
    // can have the same one.

    typedef void (*GoneFn)(void* object);

    struct Watch
    {
        IUnknownVtbl* lpVtbl;
        volatile long references;
        GoneFn gone;
        void* object;
    };

    HRESULT STDMETHODCALLTYPE WatchQuery(IUnknown* self, REFIID id, void** out)
    {
        if (!IsEqualGUID(id, IID_IUnknown))
        {
            *out = NULL;
            return E_NOINTERFACE;
        }
        InterlockedIncrement(&((Watch*)self)->references);
        *out = self;
        return S_OK;
    }

    ULONG STDMETHODCALLTYPE WatchAdd(IUnknown* self)
    {
        return InterlockedIncrement(&((Watch*)self)->references);
    }

    ULONG STDMETHODCALLTYPE WatchRelease(IUnknown* self)
    {
        Watch* watch = (Watch*)self;
        long left = InterlockedDecrement(&watch->references);
        if (left == 0)
        {
            watch->gone(watch->object);
            free(watch);
        }
        return left;
    }

    IUnknownVtbl s_WatchTable = { WatchQuery, WatchAdd, WatchRelease };
    // {7C1C6C0E-8E0B-4B0E-9A57-5B1D6B0E2F31}
    const GUID WatchId = { 0x7c1c6c0e, 0x8e0b, 0x4b0e, { 0x9a, 0x57, 0x5b, 0x1d, 0x6b, 0x0e, 0x2f, 0x31 } };

    // False: the end of the object would not be known, so the object must not get into a table.
    bool WatchObject(ID3D12Object* object, GoneFn gone)
    {
        Watch* watch = (Watch*)malloc(sizeof(Watch));
        if (!watch) return false;

        *watch = { &s_WatchTable, 1, gone, object };
        bool works = SUCCEEDED(object->lpVtbl->SetPrivateDataInterface(object, WatchId, (IUnknown*)watch));
        // Without an entry in a table this call changes nothing.
        WatchRelease((IUnknown*)watch);
        return works;
    }

    // ---- The heaps -----------------------------------------------------------------------------------------------------------------

    struct Heap
    {
        ID3D12DescriptorHeap* heap;
        UINT64 gpu;
        SIZE_T cpu;
        UINT first;
    };

    typedef HRESULT (STDMETHODCALLTYPE* CreateHeapFn)(ID3D12Device*, const D3D12_DESCRIPTOR_HEAP_DESC*, REFIID, void**);

    CreateHeapFn s_CreateHeap;
    Heap s_Heaps[MaxHeaps];
    long s_HeapCount;
    // The number of places that Unity asks for = the first extra place, the same in all heaps.
    UINT s_FirstPlace;
    // The source of the extra places. No shader can see it.
    ID3D12DescriptorHeap* s_Source;
    SIZE_T s_SourceCpu;
    UINT s_Step;

    void HeapGone(void* object)
    {
        AcquireSRWLockExclusive(&s_Lock);
        for (long i = 0; i < s_HeapCount; i++)
        {
            if (s_Heaps[i].heap != object) continue;

            s_Heaps[i] = s_Heaps[--s_HeapCount];
            break;
        }
        ReleaseSRWLockExclusive(&s_Lock);
    }

    HRESULT STDMETHODCALLTYPE CreateHeap(ID3D12Device* device, const D3D12_DESCRIPTOR_HEAP_DESC* desc, REFIID id, void** out)
    {
        if (!out || desc->Type != ViewHeap || !(desc->Flags & D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE) || desc->NumDescriptors < SmallestHeap)
        {
            return s_CreateHeap(device, desc, id, out);
        }

        D3D12_DESCRIPTOR_HEAP_DESC more = *desc;
        more.NumDescriptors += Places;
        HRESULT result = s_CreateHeap(device, &more, id, out);
        if (FAILED(result)) return s_CreateHeap(device, desc, id, out);

        ID3D12DescriptorHeap* heap = (ID3D12DescriptorHeap*)*out;
        if (!WatchObject((ID3D12Object*)heap, HeapGone)) return result;

        D3D12_CPU_DESCRIPTOR_HANDLE cpu;
        D3D12_GPU_DESCRIPTOR_HANDLE gpu;
        heap->lpVtbl->GetCPUDescriptorHandleForHeapStart(heap, &cpu);
        heap->lpVtbl->GetGPUDescriptorHandleForHeapStart(heap, &gpu);
        AcquireSRWLockExclusive(&s_Lock);
        if (!s_FirstPlace) s_FirstPlace = desc->NumDescriptors;
        // A heap that is not in the table drops the jobs (OldHeap).
        if (s_HeapCount < MaxHeaps && s_FirstPlace == desc->NumDescriptors)
        {
            D3D12_CPU_DESCRIPTOR_HANDLE from = { s_SourceCpu };
            D3D12_CPU_DESCRIPTOR_HANDLE to = { cpu.ptr + (SIZE_T)desc->NumDescriptors * s_Step };
            device->lpVtbl->CopyDescriptorsSimple(device, Places, to, from, ViewHeap);
            s_Heaps[s_HeapCount++] = { heap, gpu.ptr, cpu.ptr, desc->NumDescriptors };
            s_Stats.heaps++;
        }
        ReleaseSRWLockExclusive(&s_Lock);
        return result;
    }

    // ---- The root signatures and the pipelines ---------------------------------------------------------------------------------------

    struct Root
    {
        ID3D12RootSignature* root;
        void* blob;
        SIZE_T size;
        ID3D12RootSignature* twin;
    };

    struct State
    {
        ID3D12PipelineState* state;
        ID3D12RootSignature* twin;
    };

    typedef HRESULT (STDMETHODCALLTYPE* CreateRootFn)(ID3D12Device*, UINT, const void*, SIZE_T, REFIID, void**);
    typedef HRESULT (STDMETHODCALLTYPE* CreateComputeFn)(ID3D12Device*, const D3D12_COMPUTE_PIPELINE_STATE_DESC*, REFIID, void**);

    CreateRootFn s_CreateRoot;
    CreateComputeFn s_CreateCompute;
    Root s_Roots[MaxRoots];
    long s_RootCount;
    State s_States[MaxStates];
    long s_StateCount;

    void RootGone(void* object)
    {
        AcquireSRWLockExclusive(&s_Lock);
        for (long i = 0; i < s_RootCount; i++)
        {
            if (s_Roots[i].root != object) continue;

            // The copy with the flag stays: pipelines can still use it.
            free(s_Roots[i].blob);
            s_Roots[i] = s_Roots[--s_RootCount];
            break;
        }
        ReleaseSRWLockExclusive(&s_Lock);
    }

    void StateGone(void* object)
    {
        AcquireSRWLockExclusive(&s_Lock);
        for (long i = 0; i < s_StateCount; i++)
        {
            if (s_States[i].state != object) continue;

            s_States[i] = s_States[--s_StateCount];
            break;
        }
        ReleaseSRWLockExclusive(&s_Lock);
    }

    // Keeps the description of each root signature: Direct3D has no call that gives it back.
    HRESULT STDMETHODCALLTYPE CreateRoot(ID3D12Device* device, UINT mask, const void* blob, SIZE_T size, REFIID id, void** out)
    {
        HRESULT result = s_CreateRoot(device, mask, blob, size, id, out);
        if (FAILED(result) || !out) return result;

        // Direct3D can give the same object for the same description.
        ID3D12RootSignature* root = (ID3D12RootSignature*)*out;
        bool known = false;
        AcquireSRWLockShared(&s_Lock);
        for (long i = 0; i < s_RootCount && !known; i++) known = s_Roots[i].root == root;
        ReleaseSRWLockShared(&s_Lock);
        if (known) return result;

        void* copy = malloc(size);
        if (!copy) return result;

        memcpy(copy, blob, size);
        if (!WatchObject((ID3D12Object*)root, RootGone))
        {
            free(copy);
            return result;
        }
        AcquireSRWLockExclusive(&s_Lock);
        bool fits = s_RootCount < MaxRoots;
        if (fits) s_Roots[s_RootCount++] = { root, copy, size, NULL };
        ReleaseSRWLockExclusive(&s_Lock);
        if (!fits) free(copy);
        return result;
    }

    // The same root signature with the flag that lets a shader index the heap. The lock of the tables is free while Direct3D works: it can
    // release another object at the same time, and that takes the lock too (RootGone).
    ID3D12RootSignature* Twin(ID3D12Device* device, ID3D12RootSignature* root)
    {
        void* copy = NULL;
        SIZE_T size = 0;
        ID3D12RootSignature* twin = NULL;
        AcquireSRWLockShared(&s_Lock);
        for (long i = 0; i < s_RootCount; i++)
        {
            if (s_Roots[i].root != root) continue;

            twin = s_Roots[i].twin;
            size = s_Roots[i].size;
            copy = twin ? NULL : malloc(size);
            if (copy) memcpy(copy, s_Roots[i].blob, size);
            break;
        }
        ReleaseSRWLockShared(&s_Lock);
        if (twin) return twin;
        if (!copy)
        {
            s_Stats.lastReason = NoRoot;
            return NULL;
        }

        ID3D12VersionedRootSignatureDeserializer* reader = NULL;
        ID3DBlob* blob = NULL;
        ID3DBlob* error = NULL;
        HRESULT result = D3D12CreateVersionedRootSignatureDeserializer(copy, size, IID_ID3D12VersionedRootSignatureDeserializer, (void**)&reader);
        if (FAILED(result))
        {
            s_Stats.lastReason = NoReader;
            free(copy);
            return NULL;
        }
        D3D12_VERSIONED_ROOT_SIGNATURE_DESC desc = *reader->lpVtbl->GetUnconvertedRootSignatureDesc(reader);
        // The flags are at the same place in the versions 1.0 to 1.2.
        desc.Desc_1_1.Flags |= D3D12_ROOT_SIGNATURE_FLAG_CBV_SRV_UAV_HEAP_DIRECTLY_INDEXED;
        result = D3D12SerializeVersionedRootSignature(&desc, &blob, &error);
        if (SUCCEEDED(result))
        {
            result = s_CreateRoot(device, 0, blob->lpVtbl->GetBufferPointer(blob), blob->lpVtbl->GetBufferSize(blob),
                IID_ID3D12RootSignature, (void**)&twin);
        }
        if (blob) blob->lpVtbl->Release(blob);
        if (error) error->lpVtbl->Release(error);
        reader->lpVtbl->Release(reader);
        free(copy);
        if (FAILED(result))
        {
            s_Stats.lastReason = NoCopy;
            return NULL;
        }

        // Two threads can make the same copy: both work.
        AcquireSRWLockExclusive(&s_Lock);
        for (long i = 0; i < s_RootCount; i++)
        {
            if (s_Roots[i].root == root && !s_Roots[i].twin) s_Roots[i].twin = twin;
        }
        ReleaseSRWLockExclusive(&s_Lock);
        return twin;
    }

    // True for shader code with the feature flag "ResourceDescriptorHeapIndexing".
    bool IndexesHeap(const void* data, SIZE_T size)
    {
        const unsigned char* bytes = (const unsigned char*)data;
        if (size < 32 || memcmp(bytes, "DXBC", 4)) return false;

        UINT parts = *(const UINT*)(bytes + 28);
        for (UINT i = 0; i < parts && 36 + (SIZE_T)i * 4 <= size; i++)
        {
            UINT at = *(const UINT*)(bytes + 32 + i * 4);
            if ((SIZE_T)at + 16 <= size && !memcmp(bytes + at, "SFI0", 4)) return (*(const UINT64*)(bytes + at + 8) & 0x02000000) != 0;
        }
        return false;
    }

    HRESULT STDMETHODCALLTYPE CreateCompute(ID3D12Device* device, const D3D12_COMPUTE_PIPELINE_STATE_DESC* desc, REFIID id, void** out)
    {
        if (!out || !IndexesHeap(desc->CS.pShaderBytecode, desc->CS.BytecodeLength)) return s_CreateCompute(device, desc, id, out);

        ID3D12RootSignature* twin = Twin(device, desc->pRootSignature);
        if (!twin)
        {
            InterlockedIncrement(&s_Stats.pipelineFailures);
            return s_CreateCompute(device, desc, id, out);
        }

        D3D12_COMPUTE_PIPELINE_STATE_DESC own = *desc;
        own.pRootSignature = twin;
        HRESULT result = s_CreateCompute(device, &own, id, out);
        if (FAILED(result) || !WatchObject((ID3D12Object*)*out, StateGone))
        {
            InterlockedIncrement(&s_Stats.pipelineFailures);
            s_Stats.lastReason = NoPipeline;
            return result;
        }
        AcquireSRWLockExclusive(&s_Lock);
        bool fits = s_StateCount < MaxStates;
        if (fits) s_States[s_StateCount++] = { (ID3D12PipelineState*)*out, twin };
        ReleaseSRWLockExclusive(&s_Lock);
        InterlockedIncrement(fits ? &s_Stats.pipelines : &s_Stats.pipelineFailures);
        return result;
    }

    // ---- The textures ---------------------------------------------------------------------------------------------------------------
    // The number of a texture never changes. Its place changes when Unity makes a new resource for it (mip streaming). The buffer "slots"
    // of the shader has the place of each number. It changes on the GPU at the right moment: frames in progress keep the old place, which
    // stays as it is until they are done. Only the render thread uses this part.

    struct Texture
    {
        UnityTextureID id;
        bool used;
        // False: the slots buffer does not have the place yet.
        bool written;
        // True: the next refresh searches the id.
        bool wanted;
        int format;
        ID3D12Resource* known;
        UINT place;
    };

    struct OldPlace
    {
        UINT place;
        UINT64 fence;
    };

    Texture s_Textures[MaxTextures];
    UINT s_TextureCount;
    UINT s_Free[Places];
    int s_FreeCount;
    OldPlace s_Old[Places];
    UINT s_OldHead;
    UINT s_OldTail;
    LONGLONG s_RefreshTicks;

    // What the main thread knows of a texture that has no id yet.
    struct Wanted
    {
        ID3D12Resource* resource;
        int format;
    };

    SRWLOCK s_WantedLock = SRWLOCK_INIT;
    Wanted s_Wanted[MaxTextures];
    // The numbers that the last searches did not find, for the main thread.
    UINT s_Lost[MaxTextures];
    UINT s_LostCount;
    bool s_Search;
    UINT s_HighestId;

    // The formats that a view and a resource can have together have the same family.
    int Family(int format)
    {
        // The first and the last format of each family: RGBA half, RGBA8, RG8, R8, BC1 to BC5, BGRA8, BC6H, BC7.
        static const int ranges[][2] = { { 9, 14 }, { 27, 32 }, { 48, 52 }, { 60, 64 }, { 70, 72 }, { 73, 75 }, { 76, 78 }, { 79, 81 }, { 82, 84 },
            { 90, 91 }, { 94, 96 }, { 97, 99 } };
        if (format == DXGI_FORMAT_B8G8R8A8_UNORM) return DXGI_FORMAT_B8G8R8A8_TYPELESS;

        for (const int* range : ranges)
        {
            if (format >= range[0] && format <= range[1]) return range[0];
        }
        return -1;
    }

    // False for a texture that changed after its registration, for example by an import with another format. Its place then reads zero.
    bool Fits(ID3D12Resource* resource, int format)
    {
        D3D12_RESOURCE_DESC desc;
        resource->lpVtbl->GetDesc(resource, &desc);
        int family = Family(format);
        return desc.Dimension == D3D12_RESOURCE_DIMENSION_TEXTURE2D && desc.DepthOrArraySize == 1 && desc.SampleDesc.Count == 1 &&
            family >= 0 && Family(desc.Format) == family;
    }

    // A null resource gives a view that reads zero.
    void Write(ID3D12Device* device, UINT place, ID3D12Resource* resource, int format)
    {
        D3D12_SHADER_RESOURCE_VIEW_DESC view = {};
        view.Format = (DXGI_FORMAT)format;
        view.ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2D;
        view.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
        view.Texture2D.MipLevels = resource ? (UINT)-1 : 1;
        D3D12_CPU_DESCRIPTOR_HANDLE from = { s_SourceCpu + (SIZE_T)place * s_Step };
        AcquireSRWLockExclusive(&s_Lock);
        device->lpVtbl->CreateShaderResourceView(device, resource, &view, from);
        for (long i = 0; i < s_HeapCount; i++)
        {
            D3D12_CPU_DESCRIPTOR_HANDLE to = { s_Heaps[i].cpu + (SIZE_T)(s_Heaps[i].first + place) * s_Step };
            device->lpVtbl->CopyDescriptorsSimple(device, 1, to, from, ViewHeap);
        }
        ReleaseSRWLockExclusive(&s_Lock);
    }

    // Writes the changed places to the slots buffer.
    struct SlotWriter
    {
        List* list;
        ID3D12Resource* slots;
        ID3D12GraphicsCommandList2* list2;
        UINT64 address;
        UINT count;
        D3D12_WRITEBUFFERIMMEDIATE_PARAMETER words[256];

        void Add(UINT number, UINT place)
        {
            words[count++] = { address + number * 4, place };
            if (count == 256) Flush();
        }

        void Flush()
        {
            if (count == 0) return;

            if (!list2)
            {
                s_D3D12->RequestResourceState(slots, D3D12_RESOURCE_STATE_COPY_DEST);
                list->lpVtbl->QueryInterface(list, IID_ID3D12GraphicsCommandList2, (void**)&list2);
            }
            if (list2) list2->lpVtbl->WriteBufferImmediate(list2, count, words, NULL);
            else InterlockedIncrement(&s_Stats.errors);
            count = 0;
        }
    };

    // The id of a texture is the one that gives its resource. Unity has no call for it: the custom blit gives ids only for render textures, and
    // IssuePluginCustomTextureUpdateV2 writes "Invalid texture format" to the console for each compressed texture (Unity 6.7).
    void Search()
    {
        s_Search = false;
        std::unordered_map<ID3D12Resource*, UINT> numbers;
        AcquireSRWLockExclusive(&s_WantedLock);
        for (UINT i = 0; i < s_TextureCount; i++)
        {
            if (s_Textures[i].wanted && s_Wanted[i].resource) numbers[s_Wanted[i].resource] = i;
        }
        for (UINT id = 1; id < LastSearchedId && !numbers.empty(); id++)
        {
            ID3D12Resource* resource = s_D3D12->TextureFromNativeTexture(id);
            if (!resource) continue;

            auto found = numbers.find(resource);
            if (found == numbers.end()) continue;

            Texture& texture = s_Textures[found->second];
            texture.id = id;
            texture.used = true;
            texture.wanted = false;
            if (id > s_HighestId) s_HighestId = id;
            numbers.erase(found);
        }
        // Mip streaming made a new resource after the main thread asked, or the texture has none yet: the main thread asks again.
        for (UINT i = 0; i < s_TextureCount; i++)
        {
            if (!s_Textures[i].wanted) continue;

            s_Textures[i].wanted = false;
            if (s_LostCount < MaxTextures) s_Lost[s_LostCount++] = i;
        }
        ReleaseSRWLockExclusive(&s_WantedLock);
    }

    // The place of the texture that had this number before.
    void DropPlace(Texture& texture)
    {
        if (texture.place) s_Old[s_OldTail++ % Places] = { texture.place, s_D3D12->GetNextFrameFenceValue() };
        texture.place = 0;
        texture.known = NULL;
        texture.written = false;
    }

    void Refresh(List* list, ID3D12Resource* slots)
    {
        if (s_Search) Search();
        LARGE_INTEGER begin;
        LARGE_INTEGER end;
        QueryPerformanceCounter(&begin);
        ID3D12Fence* fence = s_D3D12->GetFrameFence();
        UINT64 done = fence->lpVtbl->GetCompletedValue(fence);
        UINT64 next = s_D3D12->GetNextFrameFenceValue();
        while (s_OldHead != s_OldTail && s_Old[s_OldHead % Places].fence <= done) s_Free[s_FreeCount++] = s_Old[s_OldHead++ % Places].place;

        D3D12_RESOURCE_DESC desc;
        slots->lpVtbl->GetDesc(slots, &desc);
        UINT count = s_TextureCount;
        if ((UINT64)count * 4 > desc.Width) count = (UINT)(desc.Width / 4);
        SlotWriter writer = {};
        writer.list = list;
        writer.slots = slots;
        writer.address = slots->lpVtbl->GetGPUVirtualAddress(slots);
        for (UINT i = 0; i < count; i++)
        {
            Texture& texture = s_Textures[i];
            ID3D12Resource* resource = texture.used ? s_D3D12->TextureFromNativeTexture(texture.id) : NULL;
            if (resource && resource != texture.known && !Fits(resource, texture.format)) resource = NULL;
            if (texture.used && !resource) InterlockedIncrement(&s_Stats.missing);
            // In each frame, also for a texture that did not change: a draw or a copy of Unity leaves it in another state, and nothing
            // tells it.
            if (resource) s_D3D12->RequestResourceState(resource, ReadState);
            if (resource != texture.known)
            {
                if (resource && s_FreeCount == 0)
                {
                    InterlockedIncrement(&s_Stats.waiting);
                    continue;
                }
                if (texture.place) s_Old[s_OldTail++ % Places] = { texture.place, next };
                texture.place = resource ? s_Free[--s_FreeCount] : 0;
                texture.known = resource;
                texture.written = false;
                if (resource) Write(s_Device, texture.place, resource, texture.format);
                InterlockedIncrement(&s_Stats.changes);
            }
            if (texture.written) continue;

            texture.written = true;
            writer.Add(i, texture.place);
        }
        writer.Flush();
        if (writer.list2) writer.list2->lpVtbl->Release(writer.list2);
        QueryPerformanceCounter(&end);
        s_RefreshTicks += end.QuadPart - begin.QuadPart;
        InterlockedIncrement(&s_Stats.refreshes);
    }

    // ---- The jobs --------------------------------------------------------------------------------------------------------------------
    // Between Begin and End the command list has a copy of its function table. It remembers what Unity sets, and sets the copy of the
    // root signature for a job that needs it.

    struct Argument
    {
        enum { None, View, Constants } kind;
        UINT64 value;
    };

    // The memory of the copies is static, so a list can never point to memory that is gone.
    void* s_Tables[MaxThreads][MaxSlots + 1];
    Table* s_Originals[MaxThreads];
    volatile long s_TableCount;

    thread_local void** t_Table;
    thread_local Table* t_Original;
    thread_local List* t_List;
    thread_local ID3D12RootSignature* t_Root;
    thread_local ID3D12PipelineState* t_State;
    thread_local Argument t_Arguments[MaxArguments];
    thread_local UINT64 t_Heap;
    // True: Unity set an argument that the copy cannot set again.
    thread_local bool t_Unknown;

    // The number of the copy that a table is, or -1.
    long Own(void** table)
    {
        void** first = &s_Tables[0][0];
        return table >= first && table < first + MaxThreads * (MaxSlots + 1) ? (long)((table - first) / (MaxSlots + 1)) : -1;
    }

    // The functions of Direct3D (or of a plugin that changed the list before this one). Another plugin can close its group after End:
    // then the list still has the copy of this plugin, and the copy only passes the calls on.
    Table* Real(List* list)
    {
        if (t_List == list) return t_Original;

        long own = Own(*(void***)list);
        return own >= 0 ? s_Originals[own] : t_Original;
    }

    void Drop(Reason reason)
    {
        InterlockedIncrement(&s_Stats.dropped);
        s_Stats.lastReason = reason;
    }

    void Remember(UINT index, Argument argument)
    {
        if (index < MaxArguments) t_Arguments[index] = argument;
        else t_Unknown = true;
    }

    void STDMETHODCALLTYPE SetRoot(List* list, ID3D12RootSignature* root)
    {
        t_Root = root;
        t_Unknown = false;
        memset(t_Arguments, 0, sizeof(t_Arguments));
        Real(list)->SetComputeRootSignature(list, root);
    }

    void STDMETHODCALLTYPE SetState(List* list, ID3D12PipelineState* state)
    {
        t_State = state;
        Real(list)->SetPipelineState(list, state);
    }

    void STDMETHODCALLTYPE SetViews(List* list, UINT index, D3D12_GPU_DESCRIPTOR_HANDLE handle)
    {
        Remember(index, { Argument::View, handle.ptr });
        Real(list)->SetComputeRootDescriptorTable(list, index, handle);
    }

    void STDMETHODCALLTYPE SetConstants(List* list, UINT index, D3D12_GPU_VIRTUAL_ADDRESS address)
    {
        Remember(index, { Argument::Constants, address });
        Real(list)->SetComputeRootConstantBufferView(list, index, address);
    }

    void STDMETHODCALLTYPE SetRead(List* list, UINT index, D3D12_GPU_VIRTUAL_ADDRESS address)
    {
        t_Unknown = true;
        Real(list)->SetComputeRootShaderResourceView(list, index, address);
    }

    void STDMETHODCALLTYPE SetWrite(List* list, UINT index, D3D12_GPU_VIRTUAL_ADDRESS address)
    {
        t_Unknown = true;
        Real(list)->SetComputeRootUnorderedAccessView(list, index, address);
    }

    void STDMETHODCALLTYPE SetValue(List* list, UINT index, UINT value, UINT offset)
    {
        t_Unknown = true;
        Real(list)->SetComputeRoot32BitConstant(list, index, value, offset);
    }

    void STDMETHODCALLTYPE SetValues(List* list, UINT index, UINT count, const void* values, UINT offset)
    {
        t_Unknown = true;
        Real(list)->SetComputeRoot32BitConstants(list, index, count, values, offset);
    }

    void STDMETHODCALLTYPE SetHeaps(List* list, UINT count, ID3D12DescriptorHeap* const* heaps)
    {
        for (UINT i = 0; i < count; i++)
        {
            D3D12_DESCRIPTOR_HEAP_DESC desc;
            heaps[i]->lpVtbl->GetDesc(heaps[i], &desc);
            if (desc.Type != ViewHeap) continue;

            D3D12_GPU_DESCRIPTOR_HANDLE handle;
            heaps[i]->lpVtbl->GetGPUDescriptorHandleForHeapStart(heaps[i], &handle);
            t_Heap = handle.ptr;
        }
        Real(list)->SetDescriptorHeaps(list, count, heaps);
    }

    void Replay(List* list)
    {
        for (UINT i = 0; i < MaxArguments; i++)
        {
            if (t_Arguments[i].kind == Argument::View)
            {
                D3D12_GPU_DESCRIPTOR_HANDLE handle = { t_Arguments[i].value };
                Real(list)->SetComputeRootDescriptorTable(list, i, handle);
            }
            else if (t_Arguments[i].kind == Argument::Constants)
            {
                Real(list)->SetComputeRootConstantBufferView(list, i, t_Arguments[i].value);
            }
        }
    }

#ifdef LOOGA_BINDLESS_TESTS
    // 4 = the job runs while a texture of the list is in the wrong state, 8 = asks the debug layer for the state of each texture.
    int s_Mode;
    volatile long s_StatesAsked;
    volatile long s_StatesWrong;

    void WrongState(List* list, bool on)
    {
        if (!(s_Mode & 4) || !s_Textures[5].known) return;

        D3D12_RESOURCE_BARRIER barrier = {};
        barrier.Transition.pResource = s_Textures[5].known;
        barrier.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
        barrier.Transition.StateBefore = on ? ReadState : D3D12_RESOURCE_STATE_COPY_DEST;
        barrier.Transition.StateAfter = on ? D3D12_RESOURCE_STATE_COPY_DEST : ReadState;
        Real(list)->ResourceBarrier(list, 1, &barrier);
    }

    void AskStates(List* list)
    {
        if (!(s_Mode & 8)) return;

        ID3D12DebugCommandList* debug = NULL;
        if (FAILED(list->lpVtbl->QueryInterface(list, IID_ID3D12DebugCommandList, (void**)&debug))) return;

        for (UINT i = 0; i < s_TextureCount; i++)
        {
            if (!s_Textures[i].known) continue;

            s_StatesAsked++;
            if (!debug->lpVtbl->AssertResourceState(debug, (ID3D12Resource*)s_Textures[i].known, D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES,
                D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE))
            {
                s_StatesWrong++;
            }
        }
        debug->lpVtbl->Release(debug);
    }
#endif

    enum Kind { UnityJob, ListJob, NoJob };

    // Sets the copy of the root signature for a job that needs it. NoJob: the job must not run.
    Kind Prepare(List* list)
    {
        ID3D12RootSignature* twin = NULL;
        bool known = false;
        AcquireSRWLockShared(&s_Lock);
        for (long i = 0; i < s_StateCount && !twin; i++)
        {
            if (s_States[i].state == t_State) twin = s_States[i].twin;
        }
        for (long i = 0; i < s_HeapCount && !known; i++) known = s_Heaps[i].gpu == t_Heap;
        ReleaseSRWLockShared(&s_Lock);
        if (!twin) return UnityJob;

        if (t_List != list)
        {
            Drop(OtherList);
            return NoJob;
        }
        if (!known)
        {
            InterlockedIncrement(&s_Stats.oldHeaps);
            Drop(OldHeap);
            return NoJob;
        }
        if (t_Unknown || !t_Root)
        {
            Drop(UnknownArgument);
            return NoJob;
        }
        // After the heaps: the flag needs this order. Unity sets the heaps last.
        Real(list)->SetComputeRootSignature(list, twin);
        Replay(list);
        InterlockedIncrement(&s_Stats.jobs);
#ifdef LOOGA_BINDLESS_TESTS
        WrongState(list, true);
        AskStates(list);
#endif
        return ListJob;
    }

    // Gives the root signature of Unity back after a job.
    void Restore(List* list)
    {
#ifdef LOOGA_BINDLESS_TESTS
        WrongState(list, false);
#endif
        Real(list)->SetComputeRootSignature(list, t_Root);
        Replay(list);
    }

    void STDMETHODCALLTYPE Dispatch(List* list, UINT x, UINT y, UINT z)
    {
        Kind kind = Prepare(list);
        if (kind == NoJob) return;

        Real(list)->Dispatch(list, x, y, z);
        if (kind == ListJob) Restore(list);
    }

    void STDMETHODCALLTYPE ExecuteIndirect(List* list, ID3D12CommandSignature* signature, UINT most, ID3D12Resource* arguments, UINT64 offset,
        ID3D12Resource* count, UINT64 countOffset)
    {
        Kind kind = Prepare(list);
        if (kind == NoJob) return;

        Real(list)->ExecuteIndirect(list, signature, most, arguments, offset, count, countOffset);
        if (kind == ListJob) Restore(list);
    }

    // Takes the copy off the list of the open group.
    void Detach()
    {
        if (t_List)
        {
            if (*(void***)t_List == t_Table + 1) *(void**)t_List = t_Original;
            else InterlockedIncrement(&s_Crossed);
        }
        t_List = NULL;
    }

    // Takes a copy off that stayed on the list (see Real).
    void Recover(List* list)
    {
        long own = Own(*(void***)list);
        if (own >= 0) *(void**)list = s_Originals[own];
    }

    void Attach(List* list)
    {
        void** table = *(void***)list;
        MEMORY_BASIC_INFORMATION region;
        size_t slots = 0;
        if (VirtualQuery(table, &region, sizeof(region)))
        {
            slots = ((char*)region.BaseAddress + region.RegionSize - (char*)table) / sizeof(void*);
            if (slots > MaxSlots) slots = MaxSlots;
        }
        if (slots < sizeof(Table) / sizeof(void*))
        {
            InterlockedIncrement(&s_Stats.errors);
            return;
        }
        if (!t_Table)
        {
            long index = InterlockedIncrement(&s_TableCount) - 1;
            if (index >= MaxThreads)
            {
                InterlockedIncrement(&s_Stats.errors);
                return;
            }
            t_Table = s_Tables[index];
        }
        // The word before the table is the type information of C++.
        memcpy(t_Table, table - 1, (slots + 1) * sizeof(void*));
        t_Original = s_Originals[Own(t_Table)] = (Table*)table;
        Table* copy = (Table*)(t_Table + 1);
        copy->SetComputeRootSignature = SetRoot;
        copy->SetPipelineState = SetState;
        copy->SetComputeRootDescriptorTable = SetViews;
        copy->SetComputeRootConstantBufferView = SetConstants;
        copy->SetComputeRootShaderResourceView = SetRead;
        copy->SetComputeRootUnorderedAccessView = SetWrite;
        copy->SetComputeRoot32BitConstant = SetValue;
        copy->SetComputeRoot32BitConstants = SetValues;
        copy->SetDescriptorHeaps = SetHeaps;
        copy->Dispatch = Dispatch;
        copy->ExecuteIndirect = ExecuteIndirect;
        t_Root = NULL;
        t_State = NULL;
        t_Heap = 0;
        t_Unknown = false;
        memset(t_Arguments, 0, sizeof(t_Arguments));
        t_List = list;
        *(void**)list = copy;
    }

    // ---- The events ------------------------------------------------------------------------------------------------------------------

    void UNITY_INTERFACE_API OnEvent(int id, void* data)
    {
        int event = id - s_FirstEvent;
        if (event == EventForget)
        {
            if ((UINT64)data >= MaxTextures) return;

            s_Textures[(UINT64)data].used = false;
            s_Textures[(UINT64)data].wanted = false;
            return;
        }
        if (event == EventFind)
        {
            UINT number = (UINT)(UINT64)data;
            if (!s_D3D12 || number >= MaxTextures) return;

            Texture& texture = s_Textures[number];
            AcquireSRWLockShared(&s_WantedLock);
            texture.format = s_Wanted[number].format;
            ReleaseSRWLockShared(&s_WantedLock);
            texture.used = false;
            texture.wanted = true;
            DropPlace(texture);
            if (number >= s_TextureCount) s_TextureCount = number + 1;
            s_Search = true;
            return;
        }
        if (event == EventReset)
        {
            // A new user with a new slots buffer: no texture, and each place must be written again.
            for (UINT i = 0; i < s_TextureCount; i++)
            {
                s_Textures[i].used = false;
                s_Textures[i].wanted = false;
                s_Textures[i].written = false;
            }
            return;
        }

        Detach();
        UnityGraphicsD3D12RecordingState state = {};
        if (!s_D3D12 || !s_D3D12->CommandRecordingState(&state) || !state.commandList)
        {
            InterlockedIncrement(&s_Stats.errors);
            return;
        }
        Recover(state.commandList);
        if (event == EventRefresh && data) Refresh(state.commandList, (ID3D12Resource*)data);
        else if (event == EventBegin) Attach(state.commandList);
    }

    // For a texture that the search does not find. Only takes the Unity id of the texture: no data, so Unity changes nothing. The number is in bits 0 to 15 of userData, the format in
    // bits 16 to 31.
    void UNITY_INTERFACE_API OnTexture(int id, void* data)
    {
        if (id != kUnityRenderingExtEventUpdateTextureBeginV2) return;

        UnityRenderingExtTextureUpdateParamsV2* update = (UnityRenderingExtTextureUpdateParamsV2*)data;
        update->texData = NULL;
        UINT number = update->userData & 0xFFFF;
        if (number >= MaxTextures) return;

        Texture& texture = s_Textures[number];
        texture.id = (UnityTextureID)update->textureID;
        texture.format = update->userData >> 16;
        texture.used = true;
        texture.wanted = false;
        // Another texture can have the same resource as the one before it only with the same format: write its view again.
        DropPlace(texture);
        if (number >= s_TextureCount) s_TextureCount = number + 1;
    }

    // ---- The start and the end -------------------------------------------------------------------------------------------------------

    void SetFunction(void** place, void* function)
    {
        DWORD old;
        if (!VirtualProtect(place, sizeof(void*), PAGE_READWRITE, &old)) return;

        InterlockedExchangePointer(place, function);
        VirtualProtect(place, sizeof(void*), old, &old);
    }

    void Hook(void** place, void* with, void** original)
    {
        *original = *place;
        SetFunction(place, with);
    }

    // A hook of another plugin that came later stays.
    void Unhook(void** place, void* with, void* original)
    {
        if (original && *place == with) SetFunction(place, original);
    }

    void Start()
    {
        s_D3D12 = s_Interfaces->Get<IUnityGraphicsD3D12v8>();
        if (!s_D3D12) return;

        s_Device = s_D3D12->GetDevice();
        s_Step = s_Device->lpVtbl->GetDescriptorHandleIncrementSize(s_Device, ViewHeap);
        D3D12_DESCRIPTOR_HEAP_DESC desc = {};
        desc.Type = ViewHeap;
        desc.NumDescriptors = Places;
        if (FAILED(s_Device->lpVtbl->CreateDescriptorHeap(s_Device, &desc, IID_ID3D12DescriptorHeap, (void**)&s_Source)))
        {
            s_D3D12 = NULL;
            return;
        }
        D3D12_CPU_DESCRIPTOR_HANDLE start;
        s_Source->lpVtbl->GetCPUDescriptorHandleForHeapStart(s_Source, &start);
        s_SourceCpu = start.ptr;
        for (UINT i = 0; i < Places; i++) Write(s_Device, i, NULL, DXGI_FORMAT_R8G8B8A8_UNORM);
        s_FreeCount = 0;
        for (UINT i = Places - 1; i > 0; i--) s_Free[s_FreeCount++] = i;

        ID3D12DeviceVtbl* table = s_Device->lpVtbl;
        Hook((void**)&table->CreateDescriptorHeap, (void*)&CreateHeap, (void**)&s_CreateHeap);
        Hook((void**)&table->CreateRootSignature, (void*)&CreateRoot, (void**)&s_CreateRoot);
        Hook((void**)&table->CreateComputePipelineState, (void*)&CreateCompute, (void**)&s_CreateCompute);
        for (int i = 0; i < EventCount; i++)
        {
            UnityD3D12PluginEventConfig config = {};
            config.graphicsQueueAccess = kUnityD3D12GraphicsQueueAccess_DontCare;
            config.flags = i == EventBegin ? kUnityD3D12EventConfigFlag_ModifiesCommandBuffersState : 0;
            s_D3D12->ConfigureEvent(s_FirstEvent + i, &config);
        }
    }

    void Stop()
    {
        if (!s_D3D12) return;

        ID3D12DeviceVtbl* table = s_Device->lpVtbl;
        Unhook((void**)&table->CreateDescriptorHeap, (void*)&CreateHeap, (void*)s_CreateHeap);
        Unhook((void**)&table->CreateRootSignature, (void*)&CreateRoot, (void*)s_CreateRoot);
        Unhook((void**)&table->CreateComputePipelineState, (void*)&CreateCompute, (void*)s_CreateCompute);
        s_D3D12 = NULL;
    }

    void UNITY_INTERFACE_API OnDevice(UnityGfxDeviceEventType type)
    {
        if (type == kUnityGfxDeviceEventShutdown) Stop();
        // One device in a session: the tables belong to it.
        else if (type == kUnityGfxDeviceEventInitialize && s_Early && !s_Device && s_Graphics->GetRenderer() == kUnityGfxRendererD3D12) Start();
    }
}

extern "C"
{
    void UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API UnityPluginLoad(IUnityInterfaces* interfaces)
    {
#ifdef LOOGA_BINDLESS_TESTS
        // The checks on the GPU must be on before Unity makes the device.
        ID3D12Debug1* debug = NULL;
        if (GetEnvironmentVariableA("LOOGA_GPU_CHECKS", NULL, 0) && SUCCEEDED(D3D12GetDebugInterface(IID_ID3D12Debug1, (void**)&debug)))
        {
            debug->lpVtbl->EnableDebugLayer(debug);
            debug->lpVtbl->SetEnableGPUBasedValidation(debug, TRUE);
            debug->lpVtbl->Release(debug);
        }
#endif
        s_Interfaces = interfaces;
        s_Graphics = interfaces->Get<IUnityGraphics>();
        s_FirstEvent = s_Graphics->ReserveEventIDRange(EventCount);
        // With a device, the first heaps and root signatures of Unity exist already: too late.
        s_Early = s_Graphics->GetRenderer() == kUnityGfxRendererNull;
        s_Graphics->RegisterDeviceEventCallback(OnDevice);
        OnDevice(kUnityGfxDeviceEventInitialize);
    }

    void UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API UnityPluginUnload()
    {
        Stop();
        if (s_Graphics) s_Graphics->UnregisterDeviceEventCallback(OnDevice);
    }

    // -1: no Direct3D 12, or the plugin loaded too late.
    int UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API LoogaBindlessFirstEvent()
    {
        return s_D3D12 ? s_FirstEvent : -1;
    }

    UnityRenderingEventAndData UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API LoogaBindlessEvent()
    {
        return OnEvent;
    }

    UnityRenderingEventAndData UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API LoogaBindlessTextureEvent()
    {
        return OnTexture;
    }

    // Main thread, before EventFind with the number: the resource of a texture (Texture.GetNativeTexturePtr) and the format of its view.
    void UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API LoogaBindlessWant(int number, int format, void* resource)
    {
        if (number < 0 || number >= (int)MaxTextures) return;

        AcquireSRWLockExclusive(&s_WantedLock);
        s_Wanted[number] = { (ID3D12Resource*)resource, format };
        ReleaseSRWLockExclusive(&s_WantedLock);
    }

    // Main thread: a number whose texture the search did not find, or -1. Each one comes once.
    int UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API LoogaBindlessLost()
    {
        AcquireSRWLockExclusive(&s_WantedLock);
        int number = s_LostCount ? (int)s_Lost[--s_LostCount] : -1;
        ReleaseSRWLockExclusive(&s_WantedLock);
        return number;
    }

    // The highest id that a search found (LastSearchedId).
    int UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API LoogaBindlessHighestId()
    {
        return (int)s_HighestId;
    }

    // The heap index of place 0 (0: no heap yet). The shader adds the place of a texture.
    int UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API LoogaBindlessBase()
    {
        return (int)s_FirstPlace;
    }

    // The 12 numbers of Stats.
    void UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API LoogaBindlessStats(int* values)
    {
        memcpy(values, (const void*)&s_Stats, sizeof(s_Stats));
    }

    // The groups that another plugin closed in the wrong order.
    int UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API LoogaBindlessCrossed()
    {
        return s_Crossed;
    }

    // The mean CPU time of a refresh.
    double UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API LoogaBindlessRefreshMicroseconds()
    {
        LARGE_INTEGER frequency;
        QueryPerformanceFrequency(&frequency);
        return s_Stats.refreshes ? 1e6 * s_RefreshTicks / frequency.QuadPart / s_Stats.refreshes : 0.0;
    }

#ifdef LOOGA_BINDLESS_TESTS
    UNITY_INTERFACE_EXPORT void* UNITY_INTERFACE_API LoogaBindlessAsk(int id) { return s_D3D12->TextureFromNativeTexture(id); }
    int UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API LoogaBindlessId(int number) { return s_Textures[number].id; }
    void UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API LoogaBindlessMode(int mode) { s_Mode = mode; }
    double UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API LoogaBindlessLookMicroseconds() { return 0.0; }
    int UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API LoogaBindlessGpuChecks() { return GetEnvironmentVariableA("LOOGA_GPU_CHECKS", NULL, 0) != 0; }

    void UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API LoogaBindlessStates(int* asked, int* wrong)
    {
        *asked = s_StatesAsked;
        *wrong = s_StatesWrong;
    }

    // The open objects of the tables.
    int UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API LoogaBindlessLog(char* text, int size)
    {
        return snprintf(text, size, "early %d, heaps %ld, roots %ld, states %ld, free places %d, old places %u\n", s_Early, s_HeapCount, s_RootCount,
            s_StateCount, s_FreeCount, s_OldTail - s_OldHead);
    }

    int UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API LoogaBindlessErrors(char* text, int size)
    {
        ID3D12InfoQueue* queue = NULL;
        if (!s_Device || FAILED(s_Device->lpVtbl->QueryInterface(s_Device, IID_ID3D12InfoQueue, (void**)&queue))) return -1;

        static bool s_Open;
        if (!s_Open)
        {
            s_Open = true;
            queue->lpVtbl->PushEmptyStorageFilter(queue);
            queue->lpVtbl->PushEmptyRetrievalFilter(queue);
            queue->lpVtbl->SetMessageCountLimit(queue, 100000);
        }
        int errors = 0;
        text[0] = 0;
        UINT64 count = queue->lpVtbl->GetNumStoredMessages(queue);
        for (UINT64 i = 0; i < count; i++)
        {
            SIZE_T length = 0;
            queue->lpVtbl->GetMessage(queue, i, NULL, &length);
            D3D12_MESSAGE* message = (D3D12_MESSAGE*)malloc(length);
            if (SUCCEEDED(queue->lpVtbl->GetMessage(queue, i, message, &length)) && message->Severity <= D3D12_MESSAGE_SEVERITY_ERROR && !errors++)
            {
                strncpy_s(text, size, message->pDescription, _TRUNCATE);
            }
            free(message);
        }
        queue->lpVtbl->ClearStoredMessages(queue);
        queue->lpVtbl->Release(queue);
        return errors;
    }

    // One error on purpose, on the CPU only.
    void UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API LoogaBindlessMistake()
    {
        D3D12_DESCRIPTOR_HEAP_DESC desc = {};
        desc.Type = D3D12_DESCRIPTOR_HEAP_TYPE_RTV;
        desc.NumDescriptors = 1;
        desc.Flags = D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE;
        ID3D12DescriptorHeap* heap = NULL;
        s_Device->lpVtbl->CreateDescriptorHeap(s_Device, &desc, IID_ID3D12DescriptorHeap, (void**)&heap);
        if (heap) heap->lpVtbl->Release(heap);
    }
#endif
}
