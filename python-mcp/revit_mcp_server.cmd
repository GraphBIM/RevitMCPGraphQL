@echo off
REM Windows launcher for the Revit MCP server (stdio).
REM IMPORTANT: stdout is the MCP protocol channel - everything else must go to stderr.
setlocal
set "SCRIPT_DIR=%~dp0"

if not defined PYTHON (
  where py <NUL >NUL 2>&1 && (set "PYTHON=py") || (set "PYTHON=python")
)

"%PYTHON%" -c "import mcp, httpx" <NUL 1>NUL 2>NUL
if errorlevel 1 (
  echo [revit-mcp] Installing dependencies... 1>&2
  "%PYTHON%" -m pip install --quiet --disable-pip-version-check -r "%SCRIPT_DIR%requirements.txt" <NUL 1>&2
  if errorlevel 1 (
    echo [revit-mcp] Failed to install dependencies. 1>&2
    exit /b 1
  )
)

"%PYTHON%" "%SCRIPT_DIR%revit_mcp_server.py" %*
exit /b %ERRORLEVEL%
