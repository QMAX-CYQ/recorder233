@echo off
setlocal
set "RECORDER_CSC=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%RECORDER_CSC%" set "RECORDER_CSC=%SystemRoot%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
"%RECORDER_CSC%" /nologo /codepage:65001 /optimize+ /target:winexe /out:"%~dp0RecorderViewer.exe" /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll "%~dp0RecorderWindow.cs" "%~dp0LogData.cs" "%~dp0LogInput.cs" "%~dp0WavePlot.cs" "%~dp0SnapshotView.cs" "%~dp0FirmwareAnalysis.cs"
exit /b %errorlevel%
