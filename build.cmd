@echo off
rem Builds TinyTrim.exe with the C# compiler that ships with Windows. Nothing to install.
setlocal
cd /d "%~dp0"
set "FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319"
if not exist "%FW%\csc.exe" set "FW=%WINDIR%\Microsoft.NET\Framework\v4.0.30319"
"%FW%\csc.exe" /nologo /target:winexe /optimize+ /warn:4 /out:TinyTrim.exe /win32icon:src\icon.ico /resource:src\ui.xaml,ui.xaml ^
  /r:"%FW%\WPF\PresentationFramework.dll" /r:"%FW%\WPF\PresentationCore.dll" /r:"%FW%\WPF\WindowsBase.dll" /r:"%FW%\System.Xaml.dll" ^
  src\App.cs src\Timeline.cs src\Player.cs src\Engine.cs src\RightClickMenu.cs
if errorlevel 1 (echo Build failed. & exit /b 1)
echo Built TinyTrim.exe
