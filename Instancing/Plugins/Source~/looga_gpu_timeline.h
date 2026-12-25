// The GPU timeline (looga_gpu_timeline.cpp). The plugin entry points in looga_gpu_overlap.cpp call these functions.
#pragma once
#include "IUnityInterface.h"
#include "IUnityGraphics.h"

void TimelineLoad(IUnityInterfaces* interfaces, IUnityGraphics* graphics);
void TimelineDevice(UnityGfxDeviceEventType type, UnityGfxRenderer renderer);
