This package contains third-party software components governed by the license(s) indicated below:

---------

Component Name: meshoptimizer

License Type: MIT

Copyright (c) 2016-2026 Arseny Kapoulkine

https://github.com/zeux/meshoptimizer

Use: virtual geometry builds simplify cluster groups with `meshopt_simplifyWithAttributes`
(`VirtualGeometry/Runtime/ClusterSimplifier.cs`).

Files: `VirtualGeometry/Plugins/Windows/x86_64/meshoptimizer_looga.dll` (Windows x64 editor and player). License
text: `VirtualGeometry/Plugins/meshoptimizer-LICENSE.md`.

Source: tag v1.3 (commit 9e1f07b), MODIFIED by LoogaSoft. The patch
(`VirtualGeometry/Plugins/meshoptimizer-looga.patch`, `src/meshoptimizer.h` and `src/simplifier.cpp`) adds the
option `meshopt_SimplifyLoogaStrictTopology` (1 << 28): the simplifier rejects collapses that break the link condition
or that join two locked vertices with a new edge. Without the option, the library behaves as v1.3. The DLL has its own
name, so it does not clash with a stock meshoptimizer plugin of another package. Build (Visual Studio 2026 x64
developer prompt, `vcvars64.bat`, in the patched source folder):

```
cl /nologo /O2 /LD /MT /EHsc /DNDEBUG "/DMESHOPTIMIZER_API=__declspec(dllexport)" src\*.cpp /Fe:meshoptimizer_looga.dll
```

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.

---------

Component Name: Unity Core Render Pipeline Library (surface cache and unified ray tracing)

License Type: Unity Companion License

com.unity.render-pipelines.core copyright (c) 2020 Unity Technologies ApS

Licensed under the Unity Companion License for Unity-dependent projects (see
https://unity3d.com/legal/licenses/unity_companion_license). Unless expressly provided otherwise, the software under this
license is made available strictly on an "AS IS" BASIS WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED. Please review
the license for details on these and other terms and conditions.

Use: the realtime global illumination. Files in `GlobalIllumination/ShaderLibrary` and `GlobalIllumination/Runtime/Resources`
that name the package in their first lines are adapted from version 17.7. MODIFIED by LoogaSoft.

---------

Component Name: NVIDIA NVAPI (Reflex Low Latency)

License Type: MIT

Copyright (c) 2019-2026 NVIDIA CORPORATION & AFFILIATES. All rights reserved.

https://github.com/NVIDIA/nvapi

Use: `Latency/Plugins/Source~/looga_latency.cpp` has adapted parts of `nvapi.h` and `nvapi_interface.h`: the declarations that the
plugin needs to call the graphics driver. The package has no file of the maker.

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.

---------

Component Name: AMD Anti-Lag 2 SDK

License Type: MIT

Copyright (c) 2024 Advanced Micro Devices, Inc. All rights reserved.

https://github.com/GPUOpen-LibrariesAndSDKs/AntiLag2-SDK

Use: `Latency/Plugins/Source~/looga_latency.cpp` has adapted parts of `ffx_antilag2_dx12.h`: the declarations that the
plugin needs to call the graphics driver. The package has no file of the maker.

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
