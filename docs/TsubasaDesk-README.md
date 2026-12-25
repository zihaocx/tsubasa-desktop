<div align="center">
  <img src="branding/logo.png" width="144" height="144" alt="Tsubasa Desk 产品标志">
  <h1>Tsubasa Desk</h1>
  <p>面向 Windows 的轻量、私密、原生体验的 Yamabiko 桌面客户端。</p>
</div>

![Tsubasa Desk 界面预览](docs/TsubasaDesk-preview.png)

<p align="center"><img src="docs/TsubasaDesk-engine-update.png" width="360" alt="设置中的连接核心更新检查"></p>

## 简介

Tsubasa Desk 使用 **WPF / .NET 8** 重新构建 Windows 桌面体验。网络核心直接启动并监督上游 `yamabiko.exe`，没有重写传输协议，也没有捆绑旧版 Yamabiko GUI。界面中的节点库由当前 Windows 账户的 DPAPI 加密保存。启动连接后，客户端既提供本地 SOCKS5 / HTTP 代理，也可以自动为当前 Windows 用户接管系统代理；默认的内置「绕过大陆」规则让国内及私有地址直连，其余境外流量走加密隧道。

> 当前版本为 `0.7.0`。系统代理只影响遵循 Windows 当前用户代理设置的应用，不是全局透明代理；不修改其他 Windows 用户的设置，也不更改系统默认路由或 DNS。本项目是独立的第三方桌面界面，不是 Yamabiko 官方发行版。

## 功能

- **导入官方节点链接**：直接粘贴官方客户端／服务端生成的 `tsubasa://密码@服务器:端口?参数#名称` 节点链接，无需先转换成其他格式。支持 `udp`、`tcp`、TLS 混淆，以及 `look=quic`（QUIC 流量伪装）、`look=tls`（真实 TLS 伪装）、`sni`、客户端隧道地址 `ip`、百分号编码密码、IPv6 入口和多行断行链接。节点名、入口、传输、伪装、FEC 与保护方式会在确认导入前展示。
- **兼容原有分享链接**：继续支持本客户端 `tsubasa://import/v1/…` 节点备份格式，密码不会显示在预览中。复制节点仍导出这种包含更多高级参数的备份格式。
- **手动配置节点**：支持节点名称、多个入口（每行一个）、访问密码、UDP/TCP 传输、FEC、TLS 混淆、混淆前缀、分组大小与并发路径等参数；使用官方 QUIC/TLS 流量伪装时会锁定冲突的 TLS 混淆开关并保留原配置。
- **管理本机节点**：选择、编辑、重命名、复制分享链接、删除；多个入口可作为一个节点保存。
- **Windows 凭据保护**：节点库使用当前用户的 DPAPI 加密后再写入磁盘，文件头为 `TSD1`。分享链接只是 Base64 编码，并非加密。
- **真实核心监督**：独立子进程运行 Yamabiko `3.10.34`，仅在核心报告 `secured=true` 后呈现本地代理地址，不会把尚未就绪的端口当作可用代理。
- **连接核心更新与回滚**：在「设置 → 连接核心」检查上游 `AFK-in-RL/yamabiko` 的官方稳定版；只识别 Windows 核心包和校验文件，校验 SHA-256、发布摘要、包内版本与必要载荷后才允许安装。安装前请求确认，有活动连接时先断开并恢复代理；安装后保持断开，下次连接使用新核心。旧核心保留，可回滚并再次切换；不修改节点、凭据或代理设置，也不更新桌面程序本身。只支持 `yamabiko-<版本>-windows-amd64.zip` 布局，不支持的发布布局会被拒绝。
- **连接中无缝切换节点**：保持连接时选中另一节点，会自动关闭旧节点核心与本地代理，再以新节点重建加密通道并刷新延迟、流量、配置详情和系统代理。连续切换只落到最后选中的节点；切换期间也可安全断开。
- **自动系统代理**：节点默认开启「自动配置系统代理」。隧道就绪后，将当前用户的 Windows 代理指向本次连接的本地 HTTP 入口，并设置本地地址绕过列表；无需手动填写代理端口。
- **断线自动重连（默认开启）**：监听网络可用性/地址变化和睡眠恢复事件，并每 10 秒经本地代理做一次端到端 HTTPS 健康检查。核心异常退出、网络切换、睡眠唤醒、启动/握手超过 30 秒或健康检查连续 3 次失败时，自动重建当前节点连接；重试按 2/5/10 秒退避，每轮最多 3 次，稳定运行 30 秒后重置计数。手动断开不会触发自动重连；同一套重连逻辑也可在设置中关闭。
- **开机自动连接与托盘直接切换节点**：开启「开机自启动」后可再开启「开机自动连接」；通过 Windows 启动项登录时会自动连接上次选择的节点并隐藏到通知区域。托盘右键菜单实时显示状态，可直接连接/断开、在节点之间切换（连接中切换会重建隧道）、显示主窗口或退出。
- **一键诊断与脱敏报告**：顶部「一键诊断」检查核心文件/版本、隧道安全性、本地代理是否可连接、系统代理状态、网络接口和自动重连状态，生成脱敏文本报告并保存到数据目录的 `diagnostics\`。报告支持重新诊断、复制和另存；会隐藏节点名称、节点地址/SNI、密码、分享链接、GitHub token、公网 IP 和 Windows 用户名。
- **绕过大陆智能分流（默认开启）**：离线嵌入式规则参考 v2rayN 的白名单策略，使用 `geosite:google`、`geosite:cn`、`geosite:private`、`geoip:cn`、`geoip:private` 及所用规则集中显式列出的直连 DNS。Google 优先走隧道；命中直连规则的域名和 IP 在本机直接连接；其余域名、境外 IP 与未知目标默认走隧道，由远端出口解析代理域名。规则无需联网下载。
- **本地混合代理**：分流在仅监听 `127.0.0.1` 的 SOCKS5 / HTTP 入口完成，支持 SOCKS5 `CONNECT`、HTTP `CONNECT` 和普通 HTTP 转发。直连目标不会进入加密隧道，走代理的目标交给 Yamabiko 远端出口；可在界面关闭「绕过大陆」以恢复单出口模式。
- **安全恢复**：接管前备份原有代理设置，断开连接、连接失败回滚或正常退出时恢复。若连接期间代理设置被其他程序改写，不会盲目覆盖新设置；异常退出后的备份也可用于恢复。
- **实时运行日志**：在「运行日志」窗口查看核心输出、连接阶段、系统代理接管/恢复与错误信息，支持刷新、打开日志目录和复制全部日志。日志写入本地文件并按行脱敏密码、令牌等敏感字段，但分享链接本身仍可能包含节点凭据，请勿公开日志或分享链接。
- **可靠性**：防止重复连接，异步停止核心，退出时清理子进程和临时运行配置；缺失核心、配置错误或异常退出会在界面中提示。
- **完整桌面体验**：深色响应式仪表盘、节点列表、延迟/丢包/流量状态、提示消息、最小化/最大化及键盘操作。最小化或关闭主窗口时可隐藏到 Windows 通知区域并保持连接；左键单击托盘图标恢复窗口，右键菜单可直接切换节点、连接/断开、显示主窗口或彻底退出。

## 下载与使用

从 [GitHub Releases](https://github.com/zihaocx/tsubasa-desktop/releases/latest) 下载 `TsubasaDesk-win-x64.zip`：

1. **完整解压**压缩包到可写的目录，例如 `D:\Apps\TsubasaDesk\`。不要只复制单独的 EXE，`engine\` 目录及同目录的原生库必须保留。
2. 双击 `TsubasaDesk.exe`。发布包是 Windows 10/11 x64 自包含版本，不需要另装 .NET，也不需要管理员权限。
3. 点击「导入分享链接」或「手动配置节点」，保存自己的节点。导入自己的订阅或服务器信息不会上传到本项目。
4. 选中节点并点击「连接节点」。当界面显示「加密隧道已连通」后，默认会自动配置 Windows 系统代理，浏览器等遵循系统代理的程序即可使用；「绕过大陆」默认开启，Google、GitHub 等境外站点走节点出口，百度、国内站点及私有地址直接连接。若关闭了「自动配置系统代理」，可手动将软件指向界面显示的本地 SOCKS5 / HTTP 地址（默认 `127.0.0.1:1080`）。连接期间切换左侧节点会自动重建到新节点的隧道；需要彻底退出时使用窗口「×」或托盘右键菜单中的退出（取决于关闭行为设置）。
5. 点击「断开连接」会停止核心、恢复连接前的系统代理设置并删除本次生成的临时运行配置。也可在「运行日志」中查看连接与代理状态。
6. 顶部「一键诊断」会检查连接、核心、本地代理、系统代理与网络环境，并直接显示和保存脱敏报告；可复制报告、另存为文本或打开诊断目录。
7. 在「设置」中可关闭断线自动重连（默认开启）；开启「开机自启动」后可进一步开启「开机自动连接」，登录后自动连接上次节点并隐藏到系统托盘。托盘右键可直接切换节点。

默认节点库保存在 `%LOCALAPPDATA%\TsubasaDesk\profiles.dat`，临时运行文件位于其下的 `runtime` 目录，日志位于 `logs\app.log`，脱敏诊断报告位于 `diagnostics\`。核心更新的隔离暂存与临时下载位于该数据目录的 `updates\engine`；安装后的核心位于程序目录的 `engine\versions\<版本>`，原始核心保留在 `engine`，不覆盖。如果该位置不可写，程序会回退到自身目录的 `UserData`。开发或测试时可以用 `TSUBASA_DESK_DATA_DIR` 指向隔离目录。

发布包不包含任何真实服务器、用户名、密码、旧客户端配置或旧客户端节点。

## 从源码构建

环境要求：Windows x64、.NET 8 SDK。仓库固定了可再分发的 Yamabiko `3.10.34` 核心及其许可证。

```powershell
# 运行自动化测试
dotnet test src\TsubasaDesk.Tests\TsubasaDesk.Tests.csproj -c Release --nologo

# 构建自包含便携版
dotnet publish src\TsubasaDesk.App\TsubasaDesk.App.csproj -c Release -r win-x64 `
  --self-contained true -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=false `
  -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false `
  -o dist\TsubasaDesk-win-x64 --nologo
```

发布后的 `CopyBundledEngineToPublishDir` MSBuild 目标会确保 `engine\` 中的核心、`wintun.dll` 和许可证完整出现在输出目录。随后可将整个 `dist\TsubasaDesk-win-x64` 压缩为 ZIP。

详细说明见 [使用与构建说明](docs/TsubasaDesk-使用与构建说明.md)。

## 项目结构

```text
.
├─ src/
│  ├─ TsubasaDesk.App/     WPF 界面、MVVM、主题、图标资源与交互窗口
│  ├─ TsubasaDesk.Core/    节点模型、分享链接、DPAPI 存储、TOML 生成、核心监督与本地分流代理
│  └─ TsubasaDesk.Tests/   xUnit 自动化测试
├─ third_party/yamabiko/   固定的 Yamabiko 3.10.34 核心及其许可证
├─ branding/               产品标志原始稿、透明 PNG 与多尺寸 ICO
├─ scripts/                品牌图标与离线分流数据生成脚本
└─ docs/                   使用说明与界面预览
```

## 品牌与图标

产品标志位于 `branding/`。`branding/logo-original.jpg` 是用户提供的 1024 × 1024 原始稿；`logo.png` 与 `logo.ico` 由 `scripts/generate-brand-assets.py`（需要 Pillow）生成，并同步到应用资源。标志已用于仪表盘侧栏、空节点引导、导入/编辑窗口、应用内窗口图标及 EXE 关联图标。

```powershell
python scripts\generate-brand-assets.py
```

## 测试与已知边界

- Release 自动化测试共 190 项，新增覆盖断线自动重连的退避/尝试上限与健康失败阈值、经本地 HTTP 代理的隧道健康探测（含端点回退与全部失败）、诊断报告脱敏（节点名称/地址/SNI、密码、分享链接、GitHub token、公网 IP、Windows 用户名）以及开机自动启动参数。原有测试继续覆盖官方节点链接解析、QUIC/TLS 伪装、TOML 生成、真实 Yamabiko 310.34 配置接受、分享链接往返、DPAPI、节点管理、系统代理恢复、智能分流、核心更新校验与回滚等。
- 已使用隔离测试节点库实测：Yamabiko 310.34 核心与本地混合代理就绪、Google / GitHub 经隧道返回、百度经直连返回、经代理查询出口 IP 为节点公网地址，以及断开后代理停止且恢复原系统代理开关。分流按目标域名或 IP 决定；直连站点能否访问仍取决于本机网络。
- 界面和核心均有自动化覆盖，但**尚未进行代码签名**，Windows SmartScreen 可能显示未知发布者提示。
- v0.7.0 的自动重连、开机自动连接、托盘节点切换与一键诊断已使用隔离数据目录和模拟节点完成实测；健康探测目标依赖出口网络可访问 gstatic/cloudflare 的 204 检测地址。若节点网络本身屏蔽这两个检测地址，健康检查会判为失败并触发重连。
- 当前只支持 Windows x64。自动配置的是当前用户的 Windows 系统代理；忽略系统代理的程序需要单独配置 SOCKS5 / HTTP 代理，其他用户或系统服务不会自动走隧道。本地混合代理转发 TCP，不提供 SOCKS5 UDP ASSOCIATE 或透明接管；不走代理的 QUIC/UDP 流量可能由应用自行回退到 TCP。不导入旧版 Yamabiko 已保存的配置，也不修改旧客户端数据。
- 官方链接中依赖 WinDivert 的 `faketcp` / `faketcp-auto`、中继链 `via`、纯 IPv6 内网地址，以及多客户端服务器下发的网络地址（如 `10.9.0.0/24`）暂不支持，会给出明确原因而不会以错误参数启动连接。官方节点必须可达，客户端不会在测试中连接真实节点。

## 上游与许可

Yamabiko 网络核心及随附运行库来自 [AFK-in-RL/tsubasa](https://github.com/AFK-in-RL/tsubasa)。`third_party/yamabiko/LICENSE` 为 **PolyForm Noncommercial License 1.0.0**，`third_party/yamabiko/NOTICE` 包含 Required Notice，`third_party/yamabiko/THIRD-PARTY-LICENSES.txt` 列出 Go 运行时及其他依赖的许可。使用、分发或商业部署本项目前，请阅读并遵守这些上游条款；需要商业授权时请联系 Yamabiko 权利人。

Tsubasa Desk 的界面与桌面端集成代码为本仓库自有实现，未声明额外许可。产品名称、标志与上游组件权益归各自权利人所有。
