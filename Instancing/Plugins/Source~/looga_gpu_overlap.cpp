// Lets independent GPU jobs run at the same time. Unity adds a wait (UAV barrier) between all compute jobs that write.
// Between the events Begin and End, the Direct3D 12 command list of Unity uses a copy of its function table in which ResourceBarrier
// leaves UAV barriers out. State transitions stay. Begin, Next and End each add one full UAV barrier, so the work before and after a
// group, and the steps of a group, keep their order.
// This is not an official use of the plugin interface: test again after each Unity update. If something is not as expected, the plugin
// stops for the rest of the session, and Unity waits as always.
#define CINTERFACE
#define COBJMACROS
#include <windows.h>
#include <dxgi.h>
#include <d3d12.h>
#include <string.h>
#include <stddef.h>
#include "IUnityInterface.h"
#include "IUnityGraphics.h"
#include "IUnityGraphicsD3D12.h"
#include "looga_gpu_timeline.h"

namespace
{
    enum { EventBegin, EventNext, EventEnd, EventCount };
    enum Failure { NoTable = 1, SmallTable, ManyThreads, NoList, OtherThread };
    // More than the newest known command list has. The copy stops at the end of the memory region.
    const size_t MaxSlots = 192;
    const int MaxThreads = 64;
    const size_t BarrierSlot = offsetof(ID3D12GraphicsCommandListVtbl, ResourceBarrier) / sizeof(void*);

    typedef void (STDMETHODCALLTYPE* ResourceBarrierFn)(ID3D12GraphicsCommandList*, UINT, const D3D12_RESOURCE_BARRIER*);

    IUnityInterfaces* s_Interfaces;
    IUnityGraphics* s_Graphics;
    IUnityGraphicsD3D12v8* s_D3D12;
    int s_FirstEvent;
    volatile long s_Failure;
    volatile long s_Groups;
    volatile long s_WaitsRemoved;

    // A thread copies the function table of its list at each Begin: Direct3D gives each command list its own table. The memory of the
    // copies is static, so a list can never point to memory that is gone.
    struct Table
    {
        void* copy[MaxSlots + 1];
        void** original;
        ResourceBarrierFn resourceBarrier;
    };

    Table s_Tables[MaxThreads];
    volatile long s_TableCount;

    // Unity can record command buffers on several threads, so each thread has its own group.
    thread_local ID3D12GraphicsCommandList* s_List;
    thread_local Table* s_Table;

    // The first failure stays.
    void Fail(Failure reason)
    {
        InterlockedCompareExchange(&s_Failure, reason, 0);
    }

    void STDMETHODCALLTYPE FilterResourceBarrier(ID3D12GraphicsCommandList* list, UINT count, const D3D12_RESOURCE_BARRIER* barriers)
    {
        // The group did not end on its thread. Unity can use the list on another one: no change.
        if (list != s_List)
        {
            Fail(OtherThread);
            ((Table*)(*(void***)list - 1))->resourceBarrier(list, count, barriers);
            return;
        }
        UINT start = 0;
        for (UINT index = 0; index < count; index++)
        {
            if (barriers[index].Type != D3D12_RESOURCE_BARRIER_TYPE_UAV) continue;

            InterlockedIncrement(&s_WaitsRemoved);
            if (index > start) s_Table->resourceBarrier(list, index - start, barriers + start);
            start = index + 1;
        }
        if (count > start) s_Table->resourceBarrier(list, count - start, barriers + start);
    }

    // Copies the function table to the memory of this thread.
    bool Copy(void** original)
    {
        if (original >= (void**)s_Tables && original < (void**)(s_Tables + MaxThreads))
        {
            Fail(OtherThread);
            return false;
        }
        if (!s_Table)
        {
            long index = InterlockedIncrement(&s_TableCount) - 1;
            if (index >= MaxThreads)
            {
                Fail(ManyThreads);
                return false;
            }
            s_Table = &s_Tables[index];
        }
        MEMORY_BASIC_INFORMATION region;
        if (!VirtualQuery(original, &region, sizeof(region)))
        {
            Fail(NoTable);
            return false;
        }
        size_t slots = ((char*)region.BaseAddress + region.RegionSize - (char*)original) / sizeof(void*);
        if (slots > MaxSlots) slots = MaxSlots;
        if (slots <= BarrierSlot)
        {
            Fail(SmallTable);
            return false;
        }
        // The entry before the table holds the type data of the class.
        memcpy(s_Table->copy, original - 1, (slots + 1) * sizeof(void*));
        s_Table->resourceBarrier = (ResourceBarrierFn)original[BarrierSlot];
        s_Table->copy[1 + BarrierSlot] = (void*)&FilterResourceBarrier;
        s_Table->original = original;
        return true;
    }

    void Detach()
    {
        // Direct3D can have set another table since then: that one stays.
        if (s_List && *(void***)s_List == s_Table->copy + 1) *(void***)s_List = s_Table->original;
        s_List = NULL;
    }

    void Attach(ID3D12GraphicsCommandList* list)
    {
        if (s_Failure || !Copy(*(void***)list)) return;

        s_List = list;
        *(void***)list = s_Table->copy + 1;
    }

    void Wait(ID3D12GraphicsCommandList* list)
    {
        D3D12_RESOURCE_BARRIER barrier = {};
        barrier.Type = D3D12_RESOURCE_BARRIER_TYPE_UAV;
        if (list == s_List) s_Table->resourceBarrier(list, 1, &barrier);
        else list->lpVtbl->ResourceBarrier(list, 1, &barrier);
    }

    void UNITY_INTERFACE_API OnEvent(int eventId)
    {
        UnityGraphicsD3D12RecordingState state = {};
        ID3D12GraphicsCommandList* list = s_D3D12 && s_D3D12->CommandRecordingState(&state) ? state.commandList : NULL;
        if (!list)
        {
            Fail(NoList);
            Detach();
            return;
        }
        switch (eventId - s_FirstEvent)
        {
            case EventBegin:
                Detach();
                Wait(list);
                Attach(list);
                if (s_List) InterlockedIncrement(&s_Groups);
                break;
            case EventNext:
                if (!s_List) Fail(OtherThread);
                // Unity continued in a new list.
                else if (s_List != list)
                {
                    Detach();
                    Attach(list);
                }
                Wait(list);
                break;
            case EventEnd:
                // A group must end on the thread where it began.
                if (!s_List) Fail(OtherThread);
                Detach();
                Wait(list);
                break;
        }
    }

    void UNITY_INTERFACE_API OnDeviceEvent(UnityGfxDeviceEventType type)
    {
        TimelineDevice(type, s_Graphics->GetRenderer());
        if (type == kUnityGfxDeviceEventInitialize && s_Graphics->GetRenderer() == kUnityGfxRendererD3D12)
        {
            s_D3D12 = s_Interfaces->Get<IUnityGraphicsD3D12v8>();
            if (!s_D3D12) return;
            // The events run on the render thread and change nothing that Unity must bind again.
            UnityD3D12PluginEventConfig config = {};
            config.graphicsQueueAccess = kUnityD3D12GraphicsQueueAccess_DontCare;
            for (int index = 0; index < EventCount; index++) s_D3D12->ConfigureEvent(s_FirstEvent + index, &config);
        }
        else if (type == kUnityGfxDeviceEventShutdown) s_D3D12 = NULL;
    }
}

extern "C"
{
    void UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API UnityPluginLoad(IUnityInterfaces* interfaces)
    {
        s_Interfaces = interfaces;
        s_Graphics = interfaces->Get<IUnityGraphics>();
        s_FirstEvent = s_Graphics->ReserveEventIDRange(EventCount);
        TimelineLoad(interfaces, s_Graphics);
        s_Graphics->RegisterDeviceEventCallback(OnDeviceEvent);
        OnDeviceEvent(kUnityGfxDeviceEventInitialize);
    }

    void UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API UnityPluginUnload()
    {
        if (s_Graphics) s_Graphics->UnregisterDeviceEventCallback(OnDeviceEvent);
    }

    // 0 when the groups work, a Failure after a problem, -1 for another graphics API.
    int UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API LoogaOverlapState() { return s_Failure ? s_Failure : s_D3D12 ? 0 : -1; }
    int UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API LoogaOverlapFirstEvent() { return s_FirstEvent; }
    UnityRenderingEvent UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API LoogaOverlapEvent() { return OnEvent; }

    // The totals since the start. They wrap around.
    void UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API LoogaOverlapCounts(int* groups, int* waitsRemoved)
    {
        *groups = s_Groups;
        *waitsRemoved = s_WaitsRemoved;
    }
}
