@echo off
setlocal
pushd "%~dp0" || exit /b 1
"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /noconfig /optimize+ /debug- /warn:4 /warnaserror+ /platform:x64 /highentropyva+ /subsystemversion:6.00 /codepage:65001 /target:winexe /win32icon:app.ico /resource:app.ico,ZomboidModUpdateChecker.app.ico /r:System.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /out:"Zomboid Mod Update Checker.exe" ZomboidModUpdateChecker.cs
set "EC=%errorlevel%"
popd
if not "%EC%"=="0" pause
exit /b %EC%