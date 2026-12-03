@echo off
chcp 936 >nul
cd /d "%~dp0"
title 编译中继服务端

set "CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" goto nocsc

echo 正在用 %CSC% 编译...
echo.
"%CSC%" /nologo /optimize+ /out:RelayServer.exe RelayServer.cs
if errorlevel 1 goto failed

echo.
echo [成功] 已生成 RelayServer.exe
echo         把这个 exe 和「启动中继服务.bat」一起上传到服务器
echo.
pause
exit /b 0

:nocsc
echo [错误] 找不到 csc.exe，这台机器可能不是 Windows 或 .NET Framework 不完整
pause
exit /b 1

:failed
echo.
echo [失败] 编译出错，请看上面的报错信息
pause
exit /b 1