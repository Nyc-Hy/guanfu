# 观复 — 交付说明

给部署的人（不是给 agent 看的）。

观复是**给 agent 用的项目管理工具**：任务、迭代版本、依赖、状态机是内核，
MCP 工具把这些原语喂给 agent，审计与审批是让人敢信这个看板的底座。

**观复不提供 AI 服务** —— 它不调模型、不跑 agent，只做**过程记录 + 审批 + 归档**。
代码是 agent 用自己的客户端工具改的，观复不碰。

---

## 一、装

包解开是一个服务端（界面 + REST + `/mcp`）：

```
bin/guanfu-server/   服务端
deploy/              启动脚本 / systemd 单元 / 反向代理 / 环境变量示例
```

服务端有两种打包形态 —— **看包根目录的 `VERSION` 写着哪种**：

| 形态 | 体积 | 运行前提 |
|---|---|---|
| 自包含（默认） | 大（50M 量级） | **不需要装 .NET** |
| lite（framework-dependent） | 小（15M 量级） | 本机要装 **.NET 8 运行时**（装「ASP.NET Core Runtime」就够：https://dotnet.microsoft.com/download/dotnet/8.0） |

**装在自己电脑上用**（单人形态）：不用装，解开后跑包里的启动脚本 ——

```bash
./deploy/start.sh          # macOS / Linux
```

Windows 上双击 `deploy\start.cmd`（或在终端里跑它）。启动脚本自己认包形态：
自包含包直接跑可执行文件，lite 包用 `dotnet` 跑，**两种包同一条命令**。
数据默认放在 `~/.guanfu`。

也可以不用脚本，直接跑 `bin/guanfu-server/guanfu-server`
（Windows 是 `bin\guanfu-server\guanfu-server.exe`）；lite 包则跑
`dotnet bin/guanfu-server/Guanfu.Web.dll`。

**放到服务器上给内网用**：

```bash
sudo mkdir -p /opt/guanfu
sudo cp -r bin /opt/guanfu/
sudo mkdir -p /var/lib/guanfu
sudo useradd -r -d /var/lib/guanfu -s /usr/sbin/nologin guanfu || true
sudo chown -R guanfu:guanfu /var/lib/guanfu
```

> `/var/lib/guanfu` 是**数据目录**：库、文档原件、密钥、交付包、运行日志都在这儿。
> 换机就搬它（或在界面「工作区」页导出一份带走）。

## 二、跑

```bash
cd /opt/guanfu
./deploy/start.sh
```

Windows：`deploy\start.cmd`。启动脚本把参数原样透传给服务端，
`--no-open` 不自动开浏览器，`--urls <地址>` 换监听地址；Ctrl+C 就停（脚本不后台化）。
人工凭证由服务端的启动横幅打印 —— 脚本不碰它。

**换端口**（三种给法都行，优先级从高到低）：

| 怎么给 | 写法 |
|---|---|
| 命令行参数 | `./deploy/start.sh --urls http://127.0.0.1:5180`；直接跑可执行文件 / dll 时同样有效 |
| 环境变量 | `ASPNETCORE_URLS=http://127.0.0.1:5180 ./deploy/start.sh` |
| 配置文件 | `Kestrel:Endpoints`（内网反代、systemd 模板走这条） |

都不给时只监听本机 `http://127.0.0.1:5177`。

> 用 `dotnet run` 起的话要写成 `dotnet run -- --urls http://127.0.0.1:5180` ——
> 不加 `--`，参数会被 `dotnet run` 自己吃掉，服务就还落在默认端口上。

**不需要先 `cd` 到可执行文件目录**：观复按可执行文件所在目录找 `wwwroot`，
从别的目录起（双击、脚本里先 `cd` 到别处、systemd 的 `WorkingDirectory`）页面样式一样正常。

**停**：关掉终端窗口或 Ctrl+C 就停。停不干净时按端口收 ——
`dotnet run` 会再起一个子进程跑真正的服务端，关掉外层时子进程有时不跟着退，端口一直被占着：

```bash
./deploy/stop.sh                # macOS / Linux，默认端口 5177
./deploy/stop.sh --port 5180    # 换过端口的话
```

Windows：`deploy\stop.cmd`（或 `deploy\stop.cmd 5180`）——
按监听端口找到进程后连整棵进程树一起收（直接 `taskkill /T /F`：Windows 上没有可靠的「先礼后兵」，
`taskkill` 不带 `/F` 只是给窗口发关闭消息，控制台程序不理会，那一次尝试必然失败）。

两个脚本杀之前都先看进程的命令行，**只停认得出是观复的**（`Guanfu.Web` / `guanfu-server`）；
同一个端口上既有观复又有别的程序时只停观复 —— 有个不相干的进程就不让停观复，等于脚本没了「腾出端口」这个用途：

- 端口上没有观复、只有别的程序（反代、别的服务）→ 多半是端口给错了，一个都不动，退出码 1；
- 看不清是谁的进程还在（观复是别的用户或管理员身份起的）→ 也不动，换 `sudo` / 管理员身份的终端再跑一次，退出码 1；
- 强杀之后观复还在监听 → 照实报「没停成」，退出码 1，不会假报已停止；
- 观复停了、端口上还留着别的程序 → 退出码 0，结尾说明留着谁。

没人指定监听地址时只监听本机 `http://127.0.0.1:5177`（要换地址用 `--urls` 或
`ASPNETCORE_URLS`）。启动后终端会打印：

```
===================== 观复已启动 =====================
  界面：http://127.0.0.1:5177    （本机单人用，不用登录）
  接 agent：界面里的「接入 agent」页，复制配置贴进客户端
  人工凭证：xxxxxxxx    （打包 / 导出这类操作要你点头时，粘贴它）
    请求头：X-Guanfu-Human-Token: xxxxxxxx
    或 Cookie：guanfu_human_token=xxxxxxxx
======================================================
```

建过成员、发过凭证的观复，第一行会变成「监听地址」，凭证那行写成「人工 token」——
它是 owner 的万能钥匙，留着，别丢（同一个 token，重启不变；也写在数据目录的
`.human-token` 文件里）。

有桌面的时候启动后会自动打开界面（加 `--no-open` 不开）。第一次打开会有一个
**上手清单**（`/start`），按着走一遍：建项目 → 建迭代版本 → 建第一个活 → 把观复接进你的 agent。

关掉这个终端窗口（或 Ctrl+C）就停。

### 常驻运行（systemd）

```bash
sudo cp deploy/guanfu.service /etc/systemd/system/
sudo mkdir -p /etc/guanfu
sudo cp deploy/env.example /etc/guanfu/env   # 按需改
sudo chmod 600 /etc/guanfu/env
sudo systemctl daemon-reload
sudo systemctl enable --now guanfu
journalctl -u guanfu -f
```

> 单元里的 `ExecStart` 指向的是**自包含包**的可执行文件
> （`/opt/guanfu/bin/guanfu-server/guanfu-server`）。装的是 **lite 包**时改成
> `ExecStart=/usr/bin/dotnet /opt/guanfu/bin/guanfu-server/Guanfu.Web.dll`
> （`dotnet` 的路径按本机实际位置改）。

### 给内网用

观复默认监听本机。内网反代终结 TLS，转发 Blazor 的 WebSocket 和 MCP 的 Streamable HTTP：

```bash
sudo cp deploy/nginx.conf /etc/nginx/conf.d/guanfu.conf
sudo nginx -t && sudo systemctl reload nginx
```

**两处必须改**：

1. 反代里的 `Host` 头要出现在 `Guanfu__AllowedHosts` 里 ——
   不在就拒（跨站与 DNS rebinding 的防线）。
2. `Guanfu__AuditArchivePath` 指到**数据目录之外** ——
   归档到数据目录里等于没归档。

## 三、接 agent

在观复的「接入 agent」页选客户端（Claude Code / Codex / Cursor / ZCode / 其它支持 HTTP 的），
复制配置贴进去，重开一次客户端会话。只支持 HTTP 的 MCP 客户端；
仅支持 stdio 的客户端接不进来。

**本机单人用**：观复还没建成员、没发过凭证时，agent 直接连 `http://127.0.0.1:5177/mcp`，
不用钥匙。

**团队 / 内网部署**：配置里留了 `<凭证>` 的位置，换成「访问凭证」页签签发出来的那一把
（绑到成员名下的），客户端在请求头 `X-Guanfu-Token` 里带上它。
发过凭证之后，不带凭证的调用一律拒绝 —— 吊销干净了才回到单人形态。

## 四、项目插件放在哪

项目插件是**装在项目仓库里**的，不是装在观复这边。约定的位置是：

```
<项目仓库>/.guanfu/plugins/<插件标识>/manifest.json
```

例如插件标识是 `release-check`，清单就放在
`<项目仓库>/.guanfu/plugins/release-check/manifest.json`。

**这只是约定**：观复不会自动扫描这个目录，也不会替你填路径 ——
在「项目 → 设置 → 插件」里填清单路径（仓库内的相对路径，或独立插件的绝对路径），
预览、确认、启用。放在别处也能用。

清单格式与调用协议见观复仓库里的 `docs/PROJECT_PLUGINS.md`。

## 五、备份

三样东西要留：

| 什么 | 在哪 | 怎么备 |
|---|---|---|
| 工作区数据 | 数据目录 | 界面「工作区」页导出（库 + 文档 + 交付包 + 密钥 + 运行日志），或直接拷这个目录 |
| 审计链头 | `Guanfu__AuditArchivePath` 指向的文件 | 这个**必须在数据目录之外**，单独备份 |
| 配置 | `/etc/guanfu/env` | 手动留一份 |

观复自己也会定时备份数据库（写在数据目录的 `backups/`）。

## 六、升级

```bash
# 1. 备份：界面「工作区」页导出（或 curl 调导出接口，请求头带上人工凭证）
#    curl -sS -X POST http://127.0.0.1:5177/api/workspace/export \
#      -H "Content-Type: application/json" -H "X-Guanfu-Human-Token: <横幅里那把>" \
#      -d '{"targetDirectory": "/tmp/guanfu-backup"}'

# 2. 停
sudo systemctl stop guanfu

# 3. 换二进制（数据目录不动 —— 库结构由观复自己升级）
sudo cp -r 新包/bin/. /opt/guanfu/bin/

# 4. 起
sudo systemctl start guanfu
journalctl -u guanfu -f
```

库结构的升级是**自动**的：观复启动时按模型补齐缺的表与列，不用手动跑迁移。

## 七、出问题

| 现象 | 大概率是 |
|---|---|
| 打开页面要登录 | 这个观复建过成员（团队形态）；单人形态在运行它的那台电脑上打开就不用登录 |
| 启动脚本说「需要 .NET 8 运行时」 | 装的是 lite 包：本机没装 .NET 8 运行时（https://dotnet.microsoft.com/download/dotnet/8.0），或者改用自包含包 |
| 启动脚本报「找不到 bin/guanfu-server」 | 脚本不在解开后的发布包里跑 —— 到包根目录再跑 `deploy/start.sh` |
| 停服脚本报「不是观复，不动它」 | 端口给错了（那个端口上是别的程序）：要停的观复换了端口就用 `--port`（Windows 直接把端口写在参数里）指定 |
| 停服脚本报「看不清它是谁」 | 观复是别的用户或管理员身份起的：换 `sudo` / 管理员身份的终端再跑一次 |
| 打包 / 导出 / 审批提示要人工凭证 | 粘贴启动横幅里的那把人工凭证（数据目录的 `.human-token` 也是它） |
| 反代后打不开 / Host 被拒 | `Guanfu__AllowedHosts` 少了这个域名 |
| agent 连不上 `/mcp`，报「要凭证」 | 建过成员或发过凭证：在配置里带上凭证；内网部署还要检查反代的 HTTP 转发 |
| agent 传本地文件报「只在本机可用」 | agent 和观复不在同一台机器：把文件内容放进 `content` / `contentBase64` |
| 「有人走过」但看不出是谁 | 审计页的「谁的人」一列 —— 凭证要**绑到成员**才有 |
| 验哈希链报断裂 | 审计链头归档没配，或数据目录被人动过 |
| 交付包下载不了 | 分享链接过期了（默认 7 天）或被撤销了 |

更多：`docs/DEPLOYMENT.md`（部署手册）、`docs/USAGE.md`（怎么用）。
