@echo off
chcp 936 >nul
cd /d "%~dp0"
title Kitchenchaotic 中继服务端

set "CONTROL_PORT=7800"
set "MAX_ROOMS=8"

if not exist "%~dp0RelayServer.exe" goto noexe

echo ============================================================
echo  Kitchenchaotic 中继服务端
echo  控制端口 TCP %CONTROL_PORT%   最多 %MAX_ROOMS% 个房间
echo  按 Ctrl+C 或直接关窗口可以停止
echo ============================================================
echo.

:loop
echo.
echo ------------------------------------------------------------
echo  启动时间 %date% %time%
echo ------------------------------------------------------------
RelayServer.exe %CONTROL_PORT% %MAX_ROOMS%
echo.
echo [警告] 中继服务已退出（退出码 %errorlevel%）
echo        5 秒后自动重启，按 Ctrl+C 可以彻底关掉
timeout /t 5 /nobreak >nul
goto loop

:noexe
echo [错误] 找不到 RelayServer.exe
echo        请先把 1-编译中继服务端.bat 编译出来的 exe 放到这个目录
pause
exit /b 1