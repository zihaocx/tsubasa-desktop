# Tsubasa Desk 0.1.0

一个面向 Windows 的轻量 Yamabiko 桌面客户端。界面使用 WPF 重建，网络核心直接使用上游 `yamabiko.exe`，没有重写协议，也没有捆绑旧版 Yamabiko GUI。

![Tsubasa Desk 0.1.0 界面预览](TsubasaDesk-preview.png)

## 直接使用

1. 将 `dist/TsubasaDesk-win-x64.zip` 完整解压到一个可写的目录，例如 `D:\Apps\TsubasaDesk\`。
2. 双击 `TsubasaDesk.exe`。程序自带 .NET 运行时，不需要另装 .NET，也不需要管理员权限。
3. 点击「导入分享链接」或「手动配置节点」。填写、粘贴或从剪贴板读取 `tsubasa://import/v1/...` 分享链接后，确认解析结果并导入。
4. 在左侧选择节点，点击「启动连接」。核心启动并通过握手后，界面会显示本地代理地址；将需要的软件指向该代理即可。客户端使用本地代理模式，不会接管系统全部流量。
5. 点击「断开连接」会停止核心并清除本次连接生成的临时运行配置。

请保留整个程序目录。`TsubasaDesk.exe` 依赖同目录的 WPF 原生库和 `engine\yamabiko.exe`、`engine\wintun.dll`，不能只复制单独的 EXE。发布包不包含旧版客户端目录里的配置、节点、密码或日志。

## 已实现的功能

- **节点导入**：解析 `tsubasa://import/v1/` Base64 JSON 分享链接，展示节点名、入口、FEC、传输方式及混淆信息，确认后保存。
- **手动配置**：节点名、多个入口（每行一个）、密码、FEC/混淆开关及混淆前缀、UDP 传输、FEC 路数等。界面会校验非法或缺失字段。
- **节点管理**：选择、编辑、重命名、复制为分享链接、删除；切换和变更即时保存。多入口节点作为同一个节点导入。
- **本地加密存储**：节点库采用 Windows DPAPI（当前用户）加密后写入磁盘，文件头为 `TSD1`。复制节点库到其他 Windows 账户或电脑不能直接解密。分享链接本身只是 Base64 编码、并非加密，请像保护密码一样保管链接。
- **连接监督**：以独立子进程启动并监控 Yamabiko 3.10.34。界面只在核心报告运行状态后显示「核心 v310.34」；只在加密会话就绪（`secured=true`）后显示可用代理地址。握手阶段会明确显示等待态，不会把尚未监听的地址冒充为可用代理。
- **可靠启停**：防止重复启动，异步停止核心，退出应用时清理子进程和临时配置。二进制缺失、配置非法、核心异常退出等均显示在界面中，可重新连接或编辑配置。
- **界面**：深色仪表盘、可拖动标题栏、最小化/最大化、节点列表、延迟、丢包、上下行流量、核心状态及提示消息。
- **统一品牌**：采用正式的产品标志，覆盖侧栏、空状态、导入与编辑窗口、应用内窗口图标以及可执行文件图标。

当前版本专注单节点每次连接和本地代理模式。它不导入旧版 Yamabiko 已保存的配置；旧客户端及其节点不受影响。

## 数据存放位置

默认节点库位于 `%LOCALAPPDATA%\TsubasaDesk\profiles.dat`，连接时临时文件位于其下的 `runtime` 子目录。若该目录不可写，程序回退到自身的 `UserData` 目录。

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

- `src/TsubasaDesk.Core`：节点模型、分享链接编解码、DPAPI 存储、Yamabiko TOML 生成和进程监督。
- `src/TsubasaDesk.App`：WPF 界面、MVVM 和转换器。
- `src/TsubasaDesk.Tests`：xUnit 自动化测试。
- `third_party/yamabiko`：固定版本的 Yamabiko 3.10.34 及许可证。
- `branding` 与 `scripts/generate-brand-assets.py`：1024 × 1024 原始标志、生成的圆角透明 PNG 和多尺寸 Windows ICO。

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

- Release 自动化测试 58 项全部通过：分享链接往返与非法输入、TOML 生成、DPAPI/篡改处理、节点库事务回滚、节点去重/切换、真实 Yamabiko 子进程启动/停止/重启等。
- 已实际启动最终发布版并完成界面烟雾测试；另用隔离的测试节点库完成分享链接导入、DPAPI 落盘、启动真实 Yamabiko 子进程、握手等待状态、断开清理及明文密码不落盘的检查。
- 测试节点使用保留的示例地址和示例凭据，没有将任何真实节点或密码写入交付包。
- 本版本未做代码签名，Windows SmartScreen 可能提示未知发布者；可从正式签名构建分发。仅支持 Windows 10/11 x64。
