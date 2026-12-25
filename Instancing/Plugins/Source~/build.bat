@echo off
rem Usage: build.bat [output folder] [PluginAPI folder of a Unity 6 editor]. Needs Visual Studio 2026 with the C++ tools.
call "C:\Program Files\Microsoft Visual Studio\18\Community\VC\Auxiliary\Build\vcvars64.bat" >nul
cl /nologo /LD /O2 /W3 /EHsc /MT /I"%~2" "%~dp0looga_gpu_overlap.cpp" "%~dp0looga_gpu_timeline.cpp" /Fo"%~1\\" /Fe:"%~1\looga_gpu_overlap.dll" /link dxguid.lib
