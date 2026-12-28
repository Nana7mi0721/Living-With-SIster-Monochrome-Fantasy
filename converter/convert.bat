@echo off
setlocal EnableExtensions DisableDelayedExpansion
chcp 65001 >nul
set "PYTHONUTF8=1"
set "PYTHONIOENCODING=utf-8"

REM ============================================================
REM 本地零售资源一键转换（Windows 玩家入口）
REM
REM 前置条件：
REM   1. 已安装 Python 3.10+，且命令行可以运行 python（或设置 PYTHON_BIN）
REM   2. 已把零售版 Data 目录解包到仓库的 work\all（或用 --root 指向它）
REM
REM 用法示例：
REM   converter\convert.bat
REM   converter\convert.bat --root "D:\Games\LivingWithSister\Data"
REM   converter\convert.bat --root "D:\Games\LivingWithSister\Data" --out game_data --reports reports
REM
REM 不带参数时使用默认值：--root work/all --out game_data --reports reports
REM ============================================================

set "ROOT=%~dp0.."
pushd "%ROOT%" || (
    echo [convert.bat] 无法进入仓库根目录："%ROOT%"
    exit /b 2
)

set "PY_VER_CHECK=import sys; raise SystemExit(0 if sys.version_info >= (3, 10) else 1)"
set "RC=2"

if not defined PYTHON_BIN goto :try_python
setlocal EnableDelayedExpansion
set "CAND_PY=!PYTHON_BIN:"=!"
if "!CAND_PY!"=="" (
    endlocal
    goto :try_python
)
for %%M in ("&" "|" "^" "(" ")" "%%") do (
    if not "!CAND_PY:%%~M=!"=="!CAND_PY!" (
        endlocal
        echo [convert.bat] 拒绝包含非法字符的 PYTHON_BIN
        exit /b 2
    )
)
endlocal
set "CAND_PY=%PYTHON_BIN:"=%"
set "CAND_EXT=%CAND_PY:~-4%"
if /i "%CAND_EXT%"==".bat" goto :try_python_bin_batch
if /i "%CAND_EXT%"==".cmd" goto :try_python_bin_batch
"%CAND_PY%" -c "%PY_VER_CHECK%" >nul 2>nul
if %ERRORLEVEL% neq 0 goto :try_python
setlocal EnableDelayedExpansion
echo [convert.bat] 工作目录：!CD!
endlocal
"%CAND_PY%" -m converter all %*
set "RC=%ERRORLEVEL%"
goto :done

:try_python_bin_batch
call "%CAND_PY%" -c "%PY_VER_CHECK%" >nul 2>nul
if %ERRORLEVEL% neq 0 goto :try_python
setlocal EnableDelayedExpansion
echo [convert.bat] 工作目录：!CD!
endlocal
"%CAND_PY%" -m converter all %*
set "RC=%ERRORLEVEL%"
goto :done

:try_python
python -c "%PY_VER_CHECK%" >nul 2>nul
if %ERRORLEVEL% neq 0 goto :try_py
setlocal EnableDelayedExpansion
echo [convert.bat] 工作目录：!CD!
endlocal
python -m converter all %*
set "RC=%ERRORLEVEL%"
goto :done

:try_py
py -3 -c "%PY_VER_CHECK%" >nul 2>nul
if %ERRORLEVEL% neq 0 goto :try_python3
setlocal EnableDelayedExpansion
echo [convert.bat] 工作目录：!CD!
endlocal
py -3 -m converter all %*
set "RC=%ERRORLEVEL%"
goto :done

:try_python3
python3 -c "%PY_VER_CHECK%" >nul 2>nul
if %ERRORLEVEL% neq 0 goto :no_python
setlocal EnableDelayedExpansion
echo [convert.bat] 工作目录：!CD!
endlocal
python3 -m converter all %*
set "RC=%ERRORLEVEL%"
goto :done

:no_python
echo [convert.bat] 找不到 Python 3.10+（已忽略 Microsoft Store 占位空壳），请先安装 Python 3.10+ 或设置 PYTHON_BIN。
set "RC=2"
goto :end

:done
if not "%RC%"=="0" echo [convert.bat] 转换失败，exit code=%RC%
if "%RC%"=="0" echo [convert.bat] 转换完成。

:end
popd
exit /b %RC%
