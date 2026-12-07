#!/usr/bin/env bash
#
# 停掉观复：按**监听端口**找到进程，整棵进程树一起收掉。
#
#   ./deploy/stop.sh                停默认端口 5177
#   ./deploy/stop.sh --port 5180    停指定端口
#
# 为什么需要它：`dotnet run` 会再起一个子进程跑真正的服务端，
# 关掉 `dotnet run` 那个终端（或 Ctrl+C）时子进程有时不跟着退，
# 端口一直被占着，下次启动就报「地址已在使用」。
# 按端口收就不会漏掉孙进程。
#
# 兼容 macOS 自带的 bash 3.2：不用数组、不用 mapfile。
set -euo pipefail

PORT=5177
while [ $# -gt 0 ]; do
  case "$1" in
    --port)
      PORT="${2:-}"
      if [ -z "$PORT" ]; then echo "--port 需要一个端口号。" >&2; exit 1; fi
      shift 2
      ;;
    -h|--help)
      echo "用法：./deploy/stop.sh [--port 端口]"
      exit 0
      ;;
    *)
      echo "不认识的参数：$1（用法：./deploy/stop.sh [--port 端口]）" >&2
      exit 1
      ;;
  esac
done

listeners() {
  if command -v lsof >/dev/null 2>&1; then
    lsof -nP -ti "tcp:$PORT" -sTCP:LISTEN 2>/dev/null || true
  elif command -v ss >/dev/null 2>&1; then
    ss -ltnp 2>/dev/null | awk -v port=":$PORT" '$4 ~ port"$" { print $NF }' \
      | sed -n 's/.*pid=\([0-9][0-9]*\).*/\1/p' || true
  elif command -v netstat >/dev/null 2>&1; then
    netstat -ltnp 2>/dev/null | awk -v port=":$PORT" '$4 ~ port"$" { print $NF }' \
      | sed -n 's/^\([0-9][0-9]*\)\/.*/\1/p' || true
  fi
}

PIDS="$(listeners | sort -u)"

if [ -z "$PIDS" ]; then
  echo "端口 $PORT 上没有在监听的进程 —— 不用停。"
  exit 0
fi

echo "==> 停止监听 $PORT 的进程：$(echo "$PIDS" | tr '\n' ' ')"

# 先给优雅退出（写完日志、关掉 SQLite）留 5 秒；到点还在就强杀整棵树。
for pid in $PIDS; do
  kill "$pid" 2>/dev/null || true
done

waited=0
while [ "$waited" -lt 10 ]; do
  if [ -z "$(listeners | sort -u)" ]; then
    echo "已停止。"
    exit 0
  fi
  sleep 0.5
  waited=$((waited + 1))
done

for pid in $(listeners | sort -u); do
  echo "==> 进程 $pid 没退干净，强杀整棵进程树。"
  if command -v pkill >/dev/null 2>&1; then
    pkill -KILL -P "$pid" 2>/dev/null || true
  fi
  kill -9 "$pid" 2>/dev/null || true
done

echo "已停止。"
