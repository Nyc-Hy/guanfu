#!/usr/bin/env bash
# 端到端验证：起一个临时观复，按顺序跑八条链路（A~H），退出时收摊。
#
#   ./tests/e2e/run.sh          # 只跑端到端
#   ./tests/verify.sh           # 一键验收：编译 → 单测 → 端到端
#
# 需要 dotnet 和一个 Python 3。Linux / macOS / Windows（Git Bash）都能跑；
# Windows 上 python3 若只是应用商店的占位符，会退回 py 启动器，也可以用 PYTHON=... 指定。
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
DOTNET="$ROOT/.dotnet/dotnet"
PORT="${WB_E2E_PORT:-5199}"
HOME_DIR="$(mktemp -d /tmp/wb-e2e-home.XXXXXX)"
LOG="$HOME_DIR/server.log"

cleanup() {
  if [[ -n "${SERVER_PID:-}" ]] && kill -0 "$SERVER_PID" 2>/dev/null; then
    kill "$SERVER_PID" 2>/dev/null || true
    wait "$SERVER_PID" 2>/dev/null || true
  fi

  # 进程刚退时库文件可能还被占着一小会儿（Windows 上常见），给几次机会
  for _ in 1 2 3 4 5; do
    rm -rf "$HOME_DIR" 2>/dev/null && break
    sleep 0.5
  done
}
trap cleanup EXIT

if [[ ! -x "$DOTNET" ]]; then
  # CI 里没有仓库自带的隔离 SDK，退回用 PATH 上的 dotnet
  # （CI 把版本固定在 8.0.x，与目标框架一致）。
  if command -v dotnet >/dev/null 2>&1; then
    DOTNET="$(command -v dotnet)"
  else
    echo "找不到 dotnet：$DOTNET 不存在，PATH 上也没有。" >&2
    echo "先跑: curl -sSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 8.0 --quality ga --install-dir \"$ROOT/.dotnet\"" >&2
    exit 1
  fi
fi

# 传给原生程序（dotnet、python）的路径要用系统自己的写法：
# Git Bash 里 /g/x 这种写法它们不认。非 Windows 上没有 cygpath，原样返回。
native() { cygpath -m "$1" 2>/dev/null || echo "$1"; }

ROOT_NATIVE="$(native "$ROOT")"
DOTNET_NATIVE="$(native "$DOTNET")"
HOME_NATIVE="$(native "$HOME_DIR")"

# 找一个真能用的 Python 3。
# Windows 的 Git Bash 里 python3 / python 可能只是应用商店的占位符：命令存在，一跑就退。
pick_python() {
  if [[ -n "${PYTHON:-}" ]]; then
    echo "$PYTHON"
    return
  fi

  local candidate
  for candidate in python3 python; do
    if command -v "$candidate" >/dev/null 2>&1 &&
       "$candidate" -c 'import sys; sys.exit(0 if sys.version_info >= (3, 10) else 1)' >/dev/null 2>&1; then
      echo "$candidate"
      return
    fi
  done

  if command -v py >/dev/null 2>&1 && py -3 -c 'import sys' >/dev/null 2>&1; then
    echo "py -3"
    return
  fi
}

PYTHON="$(pick_python)"
if [[ -z "$PYTHON" ]]; then
  echo "找不到 Python 3：需要 python3 / python / py 之一（或用 PYTHON=... 指定）。" >&2
  exit 1
fi

# 直接跑编译好的 dll，不用 dotnet run ——
# dotnet run 会再起一个子进程，收摊时杀掉的是外层那个，
# 真正在监听端口的那个留了下来（Windows 上端口就一直被占着）。
"$DOTNET" build "$ROOT/src/Guanfu.Web/Guanfu.Web.csproj" -v quiet --nologo
WEB_DLL="$ROOT/src/Guanfu.Web/bin/Debug/net8.0/Guanfu.Web.dll"

echo "起服务: http://127.0.0.1:$PORT  （Python: $PYTHON）"
# 在工程目录下起：配置文件和静态资源都按内容根目录找
pushd "$ROOT/src/Guanfu.Web" >/dev/null
WORKBENCH_HOME="$HOME_NATIVE" "$DOTNET" "$WEB_DLL" --urls "http://127.0.0.1:$PORT" > "$LOG" 2>&1 &
SERVER_PID=$!
popd >/dev/null

for _ in $(seq 1 40); do
  if curl -fsS -o /dev/null "http://127.0.0.1:$PORT/health" 2>/dev/null; then
    break
  fi
  sleep 0.5
done

if ! curl -fsS -o /dev/null "http://127.0.0.1:$PORT/" 2>/dev/null; then
  echo "服务没起来，日志：" >&2
  tail -30 "$LOG" >&2
  exit 1
fi

# 人工凭证：敏感端点（改项目配置等）要它。e2e 扮演的是「人工操作员」，
# 所以把观复生成的 token 带上 —— agent 那条路（MCP）本来就没有这个权限。
WB_HUMAN_TOKEN="$(cat "$HOME_DIR/.human-token" 2>/dev/null || true)"
export WB_HUMAN_TOKEN
# CLI 认这个环境变量（--token > GUANFU_HUMAN_TOKEN > 数据目录里的 .human-token）。
# 旧名也一并带上：两套名字 CLI 都认，端到端就都走一遍。
export GUANFU_HUMAN_TOKEN="$WB_HUMAN_TOKEN"
export WORKBENCH_HUMAN_TOKEN="$WB_HUMAN_TOKEN"

# 命令行的**本地会话**（guanfu login）单独放一个临时目录 ——
# 不然它会写进开发者自己的家目录。
export GUANFU_CLI_HOME="$HOME_NATIVE/cli"

# CLI 要单独跑一遍：它是次要入口，但 `guanfu mcp` 的 stdio 桥接不可替代，
# 而且敏感命令在 CLI 上也得守同一条人工凭证门槛。
"$DOTNET" build "$ROOT/src/Guanfu.Cli/Guanfu.Cli.csproj" -v quiet --nologo
# 要**框架依赖的 Debug 版**（不是 publish 出来的 RID 目录）——
# find 碰上 RID 子目录会挑到旧的那份，冒烟就跑到过期二进制上去了。
CLI_DLL="$ROOT/src/Guanfu.Cli/bin/Debug/net8.0/Guanfu.Cli.dll"
if [ ! -f "$CLI_DLL" ]; then
  CLI_DLL="$(find "$ROOT/src/Guanfu.Cli/bin" -name 'Guanfu.Cli.dll' -path '*/net8.0/*' ! -path '*/*/*/*' -print -quit)"
fi
if [[ -z "$CLI_DLL" ]]; then
  # 链路 E、H 都要 CLI。以前是跳过它们然后以 0 退出，总账上就成了「全过」。
  echo "找不到 Guanfu.Cli.dll —— 链路 E、H 跑不了，验收不算完成。" >&2
  exit 1
fi
CLI_DLL="$(native "$CLI_DLL")"

status=0

echo
echo "### 链路 A/B/C：MCP 全链路（编号 → 结项、评审拦截、类型编号）"
$PYTHON "$ROOT_NATIVE/tests/e2e/mcp_e2e.py" --url "http://127.0.0.1:$PORT" || status=1

echo
echo "### 链路 D：写操作的人工审批门禁"
$PYTHON "$ROOT_NATIVE/tests/e2e/approval_e2e.py" --url "http://127.0.0.1:$PORT" || status=1

echo
echo "### 链路 F：agent 会话 ↔ 项目 / 任务绑定"
$PYTHON "$ROOT_NATIVE/tests/e2e/session_e2e.py" --url "http://127.0.0.1:$PORT" || status=1

# 链路 G 自己起服务（要真崩一次再起一次），所以端口由它自己挑。
echo
echo "### 链路 G：重启对账（执行中断 → 结果未知）"
$PYTHON "$ROOT_NATIVE/tests/e2e/restart_e2e.py" --dotnet "$DOTNET_NATIVE" --root "$ROOT_NATIVE" || status=1

echo
echo "### 链路 E：CLI（guanfu）冒烟"
$PYTHON "$ROOT_NATIVE/tests/e2e/cli_smoke.py" \
  --url "http://127.0.0.1:$PORT" \
  --dotnet "$DOTNET_NATIVE" \
  --cli "$CLI_DLL" || status=1

echo
echo "### 链路 H：团队协作、项目隔离与备份恢复"
$PYTHON "$ROOT_NATIVE/tests/e2e/team_e2e.py" --root "$ROOT_NATIVE" --dotnet "$DOTNET_NATIVE" --cli "$CLI_DLL" || status=1

exit "$status"
