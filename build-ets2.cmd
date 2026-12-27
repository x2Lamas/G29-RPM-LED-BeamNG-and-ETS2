@call "%ProgramFiles(x86)%\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvars64.bat" >nul
@cl /nologo /W4 /O2 /MT /LD "%~dp0ets2-plugin.cpp" /Fo"%TEMP%\ets2-plugin.obj" /Fe"%~dp0ets2-rpm-lights.dll" /link /NOIMPLIB /NOEXP
