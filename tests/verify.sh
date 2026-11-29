#!/usr/bin/env bash
# 一键验收：编译 → 单测 → 端到端。
#
#   ./tests/verify.sh
#
# 企业验收要的就是一条命令能跑完、能复现、能看到每一步的结果。
# 末尾给一份总账：哪几步过了、哪几步没过、有多少条断言。
#
# 总账里的每个数都得是测出来的：「0 警告」「N 条断言全过」不许写死。
# 没跑的步骤要写「没跑」，不能算进「过了」里。
set -uo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DOTNET="$ROOT/.dotnet/dotnet"
E2E_LOG="$(mktemp /tmp/wb-verify-e2e.XXXXXX)"

if [[ ! -x "$DOTNET" ]]; then
  # CI 里没有仓库自带的隔离 SDK，退回用 PATH 上的 dotnet
  # （CI 把版本固定在 8.0.x，与目标框架一致；仓库根目录的 global.json 也钉着同一代 SDK）。
  if command -v dotnet >/dev/null 2>&1; then
    DOTNET="$(command -v dotnet)"
  else
    echo "找不到 dotnet：$DOTNET 不存在，PATH 上也没有。" >&2
    echo "先跑: curl -sSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 8.0 --quality ga --install-dir \"$ROOT/.dotnet\"" >&2
    exit 1
  fi
fi

FAILED=0
declare -a SUMMARY=()

record() {
  local name="$1" ok="$2" detail="$3"
  SUMMARY+=("$name|$ok|$detail")
  [[ "$ok" == "yes" ]] || FAILED=1
}

echo "════════════════════════════════════════════════════════════"
echo " 观复验收：编译 → 单测 → 端到端"
echo "════════════════════════════════════════════════════════════"

# ── 1 编译 ───────────────────────────────────────────────────────────
echo
echo "── [1/3] 编译 ──────────────────────────────────────────────"
BUILD_OUT="$("$DOTNET" build "$ROOT/Guanfu.sln" -v quiet --nologo 2>&1)"
BUILD_CODE=$?
if [[ $BUILD_CODE -eq 0 ]]; then
  # 警告行长这样：`path(line,col): warning CS1234: …`（中文系统上也是 warning 这个词）。
  # 以前这里不管有没有警告都写「0 警告」—— 那是个写死的数，不是测出来的。
  WARNINGS="$(printf '%s\n' "$BUILD_OUT" | grep -cE ': (warning|警告) [A-Z]+[0-9]+' || true)"
  echo "$BUILD_OUT" | grep -E 'Warning\(s\)|Error\(s\)|个警告|个错误' || true
  record "编译" "yes" "${WARNINGS} 个警告，0 个错误"
else
  echo "$BUILD_OUT" | tail -20
  record "编译" "no" "编译失败"
fi

# ── 2 单元测试 ───────────────────────────────────────────────────────
echo
echo "── [2/3] 单元测试 ──────────────────────────────────────────"
# --no-build：上一步刚编完，再编一遍只是白等
TEST_OUT="$("$DOTNET" test "$ROOT/Guanfu.sln" --no-build --nologo 2>&1)"
TEST_CODE=$?
printf '%s\n' "$TEST_OUT" | grep -E '已通过!|失败!|Failed!|Passed!' || true
if [[ $TEST_CODE -eq 0 ]]; then
  TOTAL="$(printf '%s' "$TEST_OUT" | grep -oE '(总计|Total):[[:space:]]*[0-9]+' | grep -oE '[0-9]+' | tail -1 || true)"
  # 跳过的要单独说：只在某个平台上跑的用例，在别的平台上是「跳过」，不是「通过」
  SKIPPED="$(printf '%s' "$TEST_OUT" | grep -oE '(已跳过|Skipped):[[:space:]]*[0-9]+' | grep -oE '[0-9]+' | tail -1 || true)"
  if [[ "${SKIPPED:-0}" -gt 0 && -n "${TOTAL:-}" ]]; then
    record "单元测试" "yes" "$((TOTAL - SKIPPED)) 条全过（另 ${SKIPPED} 条跳过）"
  else
    record "单元测试" "yes" "${TOTAL:-?} 条全过"
  fi
else
  printf '%s\n' "$TEST_OUT" | tail -80
  record "单元测试" "no" "有用例没过"
fi

# ── 3 端到端 ─────────────────────────────────────────────────────────
echo
echo "── [3/3] 端到端（A~H 八条链路） ────────────────────────────"
if [[ "$(uname -s)" == *_NT* || "${OSTYPE:-}" == msys* || "${OSTYPE:-}" == cygwin* ]]; then
  # 链路 E、G 依赖 /bin/sh 与 POSIX 信号（SIGKILL、select 管道），Windows 上跑不起来。
  # 不跑就写「没跑」：不能让总账看起来像全过了。CI（ubuntu）上会真的跑。
  echo "Windows 上不跑端到端：链路 E、G 依赖 /bin/sh 与 POSIX 信号。请在 CI（ubuntu）或 WSL 里跑。"
  record "端到端" "no" "未运行（Windows 上不支持）"
else
  "$ROOT/tests/e2e/run.sh" > "$E2E_LOG" 2>&1
  E2E_CODE=$?
  # 崩溃时的原因也在 ❌ 行里 —— 只挑「失败」两个字会把真正的报错滤掉
  grep -E '^###|全部通过|❌' "$E2E_LOG" || true
  PASSED="$(grep -c '✓' "$E2E_LOG" || true)"
  FAILED_CASES="$(grep -c '❌' "$E2E_LOG" || true)"
  if [[ $E2E_CODE -eq 0 ]]; then
    record "端到端" "yes" "${PASSED} 条断言全过"
  else
    grep -E '❌' "$E2E_LOG" | head -30
    # 「0 条断言没过」是个骗人的说法：链路崩了（脚本起不来、服务没起来）也是没跑完。
    # 那种情况要说清楚是**没跑完**，不是「一条都没挂」。
    if [[ "${FAILED_CASES:-0}" -eq 0 ]]; then
      record "端到端" "no" "没跑完（${PASSED} 条跑过，链路中途出错）"
    else
      record "端到端" "no" "${FAILED_CASES} 条断言没过"
    fi
  fi
fi

# ── 总账 ─────────────────────────────────────────────────────────────
echo
echo "════════════════════════════════════════════════════════════"
echo " 总账"
echo "════════════════════════════════════════════════════════════"
for row in "${SUMMARY[@]}"; do
  IFS='|' read -r name ok detail <<< "$row"
  if [[ "$ok" == "yes" ]]; then
    printf "  ✅ %-10s %s\n" "$name" "$detail"
  else
    printf "  ❌ %-10s %s\n" "$name" "$detail"
  fi
done

echo
if [[ $FAILED -eq 0 ]]; then
  echo "  验收通过。端到端明细见 $E2E_LOG"
else
  echo "  验收未通过。端到端明细见 $E2E_LOG"
fi

exit "$FAILED"
