namespace Sparehost.Engine.Qemu;

/// <summary>
/// The two scripts that bring Sparehost Companion into Windows: the Mac app's, with one word less (the service's description
/// doesn't speak of a Mac). Both work on Arm and on x64: Windows' compiler is looked for in both its places.
/// </summary>
static class WindowsScripts
{
    /// <summary>companion\setup.cmd: builds the helper and makes it a service. Runs as administrator.</summary>
    public const string Setup = """"
@echo off
rem Puts Sparehost Companion into this Windows. Runs as administrator; %1 is the letter of Sparehost's disk ("E:").
rem Each step leaves its note on that disk, built from two pieces, so the whole word is there only once the step really ran.
set N=SPAREHOST-COMPANION-
set D=%~1
set H=%ProgramFiles%\Sparehost
set L=%D%\companion\log.txt
echo %N%RUNNING > "%D%\companion\running.txt"
if exist "%D%\drivers\vioserial\vioser.inf" pnputil /add-driver "%D%\drivers\vioserial\vioser.inf" /install > "%L%" 2>&1
set STEP=building Sparehost Companion
set C=
for %%f in (FrameworkArm64 Framework64) do if not defined C if exist "%WINDIR%\Microsoft.NET\%%f\v4.0.30319\csc.exe" set C=%WINDIR%\Microsoft.NET\%%f\v4.0.30319\csc.exe
if not defined C goto failed
if not exist "%H%" mkdir "%H%"
sc stop SparehostCompanion >nul 2>&1
"%C%" /nologo /codepage:65001 /target:exe /out:"%H%\new.exe" /r:System.ServiceProcess.dll /r:System.Web.Extensions.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll "%D%\companion\SparehostCompanion.cs" >> "%L%" 2>&1
if not exist "%H%\new.exe" goto failed
set STEP=starting Sparehost Companion
rem A running copy can't be replaced, only renamed.
if exist "%H%\old.exe" del /f "%H%\old.exe" >> "%L%" 2>&1
if exist "%H%\SparehostCompanion.exe" ren "%H%\SparehostCompanion.exe" old.exe >> "%L%" 2>&1
ren "%H%\new.exe" SparehostCompanion.exe >> "%L%" 2>&1
sc query SparehostCompanion >nul 2>&1 || sc create SparehostCompanion binPath= "\"%H%\SparehostCompanion.exe\"" start= auto DisplayName= "Sparehost Companion" >> "%L%" 2>&1
sc description SparehostCompanion "Lets Sparehost change this virtual machine's password and display settings, and share the clipboard." >nul
sc failure SparehostCompanion reset= 60 actions= restart/1000/restart/1000/restart/5000 >> "%L%" 2>&1
for /l %%i in (1,1,10) do (
  sc start SparehostCompanion >> "%L%" 2>&1
  sc query SparehostCompanion | find "RUNNING" >nul && goto done
  ping -n 2 127.0.0.1 >nul
)
goto failed
:done
echo %N%ADDED > "%D%\companion\added.txt"
exit /b 0
:failed
echo %N%FAILED:%STEP% > "%D%\companion\failed.txt"
exit /b 1
"""";

    /// <summary>companion\add.cmd: typed into the Run box when a Windows has no helper yet; asks for permission, then runs setup.cmd.</summary>
    public const string Add = """"
@echo off
rem Typed into Windows' Run box by Sparehost: asks Windows for permission (its Yes or No question), then runs setup.cmd.
set N=SPAREHOST-COMPANION-
echo %N%ASKING > "%~1\companion\asking.txt"
powershell -NoProfile -WindowStyle Hidden -Command "Start-Process cmd.exe -Verb RunAs -WindowStyle Hidden -ArgumentList '/c %~1\companion\setup.cmd %~1'"
if errorlevel 1 echo %N%REFUSED > "%~1\companion\refused.txt"
"""";
}
