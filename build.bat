:: build.bat - compile Kitsutsuki.exe with the C# compiler that ships with Windows
:: (.NET Framework 4.x, no SDK required).
@echo off
set FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
if not exist "%FW%\csc.exe" (
  echo .NET Framework 4.x compiler not found: %FW%\csc.exe
  exit /b 1
)
"%FW%\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 ^
  /win32manifest:"%~dp0src\app.manifest" /win32icon:"%~dp0src\app.ico" ^
  /lib:"%FW%\WPF" /r:PresentationFramework.dll /r:PresentationCore.dll /r:WindowsBase.dll /r:System.Xaml.dll ^
  /out:"%~dp0Kitsutsuki.exe" "%~dp0src\Kitsutsuki.cs"
if errorlevel 1 exit /b 1
echo built Kitsutsuki.exe
