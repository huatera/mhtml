@echo off
setlocal

set VS=C:\Program Files\Microsoft Visual Studio\2022\Community
set VCVARS=%VS%\VC\Auxiliary\Build\vcvarsall.bat

if not exist "%VCVARS%" (
  echo vcvarsall.bat not found: %VCVARS%
  exit /b 1
)

call "%VCVARS%" x64
if errorlevel 1 exit /b 1

pushd "%~dp0"

cl /nologo /LD /EHsc /std:c++17 /W3 /O2 /MT /DUNICODE /D_UNICODE /DNDEBUG ^
   PreviewShim.cpp ThumbnailProvider.cpp ^
   /link /DEF:MhtmlPreviewShim.def /OUT:MhtmlPreviewShim.dll ^
   user32.lib ole32.lib shell32.lib shlwapi.lib advapi32.lib gdi32.lib gdiplus.lib

set RC=%ERRORLEVEL%
popd
exit /b %RC%
