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
#   - 是别的程序（反代、容器、别的服务）→ 不动它，只在结尾说明；
#   - 看不清是谁（别的用户起的、没权限）→ 也不动，提示用 sudo 再跑一次。
#
# 同一个端口号上既有观复又有别的程序（IPv4 / IPv6 分开绑、反代占着同号）时，
# 只停观复那一个 —— 端口上有个不相干的进程就不让停观复，等于脚本没了「腾出端口」这个用途。
#
# 退出码：0 = 观复已经不在这个端口上监听了（本来就没有，或者这次停掉了；端口上还留着别的程序时会在结尾说明）。
#         1 = 没停成：端口上只有别的程序、观复根本没在跑（多半是端口给错了）；
#             看不清是谁的进程还在，没法确认观复停了；强杀之后观复还在监听。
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
    # 不钉列号：哪一列以「:端口」结尾就算（本机地址在第几列，各版本不一样）
    ss -ltn 2>/dev/null | awk -v port=":$PORT" '
      $1 == "LISTEN" {
        for (i = 2; i <= NF; i++) { if ($i ~ port"$") { found = 1 } }
      }
      END { exit found ? 0 : 1 }'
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
  # ss 的行以状态开头（LISTEN  Recv-Q Send-Q 本机地址 远端地址 进程），
  # netstat 的行以协议开头（Linux：tcp … 本机地址 … LISTEN 1234/dotnet；Windows：TCP … LISTENING 1234），
  # 本机地址在哪一列各系统、各版本都不一样，所以按「哪一列以 :端口 结尾」找，不钉列号。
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

# 把监听者分成三类（调用前自己把这三个变量清空）：
#   GUANFU_PIDS  要停的观复，空格分隔的进程号
#   FOREIGN      别的程序，一行一条「进程号<TAB>命令行」，不动
#   UNKNOWN      看不清是谁的（进程号；「-」表示连进程号都看不到），不动
classify() {
  local pid command
  while read -r pid command || [ -n "$pid" ]; do
    if [ -z "$pid" ]; then
      continue
    fi
    if [ "$pid" = "-" ] || [ -z "$command" ]; then
      UNKNOWN="$UNKNOWN $pid"
    elif is_guanfu "$command"; then
      GUANFU_PIDS="$GUANFU_PIDS $pid"
    else
      FOREIGN="$(printf '%s%s\t%s\n' "$FOREIGN" "$pid" "$command")"
    fi
  done
}

print_foreign() {
  local pid command
  while read -r pid command || [ -n "$pid" ]; do
    if [ -n "$pid" ]; then
      echo "  进程 ${pid}：$(shorten "$command")"
    fi
  done <<EOF
$FOREIGN
EOF
}

# 重新认一遍端口上的监听者，结果覆盖 ROWS / GUANFU_PIDS / FOREIGN / UNKNOWN。
reclassify() {
  ROWS="$(listeners)" || exit 1
  GUANFU_PIDS=""
  FOREIGN=""
  UNKNOWN=""
  classify <<EOF
$ROWS
EOF
}

# 目标进程号里还有没有在监听的。等待期间只比进程号、不问命令行 ——
# 问命令行在 Windows 上每轮都要起一次 PowerShell。
still_listening() {
  local pids pid want
  pids="$(listener_pids)" || return 1
  for want in $GUANFU_PIDS; do
    for pid in $pids; do
      if [ "$pid" = "$want" ]; then
        return 0
      fi
    done
  done
  return 1
}

reclassify

if [ -z "$ROWS" ]; then
  echo "端口 $PORT 上没有在监听的进程 —— 不用停。"
  exit 0
fi

# 端口上只有别的程序（或看不清是谁）而没有观复：一个都不动，照实说。
if [ -z "$GUANFU_PIDS" ]; then
  if [ -n "$UNKNOWN" ]; then
    echo "端口 $PORT 上有进程在监听，但看不清它是谁（多半是别的用户起的）。" >&2
    echo "确认它是观复的话，用 sudo 再跑一次这个脚本。" >&2
    exit 1
  fi
  echo "端口 $PORT 上没有观复在监听，不动它 —— 要停的观复要是换了端口，用 --port 指定。" >&2
  print_foreign >&2
  exit 1
fi

# 同一个端口上既有观复又有别的程序时只停观复 —— 有个不相干的进程就不让停观复，
# 等于脚本没了「腾出端口」这个用途。
echo "==> 停止监听 $PORT 的观复：$(echo "$GUANFU_PIDS" | sed 's/^ //')"
if [ -n "$FOREIGN" ]; then
  echo "端口 $PORT 上还有别的程序在监听，不动它们：" >&2
  print_foreign >&2
fi
if [ -n "$UNKNOWN" ]; then
  echo "端口 $PORT 上还有看不清是谁的进程在监听，不动它。" >&2
fi

# pkill -P 只管直接子进程，孙进程会漏 —— 所以自己往下走：先子后父。
kill_tree() {
  local child
  for child in $(ps -ax -o pid=,ppid= | awk -v parent="$1" '$2 == parent { print $1 }'); do
    kill_tree "$child"
  done
  kill -KILL "$1" 2>/dev/null || true
}

# 先给优雅退出（写完日志、关掉 SQLite）留 5 秒
for pid in $GUANFU_PIDS; do
  kill "$pid" 2>/dev/null || true
done

waited=0
while [ "$waited" -lt 10 ]; do
  if ! still_listening; then
    break
  fi
  sleep 0.5
  waited=$((waited + 1))
done

# 进程号没了不等于停了：dotnet run 起的子进程可能换了个进程号接着监听，
# 所以无条件重新认一遍；还有观复就强杀整棵进程树。
reclassify
if [ -n "$GUANFU_PIDS" ]; then
  for pid in $GUANFU_PIDS; do
    echo "==> 进程 $pid 没退干净，强杀整棵进程树。"
    if [ "$WINDOWS" = 1 ]; then
      taskkill //PID "$pid" //T //F >/dev/null 2>&1 || kill -9 "$pid" 2>/dev/null || true
    else
      kill_tree "$pid"
    fi
  done
  sleep 1
  reclassify
fi

# 强杀不等于停了：复核一遍，照实说。
if [ -n "$GUANFU_PIDS" ]; then
  echo "没停成：端口 $PORT 上观复还在监听（进程$(echo "$GUANFU_PIDS" | sed 's/^ //')）。" >&2
  echo "手动处理：kill -9 <pid>（Windows：taskkill /PID <pid> /T /F）。" >&2
  exit 1
fi
if [ -n "$UNKNOWN" ]; then
  echo "观复已停，但端口 $PORT 上还有看不清是谁的进程在监听 —— 没法确认它不是观复。" >&2
  echo "确认的话，用 sudo 再跑一次这个脚本。" >&2
  exit 1
fi
if [ -n "$FOREIGN" ]; then
  echo "观复已停。端口 $PORT 上还留着别的程序（没动它们）："
  print_foreign
fi

echo "已停止。"
