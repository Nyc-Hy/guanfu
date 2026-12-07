# 部署手册（团队形态）

> 这是一份**能照着做**的手册。观复的形态是：
> **一台服务器上的一个部署 = 一个团队**。
>
> 人与 agent 都在**各自本地**干活，服务器上跑的是**过程与记录中枢**：
> 看板、审批、审计、归档、交付。

---

## 一、部署形态

```
   人的浏览器 ─┐
                ├─ 反代(TLS) ─ 观复(127.0.0.1:5177) ─ SQLite + 文档 + 交付包
 agent 客户端 ─┘                   ▲
   (MCP/HTTP)                      │
                        人工凭证 / 成员会话 / agent 凭证
```

**观复不碰代码** —— agent 用自己的客户端工具改代码、改库、跑命令。
观复这边只发生三件事：

| 事 | 在哪发生 | 说明 |
|---|---|---|
| 过程记录 | 观复 | 任务、状态、计划、产出、文档、流水、审计 |
| 审批 | 观复 | 危险的操作（主要是数据库写）要人点头 |
| 归档与交付 | 观复 | 文档 + 产物 → 打包 → 分享链接 |

所以服务器上**不需要有仓库、不需要有 git、不需要装 agent** —— 一台内网小机器就够。

> 曾经观复自带「产出采集 / 分支守卫 / 工位」这类能力，它们的前提是「代码在观复旁边」。
> 现在**全部作废**（见 `docs/REFACTOR.md` §4）：代码是 agent 的事，观复不猜。

---

## 二、装

### 2.1 拿发布包

```bash
./scripts/publish.sh linux-x64        # 在有源码的机器上打（自包含）
# 产物：dist/guanfu-linux-x64-<日期>.tar.gz

./scripts/publish.sh linux-x64 lite   # lite 变体：framework-dependent，体积小
# 产物：dist/guanfu-linux-x64-lite-<日期>.tar.gz
```

包里是一个服务端（命令行 `guanfu` 与 stdio 桥接已于 2026-11-29 移除）：

```
bin/guanfu-server/   服务端（界面 + REST + /mcp）
deploy/              启动脚本 / systemd 单元 / nginx 配置 / 环境变量示例
README.md            交付说明
VERSION              写了这一包是哪种形态
```

**两种形态**（看包根目录的 `VERSION`）：

| 形态 | 体积 | 运行前提 |
|---|---|---|
| 自包含（默认） | 大（50M 量级） | **不需要装 .NET** |
| lite（framework-dependent） | 小（15M 量级） | 目标机器要装 **.NET 8 运行时**（装「ASP.NET Core Runtime」就够：https://dotnet.microsoft.com/download/dotnet/8.0） |

起服务用包里的启动脚本 —— 它自己认包形态，两种包同一条命令：

```bash
./deploy/start.sh                 # macOS / Linux
```

Windows 上跑 `deploy\start.cmd`（双击也行）。

脚本把参数原样透传给服务端：没配监听地址（`--urls`、`ASPNETCORE_URLS`、
`Kestrel:Endpoints`）时听 `http://127.0.0.1:5177`；有桌面时启动后会自动打开浏览器
（加 `--no-open` 不开；Linux 上没有 `DISPLAY` / `WAYLAND_DISPLAY` 时不会去开）。
服务器上常驻用下一节的 systemd。

**换端口的三种给法**（优先级从高到低）：命令行 `--urls http://127.0.0.1:5180`、
环境变量 `ASPNETCORE_URLS`、配置文件 `Kestrel:Endpoints`。
用 `dotnet run` 起时必须写成 `dotnet run -- --urls …` —— 不加 `--`，参数会被 `dotnet run` 吃掉，
服务照旧落在 5177（这多半就是「`--urls` 不生效」的来源）。

**不需要先 `cd` 到可执行文件目录**：观复按可执行文件所在目录解析 `wwwroot`，
从别的目录起（双击、脚本里先 `cd` 到别处、systemd 的 `WorkingDirectory`）页面样式一样正常。

**停**：`deploy/stop.sh`（macOS / Linux，`--port` 换端口）与 `deploy/stop.cmd`（Windows）
按监听端口找到进程，连整棵进程树一起收 —— `dotnet run` 会再起一个子进程跑真正的服务端，
关掉外层时子进程有时不跟着退，端口一直被占着就靠它兜底。

杀之前两个脚本都先看进程的命令行，**只停认得出是观复的**（`Guanfu.Web` / `guanfu-server`）；
别的程序（反代、别的服务）与看不清是谁的（别的用户或管理员身份起的）都不动。
同一个端口上既有观复又有别的程序时只停观复，结尾说明还留着谁。

- 端口上**没有观复**、只有别的程序（多半是端口给错了）→ 一个都不动，退出码 1；
- 端口上**看不清是谁**的进程还在 → 没法确认观复停了，退出码 1（换 `sudo` / 管理员身份再跑一次）；
- 强杀之后观复还在监听 → 照实报「没停成」，退出码 1；
- 观复停了、端口上还留着别的程序 → 退出码 0，结尾说明。

不想用脚本也行：自包含包直接跑 `./bin/guanfu-server/guanfu-server`，
lite 包跑 `dotnet bin/guanfu-server/Guanfu.Web.dll`。

### 2.2 放上去

```bash
sudo mkdir -p /opt/guanfu
sudo tar -xzf guanfu-linux-x64-*.tar.gz -C /opt/guanfu --strip-components=1
sudo mkdir -p /var/lib/guanfu
sudo useradd -r -d /var/lib/guanfu -s /usr/sbin/nologin guanfu || true
sudo chown -R guanfu:guanfu /var/lib/guanfu
```

`/var/lib/guanfu` 是**数据目录**（`GUANFU_HOME`）：库、文档原件、交付包、密钥、
运行日志、备份都在这儿。**换机就搬它**。

### 2.3 常驻运行

```bash
sudo cp /opt/guanfu/deploy/guanfu.service /etc/systemd/system/
sudo mkdir -p /etc/guanfu
sudo cp /opt/guanfu/deploy/env.example /etc/guanfu/env
sudo vi /etc/guanfu/env                    # 改这两行 ↓
sudo chmod 600 /etc/guanfu/env
sudo systemctl daemon-reload
sudo systemctl enable --now guanfu
journalctl -u guanfu -f
```

必须改的两行：

```ini
GUANFU_HOME=/var/lib/guanfu
Guanfu__AllowedHosts=guanfu.corp.internal          # 反代用的域名
```

> **lite 包要改 `ExecStart`**：随包发的单元指向的是自包含包的可执行文件
> （`/opt/guanfu/bin/guanfu-server/guanfu-server`）。装的是 lite 包时改成
> `ExecStart=/usr/bin/dotnet /opt/guanfu/bin/guanfu-server/Guanfu.Web.dll`
> （`dotnet` 的路径按本机实际位置改），并且这台机器上要装 .NET 8 运行时。

> **人工凭证**（owner 的钥匙）在启动横幅里打印（`journalctl -u guanfu` 里能看到），落在 `/var/lib/guanfu/.human-token`。
> 丢了就 `sudo cat /var/lib/guanfu/.human-token`（同一个，重启不变）。

---

## 三、给内网用（反向代理）

观复默认只听 `127.0.0.1`。对外暴露交给反代 —— TLS、证书、WebSocket 都归它。

```bash
sudo cp /opt/guanfu/deploy/nginx.conf /etc/nginx/conf.d/guanfu.conf
sudo vi /etc/nginx/conf.d/guanfu.conf       # 改 server_name 与证书路径
sudo nginx -t && sudo systemctl reload nginx
```

**三处必须对上**：

| 位置 | 要是什么 | 不对会怎样 |
|---|---|---|
| 反代 `server_name` | 团队访问的域名 | 访问不到 |
| `Guanfu__AllowedHosts` | 同一个域名（可带端口） | **Host 头被拒**（跨站与 DNS rebinding 的防线） |
| 反代 `proxy_set_header Host $host` | 保留原 Host | 同上 |

MCP 使用 Streamable HTTP，反代应关闭响应缓冲并允许长连接。浏览器的 Blazor 交互使用 WebSocket，反代需要转发 Upgrade。模板已配置这两种流量。

### 审计链头归档（强烈建议配）

```ini
Guanfu__AuditArchivePath=/var/lib/guanfu-audit/chain-head.txt
```

**必须在数据目录之外** —— 归档到数据目录里等于没归档（拿到库文件的人连归档一起改）。
启用时创建归档目录并授予服务用户写权限，目录也需要在 systemd 单元的 `ReadWritePaths` 里。归档文件单独备份。

---

## 四、身份怎么配

一个部署 = 一个团队。

| 谁 | 怎么进 | 在哪建 |
|---|---|---|
| **owner**（部署的人） | 人工凭证（启动横幅里那把） | 自动生成 |
| **成员**（人） | 账号 + 密码 → 成员会话 | 「成员」页签（owner 用人工凭证进） |
| **agent** | 凭证（`X-Guanfu-Token`） | 「访问凭证」页签或 `POST /api/credentials` |

首次内网安装时，用 owner 人工凭证调用 `POST /api/members`，填写 `userName`、`password`、`role: "Admin"`，建好账户再从浏览器登录。为每位开发者的 agent 分别签发凭证并选择它负责的项目。

要点：

- **凭证要绑成员** —— 签发时选「归属成员」。这样审计里才有「谁的人」，
  而且**停用成员 → 名下钥匙立刻作废**。
- 第一个成员建成**管理员**：管理员能分配任务给别人、能代批（代批要写理由）、看得到全部。
- 普通成员**只看得到自己的东西**（分派给自己的 + 自己认领的 + 还没分派的）。
- 创建首位成员后，浏览器访问业务页面须登录，REST 请求须带成员会话或 owner 人工凭证。
  MCP 使用 agent 凭证：请求头 `X-Guanfu-Token`（或 `Authorization: Bearer`）。客户端配置在「接入 agent」页
  按客户端复制（Claude Code / Codex / Cursor / ZCode / 其它 HTTP 客户端），把凭证位换成那把 token；
  只支持 stdio 的客户端不在支持范围内。部署人员也可显式用 owner 凭证操作 REST（`X-Guanfu-Human-Token`）。
- 刚装好、还没建成员也没发凭证时是**单人形态**：只有从服务器本机直接发出、且不带 `Origin` 的 `/mcp` 调用
  能免凭证（经反代进来的不算，所以内网里别人连不上）。建首位成员、发第一把凭证之后就是团队形态，`/mcp` 必须带凭证。
- 交付包只有在包内所有来源任务均可见时才会出现在普通成员的清单中。旧包缺少来源记录，
  由管理员或 owner 管理；只装着挂在迭代版本上的文档的包没有来源任务，同样是这个口径。
  管理员签发的有效分享链接可以直接下载。

部署验收用两个项目和独立的开发、项管账号。开发机用 HTTP 接入读取任务，
确认另一项目的任务和文档受限，再上报本地报告（开发机与观复同机时可直接给本地路径 `localPath`，否则把内容放进参数）。项管在自己的浏览器验收版本、打包和下载。
停用开发账号后检验旧会话和 agent 凭证，最后把备份导入新数据目录，重启并重新下载交付包。
本地自动化覆盖同一流程（`tests/e2e/team_e2e.py`）。

---

## 五、备份

| 什么 | 在哪 | 怎么备 |
|---|---|---|
| 库 + 文档 + 交付包 + 密钥 + 运行日志 | 数据目录 | 「工作区」页导出，或 `POST /api/workspace/export`（都要人工凭证）；换机也可以停服务后把整个数据目录拷走 |
| 审计链头 | `Guanfu__AuditArchivePath` | 单独备 |
| 配置 | `/etc/guanfu/env` | 手动 |

观复自己也会定时备份数据库（写在数据目录的 `backups/`），但那只是兜底 ——
**换机前请显式 export 一次**。

导出必须走服务（库要用 SQLite 的 `VACUUM INTO` 做一致性快照，边跑边复制会拿到撕裂的页）——
在「工作区」页点导出，或者：

```bash
# 导出目录由服务进程写入：放在数据目录之外、服务用户可写的地方
sudo mkdir -p /var/lib/guanfu-backup && sudo chown guanfu:guanfu /var/lib/guanfu-backup
curl -fsS -X POST http://127.0.0.1:5177/api/workspace/export \
  -H "X-Guanfu-Human-Token: $(sudo cat /var/lib/guanfu/.human-token)" \
  -H "Content-Type: application/json" \
  -d '{"targetDirectory":"/var/lib/guanfu-backup/manual"}'
```

systemd 单元开了 `ProtectSystem=strict` 与 `PrivateTmp=true`：导出目录要像审计归档目录那样加进单元的
`ReadWritePaths`（这里是 `ReadWritePaths=-/var/lib/guanfu-backup`），也别选 `/tmp` ——
那是服务自己的私有 `/tmp`，你在服务器上看不到。

---

## 六、升级

```bash
# 1. 备份（服务还开着时导出，要人工凭证；目录先建好并加进 ReadWritePaths，见「五、备份」）
TOKEN="$(sudo cat /var/lib/guanfu/.human-token)"
curl -fsS -X POST http://127.0.0.1:5177/api/workspace/export \
  -H "X-Guanfu-Human-Token: $TOKEN" -H "Content-Type: application/json" \
  -d "{\"targetDirectory\":\"/var/lib/guanfu-backup/$(date +%Y%m%d)\"}" -o /dev/null

# 2. 停
sudo systemctl stop guanfu

# 3. 换二进制（数据目录不动）
sudo tar -xzf guanfu-linux-x64-<新>.tar.gz -C /opt/guanfu --strip-components=1

# 4. 起
sudo systemctl start guanfu
journalctl -u guanfu -f
```

**库结构自动升级**：观复启动时按模型补齐缺的表与列（`SchemaUpgrader`），
不用手动跑迁移，也不会写手写清单。

回滚：把旧二进制放回去 + 换回备份里的数据。备份（导出目录）可以直接当数据目录用：
停服务，把 `GUANFU_HOME` 指到它（或把它拷回原数据目录的位置）再起。
注意这等于用备份覆盖现在的库，先确认你要回退到哪个时间点。

---

## 七、排障

| 现象 | 多半是 | 怎么办 |
|---|---|---|
| 装的是 lite 包，服务起不来（报找不到 .NET 运行时） | 这台机器没装 .NET 8 运行时 | 装「ASP.NET Core Runtime」（https://dotnet.microsoft.com/download/dotnet/8.0），或换自包含包 |
| 启动报「地址已在使用」 | 上一次的服务没退干净（`dotnet run` 留下的子进程最常见） | `deploy/stop.sh`（Windows `deploy\stop.cmd`）按端口收；`dotnet run` 起的服务别只关窗口 |
| 停服脚本报「不是观复，不动它」或「看不清它是谁」 | 端口上不是观复（端口给错了），或观复是别的用户 / 管理员身份起的 | 换成观复实际监听的端口；或者用 `sudo` / 管理员身份的终端再跑 —— 脚本只动命令行里是观复的进程 |
| 传了 `--urls` 还是落在 5177 | 用 `dotnet run` 起时没加 `--` | 写成 `dotnet run -- --urls http://127.0.0.1:5180`，或改用 `ASPNETCORE_URLS` |
| 终端里中文是乱码（Git Bash / 旧版 Windows 控制台） | 旧版本按本地代码页输出 | 升级到本版本：控制台输出已固定为 UTF-8 |
| 打开页面提示要人工凭证 | 远程访问 | 走反代；本机直接开就自动认 |
| 反代后 400 / 打不开 | Host 头不在 `AllowedHosts` | 加上域名（可带端口） |
| agent 连不上 `/mcp` | 服务地址、反代或凭证配置有误 | 查 nginx 配置与 `X-Guanfu-Token` |
| 只支持 stdio 的客户端接不上 | 没有 stdio 桥接了（命令行已于 2026-11-29 移除） | 换能直连 HTTP 的客户端；配置在「接入 agent」页按客户端复制 |
| agent 说「按本地路径收文件只在本机可用」 | agent 不在运行观复的那台机器上（或经过了反代） | 远程 agent 把文件内容放进 `content` / `contentBase64`；按路径收只给同一台机器上的直连调用 |
| 看不到别人的活 | 你是普通成员 | 这是隔离规则；管理员看得到全部 |
| 审批批不了别人的单子 | 同上 | 管理员可代批（要写理由） |
| 审计里没有「谁的人」 | 凭证没绑成员 | 重签一把并绑定 |
| 验哈希链报断裂 | 审计链头没归档，或数据目录被人动过 | 查归档文件对账 |
| 交付包下载不了 | 分享链接过期（默认 7 天）或被撤销 | 重新签发 |
| 库报「database is locked」 | 备份任务在跑 | 等一会儿；定时备份在数据目录 `backups/` |

日志：`journalctl -u guanfu -f`；应用自己的日志在数据目录的 `runs/`。

---

## 八、这套形态的边界（诚实清单）

- **MCP 凭证在签发时选择可访问项目**。单项目凭证可以直接用任务编号，多项目凭证可传 `projectId` 选择项目。Agent 可以看到授权项目的任务范围，成员登录时按个人范围过滤。
- **产出是 agent 自报的** —— 观复不数「改了哪些文件」，所以「这个任务改了哪些代码」
  在观复里查不到（那是 agent 自己客户端工具的事）。
- **审计链头归档的可靠性归部署方** —— 观复挡不住「拿到归档文件的人一起改」。
- **一个部署 = 一个团队** —— 多团队（多租户）还没做，商业化时补。
