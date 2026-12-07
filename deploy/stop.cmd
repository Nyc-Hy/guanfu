@echo off
rem 停掉观复：按监听端口找到进程，整棵进程树一起收掉。
rem
rem   deploy\stop.cmd          停默认端口 5177
rem   deploy\stop.cmd 5180     停指定端口
rem
rem 为什么需要它：dotnet run 会再起一个子进程跑真正的服务端，
rem 关掉那个窗口（或 Ctrl+C）时子进程有时不跟着退，端口一直被占着。
rem taskkill /T 会连子进程一起收，所以按端口收不会漏掉孙进程。

setlocal
set "PORT=5177"
if not "%~1"=="" set "PORT=%~1"

set "FOUND="
for /f "tokens=5" %%p in ('netstat -ano ^| findstr /C:"LISTENING" ^| findstr /C:":%PORT% "') do (
  set "FOUND=1"
  echo ==^> 停止进程 %%p（监听 %PORT%）
  taskkill /PID %%p /T /F >nul 2>&1
)

if not defined FOUND (
  echo 端口 %PORT% 上没有在监听的进程 —— 不用停。
) else (
  echo 已停止。
)
endlocal
