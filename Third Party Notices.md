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
