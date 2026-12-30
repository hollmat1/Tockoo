@echo off
echo Hello from %COMPUTERNAME%, running as %USERNAME%
rem Wait a few seconds, so there is time to watch the job run
ping -n 6 127.0.0.1 >nul
echo Done
