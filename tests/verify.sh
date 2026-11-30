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
echo "── [3/3] 端到端（七条链路：A/B/C、D、F、G、H） ─────────────"
# Linux / macOS / Windows（Git Bash）上都跑；run.sh 自己找 Python、起临时服务。
"$ROOT/tests/e2e/run.sh" > "$E2E_LOG" 2>&1
E2E_CODE=$?
# 崩溃时的原因也在 ❌ 行里 —— 只挑「失败」两个字会把真正的报错滤掉
grep -E '^###|全部通过|❌' "$E2E_LOG" || true
PASSED="$(grep -c '✓' "$E2E_LOG" || true)"
# 「跑完」那一行只有七条链路都跑过了 run.sh 才会打。光看退出码不够：
# macOS 自带的 bash 3.2 下，脚本因 unbound variable 这类展开错误中断时退出码是 0，
# 连 EXIT trap 里都存不住；而且一条断言都没跑成也同样是「没跑完」，不是「一条都没挂」。
FINISHED="$(grep -c '^### 端到端跑完' "$E2E_LOG" || true)"
# 失败数：✗ 是一条没过的断言；「❌ 失败 N 项」只是各链路的小结，不重复数；
# 其余 ❌ 行是脚本自己崩了，单独算。
ASSERTION_FAILS="$(grep -c '✗' "$E2E_LOG" || true)"
CRASHES="$(grep -E '❌' "$E2E_LOG" | grep -vc '❌ 失败 [0-9]+ 项' || true)"
FAILED_CASES=$(( ${ASSERTION_FAILS:-0} + ${CRASHES:-0} ))
# 光看退出码不够：run.sh 中途崩掉的那次也可能是 0（bash 3.2 下因展开错误中断时就是这样，
# EXIT trap 里也存不住），而且一条断言都没跑本来就是「没跑完」，不是「一条都没挂」。
if [[ $E2E_CODE -eq 0 && "${FINISHED:-0}" -ge 1 && "${PASSED:-0}" -gt 0 ]]; then
  record "端到端" "yes" "${PASSED} 条断言全过"
else
  grep -E '✗|❌' "$E2E_LOG" | head -30
  # 没跑到「跑完」那一行的时候，❌ 行里多半什么都没有 —— 把日志末尾摆出来，崩在哪才看得到。
  if [[ "${FINISHED:-0}" -eq 0 ]]; then
    tail -15 "$E2E_LOG"
  fi
  # 「0 条断言没过」是个骗人的说法：链路崩了（脚本起不来、服务没起来）也是没跑完。
  # 那种情况要说清楚是**没跑完**，不是「一条都没挂」。
  if [[ "${FAILED_CASES:-0}" -eq 0 ]]; then
    record "端到端" "no" "没跑完（${PASSED} 条跑过，链路中途出错）"
  else
    record "端到端" "no" "${FAILED_CASES} 条断言没过"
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
