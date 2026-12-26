@echo off
rem Builds ClaudeUsageBar.exe with the C# compiler that ships with Windows.
rem Quit the running bar first (right-click it, Quit), or the exe is locked.
cd /d "%~dp0"
set FX=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
"%FX%\csc.exe" /nologo /codepage:65001 /target:winexe /optimize+ /out:ClaudeUsageBar.exe /lib:"%FX%\WPF" /r:PresentationCore.dll /r:PresentationFramework.dll /r:WindowsBase.dll /r:System.Xaml.dll /r:System.Web.Extensions.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll ClaudeUsageBar.cs
