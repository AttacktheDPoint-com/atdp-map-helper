@echo off
rem Builds AtdpMapHelper.exe with the C# compiler that is part of Windows.
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" -nologo -optimize+ -r:System.Drawing.dll -out:"%~dp0AtdpMapHelper.exe" "%~dp0AtdpMapHelper.cs"
if errorlevel 1 pause
