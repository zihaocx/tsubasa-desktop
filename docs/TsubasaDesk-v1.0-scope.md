# Tsubasa Desk v1.0.0 升级内容（依据 2026-12-26 官方文档/脚本核对）

> 当前 Windows 基线：**v0.9.2**（2026-12-26），内置 Yamabiko **312.25**。核心升级、链接兼容、一键 JSON 字段与首批链路遥测已交付；本文件其余内容为 v1.0 及后续范围。
> 本次核对来源：
> - 官方 `AFK-in-RL/yamabiko` **v312.25** 的 README / CHANGELOG / `yamabiko.example.toml` / `deploy/yamabiko-windows.md`
> - 官方 `AFK-in-RL/tsubasa` **v312.25**
> - 用户 Android 仓库 `zihaocx/tsubasa-android` **v1.0.15** README、`TunnelProfile.kt`、`server/install.sh`（`VERSION="312.25"`）
> - 用户 VPS 一键脚本：新增 `--look quic --look-site HOST:PORT`、`--multi`；服务端不再依赖显式 `-obfs`/`-look`；链接新增 `lookName`、`serverPorts`、`serverCore`

## 1. 已完成（v0.9.1）：核心升级到 312.25 + 链接兼容修复

内嵌核心已从 **310.34 → 312.25**；v0.9.0 对最新 Android 一键脚本链接的兼容缺口已修：脚本新链接带 `lookName`，旧解析器只读 `sni`，会报“QUIC 伪装需要服务器名称”。v0.9.1 已用隔离数据目录和本地丢弃地址验证：真实 312.25 核心报告版本并接受由一键 JSON（`lookName`）、官方 `look=quic&sni=`、旧 `transport=tcp&look=tls` 链接生成的 UDP/QUIC 配置。**未用真实节点复测出口，也未做真实服务器性能对比**；312.25 的提速需要服务端同时升级。

### 1.1 核心 312.25（已完成）
- 已更新 `third_party/yamabiko` 的 `yamabiko.exe`、`wintun.dll`、README 与许可证到 312.25；`yamabiko.exe -version` 与测试断言均为 `312.25`，可执行文件 SHA-256 已核对。
- 312.25 对 310 服务端保持协议兼容；性能提升（下载最高约 2 倍、页面更快、FEC/丢包恢复、Windows 调度/内存）需要服务端也升级到 tsubasa **312.25**。用户一键脚本已升级到 312.25，客户端现在会解析并显示链接的 `serverCore`；**服务端/本地核心版本不一致的主动提示尚未实现**（见 1.3）。
- 官方 312.25 行为变化：`transport = "tcp"` / `"auto"` 已移除；Windows 保存的配置与旧链接按官方规则迁移为 `udp`，`tcp + look=tls` 迁移为 `udp + look=quic`，不再输出 `tcp-sni` 或 `transport = "tcp"`。官方直链的 `transport=auto` 按上游解析器规则拒绝；`faketcp`/`faketcp-auto` 仍明确拒绝（v1.0）。
- FEC `min = 0` 仍是模型默认值，未擅自修改旧节点值；“旧配置 `min=1` 的可优化提示”未实现（见 1.3）。
- 未显式写入 `streams.*`，沿用核心默认（`streams.tcp=true`，HTTP/3/UDP streams 默认关闭）；暴露开关未实现。

### 1.2 链接与新字段（v0.9.1 已完成）
- **`lookName`**：Android 一键脚本 legacy JSON 字段；映射到 `TunnelProfile.Sni`（`sni` 存在时优先），使 `--look quic --look-site HOST:PORT` 生成的链接可直接导入。
- **`also=`**：按 312.25 官方解析器规则校验（仅 IP 或 IP:端口，逗号分隔、不可空项，仅 UDP/faketcp-auto 且不配合 `via`）。**实测上游源码后发现 yamabiko 的 SOCKS 本地代理模式不支持 `nodes`/`also` 多路径**，因此 v0.9.1 不把额外地址伪造成多出口：链接可从主地址导入，额外路径不生效，待 v1.0 的 TUN/节点模式再启用。
- **`serverPorts`**：legacy JSON 中的服务端连续端口范围（0–64）已校验/保存；节点详情显示“端口组 N”，诊断脱敏配置显示“服务端连续端口 N 个”（核心自动探测端口跳跃，无需写入客户端 config）。
- **`serverCore`**：legacy JSON 中的服务端核心版本已校验/保存；节点详情显示“服务端 312.25”，诊断配置显示服务端核心或未知。
- 已按 312.25 官方解析器规则处理 `look=quic`、`obfs` 互斥、旧 TCP/TLS look 迁移与不支持的 `via`、`faketcp`、`look=tls` 明确拒绝。

### 1.3 尚未完成的兼容增强（可并入 v1.0）
- 编辑器增加 QUIC look / `lookName`（sni）输入与显示；当前编辑已有节点会保留导入的伪装/SNI 字段但不可编辑。
- 服务端 `serverCore` 与本地核心版本不一致时的主动提示；旧节点 `FEC min=1` 的可优化提示；`streams.http3` / `streams.udp` 开关（如确认需要）。
- `also=` 真实多路径支持（依赖 v1.0 节点模式/TUN 或等价架构）。

## 2. 可选 TUN / 全局接管模式

保持现有 **系统代理模式为默认**，新增用户主动开启的 **TUN / 全流量模式**。

- 使用内置核心的 adapter 模式：**不生成 `socks-listen`**，不启动当前 `SmartProxyServer` 前端；由核心直接管理 Wintun 适配器、路由、DNS。
- Wintun 驱动使用随包 `wintun.dll`（在 engine/versions/<ver> 目录必须同时存在）；核心加载同目录 DLL。
- 提权方案：保持主 UI 非管理员（manifest `asInvoker`），增加受控提权子进程/助手承载核心与网卡操作。密码只通过受保护通道/环境传入，不能出现在命令行、日志或 world-readable 配置；控制接口仅监听回环，必要时做额外校验。UAC 必须由用户确认；开机自启+TUN 的提权体验需单独设计。
- 路由/DNS 清理与恢复：正常断开、退出、核心异常、强制终止后要能恢复；启动时检查残留适配器/路由/DNS/备份。可复用/扩展现有 SystemProxy 备份恢复思想，并做外部 watchdog/一键修复入口。
- 冲突检测：Clash/v2rayN/其它 VPN/ZeroTier/Tailscale/系统 VPN 等占用默认路由或改 DNS 时给出明确警告/拒绝；TUN 开启时不得同时接管系统代理。
- 路由语义：TUN 模式下使用核心原生 `[route]` / `[names]`；保留现有内置绕过大陆与全局/直连的等价映射。核心规则“最具体优先”，与现有自定义规则“从上到下首条优先”不同，必须选定一种语义并在 UI/文档说明；不能假装现有 front-end 命中统计在 TUN 模式仍有效。
- IPv6：v1.0 默认保持 `route.ipv6 = "block"` 或 direct，不承诺 IPv6 走隧道（官方说明 Windows 端未验证）；`BlockIPv6` 映射需写清。
- 按应用分流 `[apps]`：官方说明 Windows 真机验证不足，v1.0 不作承诺（可列为实验项/v1.1）。

## 3. WinDivert / Fake-TCP

依据官方 `deploy/yamabiko-windows.md` 与 312.25 release：

- 采用官方 **WinDivert 2.2.2**：`x64\WinDivert.dll`、`x64\WinDivert64.sys` 必须与 `yamabiko.exe` 同目录；驱动已签名，DLL 未签名，需要核对签名/哈希/许可（WinDivert 许可再分发条款另行确认）。
- 内核首次使用会安装 WinDivert 驱动，核心必须以管理员运行；该权限与 TUN 模式共用提权助手，**系统代理模式下选 Fake-TCP 也需要提权核心**。
- 支持 `transport = udp | faketcp | faketcp-auto`；`faketcp-auto` 先用 UDP，丢包/无响应或长下载约 10 秒后尝试 Fake-TCP。Windows 上会加载 WinDivert 驱动，游戏反作弊可能拒绝运行——UI 明确警告，游戏场景建议保持 UDP。
- 312.25 的 Fake-TCP 支持全部 `paths` 和 IPv6；`look=tls` 配合 fake-TCP（以官方解析规则为准）。
- 服务器路由：Fake-TCP 发出的 TCP 段必须走物理网卡到服务器；TUN 模式会固定，若其他 VPN 抢占默认路由，Fake-TCP 流量可能进入别的 VPN，需冲突检测/说明。
- 将 WinDivert 文件纳入版本目录维护：核心更新到新版本目录后必须同步这两个文件；应用更新/卸载时清理驱动与文件。
- 链接解析/编辑器：替换旧的 UDP/TCP 二选一为 UDP / faketcp / faketcp-auto；旧 `tcp` 按官方迁移为 udp；拒绝或说明不支持的组合。

## 4. Android P2 对齐（只吸收 Windows 需要的部分）

- **链路质量/逐路径统计**：连接就绪后约每 2 秒读取核心 `/status`（及可用 `/flows` 等接口，以 312.25 实际 JSON 为准），显示当前/最小 RTT、丢包率、活跃路径数、实时下行速率、带宽估算、累计流量、安全握手状态与逐路径明细；扩展现有「历史」窗口或主状态面板，不重复造轮子。
  - **v0.9.2 已先实现第一批**：主界面「◎ 遥测」页读取官方 `/status`，显示官方评分、残余丢包、FEC 重建包数、估算带宽、实时上下行速率曲线、当前/最小 RTT、最大线载荷、累计上下行、交付包数与运行时间，以及逐路径活跃/备用/不可达、RTT、丢包与质量条。受官方 `/status` 字段所限，暂未显示 Android 的恢复前公网丢包/应用层丢包、精确 RTTVar 抖动或逐路径 rateBps（Windows 用采样 RTT 波动/REC 重建/官方评分替代）。后续如需逐项对齐，先扩展上游接口或加派生计算，并补充长期统计/导出与更丰富的路径历史。
- **QUIC look UI**：编辑器可开启 QUIC 伪装并填写 look 域名；与混淆互斥；legacy/direct 链接字段正确映射。
- **serverPorts 显示**：连接参数/节点详情显示服务端端口范围；端口跳跃仍由核心自动发现。
- 现有 v0.7 自动重连（网络/睡眠/健康检查）保留；不照搬 Android 锁屏省电、快捷设置磁贴、电池优化等平台专属功能。
- 一键脚本 `--multi` 和 `-multi` 是服务端多设备选项；Windows 单客户端无需改动，可在文档/诊断中提示“多设备共用服务端需服务端 -multi 且各设备 tun-addr 不同”。

## 5. 明确不做 / 延后（v1.0 范围外）

- `via` 中继链 / lanes（官方支持，但当前 Windows 应用模型不兼容，延后 v1.1 评估）
- 按应用分流（`[apps]`）在 Windows 的正式支持（官方验证不足）
- IPv6 走 TUN 隧道正式支持（官方 Windows 未验证）
- Android 省电模式、快捷磁贴、二维码扫描等平台功能
- 服务端一键脚本修改（由 Android 仓库维护；本客户端只消费其链接与 312.25 核心）

## 6. 实施顺序与验收门槛（建议）

1. ~~v0.9.1 先行兼容修复与核心 312.25 升级~~（2026-12-26 已交付，235 项测试）。
2. **提权助手 + TUN optional**：管理员 TUN 下真实流量、DNS、路由清理；异常退出恢复；冲突检测；隔离 VM 与真实桌面回归。
3. **WinDivert FakeTCP**：UDP 被限网络实测；`faketcp-auto` 长下载触发；`look=tls`；驱动安装/卸载/反作弊警告；清理测试。
4. **`also=` 多路径**：在该架构下以节点模式启用额外地址，并做 IPv6/转发地址与连接迁移测试。
5. **链路质量面板与 UI 收尾**：1.3 的编辑器/提示项；全量回归 235+ 新测试、构建、自更新 0.9→1.0。
6. **发布阻断项**：Windows 代码签名（当前无证书）、WinDivert 许可确认、干净 Win10/11 x64 管理员/非管理员矩阵验证。
