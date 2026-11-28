@echo off
setlocal
pushd "%~dp0"
if errorlevel 1 goto failed
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
  echo ERROR: Windows .NET Framework C# compiler was not found.
  echo Do not download a compiler from an unknown source.
  goto failed
)
echo [1/3] Building the native host for this Windows computer...
"%CSC%" /nologo /codepage:65001 /target:exe /platform:anycpu /optimize+ /win32manifest:tools\app.manifest /r:System.Web.Extensions.dll /out:native\EdgeImeMemory.Host.exe native\*.cs
if errorlevel 1 goto failed
echo [2/3] Building the installer for this Windows computer...
"%CSC%" /nologo /codepage:65001 /target:winexe /platform:anycpu /optimize+ /win32manifest:tools\app.manifest /r:System.Web.Extensions.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /out:Install.exe tools\Installer.cs
if errorlevel 1 goto failed
copy /y Install.exe Uninstall.exe >nul
if errorlevel 1 goto failed
echo [3/3] Checking native logic...
native\EdgeImeMemory.Host.exe --self-test > "%TEMP%\EdgeImeMemory-selftest.txt" 2>&1
if errorlevel 1 (
  type "%TEMP%\EdgeImeMemory-selftest.txt"
  goto failed
)
echo Opening the repaired installer. Click the blue install button.
start "" /wait "%CD%\Install.exe"
popd
exit /b 0
:failed
echo.
echo Repair did not finish. Please send a screenshot of this window.
pause
popd
exit /b 1
