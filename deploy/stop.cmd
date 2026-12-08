@echo off
chcp 65001 >nul 2>&1
rem 本文件是 UTF-8，上面先把控制台代码页切到 65001：cmd 是按「当时」的代码页一行一行读批处理的，
rem 不先切的话，中文 Windows 会把前面的中文按 GBK 解析 —— 轻则乱码，重则注释碎片被当成命令。
rem 所以中文一律写在这几行之后；注释（rem）里也别写大于号、小于号、竖线、与号 —— cmd 执行前就处理重定向与连接符，rem 挡不住。
rem 停掉观复：按监听端口找到进程，确认是观复之后，连整棵进程树一起收掉。
rem
rem   deploy\stop.cmd          停默认端口 5177
rem   deploy\stop.cmd 5180     停指定端口
rem
rem 为什么需要它：dotnet run 会再起一个子进程跑真正的服务端，
rem 关掉那个窗口（或 Ctrl+C）时子进程有时不跟着退，端口一直被占着。
rem taskkill /T 会连子进程一起收，所以按端口收不会漏掉孙进程。
rem Windows 上不做「先试不强杀」：taskkill 不带 /F 只是给窗口发关闭消息，控制台程序不理会。
rem
rem 杀之前先看命令行：只停认得出是观复的（Guanfu.Web / guanfu-server）；
rem 别的程序（反代、别的服务）与看不清是谁的（别的用户或管理员身份起的）都不动。
rem 同一个端口上既有观复又有别的程序时只停观复 —— 有个不相干的进程就不让停观复，
rem 等于脚本没了「腾出端口」这个用途。
rem 退出码：0 = 观复已经不在这个端口上监听了（端口上还留着别的程序时会在结尾说明）；
rem         1 = 没停成：端口上没有观复只有别的程序（多半是端口给错了）；看不清是谁的进程还在；强杀之后观复还在。
rem
setlocal enabledelayedexpansion

set "PORT=%~1"
if "%PORT%"=="" set "PORT=5177"

rem 端口得是 1 到 65535 的整数
echo !PORT!| findstr /r /c:"^[0-9][0-9]*$" >nul 2>&1 || goto :badport
if !PORT! LSS 1 goto :badport
if !PORT! GTR 65535 goto :badport

rem 把监听这个端口的进程挨个认一遍：观复记进 PIDS，别的程序记进 FOREIGN，看不清的记进 UNKNOWN。
set "PIDS="
set "FOREIGN="
set "UNKNOWN="
for /f "tokens=5" %%p in ('netstat -ano ^| findstr /C:"LISTENING" ^| findstr /C:":%PORT% "') do (
  call :identify %%p
)
rem 端口上没有观复：一个都不动，照实说
if not defined PIDS (
  if defined UNKNOWN goto :unknown
  if defined FOREIGN goto :foreign
  echo 端口 !PORT! 上没有在监听的进程 —— 不用停。
  exit /b 0
)

rem 直接强杀整棵进程树。Windows 上没有可靠的「先礼后兵」：taskkill 不带 /F 只是给窗口发
rem 关闭消息，控制台程序（观复就是）不理会 —— 那一次尝试必然失败，错误还丢进了空设备里，白等 3 秒。
rem SQLite 靠 WAL / 日志扛得住强杀，不会因为没走优雅退出就丢库。
for %%p in (%PIDS%) do (
  echo ==^> 停止进程 %%p（监听 !PORT!）：强杀整棵进程树。
  taskkill /PID %%p /T /F >nul 2>&1
)

rem taskkill 返回不等于进程已经没了：给它几秒真的退出，再复核。
set /a WAITED=0
:waitloop
call :still_listening
if not defined STILL goto :recheck
if %WAITED% GEQ 5 goto :recheck
ping -n 2 127.0.0.1 >nul
set /a WAITED+=1
goto :waitloop

:recheck
rem 进程号没了不等于停了：dotnet run 起的子进程可能换了个进程号接着监听，
rem 所以重新认一遍（强杀也不等于停了）。
set "PIDS="
set "FOREIGN="
set "UNKNOWN="
for /f "tokens=5" %%p in ('netstat -ano ^| findstr /C:"LISTENING" ^| findstr /C:":%PORT% "') do (
  call :identify %%p
)
if defined PIDS (
  echo 没停成：端口 !PORT! 上观复还在监听。到任务管理器的「详细信息」页签里按 PID 结束它：
  echo     taskkill /PID ^<pid^> /T /F
  exit /b 1
)
if defined UNKNOWN (
  echo 观复已停，但端口 !PORT! 上还有看不清是谁的进程在监听 —— 没法确认它不是观复。
  echo 确认的话，换管理员身份的终端再跑一次这个脚本。
  exit /b 1
)
if defined FOREIGN (
  echo 观复已停。端口 !PORT! 上还留着别的程序（没动它们）。
)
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

rem ---- 目标进程号里还有没有在监听的：结果放在 STILL 里 ----
rem 只比进程号、不问命令行 —— 等待期间每轮都问命令行太贵。
:still_listening
set "STILL="
for /f "tokens=5" %%p in ('netstat -ano ^| findstr /C:"LISTENING" ^| findstr /C:":%PORT% "') do (
  for %%q in (!PIDS!) do if "%%p"=="%%q" set "STILL=1"
)
goto :eof

