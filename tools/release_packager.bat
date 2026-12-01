@echo off
setlocal EnableExtensions DisableDelayedExpansion
chcp 65001 >nul
set "PYTHONUTF8=1"
set "PYTHONIOENCODING=utf-8"

set "ROOT=%~dp0.."
pushd "%ROOT%" || (
    echo [ERROR] Failed to enter repository root: "%ROOT%"
    pause
    exit /b 2
)

setlocal EnableExtensions EnableDelayedExpansion
set "PY_VER_CHECK=import sys; raise SystemExit(0 if sys.version_info >= (3, 10) else 1)"
set "RC=2"

if not defined PYTHON_BIN goto :try_python
set "CAND_PY=!PYTHON_BIN:"=!"
if "!CAND_PY!"=="" goto :try_python
set "CAND_EXT=!CAND_PY:~-4!"
if /i "!CAND_EXT!"==".bat" goto :try_python_bin_batch
if /i "!CAND_EXT!"==".cmd" goto :try_python_bin_batch
"!CAND_PY!" -c "!PY_VER_CHECK!" >nul 2>nul
if !errorlevel! neq 0 goto :try_python
"!CAND_PY!" "tools\release_tui.py" %*
set "RC=!errorlevel!"
goto :done

:try_python_bin_batch
call "!CAND_PY!" -c "!PY_VER_CHECK!" >nul 2>nul
if !errorlevel! neq 0 goto :try_python
call "!CAND_PY!" "tools\release_tui.py" %*
set "RC=!errorlevel!"
goto :done

:try_python
python -c "!PY_VER_CHECK!" >nul 2>nul
if !errorlevel! neq 0 goto :try_py
python "tools\release_tui.py" %*
set "RC=!errorlevel!"
goto :done

:try_py
py -3 -c "!PY_VER_CHECK!" >nul 2>nul
if !errorlevel! neq 0 goto :try_python3
py -3 "tools\release_tui.py" %*
set "RC=!errorlevel!"
goto :done

:try_python3
python3 -c "!PY_VER_CHECK!" >nul 2>nul
if !errorlevel! neq 0 goto :no_python
python3 "tools\release_tui.py" %*
set "RC=!errorlevel!"
goto :done

:no_python
echo [ERROR] Python 3.10+ not found on PATH (Microsoft Store stubs are ignored).
echo         Install Python 3.10+ or set PYTHON_BIN to a valid python.exe.
set "RC=2"

:done
popd
if not "!RC!"=="0" pause
exit /b !RC!
