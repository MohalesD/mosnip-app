@echo off
rem Builds MoSnip.exe with the C# compiler that ships with Windows (.NET Framework 4.8). Nothing to install.
cd /d "%~dp0"
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /optimize+ ^
  /r:System.Windows.Forms.dll /r:System.Drawing.dll /win32icon:MoSnip.ico /out:MoSnip.exe MoSnip.cs
