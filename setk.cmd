@echo off
setlocal
where py >nul 2>nul
if %errorlevel%==0 (py -3 "%~dp0setk" %*) else (python "%~dp0setk" %*)
exit /b %errorlevel%
