@echo off
rem Builds AndyAudio.exe with the C# compiler that comes with Windows. Nothing to install.
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /optimize /target:winexe "/out:%~dp0AndyAudio.exe" "%~dp0AndyAudio.cs" || exit /b 1
echo Built AndyAudio.exe
