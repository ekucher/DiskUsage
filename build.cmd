@echo off
rem Builds DiskUsage.exe with the C# compiler shipped in .NET Framework 4.x (present on every Windows 10/11)
cd /d "%~dp0"
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /codepage:65001 /optimize+ /out:DiskUsage.exe /win32icon:DiskUsage.ico /resource:DiskUsage.ico,DiskUsage.ico /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll /r:System.Management.dll DiskUsage.cs Features\*.cs
if errorlevel 1 (
  echo BUILD FAILED
  exit /b 1
)
echo OK: %~dp0DiskUsage.exe
