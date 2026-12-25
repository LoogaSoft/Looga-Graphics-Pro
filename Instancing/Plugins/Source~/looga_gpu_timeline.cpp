// Writes a GPU time at the start and at the end of each profiler marker that has GPU work, also the markers of Unity itself. The
// result is the full order of a frame, so the time between two steps is visible too. Unity sends markers only in the editor and in
// development builds. Nothing runs before LoogaTimelineEnable. Work on the compute queue has no times: Unity gives the list of the
// main queue for its markers too. Only the thread of the frame event (the render thread) adds marks: Unity gives its command list to
// the worker threads too, and two threads on one list crash the driver.
#define CINTERFACE
#define COBJMACROS
#include <windows.h>
#include <dxgi.h>
#include <d3d12.h>
#include <string.h>
#include "IUnityGraphicsD3D12.h"
#include "IUnityProfilerCallbacks.h"
#include "looga_gpu_timeline.h"

namespace
{
    const UINT FrameSlots = 6;
    const UINT MaxMarks = 8192;

    struct Mark
    {
        // From the start of the frame.
        double milliseconds;
        const char* name;
        // 0 = start, 1 = end.
        int kind;
        // The render thread.
        int thread;
    };

    struct Frame
    {
        Mark marks[MaxMarks];
        volatile long count;
        volatile long lost;
        // The fence value after which the GPU times are readable. 0 = nothing to read.
        UINT64 fence;
        UINT64 number;
    };

    IUnityInterfaces* s_Interfaces;
    IUnityGraphicsD3D12v8* s_D3D12;
    IUnityProfilerCallbacksV2* s_Profiler;
    int s_FrameEvent;
    volatile long s_Enabled;
    volatile DWORD s_RenderThread;

    ID3D12QueryHeap* s_Queries;
    ID3D12Resource* s_Readback;
    const UINT64* s_Times;
    double s_TickMs;

    // The markers and the frame event run on the render thread, so they need no lock.
    Frame s_Frames[FrameSlots];
    UINT s_Current;
    volatile bool s_Recording;
    UINT64 s_Number;

    // The newest complete frame, for the main thread.
    SRWLOCK s_ResultLock = SRWLOCK_INIT;
    Mark s_Result[MaxMarks];
    UINT s_ResultCount;
    UINT s_ResultLost;
    UINT64 s_ResultNumber;

    ID3D12GraphicsCommandList* CurrentList()
    {
        UnityGraphicsD3D12RecordingState state = {};
        return s_D3D12 && s_D3D12->CommandRecordingState(&state) ? state.commandList : NULL;
    }

    void Close()
    {
        InterlockedExchange(&s_Enabled, 0);
        s_Recording = false;
        s_Readback = NULL;
        s_Queries = NULL;
        s_Times = NULL;
    }

    // Asks a queue of its own: the queue of Unity is not available to the render thread.
    bool ReadTickLength(ID3D12Device* device)
    {
        D3D12_COMMAND_QUEUE_DESC description = {};
        ID3D12CommandQueue* queue = NULL;
        if (FAILED(ID3D12Device_CreateCommandQueue(device, &description, IID_ID3D12CommandQueue, (void**)&queue))) return false;

        UINT64 frequency = 0;
        bool valid = SUCCEEDED(ID3D12CommandQueue_GetTimestampFrequency(queue, &frequency)) && frequency > 0;
        ID3D12CommandQueue_Release(queue);
        if (valid) s_TickMs = 1000.0 / (double)frequency;
        return valid;
    }

    bool Create()
    {
        ID3D12Device* device = s_D3D12->GetDevice();
        if (!device || !ReadTickLength(device)) return false;

        D3D12_QUERY_HEAP_DESC queries = {};
        queries.Type = D3D12_QUERY_HEAP_TYPE_TIMESTAMP;
        queries.Count = FrameSlots * MaxMarks;
        D3D12_HEAP_PROPERTIES heap = {};
        heap.Type = D3D12_HEAP_TYPE_READBACK;
        D3D12_RESOURCE_DESC buffer = {};
        buffer.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER;
        buffer.Width = (UINT64)queries.Count * sizeof(UINT64);
        buffer.Height = buffer.DepthOrArraySize = buffer.MipLevels = 1;
        buffer.SampleDesc.Count = 1;
        buffer.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
        return SUCCEEDED(ID3D12Device_CreateQueryHeap(device, &queries, IID_ID3D12QueryHeap, (void**)&s_Queries)) &&
            SUCCEEDED(ID3D12Device_CreateCommittedResource(device, &heap, D3D12_HEAP_FLAG_NONE, &buffer,
                D3D12_RESOURCE_STATE_COPY_DEST, NULL, IID_ID3D12Resource, (void**)&s_Readback)) &&
            SUCCEEDED(ID3D12Resource_Map(s_Readback, 0, NULL, (void**)&s_Times));
    }

    void UNITY_INTERFACE_API OnMarker(const UnityProfilerMarkerDesc* marker, UnityProfilerMarkerEventType type, uint16_t,
        const UnityProfilerMarkerData*, void*)
    {
        DWORD thread = GetCurrentThreadId();
        if (!s_Recording || type > 1 || thread != s_RenderThread) return;

        Frame& frame = s_Frames[s_Current];
        ID3D12GraphicsCommandList* list = CurrentList();
        if (!list || ID3D12GraphicsCommandList_GetType(list) != D3D12_COMMAND_LIST_TYPE_DIRECT)
        {
            InterlockedIncrement(&frame.lost);
            return;
        }
        UINT index = (UINT)InterlockedIncrement(&frame.count) - 1;
        // Publish and OnFrame limit the count.
        if (index >= MaxMarks) return;

        ID3D12GraphicsCommandList_EndQuery(list, s_Queries, D3D12_QUERY_TYPE_TIMESTAMP, s_Current * MaxMarks + index);
        Mark& mark = frame.marks[index];
        mark.name = marker->name;
        mark.kind = type;
        mark.thread = (int)thread;
    }

    void UNITY_INTERFACE_API OnCreateMarker(const UnityProfilerMarkerDesc* marker, void*)
    {
        // Markers without this flag can start outside a command list that is open.
        if ((marker->flags & kUnityProfilerMarkerFlagSampleGPU) != 0)
        {
            s_Profiler->RegisterMarkerEventCallback(marker, OnMarker, NULL);
        }
    }

    void Publish(UINT slot)
    {
        Frame& frame = s_Frames[slot];
        UINT count = (UINT)frame.count;
        const UINT64* times = s_Times + slot * MaxMarks;
        UINT64 start = times[0];
        for (UINT index = 1; index < count; index++) if (times[index] < start) start = times[index];
        for (UINT index = 0; index < count; index++) frame.marks[index].milliseconds = (double)(times[index] - start) * s_TickMs;
        AcquireSRWLockExclusive(&s_ResultLock);
        memcpy(s_Result, frame.marks, count * sizeof(Mark));
        s_ResultCount = count;
        s_ResultLost = (UINT)frame.lost;
        s_ResultNumber = frame.number;
        ReleaseSRWLockExclusive(&s_ResultLock);
        frame.fence = 0;
    }

    // Once each frame, outside of all render passes.
    void UNITY_INTERFACE_API OnFrame(int)
    {
        bool recorded = s_Recording;
        s_Recording = false;
        ID3D12GraphicsCommandList* list = CurrentList();
        if (!s_D3D12 || !list) return;
        if (!s_Queries && s_Enabled && !Create())
        {
            if (s_Readback) ID3D12Resource_Release(s_Readback);
            if (s_Queries) ID3D12QueryHeap_Release(s_Queries);
            Close();
            return;
        }
        if (!s_Queries) return;

        UINT64 done = ID3D12Fence_GetCompletedValue(s_D3D12->GetFrameFence());
        for (UINT step = 1; step <= FrameSlots; step++)
        {
            UINT slot = (s_Current + step) % FrameSlots;
            if (s_Frames[slot].fence != 0 && s_Frames[slot].fence <= done) Publish(slot);
        }
        if (recorded && s_Frames[s_Current].count > 0)
        {
            if (s_Frames[s_Current].count > (long)MaxMarks)
            {
                s_Frames[s_Current].lost += s_Frames[s_Current].count - MaxMarks;
                s_Frames[s_Current].count = MaxMarks;
            }
            ID3D12GraphicsCommandList_ResolveQueryData(list, s_Queries, D3D12_QUERY_TYPE_TIMESTAMP, s_Current * MaxMarks,
                (UINT)s_Frames[s_Current].count, s_Readback, (UINT64)s_Current * MaxMarks * sizeof(UINT64));
            s_Frames[s_Current].fence = s_D3D12->GetNextFrameFenceValue();
        }
        s_Number++;
        UINT next = (s_Current + 1) % FrameSlots;
        // The GPU still uses the oldest frame: leave this frame out.
        if (!s_Enabled || s_Frames[next].fence != 0) return;

        s_RenderThread = GetCurrentThreadId();
        s_Current = next;
        s_Frames[next].count = s_Frames[next].lost = 0;
        s_Frames[next].number = s_Number;
        s_Recording = true;
    }
}

void TimelineLoad(IUnityInterfaces* interfaces, IUnityGraphics* graphics)
{
    s_Interfaces = interfaces;
    s_Profiler = interfaces->Get<IUnityProfilerCallbacksV2>();
    s_FrameEvent = graphics->ReserveEventIDRange(1);
}

void TimelineDevice(UnityGfxDeviceEventType type, UnityGfxRenderer renderer)
{
    if (type == kUnityGfxDeviceEventInitialize && renderer == kUnityGfxRendererD3D12)
    {
        s_D3D12 = s_Interfaces->Get<IUnityGraphicsD3D12v8>();
        if (!s_D3D12) return;

        UnityD3D12PluginEventConfig config = {};
        config.graphicsQueueAccess = kUnityD3D12GraphicsQueueAccess_DontCare;
        config.flags = kUnityD3D12EventConfigFlag_SyncWorkerThreads;
        s_D3D12->ConfigureEvent(s_FrameEvent, &config);
    }
    else if (type == kUnityGfxDeviceEventShutdown)
    {
        // The GPU can still use the queries here, so the device frees them at its end.
        Close();
        s_D3D12 = NULL;
    }
}

extern "C"
{
    // Main thread. False when Unity sends no markers.
    bool UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API LoogaTimelineEnable(bool enable)
    {
        if (!s_Profiler || !s_D3D12) return false;
        if (enable == (s_Enabled != 0)) return enable;

        if (enable)
        {
            InterlockedExchange(&s_Enabled, 1);
            return s_Profiler->RegisterCreateMarkerCallback(OnCreateMarker, NULL) == 0;
        }
        InterlockedExchange(&s_Enabled, 0);
        s_Profiler->UnregisterCreateMarkerCallback(OnCreateMarker, NULL);
        s_Profiler->UnregisterMarkerEventCallback(NULL, OnMarker, NULL);
        return false;
    }

    int UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API LoogaTimelineFrameEvent() { return s_FrameEvent; }
    UnityRenderingEvent UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API LoogaTimelineEvent() { return OnFrame; }

    // Copies the newest complete frame. Returns its number of marks, 0 before the first one.
    int UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API LoogaTimelineRead(Mark* marks, int capacity, int* frame, int* lost)
    {
        AcquireSRWLockShared(&s_ResultLock);
        UINT count = s_ResultCount < (UINT)capacity ? s_ResultCount : (UINT)capacity;
        memcpy(marks, s_Result, count * sizeof(Mark));
        *frame = (int)s_ResultNumber;
        *lost = (int)(s_ResultLost + s_ResultCount - count);
        ReleaseSRWLockShared(&s_ResultLock);
        return (int)count;
    }
}
