#!/usr/bin/env bash
#
# 停掉观复：按**监听端口**找到进程，确认它确实是观复，再整棵进程树一起收掉。
#
#   ./deploy/stop.sh                停默认端口 5177
#   ./deploy/stop.sh --port 5180    停指定端口
#
# 为什么需要它：`dotnet run` 会再起一个子进程跑真正的服务端，
# 关掉 `dotnet run` 那个终端（或 Ctrl+C）时子进程有时不跟着退，
# 端口一直被占着，下次启动就报「地址已在使用」。
# 按端口收就不会漏掉孙进程。
#
# 按端口找等于「谁占着端口就杀谁」，所以杀之前先看命令行：
#   - 是观复（命令行里有 Guanfu.Web / guanfu-server）才动；
#   - 是别的程序（反代、容器、别的服务）→ 多半是端口给错了，一律不动；
#   - 看不清是谁（别的用户起的、没权限）→ 也不动，提示用 sudo 再跑一次。
#
# 退出码：0 = 没有观复在监听了；1 = 没停成（不是观复 / 看不清是谁 / 强杀之后还在监听）。
#
# 兼容 macOS 自带的 bash 3.2：不用数组、不用 mapfile；变量后面紧跟中文时要写 ${var}
# （裸写 $var 会把中文的首字节吞进变量名，开着 -u 直接报 unbound variable）。Git Bash（Windows）也能跑。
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

case "$PORT" in
  *[!0-9]*|'')
    echo "端口要是一个数字（1–65535），收到的是「${PORT}」。" >&2
    exit 1
    ;;
esac
if [ "$PORT" -lt 1 ] || [ "$PORT" -gt 65535 ]; then
  echo "端口要在 1–65535 之间，收到的是「${PORT}」。" >&2
  exit 1
fi

case "$(uname -s 2>/dev/null || true)" in
  MINGW*|MSYS*|CYGWIN*) WINDOWS=1 ;;
  *) WINDOWS=0 ;;
esac

# 进程的命令行。Windows 上 Git Bash 的 ps 看不到原生进程，得问 PowerShell。
command_of() {
  if [ "$WINDOWS" = 1 ]; then
    powershell -NoProfile -NonInteractive -Command \
      "\$p = Get-CimInstance Win32_Process -Filter 'ProcessId=$1'; if (\$p) { \$p.CommandLine }" 2>/dev/null \
      | tr -d '\r' | head -n 1 || true
  else
    ps -o command= -p "$1" 2>/dev/null || true
  fi
}

# 端口上有没有人在监听 —— 不问是谁。lsof 只看得到自己起的进程，
# 别人起的观复在它眼里等于「没人监听」，得用这条再问一遍，不然会报「不用停」。
listening_anywhere() {
  if command -v ss >/dev/null 2>&1; then
    ss -ltn 2>/dev/null | awk -v port=":$PORT" '$4 ~ port"$" { found = 1 } END { exit found ? 0 : 1 }'
  elif command -v netstat >/dev/null 2>&1; then
    # 本机地址在状态列前面，但不见得紧挨着（macOS 的 netstat 在中间还隔着一列远端地址）
    netstat -an 2>/dev/null | awk -v port="$PORT" '
      tolower($1) ~ /^tcp/ {
        for (i = 2; i <= NF; i++) {
          if ($i ~ /^LISTEN/) {
            for (j = 2; j < i; j++) {
              if ($j ~ (":" port "$") || $j ~ ("\\." port "$")) { found = 1 }
            }
          }
        }
      }
      END { exit found ? 0 : 1 }'
  else
    return 2
  fi
}

# 每行「pid<TAB>命令行」：pid 是「-」表示有进程在监听、但看不到它（别的用户起的）。
# 一行都没有 = 端口上没人监听。
listeners() {
  local pids pid
  pids="$(listener_pids)" || return 1

  if [ -z "$pids" ]; then
    return 0
  fi

  echo "$pids" | sort -u | while read -r pid; do
    if [ "$pid" = "-" ]; then
      printf -- '-\t\n'
    else
      printf '%s\t%s\n' "$pid" "$(command_of "$pid")"
    fi
  done
}

# 监听在这个端口上的进程号，一行一个；「-」表示有人在监听但看不到是谁。
# lsof 只看得到自己起的进程，所以它说「没有」时要再用 ss / netstat 问一遍。
listener_pids() {
  if command -v lsof >/dev/null 2>&1; then
    local own
    own="$(lsof -nP -ti "tcp:$PORT" -sTCP:LISTEN 2>/dev/null || true)"
    if [ -n "$own" ]; then
      printf '%s\n' "$own"
    elif listening_anywhere; then
      printf -- '-\n'
    fi
    return 0
  fi

  local raw
  if command -v ss >/dev/null 2>&1; then
    raw="$(ss -ltnp 2>/dev/null || true)"
  elif command -v netstat >/dev/null 2>&1; then
    # Linux 的 netstat 认 -ltnp；Git Bash 里是 Windows 的 netstat.exe，只认 -ano
    raw="$(netstat -ltnp 2>/dev/null || netstat -ano 2>/dev/null || true)"
  else
    echo "找不到 lsof / ss / netstat —— 没法按端口找进程。请在任务管理器（或 ps）里找到观复后手动结束。" >&2
    return 1
  fi

  local rows
  # ss 的行以状态开头（LISTEN  Recv-Q Send-Q 本机地址 远端地址 进程），本机地址固定是第 4 列；
  # netstat 的行以协议开头（Linux：tcp … 本机地址 … LISTEN 1234/dotnet；Windows：TCP … LISTENING 1234），
  # 本机地址在哪一列各系统不一样，所以按「哪一列以 :端口 结尾」找。
  rows="$(printf '%s\n' "$raw" | awk -v port=":$PORT" '
    $1 == "LISTEN" || tolower($1) ~ /^tcp/ {
      local_addr = ""
      next_field = 0
      for (i = 2; i <= NF; i++) {
        if ($i ~ port"$" || $i ~ ("\\." port "$")) { local_addr = $i; next_field = i + 1; break }
      }
      if (local_addr == "") next
      # ss 把进程写在 users:(("dotnet",pid=1234,fd=106)) 里，不占单独的列
      pid = "-"
      if (match($0, /pid=[0-9]+/)) {
        pid = substr($0, RSTART + 4, RLENGTH - 4)
      } else {
        for (i = next_field; i <= NF; i++) {
          if ($i ~ /^[0-9]+\//) { pid = $i; sub(/\/.*/, "", pid); break }
          if ($i ~ /^[0-9]+$/ && $(i - 1) == "LISTENING") {
            if ($i != "0") { pid = $i }
            break
          }
        }
      }
      print pid
    }')"

  # 认不出格式不等于没人监听：再问一遍，有人就按「看不清是谁」处理
  if [ -z "$rows" ] && listening_anywhere; then
    rows="-"
  fi
  printf '%s\n' "$rows"
}

is_guanfu() {
  printf '%s\n' "$1" | grep -qiE 'guanfu\.web|guanfu-server'
}

shorten() {
  printf '%s' "$1" | cut -c1-200
}

ROWS="$(listeners)" || exit 1

if [ -z "$ROWS" ]; then
  echo "端口 $PORT 上没有在监听的进程 —— 不用停。"
  exit 0
fi

# 先把每个监听的进程都认一遍：有一个不是观复（或看不清）就一个都不动。
echo "$ROWS" |
while read -r pid command; do
  if [ "$pid" = "-" ] || [ -z "$command" ]; then
    echo "端口 $PORT 上有进程在监听，但看不清它是谁（多半是别的用户起的）。" >&2
    echo "确认它是观复的话，用 sudo 再跑一次这个脚本。" >&2
    exit 1
  fi
  if ! is_guanfu "$command"; then
    echo "监听 $PORT 的不是观复，不动它 —— 要停的观复要是换了端口，用 --port 指定。" >&2
    echo "  进程 ${pid}：$(shorten "$command")" >&2
    exit 1
  fi
done

PIDS=""
while read -r pid command; do
  PIDS="$PIDS $pid"
done <<EOF
$ROWS
EOF

echo "==> 停止监听 $PORT 的观复：$(echo "$PIDS" | sed 's/^ //')"

# pkill -P 只管直接子进程，孙进程会漏 —— 所以自己往下走：先子后父。
kill_tree() {
  local child
  for child in $(ps -ax -o pid=,ppid= | awk -v parent="$1" '$2 == parent { print $1 }'); do
    kill_tree "$child"
  done
  kill -KILL "$1" 2>/dev/null || true
}

# 先给优雅退出（写完日志、关掉 SQLite）留 5 秒
for pid in $PIDS; do
  kill "$pid" 2>/dev/null || true
done

waited=0
while [ "$waited" -lt 10 ]; do
  if [ -z "$(listeners)" ]; then
    echo "已停止。"
    exit 0
  fi
  sleep 0.5
  waited=$((waited + 1))
done

# 到点还在就强杀整棵进程树
for pid in $PIDS; do
  echo "==> 进程 $pid 没退干净，强杀整棵进程树。"
  if [ "$WINDOWS" = 1 ]; then
    taskkill //PID "$pid" //T //F >/dev/null 2>&1 || kill -9 "$pid" 2>/dev/null || true
  else
    kill_tree "$pid"
  fi
done

sleep 1

# 强杀不等于停了：复核一遍，还在监听就照实说没停成
LEFT="$(listeners)"
if [ -n "$LEFT" ]; then
  echo "没停成：端口 $PORT 上还有进程在监听。" >&2
  echo "$LEFT" | while read -r pid command; do
    echo "  进程 ${pid}：$(shorten "$command")" >&2
  done
  echo "手动处理：kill -9 ${PIDS}（Windows：taskkill /PID <pid> /T /F）。" >&2
  exit 1
fi

echo "已停止。"
