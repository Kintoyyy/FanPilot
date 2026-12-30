@echo off
rem Uses the C# compiler that ships with Windows (.NET Framework 4.x) - nothing to install.
rem x86 because TVicPort.dll (installed by TPFanControl) is 32-bit. Output goes to bin\.
rem Then run "bin\FanPilot.exe --install" as admin (or click "Install service" in the dashboard).
cd /d "%~dp0"
if not exist bin mkdir bin
set CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
"%CSC%" -nologo -platform:x86 -out:bin\selftest.exe -main:SelfTest FanPilot.cs selftest.cs || exit /b 1
if not exist FanPilot.ico bin\selftest.exe icon FanPilot.ico || exit /b 1
"%CSC%" -nologo -platform:x86 -target:winexe -optimize -win32icon:FanPilot.ico -out:bin\FanPilot.exe FanPilot.cs || exit /b 1
echo Built bin\FanPilot.exe
