#!/usr/bin/env bash
#
# 打出可交付的观复：一个 tar.gz，解开就能跑。
#
#   ./scripts/publish.sh                      # 按当前机器的平台打（自包含）
#   ./scripts/publish.sh linux-x64            # 指定平台（交叉发布）
#   ./scripts/publish.sh linux-arm64
#   ./scripts/publish.sh win-x64              # Windows（在 Git Bash 里跑）
#   ./scripts/publish.sh lite                 # lite 变体：framework-dependent，体积小
#   ./scripts/publish.sh linux-x64 lite       # 指定平台 + lite 变体
#   ./scripts/publish.sh --variant lite       # 同上（写法二）
#
# 两种变体：
#   full（默认）自包含 —— 不需要装 .NET，包大（约 50M+）。
#   lite          framework-dependent —— 包小（约 15M），但**运行前本机要装 .NET 8 运行时**。
#
# 产物结构：
#   dist/guanfu-<平台>[-lite]-<日期>/
#     bin/guanfu-server/   服务端
#     deploy/              启动脚本 / systemd 单元 / 反向代理 / 环境变量示例
#     README.md            交付说明：装、跑、备份、升级
#     VERSION
#
set -euo pipefail

cd "$(dirname "$0")/.."

usage() {
  cat <<'EOF'
用法：
  ./scripts/publish.sh [平台] [变体]

  平台（可省）：linux-x64 / linux-arm64 / osx-arm64 / osx-x64 / win-x64 / win-arm64
               不写就按当前机器的平台。
  变体（可省）：full（默认）自包含，不需要装 .NET
               lite          framework-dependent，包小，需要本机已装 .NET 8 运行时

例：
  ./scripts/publish.sh                  # 当前平台，自包含
  ./scripts/publish.sh linux-x64        # 指定平台，自包含
  ./scripts/publish.sh lite             # 当前平台，lite
  ./scripts/publish.sh linux-x64 lite   # 指定平台，lite
  ./scripts/publish.sh --variant lite   # 同上
EOF
}

RID=""
VARIANT="full"

while [ $# -gt 0 ]; do
  case "$1" in
    lite) VARIANT="lite"; shift ;;
    full|self-contained) VARIANT="full"; shift ;;
    --variant)
      if [ $# -lt 2 ]; then
        echo "--variant 后面要写变体名（full / lite）。" >&2
        usage
        exit 1
      fi
      VARIANT="$2"
      shift 2
      ;;
    --variant=*) VARIANT="${1#--variant=}"; shift ;;
    -h|--help) usage; exit 0 ;;
    -*) echo "不认识的选项：$1" >&2; usage; exit 1 ;;
    *)
      if [ -z "$RID" ]; then
        RID="$1"
      else
        echo "多余的参数：$1" >&2
        usage
        exit 1
      fi
      shift
      ;;
  esac
done

case "$VARIANT" in
  full|lite) ;;
  *) echo "不认识的变体：${VARIANT}（只有 full / lite）。" >&2; usage; exit 1 ;;
esac

if [ -z "$RID" ]; then
  case "$(uname -s)-$(uname -m)" in
    Darwin-arm64) RID="osx-arm64" ;;
    Darwin-x86_64) RID="osx-x64" ;;
    Linux-x86_64) RID="linux-x64" ;;
    Linux-aarch64) RID="linux-arm64" ;;
    # Git Bash / MSYS2：uname -s 是 MINGW64_NT-<版本> 或 MSYS_NT-<版本>
    MINGW*-x86_64|MSYS*-x86_64) RID="win-x64" ;;
    MINGW*-aarch64|MSYS*-aarch64) RID="win-arm64" ;;
    *) echo "不认识的平台：$(uname -s)-$(uname -m)。请显式指定，例如 linux-x64。" >&2; exit 1 ;;
  esac
fi

case "$RID" in
  win-*) IS_WINDOWS=1 ;;
  *) IS_WINDOWS=0 ;;
esac

STAMP="$(date +%Y%m%d)"
DIST="${GUANFU_DIST_DIR:-dist}"
DOTNET="./.dotnet/dotnet"
if [ ! -x "$DOTNET" ]; then
  DOTNET="$(command -v dotnet)"
fi

if [ "$VARIANT" = "lite" ]; then
  NAME="guanfu-${RID}-lite-${STAMP}"
  SELF_CONTAINED="false"
  VARIANT_LABEL="lite（framework-dependent）"
  VARIANT_NEED="需要本机已装 .NET 8 运行时（ASP.NET Core Runtime 就够）"
  VARIANT_NOTE="本包是 **lite（framework-dependent）** 版：体积小，但**需要本机已装 .NET 8 运行时**（装「ASP.NET Core Runtime」就够，装址 https://dotnet.microsoft.com/download/dotnet/8.0）。"
else
  NAME="guanfu-${RID}-${STAMP}"
  SELF_CONTAINED="true"
  VARIANT_LABEL="自包含"
  VARIANT_NEED="不需要装 .NET"
  VARIANT_NOTE="本包是 **自包含** 版：**不需要装 .NET**。"
fi
OUT="$DIST/$NAME"

echo "==> 清理 $OUT"
rm -rf "$OUT"
mkdir -p "$OUT/bin" "$OUT/deploy"

echo "==> 发布服务端（${RID}，${VARIANT_LABEL}：${VARIANT_NEED}）"
"$DOTNET" publish src/Guanfu.Web/Guanfu.Web.csproj \
  -c Release \
  -r "$RID" \
  --self-contained "$SELF_CONTAINED" \
  -o "$OUT/bin/guanfu-server"

# 服务端的可执行文件改成好认的名字（原来叫 Guanfu.Web）
if [ -f "$OUT/bin/guanfu-server/Guanfu.Web" ]; then
  mv "$OUT/bin/guanfu-server/Guanfu.Web" "$OUT/bin/guanfu-server/guanfu-server"
fi
if [ -f "$OUT/bin/guanfu-server/Guanfu.Web.exe" ]; then
  mv "$OUT/bin/guanfu-server/Guanfu.Web.exe" "$OUT/bin/guanfu-server/guanfu-server.exe"
fi

echo "==> 写部署模板"
if [ -d deploy ]; then
  cp -R deploy/. "$OUT/deploy/"
fi

# 交付说明放在包根目录（拆开就能读）
if [ -f deploy/README.md ]; then
  cp deploy/README.md "$OUT/README.md"
fi

cat > "$OUT/VERSION" <<EOF
观复 $STAMP
平台：$RID
形态：$VARIANT_LABEL —— $VARIANT_NEED
构建时间：$(date -u '+%Y-%m-%d %H:%M:%S UTC')
EOF

# 包里的 README 追加一段「本包形态」—— 形态是打包时定的，静态说明里没有
if [ -f "$OUT/README.md" ]; then
cat >> "$OUT/README.md" <<EOF

---

## 本包形态

$VARIANT_NOTE

启动：

\`\`\`bash
./deploy/start.sh            # macOS / Linux
\`\`\`

Windows：双击 \`deploy\\start.cmd\`（或在终端里跑 \`deploy\\start.cmd\`）。

启动脚本自己认包形态，两种包都用同一条命令。参数原样透传：
\`--no-open\` 不自动开浏览器，\`--urls <地址>\` 换监听地址。Ctrl+C 就停。

停不干净时（端口还被占着、\`dotnet run\` 留下的子进程还在）按端口收：

\`\`\`bash
./deploy/stop.sh                # macOS / Linux，默认端口 5177
./deploy/stop.sh --port 5180    # 换过端口的话
\`\`\`

Windows：\`deploy\\stop.cmd\`（或 \`deploy\\stop.cmd 5180\`）—— 按端口找到进程、确认是观复之后连整棵进程树一起收。
两个脚本都只动观复（命令行里有 Guanfu.Web / guanfu-server）：端口上是别的程序、或看不清是谁，都不动，退出码 1。
EOF
fi

tar -czf "$OUT.tar.gz" -C "$DIST" "$NAME"

echo
echo "==> 打包完成：$OUT.tar.gz"
du -sh "$OUT.tar.gz" | sed 's/^/    /'
echo
echo "解开就能跑："
echo "    tar -xzf $(basename "$OUT.tar.gz")"
echo "    cd $NAME"
if [ "$IS_WINDOWS" = 1 ]; then
  echo "    deploy\\start.cmd                # 双击或在终端里跑；起来后自动打开界面"
else
  echo "    ./deploy/start.sh                # 起来后自动打开界面（加 --no-open 不开）"
fi
if [ "$VARIANT" = "lite" ]; then
  echo "    （本包是 lite 版：运行前先装好 .NET 8 运行时，https://dotnet.microsoft.com/download/dotnet/8.0）"
fi
echo "    （服务只监听 127.0.0.1:5177；关掉那个窗口就停）"
echo
echo "详细说明在包里的 README.md。"
