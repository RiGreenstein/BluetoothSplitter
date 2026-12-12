@echo off
rem Usage: test\run.bat "<source output>" "<target output>"   e.g. test\run.bat "Steam Streaming" "CABLE Input"
rem Plays a test tone on both, so use outputs nobody is listening to.
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /r:System.Management.dll "/out:%~dp0SelfTest.exe" /main:AndyAudio.SelfTest "%~dp0..\AndyAudio.cs" "%~dp0SelfTest.cs" || exit /b 1
"%~dp0SelfTest.exe" %*
