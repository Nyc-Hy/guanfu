@echo off
rem 停掉观复：按监听端口找到进程，确认是观复之后，连整棵进程树一起收掉。
rem
rem   deploy\stop.cmd          停默认端口 5177
rem   deploy\stop.cmd 5180     停指定端口
rem
rem 为什么需要它：dotnet run 会再起一个子进程跑真正的服务端，
rem 关掉那个窗口（或 Ctrl+C）时子进程有时不跟着退，端口一直被占着。
rem taskkill /T 会连子进程一起收，所以按端口收不会漏掉孙进程。
rem
rem 杀之前先看命令行：不是观复（命令行里没有 Guanfu.Web / guanfu-server）就不动，
rem 端口上要是别的程序，多半是端口给错了；看不清是谁（别的用户或管理员身份起的）也不动，
rem 换管理员身份的终端再跑一次。退出码：0 = 已停，1 = 没停成。
rem
rem 本文件是 UTF-8：先切控制台代码页，否则中文在 cmd 里是乱码。
chcp 65001 >nul 2>&1
setlocal enabledelayedexpansion

set "PORT=%~1"
if "%PORT%"=="" set "PORT=5177"

rem 端口得是 1 到 65535 的整数
echo !PORT!| findstr /r /c:"^[0-9][0-9]*$" >nul 2>&1 || goto :badport
if !PORT! LSS 1 goto :badport
if !PORT! GTR 65535 goto :badport

rem 把监听这个端口的进程挨个认一遍：有一个不是观复（或看不清）就一个都不动
set "PIDS="
set "FOREIGN="
set "UNKNOWN="
for /f "tokens=5" %%p in ('netstat -ano ^| findstr /C:"LISTENING" ^| findstr /C:":%PORT% "') do (
  call :identify %%p
)
if defined UNKNOWN goto :unknown
if defined FOREIGN goto :foreign
if not defined PIDS (
  echo 端口 !PORT! 上没有在监听的进程 —— 不用停。
  exit /b 0
)

rem 先试不强杀的办法，给它 3 秒；控制台程序多半不理会，那就到点强杀整棵进程树
for %%p in (%PIDS%) do (
  echo ==^> 停止进程 %%p（监听 !PORT!）
  taskkill /PID %%p /T >nul 2>&1
)
set /a WAITED=0
:waitloop
netstat -ano | findstr /C:"LISTENING" | findstr /C:":%PORT% " >nul 2>&1
if errorlevel 1 goto :stopped
if %WAITED% GEQ 3 goto :force
ping -n 2 127.0.0.1 >nul
set /a WAITED+=1
goto :waitloop

:force
for %%p in (%PIDS%) do (
  echo ==^> 进程 %%p 没退干净，强杀整棵进程树。
  taskkill /PID %%p /T /F >nul 2>&1
)
ping -n 2 127.0.0.1 >nul

rem 强杀不等于停了：复核一遍，还在监听就照实说没停成
netstat -ano | findstr /C:"LISTENING" | findstr /C:":%PORT% " >nul 2>&1
if errorlevel 1 goto :stopped
echo 没停成：端口 %PORT% 上还有进程在监听。到任务管理器的「详细信息」页签里按 PID 结束它：
echo     taskkill /PID ^<pid^> /T /F
exit /b 1

:stopped
echo 已停止。
exit /b 0

:badport
echo 端口要是一个数字，范围 1 到 65535，收到的是「%PORT%」。
exit /b 1

:unknown
echo 端口 !PORT! 上有进程在监听，但看不清它是谁。
echo 确认它是观复的话，换管理员身份的终端再跑一次这个脚本。
exit /b 1

:foreign
echo 要停的观复要是换了端口，把端口写在参数里：deploy\stop.cmd 5180。
exit /b 1

rem ---- 认一个进程：%1 是进程号 ----
rem 是观复就记进 PIDS；是别的程序记进 FOREIGN；命令行读不到记进 UNKNOWN。
:identify
rem 这一段先关掉延迟展开：命令行里要是有感叹号，开着会被吃掉
setlocal disabledelayedexpansion
set "CMDLINE="
for /f "usebackq delims=" %%c in (`powershell -NoProfile -NonInteractive -Command "(Get-CimInstance Win32_Process -Filter 'ProcessId=%1').CommandLine" 2^>nul`) do if not defined CMDLINE set "CMDLINE=%%c"
if not defined CMDLINE (
  endlocal
  set "UNKNOWN=1"
  echo 看不清进程 %1 的命令行。
  goto :eof
)
rem 输出命令行时再打开：不然命令行里的尖括号、竖线会被当成重定向
setlocal enabledelayedexpansion
echo !CMDLINE!| findstr /i /c:"Guanfu.Web" /c:"guanfu-server" >nul 2>&1
if errorlevel 1 (
  echo 监听 !PORT! 的不是观复，不动它：
  echo     进程 %1：!CMDLINE!
  endlocal
  endlocal
  set "FOREIGN=1"
  goto :eof
)
endlocal
endlocal
rem 同一个进程可能占两行（IPv4 与 IPv6 各一条），只记一次
set "DUP="
for %%q in (%PIDS%) do if %%q==%1 set "DUP=1"
if not defined DUP set "PIDS=%PIDS% %1"
goto :eof
