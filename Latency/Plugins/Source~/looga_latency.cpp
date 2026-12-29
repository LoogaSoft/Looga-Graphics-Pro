// NVIDIA Reflex Low Latency and AMD Radeon Anti-Lag 2 for the Direct3D 12 player of Unity.
// Both need a short wait before the game reads the input, so the input is as new as possible when the GPU draws the frame.
// Reflex also needs markers for the parts of each frame. The functions come from the installed graphics driver: no file of NVIDIA or
// AMD is necessary. The declarations below are the parts of the public interfaces that this plugin uses (see Third Party Notices.md).
#include <windows.h>
#include <dxgi.h>
#include <d3d12.h>
#include "IUnityInterface.h"
#include "IUnityGraphics.h"
#include "IUnityGraphicsD3D12.h"

namespace
{
    enum Technology { TechnologyNone, TechnologyReflex, TechnologyAntiLag };
    enum Mode { ModeOff, ModeOn, ModeBoost };
    enum Event { EventRenderStart, EventRenderEnd, EventPresentStart, EventPresentEnd, EventCount };

#pragma region NVIDIA
    // From nvapi.h and nvapi_interface.h, MIT license, Copyright (c) 2019-2026 NVIDIA CORPORATION & AFFILIATES.
    const unsigned NvInitialize = 0x0150e828;
    const unsigned NvGetSleepStatus = 0xaef96ca1;
    const unsigned NvSetSleepMode = 0xac1ca9e0;
    const unsigned NvSleep = 0x852cd1d2;
    const unsigned NvGetLatency = 0x1a587f9c;
    const unsigned NvSetLatencyMarker = 0xd9984c05;
    const int NvOk = 0;

    enum NvMarker { SimulationStart, SimulationEnd, RenderSubmitStart, RenderSubmitEnd, PresentStart, PresentEnd };

#pragma pack(push, 8)
    struct NvSleepStatus
    {
        UINT32 version;
        UINT8 lowLatencyMode, fullscreenVrr, controlPanelVsync;
        UINT32 sleepIntervalUs;
        UINT8 usesGameSleep, fullscreenFlip, frameGeneration, dynamicFrameGeneration;
        UINT32 dynamicTargetUs;
        UINT8 reserved[114];
    };

    struct NvSleepMode
    {
        UINT32 version;
        UINT8 lowLatencyMode, lowLatencyBoost;
        UINT32 minimumIntervalUs;
        UINT8 useMarkersToOptimize, useMinimumQueueTime;
        UINT8 reserved[30];
    };

    struct NvLatencyMarker
    {
        UINT32 version;
        UINT64 frame;
        int marker;
        UINT64 reserved0;
        UINT8 reserved[56];
    };

    struct NvFrameReport
    {
        UINT64 frame, inputSample, simulationStart, simulationEnd, renderSubmitStart, renderSubmitEnd, presentStart, presentEnd;
        UINT64 driverStart, driverEnd, queueStart, queueEnd, gpuStart, gpuEnd;
        UINT32 gpuActiveUs, gpuFrameUs;
        UINT64 cameraConstructed;
        UINT32 crossAdapterCopyUs, generatedFrameUs;
        UINT8 reserved[104];
    };

    struct NvLatencyResult
    {
        UINT32 version;
        NvFrameReport frames[64];
        UINT8 reserved[32];
    };
#pragma pack(pop)

    static_assert(sizeof(NvSleepStatus) == 136 && sizeof(NvSleepMode) == 44 && sizeof(NvLatencyMarker) == 88 &&
        sizeof(NvFrameReport) == 240, "The layout must be the same as in nvapi.h.");

    template<typename T> T NvVersioned()
    {
        T value = {};
        value.version = (UINT32)sizeof(T) | 1 << 16;
        return value;
    }

    int (__cdecl* s_NvGetSleepStatus)(IUnknown*, NvSleepStatus*);
    int (__cdecl* s_NvSetSleepMode)(IUnknown*, NvSleepMode*);
    int (__cdecl* s_NvSleep)(IUnknown*);
    int (__cdecl* s_NvGetLatency)(IUnknown*, NvLatencyResult*);
    int (__cdecl* s_NvSetLatencyMarker)(IUnknown*, NvLatencyMarker*);
#pragma endregion

#pragma region AMD
    // From ffx_antilag2_dx12.h, MIT license, Copyright (c) 2024 Advanced Micro Devices, Inc.
    MIDL_INTERFACE("44085fbe-e839-40c5-bf38-0ebc5ab4d0a6")
    AmdAntiLag : public IUnknown
    {
    public:
        virtual HRESULT UpdateAntiLagState(void* data) = 0;
    };

    struct AmdAntiLagState
    {
        unsigned size, version;
        // 1: on, 2: off.
        unsigned mode;
        const char* control;
        unsigned controlLength, maximumFps;
    };
    static_assert(sizeof(AmdAntiLagState) == 32, "The layout must be the same as in ffx_antilag2_dx12.h.");

    AmdAntiLag* s_AntiLag;
#pragma endregion

    IUnityInterfaces* s_Interfaces;
    IUnityGraphics* s_Graphics;
    IUnityGraphicsD3D12v8* s_D3D12;
    ID3D12Device* s_Device;
    int s_FirstEvent;
    Technology s_Technology;
    int s_Mode;
    // The first result of the driver that was not a success, for the report.
    volatile long s_Error;

    void Check(long result)
    {
        if (result != 0) InterlockedCompareExchange(&s_Error, result, 0);
    }

    bool StartReflex()
    {
        // The file comes with the driver. Only the system folder is safe.
        HMODULE library = LoadLibraryExA("nvapi64.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
        if (!library) return false;

        void* (__cdecl* query)(unsigned) = (void* (__cdecl*)(unsigned))GetProcAddress(library, "nvapi_QueryInterface");
        if (!query) return false;

        int (__cdecl* initialize)() = (int (__cdecl*)())query(NvInitialize);
        s_NvGetSleepStatus = (decltype(s_NvGetSleepStatus))query(NvGetSleepStatus);
        s_NvSetSleepMode = (decltype(s_NvSetSleepMode))query(NvSetSleepMode);
        s_NvSleep = (decltype(s_NvSleep))query(NvSleep);
        s_NvGetLatency = (decltype(s_NvGetLatency))query(NvGetLatency);
        s_NvSetLatencyMarker = (decltype(s_NvSetLatencyMarker))query(NvSetLatencyMarker);
        if (!initialize || !s_NvGetSleepStatus || !s_NvSetSleepMode || !s_NvSleep || !s_NvGetLatency || !s_NvSetLatencyMarker) return false;

        if (initialize() != NvOk) return false;

        // Fails when the device is not on an NVIDIA graphics card, for example on a laptop with two.
        NvSleepStatus status = NvVersioned<NvSleepStatus>();
        return s_NvGetSleepStatus(s_Device, &status) == NvOk;
    }

    HRESULT SetAntiLag(bool on)
    {
        AmdAntiLagState state = {};
        state.size = sizeof(state);
        state.version = 1;
        state.mode = on ? 1 : 2;
        return s_AntiLag->UpdateAntiLagState(&state);
    }

    void StopAntiLag()
    {
        if (!s_AntiLag) return;

        s_AntiLag->Release();
        s_AntiLag = nullptr;
    }

    bool StartAntiLag()
    {
        // The driver loads the file for a device on an AMD graphics card.
        HMODULE library = GetModuleHandleA("amdxc64.dll");
        if (!library) return false;

        HRESULT (__cdecl* create)(IUnknown*, REFIID, void**) =
            (HRESULT (__cdecl*)(IUnknown*, REFIID, void**))GetProcAddress(library, "AmdExtD3DCreateInterface");
        if (!create || create(s_Device, __uuidof(AmdAntiLag), (void**)&s_AntiLag) != S_OK || !s_AntiLag)
        {
            s_AntiLag = nullptr;
            return false;
        }
        if (SetAntiLag(false) == S_OK) return true;

        StopAntiLag();
        return false;
    }

    void Mark(NvMarker marker, UINT64 frame)
    {
        if (s_Technology != TechnologyReflex) return;

        NvLatencyMarker parameters = NvVersioned<NvLatencyMarker>();
        parameters.frame = frame;
        parameters.marker = marker;
        Check(s_NvSetLatencyMarker(s_Device, &parameters));
    }

    void UNITY_INTERFACE_API OnRenderEvent(int eventId, void* data)
    {
        const NvMarker markers[EventCount] = { RenderSubmitStart, RenderSubmitEnd, PresentStart, PresentEnd };
        int index = eventId - s_FirstEvent;
        if (index >= 0 && index < EventCount) Mark(markers[index], (UINT64)data);
    }

    void UNITY_INTERFACE_API OnDeviceEvent(UnityGfxDeviceEventType type)
    {
        if (type == kUnityGfxDeviceEventInitialize && s_Graphics->GetRenderer() == kUnityGfxRendererD3D12)
        {
            s_D3D12 = s_Interfaces->Get<IUnityGraphicsD3D12v8>();
            s_Device = s_D3D12 ? s_D3D12->GetDevice() : nullptr;
            if (!s_Device) return;

            s_Technology = StartReflex() ? TechnologyReflex : StartAntiLag() ? TechnologyAntiLag : TechnologyNone;
            for (int index = 0; index < EventCount; index++)
            {
                // The thread that sends the work to the GPU calls the events. It also shows the picture, so the order is correct.
                UnityD3D12PluginEventConfig config = {};
                config.graphicsQueueAccess = kUnityD3D12GraphicsQueueAccess_Allow;
                config.flags = index == EventRenderEnd ? kUnityD3D12EventConfigFlag_FlushCommandBuffers : 0;
                s_D3D12->ConfigureEvent(s_FirstEvent + index, &config);
            }
        }
        else if (type == kUnityGfxDeviceEventShutdown)
        {
            StopAntiLag();
            s_Technology = TechnologyNone;
            s_Mode = ModeOff;
            s_Device = nullptr;
            s_D3D12 = nullptr;
        }
    }
}

extern "C" void UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API UnityPluginLoad(IUnityInterfaces* interfaces)
{
    s_Interfaces = interfaces;
    s_Graphics = interfaces->Get<IUnityGraphics>();
    if (!s_Graphics) return;

    s_FirstEvent = s_Graphics->ReserveEventIDRange(EventCount);
    s_Graphics->RegisterDeviceEventCallback(OnDeviceEvent);
    OnDeviceEvent(kUnityGfxDeviceEventInitialize);
}

extern "C" void UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API UnityPluginUnload()
{
    if (s_Graphics) s_Graphics->UnregisterDeviceEventCallback(OnDeviceEvent);
}

// 0: none, 1: NVIDIA Reflex, 2: AMD Anti-Lag 2.
extern "C" int UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API LoogaLatencyTechnology()
{
    return s_Technology;
}

// 0: off, 1: on, 2: on, and the GPU keeps its highest clock (only Reflex).
extern "C" void UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API LoogaLatencySetMode(int mode)
{
    if (mode == s_Mode) return;

    s_Mode = mode;
    if (s_Technology == TechnologyReflex)
    {
        NvSleepMode parameters = NvVersioned<NvSleepMode>();
        parameters.lowLatencyMode = mode != ModeOff;
        parameters.lowLatencyBoost = mode == ModeBoost;
        parameters.useMarkersToOptimize = 1;
        Check(s_NvSetSleepMode(s_Device, &parameters));
    }
    else if (s_Technology == TechnologyAntiLag)
    {
        Check(SetAntiLag(mode != ModeOff));
    }
}

// Waits until it is time for the next frame, then starts it. Call it one time for each frame, directly before the game reads the input.
// Both makers want this call also when the mode is off.
extern "C" void UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API LoogaLatencyStartFrame(UINT64 frame)
{
    if (s_Technology == TechnologyReflex)
    {
        Check(s_NvSleep(s_Device));
        Mark(SimulationStart, frame);
    }
    else if (s_Technology == TechnologyAntiLag)
    {
        HRESULT result = s_AntiLag->UpdateAntiLagState(nullptr);
        if (result != S_FALSE) Check(result);
    }
}

extern "C" void UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API LoogaLatencyEndSimulation(UINT64 frame)
{
    Mark(SimulationEnd, frame);
}

// The events are the start and the end of the rendering, then the start and the end of the present. Their data is the frame number.
extern "C" int UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API LoogaLatencyFirstEvent()
{
    return s_FirstEvent;
}

extern "C" UnityRenderingEventAndData UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API LoogaLatencyEvent()
{
    return OnRenderEvent;
}

extern "C" int UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API LoogaLatencyError()
{
    return s_Error;
}

// The averages of the last 64 frames in milliseconds after the start of the simulation: end of the simulation, start and end of the
// render submit, start and end of the present call of the game, end of the work of the driver, end of the GPU work. The last value
// is the GPU time between two frames. Returns the number of frames, or 0 without a report (only Reflex has one).
extern "C" int UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API LoogaLatencyReport(float* values)
{
    if (s_Technology != TechnologyReflex) return 0;

    static NvLatencyResult result;
    ZeroMemory(&result, sizeof(result));
    result.version = (UINT32)sizeof(result) | 1 << 16;
    if (s_NvGetLatency(s_Device, &result) != NvOk) return 0;

    double sums[8] = {};
    int count = 0;
    for (const NvFrameReport& frame : result.frames)
    {
        const UINT64 times[7] = { frame.simulationEnd, frame.renderSubmitStart, frame.renderSubmitEnd, frame.presentStart, frame.presentEnd,
            frame.driverEnd, frame.gpuEnd };
        if (!frame.simulationStart || !frame.gpuEnd) continue;

        for (int index = 0; index < 7; index++) sums[index] += (double)(INT64)(times[index] - frame.simulationStart);
        sums[7] += frame.gpuFrameUs;
        count++;
    }
    for (int index = 0; index < 8; index++) values[index] = count ? (float)(sums[index] / count / 1000.0) : 0.0f;
    return count;
}
