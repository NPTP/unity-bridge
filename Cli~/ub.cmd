@echo off
rem Windows shim for the Unity Bridge client. Put this folder on PATH, or call it by full path.
setlocal
set "UB_DIR=%~dp0"
where py >nul 2>nul
if %errorlevel%==0 (
  py -3 "%UB_DIR%ub.py" %*
) else (
  python "%UB_DIR%ub.py" %*
)
endlocal
