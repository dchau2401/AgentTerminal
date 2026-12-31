@echo off
rem Build AgentTerminal from source with the stock .NET Framework
rem compiler. No SDK or Visual Studio required.
set CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe
"%CSC%" /nologo /target:winexe /out:AgentTerminal.exe ^
  /reference:System.Windows.Forms.dll ^
  /reference:System.Drawing.dll ^
  /reference:System.Web.Extensions.dll ^
  /reference:System.ServiceProcess.dll ^
  Dashboard.cs
if %ERRORLEVEL%==0 echo Built AgentTerminal.exe
