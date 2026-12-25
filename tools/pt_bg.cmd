@echo off
rem Runs one protocoltest side in background (the host in verify_all) and saves its exit code.
rem Args, no quotes or spaces: 1 exe, 2 mode, 3 port, 4 log, 5 rc file.
rem A separate file, not a nested cmd /c with echo: there errorlevel expands at parse time,
rem before the client starts. The redirect goes first, or "0" is taken as a handle number.
%1 %2 %3 >%4 2>&1
>%5 echo %errorlevel%
