@echo off
setlocal
where py >nul 2>nul
if errorlevel 1 goto try_python
py -3 "%~dp0setk" %*
exit /b %errorlevel%
:try_python
python "%~dp0setk" %*
exit /b %errorlevel%

