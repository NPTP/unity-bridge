@echo off
rem Serve the Unity Bridge over MCP on stdio. Point an MCP client at this file.
setlocal
where py >nul 2>nul
if %errorlevel%==0 (
  py -3 "%~dp0ub.py" mcp %*
) else (
  python "%~dp0ub.py" mcp %*
)
endlocal
