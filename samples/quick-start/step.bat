@echo off
rem Stands in for a real program:  step.bat <name> <seconds> <ok|fail|flaky>
echo %~1: started, attempt %SCHEDULER_ATTEMPT%
rem There is no sleep command that works in a service, so ping waits about one second per extra reply
set /a pings=%~2+1
ping -n %pings% 127.0.0.1 >nul
if "%~3"=="fail" goto failed
if "%~3"=="flaky" if "%SCHEDULER_ATTEMPT%"=="1" goto failed
echo %~1: done
exit /b 0
:failed
echo %~1: failed 1>&2
exit /b 1
