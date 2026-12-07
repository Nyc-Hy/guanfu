#!/usr/bin/env bash
#
# 启动观复（发布包里带的那一份）。
#
#   ./deploy/start.sh                             起服务
#   ./deploy/start.sh --no-open                   不自动开浏览器
#   ./deploy/start.sh --urls http://127.0.0.1:5180
#
# 包形态由脚本自己判断，两种包都能直接起：
#   自包含（体积大，不需要装 .NET）  → 跑 bin/guanfu-server/guanfu-server
#   lite（体积小，需要 .NET 8 运行时）→ 跑 dotnet bin/guanfu-server/Guanfu.Web.dll
#
# 参数原样透传给服务端（--urls / --no-open 等都认）。
# Ctrl+C 就停 —— 脚本不后台化，也不改工作目录。
# 人工凭证由服务端的启动横幅打印，脚本不碰它。
#
# 兼容 macOS 自带的 bash 3.2：不用 mapfile / declare -A / ${var,,}。
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
PKG_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
SERVER_DIR="$PKG_ROOT/bin/guanfu-server"

if [ ! -d "$SERVER_DIR" ]; then
  echo "找不到 $SERVER_DIR —— 这个脚本要在解开后的发布包里跑（包根目录有 bin/ 和 deploy/）。" >&2
  exit 1
fi

# 判断包形态：
#   自包含包带 System.Private.CoreLib.dll，runtimeconfig 里写的是 includedFrameworks；
#   lite 包两样都没有，runtimeconfig 里只有一个 framework 依赖（要本机装 .NET 8 运行时）。
SELF_CONTAINED=0
if [ -f "$SERVER_DIR/System.Private.CoreLib.dll" ]; then
  SELF_CONTAINED=1
elif [ -f "$SERVER_DIR/Guanfu.Web.runtimeconfig.json" ] &&
     grep -q 'includedFrameworks' "$SERVER_DIR/Guanfu.Web.runtimeconfig.json"; then
  SELF_CONTAINED=1
fi

if [ "$SELF_CONTAINED" = 1 ]; then
  EXE="$SERVER_DIR/guanfu-server"
  if [ ! -x "$EXE" ]; then
    echo "包里找不到可执行文件 $EXE —— 包不完整？请重新解开发布包。" >&2
    exit 1
  fi
  echo "==> 启动观复（自包含包）"
  exec "$EXE" "$@"
fi

DLL="$SERVER_DIR/Guanfu.Web.dll"
if [ ! -f "$DLL" ]; then
  echo "包里找不到 $DLL —— 包不完整？请重新解开发布包。" >&2
  exit 1
fi

DOTNET_CMD="$(command -v dotnet || true)"
if [ -z "$DOTNET_CMD" ] && [ -n "${DOTNET_ROOT:-}" ] && [ -x "$DOTNET_ROOT/dotnet" ]; then
  DOTNET_CMD="$DOTNET_ROOT/dotnet"
fi
if [ -z "$DOTNET_CMD" ]; then
  echo "这是 lite 包（framework-dependent）：需要本机已装 .NET 8 运行时。" >&2
  echo "装：https://dotnet.microsoft.com/download/dotnet/8.0" >&2
  echo "选「ASP.NET Core Runtime」就够了。装完再跑一次这个脚本，" >&2
  echo "或者改用自包含包（那种不需要装 .NET）。" >&2
  exit 1
fi

echo "==> 启动观复（lite 包，用 ${DOTNET_CMD}）"
exec "$DOTNET_CMD" "$DLL" "$@"
