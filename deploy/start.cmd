@echo off
chcp 65001 >nul 2>&1
rem 本文件是 UTF-8，上面先把控制台代码页切到 65001：cmd 是按「当时」的代码页一行一行读批处理的，
rem 不先切的话，中文 Windows 会把前面的中文按 GBK 解析 —— 轻则乱码，重则注释碎片被当成命令。
rem 所以中文一律写在这几行之后；注释（rem）里也别写大于号、小于号、竖线、与号 —— cmd 执行前就处理重定向与连接符，rem 挡不住。
rem 启动观复（发布包里带的那一份）。
rem
rem   deploy\start.cmd
rem   deploy\start.cmd --no-open
rem   deploy\start.cmd --urls http://127.0.0.1:5180
rem
rem 包形态由脚本自己判断，两种包都能直接起：
rem   自包含（体积大，不需要装 .NET）  →  跑 bin\guanfu-server\guanfu-server.exe
rem   lite（体积小，需要 .NET 8 运行时）→  跑 dotnet bin\guanfu-server\Guanfu.Web.dll
rem
rem 参数原样透传给服务端（--urls / --no-open 等都认）。
rem Ctrl+C 就停 —— 脚本不后台化。人工凭证由服务端的启动横幅打印，脚本不碰它。
rem
setlocal

set "SCRIPT_DIR=%~dp0"
for %%I in ("%SCRIPT_DIR%..") do set "PKG_ROOT=%%~fI"
set "SERVER_DIR=%PKG_ROOT%\bin\guanfu-server"

if not exist "%SERVER_DIR%\Guanfu.Web.dll" goto :nopackage

rem 判断包形态：自包含包带 System.Private.CoreLib.dll，runtimeconfig 里写的是 includedFrameworks；
rem lite 包两样都没有，runtimeconfig 里只有一个 framework 依赖。
set "SELF_CONTAINED="
if exist "%SERVER_DIR%\System.Private.CoreLib.dll" set "SELF_CONTAINED=1"
if not defined SELF_CONTAINED findstr /c:"includedFrameworks" "%SERVER_DIR%\Guanfu.Web.runtimeconfig.json" >nul 2>&1 && set "SELF_CONTAINED=1"

if defined SELF_CONTAINED goto :selfcontained

rem ---- lite 变体：framework-dependent，要本机装 .NET 8 运行时 ----
set "DOTNET_CMD="
for /f "delims=" %%D in ('where dotnet 2^>nul') do if not defined DOTNET_CMD set "DOTNET_CMD=%%D"
if not defined DOTNET_CMD if defined DOTNET_ROOT if exist "%DOTNET_ROOT%\dotnet.exe" set "DOTNET_CMD=%DOTNET_ROOT%\dotnet.exe"
if not defined DOTNET_CMD goto :nodotnet
echo ==^> 启动观复（lite 包）
"%DOTNET_CMD%" "%SERVER_DIR%\Guanfu.Web.dll" %*
exit /b %errorlevel%

rem ---- 自包含变体：不需要装 .NET ----
:selfcontained
if not exist "%SERVER_DIR%\guanfu-server.exe" goto :broken
echo ==^> 启动观复（自包含包）
"%SERVER_DIR%\guanfu-server.exe" %*
exit /b %errorlevel%

:nodotnet
echo 这是 lite 包（framework-dependent）：需要本机已装 .NET 8 运行时。
echo 装：https://dotnet.microsoft.com/download/dotnet/8.0
echo 选「ASP.NET Core Runtime」就够了。装完再跑一次这个脚本，
echo 或者改用自包含包（那种不需要装 .NET）。
exit /b 1

:nopackage
echo 找不到 "%SERVER_DIR%" —— 这个脚本要在解开后的发布包里跑（包根目录有 bin\ 和 deploy\）。
exit /b 1

:broken
echo 包里找不到 "%SERVER_DIR%\guanfu-server.exe" —— 包不完整？请重新解开。
exit /b 1

