@echo off
rem Usage: test\run.bat "<source output>" "<target output>" "<recording device that hears target>"
rem e.g.   test\run.bat "Steam Streaming Speakers" "CABLE Input" "CABLE Output"   (needs VB-Audio Virtual Cable)
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo "/out:%~dp0SelfTest.exe" /main:AndyAudio.SelfTest "%~dp0..\AndyAudio.cs" "%~dp0SelfTest.cs" || exit /b 1
"%~dp0SelfTest.exe" %*
