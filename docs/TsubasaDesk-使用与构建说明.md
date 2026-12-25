# Tsubasa Desk 0.7.0

一个面向 Windows 的轻量 Yamabiko 桌面客户端。界面使用 WPF 重建，网络核心直接使用上游 `yamabiko.exe`，没有重写协议，也没有捆绑旧版 Yamabiko GUI。

![Tsubasa Desk 界面预览](TsubasaDesk-preview.png)

<p align="center"><img src="TsubasaDesk-light.png" width="640" alt="Tsubasa Desk 浅色主题界面"></p>

<p align="center"><img src="TsubasaDesk-engine-update.png" width="360" alt="设置中的连接核心更新检查"></p>

## 直接使用

1. 将 `dist/TsubasaDesk-win-x64.zip` 完整解压到一个可写的目录，例如 `D:\Apps\TsubasaDesk\`。
2. 双击 `TsubasaDesk.exe`。程序自带 .NET 运行时，不需要另装 .NET，也不需要管理员权限。
3. 点击「导入分享链接」或「手动配置节点」。可粘贴官方客户端／服务端生成的 `tsubasa://密码@服务器:端口?参数#名称` 节点链接，也可继续使用 `tsubasa://import/v1/...` 备份链接；确认解析结果后导入。
4. 在左侧选择节点，点击「连接节点」。核心启动并完成握手后，界面会显示「加密隧道已连通」。节点的「自动配置系统代理」默认开启，此时当前 Windows 用户的系统代理会自动指向本次连接的本地 HTTP 代理，浏览器等遵循系统代理的应用可以直接上网。分流设置中的「绕过大陆」也默认开启：Google、GitHub 等境外站点走节点出口，国内站点、私有地址以及规则命中的国内 IP 直连。关闭自动系统代理后，可手动将软件指向界面显示的本地 SOCKS5 / HTTP 地址（默认 `127.0.0.1:1080`）。
5. 点击「断开连接」会停止核心、恢复连接前的 Windows 系统代理设置，并清除本次连接生成的临时运行配置。
6. 点击右上角齿轮打开「设置」，可调整外观主题、断线自动重连、开机自启动、开机自动连接和关闭主窗口时的行为，修改即时生效并保存在本机。断线自动重连默认开启；开启「开机自启动」后可再开启「开机自动连接」，登录 Windows 后会自动连接上次选择的节点并隐藏到系统托盘。
7. 设置中的「连接核心」可检查官方 Yamabiko 稳定版。发现更新时按「下载并校验」获取官方 Windows 核心包；SHA-256、官方发布摘要、包内版本和必要文件均通过后才显示「安装更新」。安装前若正在连接会先确认断开并恢复系统代理，安装后主动保持断开，下次连接使用新核心。旧核心会保留，可用「回滚」在已装版本与随客户端提供的版本之间切换；回滚不会修改节点、密码或远端服务器。
8. 顶部「一键诊断」会检查核心、加密隧道、本地代理可达性、系统代理、网络接口和自动重连状态，生成脱敏报告并自动保存到数据目录的 `diagnostics\`；支持复制、另存为文本和打开报告目录。托盘右键菜单可查看状态、连接/断开，并直接切换节点。

请保留整个程序目录。`TsubasaDesk.exe` 依赖同目录的 WPF 原生库和 `engine\yamabiko.exe`、`engine\wintun.dll`，不能只复制单独的 EXE。发布包不包含旧版客户端目录里的配置、节点、密码或日志。

## 已实现的功能

- **官方节点链接导入**：解析官方客户端／服务端 `tsubasa://` 直接节点链接。支持 `transport=udp|tcp`、`obfs=tls|none`、`look=quic`（UDP + `look-name=<sni>`）、`look=tls`（TCP + `look-name=<sni>`）、普通 TCP 的真实 TLS `tcp-sni=<sni>`、客户端隧道 IPv4 CIDR（`ip=`，可带 IPv6 逗号项）、百分号编码的密码与节点名，以及聊天软件折行的链接。解析后按真实传输配置生成 TOML，不再把使用 `look` 的节点错误叠加为普通 TLS 混淆。
- **兼容备份链接**：继续解析 `tsubasa://import/v1/` Base64 JSON 分享链接；复制节点仍导出这种格式，以保留 FEC、MTU、DNS 等桌面端高级参数。
- **手动配置**：节点名、多个入口（每行一个）、密码、UDP/TCP、FEC、普通 TLS 混淆与混淆前缀、分组大小及并发路径等。使用官方 QUIC/TLS 伪装时界面会说明伪装类型并锁定冲突的 TLS 混淆开关；编辑已有节点时不会删除伪装字段或擅自改写混淆前缀。
- **节点管理**：选择、编辑、重命名、复制备份链接、删除；切换和变更即时保存。多入口节点作为同一个节点导入。
- **本地加密存储**：节点库采用 Windows DPAPI（当前用户）加密后写入磁盘，文件头为 `TSD1`。复制节点库到其他 Windows 账户或电脑不能直接解密。分享链接本身只是 Base64 编码、并非加密，请像保护密码一样保管链接。
- **连接监督**：以独立子进程启动并监控 Yamabiko 3.10.34。界面只在核心报告运行状态后显示「核心 v310.34」；只在加密会话就绪（`secured=true`）后显示可用代理地址。握手阶段会明确显示等待态，不会把尚未监听的地址冒充为可用代理。
- **连接核心更新与回滚**：固定查询上游 `AFK-in-RL/yamabiko` 的正式 Release，识别 `yamabiko-<版本>-windows-amd64.zip` 与 `SHA256SUMS-<版本>`，只接受官方域名 HTTPS 重定向。下载时限制元数据、校验文件、压缩包及可执行文件体积，核对 GitHub 资产摘要和 SHA256SUMS，再将白名单载荷（核心、Wintun、许可证及说明）提取到隔离目录并用核心自身 `-version` 复核。下载或校验失败不修改当前版本；切换只在用户确认后执行，已有连接会先安全断开。旧版本保留，支持失败后的重试、首装后的回滚及再次切换。该功能只升级随客户端使用的连接核心，不会更新 `TsubasaDesk.exe` 本身，也不会替换节点或系统代理设置。
- **自动系统代理**：仅在实际连接期间、核心就绪后接管当前用户的 Windows 系统代理（WinINET/Internet Settings），不对其他用户或需要管理员权限的系统范围做修改。连接前备份原代理开关、服务器、绕过列表和自动配置脚本项；本地地址默认绕过代理。
- **断线自动重连**：默认开启。监听 Windows 网络可用性/地址变化和系统睡眠恢复事件，并每 10 秒经本地代理做一次端到端 HTTPS 健康检查。核心异常退出、网络切换、睡眠唤醒、启动/握手超过 30 秒或健康检查连续 3 次失败时，自动重建当前所选节点连接；按 2/5/10 秒退避，每轮最多 3 次，稳定运行 30 秒后重置计数。手动断开、切换节点或退出不会触发；重连过程中同样遵守自动系统代理的备份/恢复与干净清理。健康探测使用 `https://www.gstatic.com/generate_204` 和 `https://cp.cloudflare.com/generate_204`。
- **开机自动连接与托盘切换节点**：开机自启动的注册命令携带 `--autostart` 参数；开启「开机自动连接」后，由此方式启动时会自动连接上次选择的节点并隐藏到 Windows 通知区域（无可用节点时保持窗口显示）。托盘右键菜单显示当前状态，可直接连接/断开、逐节点勾选切换、显示主窗口或退出；连接中从托盘选择其他节点会走与主界面一致的安全切换流程。
- **一键诊断与脱敏报告**：采集应用版本、主题与启动设置、核心文件/版本、引擎阶段、隧道安全状态、延迟/丢包/流量、本地代理端口可达性、智能分流、系统代理接管状态、活动网络接口类型以及自动重连计数，并附最近 160 行运行日志。报告对节点名称、入口/隧道地址、SNI、密码、分享链接、GitHub token、公网 IP 和 Windows 用户名等做二次脱敏后再写入数据目录 `diagnostics\TsubasaDesk-diagnostics-<时间>.txt`。
- **绕过大陆智能分流**：规则表内置于程序，不联网更新。参考本机 v2rayN 生成的白名单与 `geosite:google`、`geosite:cn`、`geosite:private`、`geoip:cn`、`geoip:private` 及所用规则集中的直连 DNS 名单。域名先于 IP 分类：Google 命中优先代理，直连名单命中直接连接，其余（包括未知域名和未命中境外 IP）默认经 Yamabiko 隧道。代理域名不在本机解析，由远端出口处理。
- **本地混合入口**：客户端在 `127.0.0.1` 提供带分流的 SOCKS5 / HTTP 代理，支持 SOCKS5 `TCP CONNECT`、HTTP `CONNECT` 及普通 HTTP 代理请求；应用无需理解规则。可在界面关闭「绕过大陆」以使用单出口纯隧道。统计直连、隧道代理和失败次数，停止时写入日志。
- **安全恢复**：断开、连接失败回滚或正常退出时恢复原设置。若期间其他程序修改了系统代理，客户端会保留新设置并在日志中提示，不用旧备份覆盖；若异常退出后遗留备份，下次启动会重试恢复。恢复失败时会保留备份供后续重试，并在界面和日志中提示。
- **运行日志**：在界面打开「运行日志」可实时查看连接阶段、核心输出、代理接管/恢复和异常原因，支持刷新、打开日志目录与复制全部日志。日志按行脱敏明显密码、令牌等字段，但节点凭据或分享链接仍应视为敏感信息，请勿随意公开完整日志。
- **可靠启停**：防止重复启动，异步停止核心，退出应用时清理子进程和临时配置。二进制缺失、配置非法、核心异常退出等均显示在界面中，可重新连接或编辑配置。
- **外观主题**：默认使用深色主题，也可在「设置」中即时切换为浅色主题；主界面、设置面板、提示与对话框会同步换肤，兼顾暗光与日间环境下的可读性。
- **开机自启动**：可在「设置」中开启或关闭，仅针对当前 Windows 用户，默认关闭。优先写入当前用户的 Windows 启动项；如果当前账户对启动项的访问受策略限制，会自动改用当前用户「启动」文件夹中的 Tsubasa Desk 快捷方式（参数 `--autostart`），并在设置面板给出结果提示。关闭时会撤销本程序的启动项或快捷方式。从源码或隔离目录运行时，开启自启动会指向该正在运行的 EXE 路径。开启自启动后可进一步开启「开机自动连接」；关闭自启动会同时关闭该选项。
- **关闭行为**：可选择关闭主窗口时「最小化窗口」（默认）或「直接退出」。最小化后程序和隧道保持运行，可从任务栏恢复；选择直接退出会停止正在运行的连接、恢复系统代理并清理临时运行配置。点击「断开连接」仍然只断开网络，不退出应用。
- **界面**：深色与浅色主题、可拖动标题栏、最小化/最大化、节点列表、延迟、丢包、上下行流量、核心状态及提示消息；设置窗口采用清晰的卡片分组、自绘单选与开关控件。
- **统一品牌**：采用正式的产品标志，覆盖侧栏、空状态、导入与编辑窗口、应用内窗口图标以及可执行文件图标。

当前版本每次连接一个节点，可选择自动配置当前用户系统代理或仅使用本地代理。智能分流作用于本地混合代理入口，不是全局透明代理或 TUN 全局接管：不遵循 Windows 代理设置的程序、其他 Windows 用户和多数系统服务不会自动走隧道，需要时为这些程序配置本地 SOCKS5 / HTTP 代理。入口仅转发 TCP，不提供 SOCKS5 UDP ASSOCIATE；不走代理的 UDP/QUIC 流量可能由应用自行回退到 TCP。分流结果取决于目标主机名或 IP 是否命中内置规则，直连站点是否可达取决于本机网络；需要访问受限站点时可关闭「绕过大陆」。本版本不导入旧版 Yamabiko 已保存的配置；旧客户端及其节点不受影响。

## 数据存放位置

默认数据目录为 `%LOCALAPPDATA%\TsubasaDesk`：节点库位于 `profiles.dat`，界面偏好位于 `settings.json`（主题、开机自启动、开机自动连接、断线自动重连与关闭行为，均为非敏感本机设置），连接时临时文件位于 `runtime` 子目录，运行日志位于 `logs\app.log`，自动保存的脱敏诊断报告位于 `diagnostics\`。核心更新的隔离暂存与临时下载位于数据目录的 `updates\engine`；安装后的核心位于程序目录的 `engine\versions\<版本>`，由 `engine\active.txt` 与 `engine\previous.txt` 选择，随客户端提供的原始核心保持在 `engine` 不覆盖。若默认目录不可写，程序回退到自身目录的 `UserData`。系统代理接管前的备份保存在数据目录中；应用会自行管理，请勿把测试用备份或节点库复制到日常数据目录。

开机自启动优先使用 `HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run` 下名为 `TsubasaDesk` 的当前用户启动项；若权限受限而改用启动文件夹，则只创建和管理 `%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup\TsubasaDesk.lnk`，不会改动该文件夹中的其他快捷方式。两者都不涉及管理员权限或全机范围设置。

开发和测试时可用环境变量 `TSUBASA_DESK_DATA_DIR` 指向独立目录，将测试节点库与日常使用的节点库隔离。

## 发布包结构

`dist/TsubasaDesk-win-x64/` 是自包含的 Windows x64 便携版：

| 路径 | 用途 |
| --- | --- |
| `TsubasaDesk.exe` | 客户端主程序 |
| `D3DCompiler_47_cor3.dll`、`PenImc_cor3.dll`、`PresentationNative_cor3.dll`、`vcruntime140_cor3.dll`、`wpfgfx_cor3.dll` | WPF / .NET 原生运行库，与原程序放在同一目录 |
| `engine/yamabiko.exe` | 上游 Yamabiko 3.10.34 核心 |
| `engine/wintun.dll` | 上游核心使用的虚拟网卡驱动库 |
| `engine/LICENSE`、`engine/NOTICE`、`engine/README.md`、`engine/THIRD-PARTY-LICENSES.txt` | 上游许可证与说明 |

最终发布采用压缩的托管单文件，但不把原生库塞入需要解压到临时目录的自解压包。因此在 `%TEMP%` 不可写的受限桌面上也能从最终目录直接启动。

## 从源码构建

需要 Windows x64 与 .NET 8 SDK。项目源码位于 `src/`：

- `src/TsubasaDesk.Core`：节点模型、分享链接编解码、DPAPI 存储、Yamabiko TOML 生成、进程监督、系统代理管理、日志脱敏、本地分流代理及官方核心更新校验与版本切换。
- `src/TsubasaDesk.App`：WPF 界面、MVVM、转换器及运行日志窗口。
- `src/TsubasaDesk.Tests`：xUnit 自动化测试。
- `third_party/yamabiko`：固定版本的 Yamabiko 3.10.34 及许可证。
- `branding` 与 `scripts/generate-brand-assets.py`：1024 × 1024 原始标志、生成的圆角透明 PNG 和多尺寸 Windows ICO。
- `scripts/update-routing-data.py` 与 `src/TsubasaDesk.Core/Routing/routing-data.tsv.gz`：从 v2fly 格式的 `geosite.dat`、`geoip-only-cn-private.dat` 提取并压缩内置的白名单规则。

在仓库根目录执行：

```powershell
dotnet test src\TsubasaDesk.Tests\TsubasaDesk.Tests.csproj -c Release --nologo

dotnet publish src\TsubasaDesk.App\TsubasaDesk.App.csproj -c Release -r win-x64 `
  --self-contained true -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=false `
  -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false `
  -o dist\TsubasaDesk-win-x64 --nologo
```

项目文件的发布后目标会把 `engine` 载荷再次同步到发布目录，避免不同 SDK 的单文件打包策略遗漏外部核心。重新发布后，再把发布目录压缩为 ZIP。

产品标志已嵌入程序集并设置为应用程序图标。需要重新生成派生素材时，在仓库根目录执行：

```powershell
python scripts\generate-brand-assets.py
```

脚本使用 Pillow，以 `branding/logo-original.jpg` 为唯一原始稿，输出 `branding/logo.png`、`branding/logo.ico`，并同步到 `src/TsubasaDesk.App/Assets/`。

## 验证范围与说明

- Release 自动化测试 190 项：在原有分享链接往返与非法输入、TOML 生成与混淆前缀保留、DPAPI/篡改处理、节点库事务回滚、节点去重/切换、真实 Yamabiko 子进程启停、系统代理接管/恢复、外部修改保护、崩溃备份恢复、日志文件与脱敏、嵌入式规则优先级、直连/代理统计、SOCKS5 分流、HTTP 普通转发与 `CONNECT`、畸形请求处理、主题/关闭行为偏好、开机自启动与核心更新测试之外，新增退避策略/尝试上限与健康失败阈值、经本地 HTTP 代理的隧道健康探测（204 成功、非 2xx 回退下一端点、全部失败）、诊断报告脱敏（节点名/地址/SNI、密码、分享链接、GitHub token、公网 IP、Windows 用户名）以及 `--autostart` 启动参数与快捷方式参数校验，并保留官方节点链接解析、QUIC/TLS 伪装、真实 Yamabiko 310.34 配置接受等测试。
- 使用隔离测试节点库实测：真实 Yamabiko 310.34 核心启动后，智能分流前端监听 `127.0.0.1:1080`，核心后端仅监听回环随机端口；通过前端访问百度与 Google 均返回 `HTTP 200`，Google、GitHub、出口 IP 查询经隧道，查询到的出口 IP 为节点公网地址；界面显示隧道流量增长。断开后日志记录分流统计，本地代理停止，核心退出，原系统代理开关恢复为关闭。测试节点使用隔离的开发配置，交付包不包含任何真实节点、密码、密钥或测试数据。
- 主题、开机自启动与关闭行为使用独立的数据目录、临时启动文件夹和临时快捷方式实测：深色与浅色主题即时切换并持久化；受限会话中回退创建的快捷方式可读取、可撤销，退出时删除；重新启动后三项设置恢复为上次保存值，关闭主窗口的「最小化」和「直接退出」均符合预期。上述界面验证使用调试构建，与最终发布包的 Release 构建共用同一套源码；发布包经另行的构建与启动检查。
- v0.7.0 使用隔离数据目录和合成测试节点实测：设置面板可切换断线自动重连、开机自启动与开机自动连接并写入 `settings.json`；启动快捷方式带有 `--autostart` 参数；以 `--autostart` 启动后窗口隐藏到托盘并自动连接所选节点；模拟电源恢复事件触发第 1 次自动重连，连续终止测试核心后按 5 秒、10 秒退避重试并在 3 次后停止，手动断开后不再自动连接；一键诊断窗口自动生成并保存脱敏报告。真实节点的日常连接、节点库与系统代理不受隔离测试影响。
- 当前只支持 Windows 10/11 x64。系统代理仅作用于当前用户及其遵循系统代理的应用；不提供全局 TUN 接管、系统服务级代理或 UDP 透明转发。规则是随版本发布的离线快照，不保证覆盖所有地域 CDN 或未来新增域名。
- 官方 `tsubasa://` 导入当前支持使用 UDP/TCP、QUIC/TLS 流量伪装、普通 TLS 混淆或 `tcp-sni` 的单客户端直连节点。依赖 WinDivert 的 `faketcp`/`faketcp-auto`、中继 `via`、纯 IPv6 内网地址，以及多客户端服务器生成的网络/广播地址（如 `10.9.0.0/24`）会明确报错而不导入。官方节点在线握手和实际出口仍取决于节点凭据、服务器可达性和本机网络；自动化测试只验证解析、配置生成、核心接受配置，不验证第三方节点的可用性。
- 本版本未做代码签名，Windows SmartScreen 可能提示未知发布者；可从正式签名构建分发。
