# Tsubasa Desk v1.0 系列升级范围与验收记录

> 当前已发布版本：**v1.1.4**（内置核心跟进到官方 Yamabiko 314.75，2027-01-02 发布）；上一发布版本：**v1.1.3**（2026-12-31）。数据源核对到 2027-01-02：官方 Yamabiko／tsubasa **v314.75**，Android 仓库 **v1.0.22**。
> 本轮以 v0.10.0 为基础，继续使用官方 `yamabiko.exe` 和官方 Wintun，不重写传输协议。

## 已完成

### v1.1.4 内置核心跟进到 Yamabiko 314.75

- 官方 Yamabiko／tsubasa 于 2027-01-02 发布 **v314.75**。Windows 包 `yamabiko-314.75-windows-amd64.zip` 为 22,808,727 字节，SHA-256 `7a5b782190d986ff0327926aedd299719756c9d2d1ce0ce25b35536e96e31361`（与官方 `SHA256SUMS-314.75` 核对一致）；`yamabiko.exe` 为 19,905,536 字节，SHA-256 `022e7bd2dc24b80051c9ba87a4a74a359de65f4355a0bcdf91d9caf7eac4a94c`，`-version` 为 314.75。`wintun.dll`、`LICENSE`、`NOTICE`、`THIRD-PARTY-LICENSES.txt` 与旧包一致。
- 更新 `third_party/yamabiko` 的运行时载荷/说明/示例和 `EngineCompatibility.BundledVersion=314.75`；App/Core/设置版本为 **1.1.4**。不引入官方 GUI/Flutter/Android 包；不启用上游 314 新增的广告过滤、Lanes、应用分流等未接入 UI 的功能，也不改 FEC/route/TUN/Fake-TCP 配置生成。
- 验证：用户关闭 TUN 后 Release 自动化 **278 项通过**，Debug/Release 构建 **0 警告**。`EngineUpdateService` 对真实官方 Release 完成 `313.71 → 314.75` 的检查、下载、SHA-256/资产摘要/白名单载荷校验、激活、`-version` 复核与回滚；管理员宿主加载 314.75 启动/停止/重启成功，宿主退出后核心在约 1.5 秒内退出且 5 秒内无残留。隔离真实节点系统代理 UDP 约 642 ms `secured=true`、SOCKS5 CONNECT 成功并收到 HTTP 204，停止后运行目录为空。TUN 与 Fake-TCP 在本轮用真实 314.75 二进制通过 `-check` 覆盖，未重新做实网数据连接；此时系统代理指向 v2rayN，未改动它。
- 激活验证时用户仍在 TUN 连接，首次测试因真实 TUN 适配器使 `Repair_service_cleans_runtime_artifacts_checks_ports_and_reports_dns` 多出一个 Warning（1→2）；用户断开后完整 278 项通过，属测试环境干扰，不是升级回归。部署状态见 HANDOFF。

### v1.1.3 遥测口径修正

- 用户发现高丢包时「FEC 补回」长期显示 0 包。只读核对当前连接：配置 `[fec] enabled=true`，核心使用 313.71；日志显示 TCP 走 streams（`the exit takes streams…`）；`/status.stats.delivered` 和 `recovered` 在累计下行持续增长时仍为 0。上游 313.71 默认 `streams.tcp=true`，stream 层自行修复丢包，而 `/status` 的 `delivered`/`recovered` 只在链路层数据报 FEC 路径计数；stream 层的重建数不通过 `/status` 暴露。
- 运行页「FEC 补回」改为「数据报 FEC 补回」：没有数据报交付/重建计数时不显示 0 包，显示 `—`，有流量时备注「TCP 流不计入此数」，无流量时备注「等待数据报流量」；数据报计数正常时仍显示包数和「占数据报交付 x%」。`已交付 0 包` 同步改为「数据报交付 —」或「数据报已交付 N 包」并加口径 tooltip，不再把 TCP 流误写成没有交付。
- 313.71 的 `stats.loss_pct` 是入向线路丢包估计（上游界面称 *Lost inbound*），不是 FEC 后残余。顶部摘要与指标卡的「残余丢包（FEC 后）」改为「入向线路丢包」，备注「核心估计 · 非 FEC 后残余」；告警阈值不再读取 `FecTarget`，改为超过 1.0% 时标红。未改核心字段、节点、FEC 配置或网络逻辑。
- 验证：Release 自动化 278 项通过，Debug/Release 构建 0 警告；UI 预览断言覆盖有计数、零数据报但有流量、无流量、未连接/FEC 关闭和 1% 阈值；隔离渲染浅/深色运行页及零数据报场景，新文案未被裁切，旧「残余丢包」「FEC 补回」标签不再出现。更新 `docs/TsubasaDesk-preview.png` 为修正后的浅色运行页。用户连接期间只做只读检查与源码/打包验证，是否部署见 HANDOFF。

### v1.1.2 羽片图标替换

- 用户提供 `Tsubasa 图标套装.zip`（light、dark、transparent-black、transparent-white 各 16/32/64/128/256/512/1024 PNG 及原始 ICO）。原样保存在 `branding/tsubasa-icon/`，不重画、不改色；`scripts/generate-brand-assets.py` 用套装的 16/32/64/128/256 PNG 封装多帧 ICO（不采用原始 ICO 的单张 256 帧作为运行时图标），同步应用资源。
- EXE/快捷方式固定亮底黑羽片；窗口、任务栏与 Alt-Tab 图标跟随应用浅/深主题，并在设置为「跟随系统」时随系统主题事件切换；托盘固定暗底白羽片（通知区域主题独立于应用）；导入分享链接与编辑节点窗口抬头使用透明底黑/白线稿随主题切换。主窗口布局不改，当前标题栏和侧栏没有品牌图位。
- 验证：Release 自动化 278 项通过，Debug/Release 构建 0 警告；带主题断言的 UI 冒烟通过（窗口图标与弹窗线稿切换后恢复）；隔离渲染了导入/编辑窗口抬头的浅/深两种主题；从编译后 EXE 提取 16/32/48/256 像素图标并核对为新羽片线稿。没有触碰网络、节点、TUN、Fake-TCP 或更新逻辑。

### v1.1.1 TUN 实网修复

- 用户实机验收 TUN 发现「连不上网络」。日志显示 TUN 刚就绪约 3 秒就出现 `网络地址发生变化`，随后触发自动重连并重建 TUN，循环打断网络。根因是 `NetworkAddressChanged` 也会因本客户端 TUN 网卡创建、路由和 DNS 写入而触发，旧逻辑未区分自身变更与外部网络变化。
- 修复：`MainWindow` 维护除 `TsubasaDesk` TUN 外的网卡指纹（ID/OperationalStatus/类型、单播地址、网关、DNS）；`NetworkAddressChanged` 仅在指纹变化时排队重连，并记录「已忽略 TUN 自身配置变更触发的网络地址变化」；`NetworkAvailabilityChanged` 增加状态迁移判断。真实网络变化仍触发重连；TUN 下健康检查继续兜底。
- 实测（真实节点、规则分流、TUN）：连接 15:26:04 至 15:27:47，60+ 秒稳定；TUN 适配器 Up、地址 10.9.0.2/24、DNS 1.1.1.1；`curl --noproxy '*'` 访问 gstatic/cloudflare 的 generate_204 均为 204；无自动重连/健康失败日志。断开后无 TsubasaDesk 适配器、无 yamabiko，直连恢复 204，系统代理保持关闭。测试 278 项通过。

### v1.1.0 黑白极简界面重构

- 主窗口改为参考稿的三页结构：**运行 / 节点 / 设置**（Ctrl+1/2/3），默认 1240×780；标题栏 44px、侧栏 232px、工具栏 66px、内容边距 30px。中性色 token 支持浅/深色反转，深色下选中行与详情面板为浅底黑字；窗口缩窄时切到紧凑侧栏、单列运行页、2×2 指标与横向设置分类。
- **运行页**合并原主面板与遥测：大延迟、最低延迟、采样 RTT 波动、官方线路分与健康等级、FEC 后残余丢包；指标带显示原始丢包（FEC 前）、FEC 补回、残余丢包、传输通道/最大线载荷；速率图新增上行历史与双线（下实上虚）；保留累计流量、已交付包数、运行时长、估算带宽、服务端核心提示和全部路径轨道。没有把官方 CLI 不提供的“应用层丢包”或精确抖动伪装成真实数据。
- **节点页**左侧线路列表、右侧反色连接详情与操作；编辑、复制链接、重命名、备用节点、移除、自动系统代理、智能分流、节点检测、订阅与手动配置入口迁入该页。连接中切换仍由原 `SelectedProfile` 绑定与 `MainViewModel` 处理。
- **设置页**由独立 `SettingsWindow` 迁为内嵌 `SettingsView`：连接 / 通用 / 关于三个分类，保留连接方式、自动重连、日志、外观、自启动、自动连接、关闭行为、核心更新/回滚、桌面更新、诊断与修复；不再使用独立设置窗口。设计稿中的 Android 专属“快捷设置磁贴”和未实现的“分应用代理”不伪装成可用功能。
- 共享 `App.xaml` 样式与 `LightTheme.xaml`/`DarkTheme.xaml` 改为扁平黑白控件；旧弹窗的蓝色/青色/紫色 token 同步中性化，保留红/绿仅表达失败与成功。
- **验证**：Release 自动化 **278 项通过**（新增上行速率历史测试）；用合成节点隔离渲染真实 `MainWindow` 的 1240×780 浅/深色、1000×720、760×600 三页、空节点和未连接状态，并用进程内点击冒烟验证主导航、设置二级分类、主题切换与持久化。TUN 实网在当时仍未验收（v1.1.1 已修复自触发重连并通过，见上）；本轮未改核心 313.71、TUN、Fake-TCP、更新逻辑。

### v1.0.0 新增

- **可选 TUN 全流量**：设置 →「连接方式」选择系统代理（默认）或 TUN。TUN 只支持规则分流或全局代理；使用核心 adapter 模式，创建 `TsubasaDesk` Wintun 适配器，配置 IPv4、DNS 和路由，不启动本地 SOCKS 前端、不接管 Windows 系统代理。Direct 模式、已启用的其他系统代理或已知 VPN/虚拟网卡会阻止启动并给出说明；不会修改其它程序设置。规则分流将自定义 `domain`/`exact`/`keyword`/CIDR 转为官方 `rules`；官方采用“最具体优先”和国内网络表，界面明确提示与系统代理的“首条命中”不同。IPv6 仅可选 block 或 direct（绕过），不承诺经隧道。
- **管理员引擎宿主**：`TsubasaDesk.exe --engine-host` 无界面模式，同一 `TsubasaDesk.exe` 通过 `runas` UAC 启动。主界面保持普通用户；宿主在本次程序运行期间复用，自动重连和切换节点不再次 UAC。命名管道限制当前用户/本机；宿主校验核心只能在应用目录、只接收结构化节点、规则和启停命令；密码不在日志/配置/命令行。宿主设置管道断开清理和 Windows Job Object kill-on-close；断开后核心与临时配置清理，宿主继续待机到退出。登录自动连接遇管理员模式不自动弹 UAC，改为显示窗口提示。
- **Fake-TCP / faketcp-auto**：纳入官方 WinDivert **2.2.2 x64**（`WinDivert.dll`、已签名 `WinDivert64.sys`、LGPL/GPL 双许可），随包和每个激活的核心版本目录自动保存；链接解析、编辑器运输方式、look=quic/tls 组合和需要管理员判定全部接入。系统代理模式下仍使用本地分流与命中统计；TUN 可与 UDP/Fake-TCP 同用。加载驱动可能被游戏反作弊拒绝。
- **诊断与修复**：诊断增加连接方式、管理员宿主状态、WinDivert 文件及虚拟网卡；一键修复对残留 `TsubasaDesk` TUN 适配器提示重新连接核心或重启，不直接改路由/网卡。

### 此前已并入的升级

- v0.10.0：官方核心 **313.05**、真实零填充版号、更新器接受新 Windows 包并忽略 GUI/Flutter、`312.25→313.05` 更新/回滚；313.05 不再写 `[obfs] prefix`（回滚旧核保留）；QUIC 缺站点默认、旧站点警告、服务端版本提示、遥测“运行总览”与原始丢包。

### v1.0.1 修复

- 本机 Fake-TCP 一直握手的原因是系统中残留的 `WinDivert` 驱动服务仍指向一个已不存在的旧加速器驱动文件。Windows 服务日志报告 Event 7000“WinDivert 服务启动失败: 系统找不到指定的文件”。已备份注册表项并删除过期服务，使用随包 **WinDivert 2.2.2 x64** 重新注册到当前安装目录的有效驱动文件；之后真实节点 `faketcp + look=tls` 握手约 0.1 秒成功，SOCKS 返回成功。
- 管理员宿主日志改为写入 `<data>\logs\app.log`，与主界面共用；之前误写到 `<data>\app.log`，运行日志窗口看不到核心错误。
- 增加 `WinDivertServiceHealth` 前置检查：`faketcp` / `faketcp-auto` 启动核心前，如 `WinDivert` 服务指向不存在的文件，立即提示清理，而不是一直显示握手中。v1.0.1 当时覆盖全部 274 项测试。

### v1.0.2 核心跟进

- 随包核心升级至官方 **Yamabiko 313.71**。官方 Windows zip 22,453,967 字节，SHA-256 `54285a1c118ee951324ae11985c6669513e28f9c4c8cab111677dd50c6f68ab7`，与官方 `SHA256SUMS-313.71` 核对一致；`yamabiko.exe` SHA-256 `fa7970dd92c2339fb887386b50c5bac3973efe32e66daf4c9426a82e4c92bd8d`，`wintun.dll` 哈希未变。使用隔离目录的真实更新流程验证 `313.05 → 313.71` 的检查、下载、SHA-256／资产摘要／白名单载荷校验、激活和回滚；官方包的 GUI／Flutter 等载荷未安装。
- **控制面适配**：313.33 起 TCP `control` 地址只保留只读查询；核心成功创建配置旁的 `yamabiko.sock` 后，`POST /quit` 等控制命令必须走该 socket。`YamabikoEngine` 停止时优先在 `yamabiko.sock` 发送 `/quit`，失败／不存在时保留原 TCP `/quit` 回退，并清理崩溃或强制结束留下的 socket 文件。读取 `/status` 的方式不变；`EngineControlChannelTests` 新增 3 项，测试总数 277。
- **实测边界**：用 313.71 启动现有生成格式的隔离配置（仅本地丢弃地址）成功，`/status` 可读，停止成功。本机 Windows 在创建 AF_UNIX socket 时报 `WSAEACCES`，上游核心自动回退为 TCP 全控制并打印告警，本应用随后通过 TCP `/quit` 正常停止；`yamabiko.sock` 成功连接路径由隔离 HTTP 测试覆盖，尚未在另一台支持 AF_UNIX 的 Windows 上实机验收。
- **真实节点与宿主**：用本机已保存节点隔离启动系统代理模式的真实 UDP 连接，约 0.73 秒达到 `secured=true`；经本地 SOCKS5 代理访问 `www.gstatic.com/generate_204` 返回 HTTP 204，停止后运行目录为空、核心退出。管理员宿主用真实 `TsubasaDesk.exe --engine-host` 加载 313.71 完成启动／停止／重启，未残留 `yamabiko` 进程。测试输出不包含节点地址或凭据。
- **范围**：本轮只跟进核心与必要兼容。未把 313.33–313.71 新增的规则／Lua／询问式放行、Lanes、Mesh、OpenWrt、iOS 等能力加入 Desk 界面；`via`、`also=` 等既有边界见下。

## 字段与验证边界

- 官方 CLI `/status` 仍不返回顶层 `sent`、`RTTVar` 或逐路径 `rateBps`。Android v1.0.17 的“应用层丢包”、精确抖动和本地体验分依赖其修改过的 Go 桥接层（`Stats.Sent` 等），Windows 不伪造这些指标；继续使用官方 `score`、入向线路估计 `loss_pct`、原始路径 `loss`/`loss_in` 和本机采样 RTT 波动。`delivered`/`recovered` 只统计数据报，TCP streams 的补回数不通过 `/status` 暴露；没有数据报计数时客户端显示 `—`，不把流层当作 0 补回。
- 真实 314.75 核心已通过 `-check` 接受 TUN、普通 Fake-TCP、faketcp-auto+QUIC 的生成配置。宿主用真实 `TsubasaDesk.exe --engine-host` 加载 314.75 完成启动/停止/重启，验证后无残留 `yamabiko`。v1.0.0 验收时当前自动化会话权限缺少 Wintun 所需的 Windows 特权，实际 TUN 网卡创建在本地测试中失败并由宿主正常清理；v1.1.1 已完成 TUN 实网验收，本轮未重跑其真实数据连接。
- TUN 的真实路由/DNS/网卡清理和 FakeTCP 驱动安装是上游 Yamabiko/WinDivert 行为；客户端负责提权、配置、正常停止与失败清理。FakeTCP 已在 v1.0.1 和 v1.0.2 实网验证成功（v1.0.2 部署版以真实节点 `faketcp` + `look=tls` 握手 `secured=true`、SOCKS5 返回成功，WinDivert 服务由库加载后为 Healthy）；TUN 已在 v1.1.1 完成实网验证（真实节点、规则分流、稳定连接 60+ 秒、不再自触发重连）；对仍标为未验收的其他项目，不把“已接受配置”写成“实网通过”。

## 仍未实施

- `also=` 多地址：上游需要 `nodes=` 链接并在运行配置内写密码；与当前“密码不写入运行配置”安全边界冲突，只校验导入，不启用额外地址。
- Mesh/Machines、节点模式应用分流、按应用分流（`[apps]`）的正式支持、通过 TUN 的 IPv6 隧道、`via` 中继链、Windows 服务与核心自更新、代码签名。
- Android 专属省电/快捷磁贴/二维码/TUN More 不移植。

## 后续验收门槛

1. 在普通用户上下文从资源管理器启动，确认 UAC 只出现一次；拒绝 UAC 时不变更代理/路由/网卡。
2. 用真实节点打开 TUN：浏览器、DNS、规则直连正常，断开后 `TsubasaDesk` 适配器与核心均退出，系统代理状态不变；强制终止界面时宿主会自动清理。
3. 用真实节点测试 Fake-TCP 或 faketcp-auto，确认日志加载 WinDivert 并可正常断开；检查反作弊警告文案。
4. 保留默认系统代理+UDP 的无 UAC 回归、核心更新/回滚、自动重连和节点切换测试。
5. 用户确认本机 v1.1.0 并授权发布：同步 Git、打 tag、发 Release 并更新交接笔记。
