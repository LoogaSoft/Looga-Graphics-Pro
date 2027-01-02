@echo off
rem Usage: build.bat [output folder]. Needs Visual Studio 2026 with the C++ tools.
call "C:\Program Files\Microsoft Visual Studio\18\Community\VC\Auxiliary\Build\vcvars64.bat" >nul
cl /nologo /LD /O2 /W3 /MT "%~dp0looga_residency.cpp" /Fo"%~1\\" /Fe:"%~1\looga_residency.dll"
