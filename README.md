# RoutingStudio

**Windows 与 Android 图形化分流工作台。** 当前开发分支默认使用「系统分流 · TUN」接入流量，也保留手工配置本地代理的高级模式。

[下载安装包](https://github.com/jz-jz/routingstudio/releases/latest) · [快速开始](#快速开始) · [参与开发](CONTRIBUTING.md) · [MIT 许可](LICENSE)

![RoutingStudio 分流规则工作台：规则列表旁显示所选规则的匹配条件和出口](docs/images/windows-rules.png)

## 能做什么

- **发现并导入 Clash 配置**：识别当前用户的 Clash Verge Rev 配置，也支持手动选 YAML；先看摘要再确认，不修改原文件，不自动启动代理。
- **UniVPN 站点与账号**：可以选择启动时自动导入，或在工作区查看、复制网关和补填用户名。可对已保存网关发起认证，网关认证与系统流量接入分别显示。
- **按规则选出口**：系统分流启用后，经过 TUN 的连接按进程名、域名后缀或 IP／端口等条件匹配规则，不用逐个配置应用代理。选择应用会覆盖该进程和经 Windows 身份核实的子进程；连接页仍显示实际发起请求的进程。选择应用不会启动 TUN，也不限制只有选中的应用才会进入 TUN。
- **本地入口与连接诊断**：Windows 使用 RoutingStudio 自研分流核心，在 `127.0.0.1` 提供代理入口，可在「连接」查看实际出口和失败原因。
- **实时连接与运行日志**：查看实际命中的应用、目标、出口、规则及上下行字节，保留短连接记录；启动、监听、导入、热更新和失败日志在内存中保留最新 200 条，可搜索和复制。只统计本工作台实际处理的流量。
- **一体化窗口**：顶部导航同时提供拖动区域和窗口按钮，移除原生标题栏，保留边缘缩放、最大化和系统菜单，不增加窗口管理插件。
- **Windows 托盘**：通知区域图标可用时，最小化或关闭窗口会收起工作台，已运行的独立代理继续运行。图标提示当前代理状态；双击图标、选择「打开工作台」或再次启动同一路径的程序，可唤回原窗口。要结束程序，使用托盘菜单「退出 RoutingStudio」，并按应用提示确认。
- **运行中热更新**：编辑、排序和导入规则、导入配置或调整入口端口后，点击「保存并应用」。先校验新配置再加载，核心进程保持运行，新连接使用新规则，已有连接继续传输；校验失败时保留原配置。
- **旧代理隧道接管**：TUN 识别应用发出的 CONNECT 和无认证 SOCKS5 请求，以最终网站和端口匹配规则，移除旧 HTTP 代理认证信息后使用所选出口。普通 HTTP 代理请求通过本应用的默认代理入口处理；TUN 直连路径中的绝对地址 HTTP 保留原始目标，不凭请求格式重新解析目的地址。不修改其他代理工具的配置。加密的旧代理连接无法在 TUN 中解密，固定旧代理地址的应用应改用本应用提供的入口。
- **IPv4 出口与 IPv6 请求**：导入配置关闭 IPv6 时，内置 DNS 对 AAAA 返回空回答；已有 IPv6 连接中从 TLS SNI 识别出的域名可通过 IPv4 HTTP/SOCKS5 代理交由上游解析，仍执行原始地址的拒绝规则。普通 HTTP、无域名的 IPv6 目标和本地 IPv6 拨号仍受限制，不自动开启系统 IPv6 或改走其他出口。
- **出口 IP 对照**：在「代理地址」检测所选入口与本机当前网络的出口。检测会访问 `https://api.ipify.org/`，该网站会看到请求的公网 IP。命中 `DIRECT` 时 IP 可能相同，检测入口不能证明浏览器已接入。

Windows 发布目标为 **x64**，安装包不包含订阅或用户配置。系统分流使用自研核心，协议范围和 UniVPN 兼容边界见下文；系统接入须通过启动时的真实双向自检。已发布版本的验证结果以对应发行说明和提交的 CI 为准。Android 使用自研 Kotlin 转发实现，面向 ARM64 与 x86_64 分别构建 APK；具体能力与验收边界见下文。

## 快速开始

1. 从 [Releases](https://github.com/jz-jz/routingstudio/releases/latest) 下载 `RoutingStudio-<版本>-Windows-x64.msi` 和对应的 `.sha256` 文件。运行 `Get-FileHash .\RoutingStudio-<版本>-Windows-x64.msi -Algorithm SHA256`，确认散列一致后再安装。当前安装包没有 Authenticode 签名；散列校验不等同于签名。

   本地验收使用完整免安装文件夹，双击 `RoutingStudio.exe` 即可；移动时一起保留 DLL、`data`、`bridge` 和 `licenses`。需要检查 MSI 时只解包核对，不在个人电脑上试装或卸载。
2. 在「配置」点击「预览本机配置」，或手动选择可信的 Clash YAML；确认后直接进入「规则」。点击「选择应用」搜索正在运行的程序，也可选择 exe 文件，再指定出口。新增或修改规则后点击「保存并启动」，自动保存到工作区，无需先选规则文件。

![Windows 应用选择：搜索程序或从 exe 文件选择](docs/images/windows-application-picker.png)

3. 在「配置 → 分流与接入」选择流量接入方式，再启动。Windows 10 2004 或更高版本的 x64 系统可选择默认的「系统分流 · TUN」，需要以管理员身份运行。启动时创建 Wintun 网卡和本次接入所需的路由，双向自检通过后接管系统代理；停止时清理本次建立的网卡、路由和入站规则，恢复本应用接管的系统代理设置。以界面的系统接入状态和新连接的实际命中为准。

   也可选择「仅本地入口 · 高级」：此模式不创建 TUN，也不接管系统代理。启动后，从「代理地址」复制 HTTP 或 SOCKS5 入口填入目标应用；未使用这些入口的流量不进入本模式。默认入口可按识别出的进程名匹配，应用专用入口可直接使用对应应用规则。

   在「连接」查看访问目标、实际命中规则和出口，区分等待流量、规则拒绝及出口失败。要覆盖原规则，在运行中编辑自建规则并点击「保存并应用」；新连接使用新规则，已有连接保持原出口。

   Windows 导入后，可在「配置」查看当前订阅来源和 YAML 节点提供器，在「规则 → 查看 Clash 原规则」按顺序查看只读规则。自建规则仍单独编辑并优先生效。只有从 Clash Verge Rev 当前远程配置导入时才记录订阅来源名称；手选 YAML 不会关联订阅链接。RoutingStudio 不复制订阅 URL 或令牌，不同步其他订阅，也不自动刷新订阅。

   「配置 → 策略组选项」显示每个手动选择策略组当前选中的出口。`DIRECT` 显示为「直连·使用本机出口」，可以保留或手动切换。运行中切换后点击「保存并应用」，无需停止代理。

   ![RoutingStudio 代理地址页：默认和独立应用入口均显示回环地址和复制按钮](docs/images/windows-proxy-addresses.png)

以上截图来自演示工作区，端口、应用入口和配置文件名仅供示例。缺少 Microsoft Visual C++ x64 运行库时，请先从 Microsoft 安装。

### Windows 接入边界

- TUN 透明接入处理受支持的 IPv4／IPv6 TCP 和 UDP；IPv6 还取决于配置、物理出口和上游。进入 TUN 的 ICMP（包括 `ping`）、IP 分片和带不支持的 IPv6 扩展头的包不会转发。
- 目前支持的 Windows 出口是 `DIRECT`、`REJECT`、HTTP、SOCKS5 和实验性的 UniVPN 协议路径。HTTP／SOCKS5 上游仅转发 TCP；HTTP／SOCKS5 出口命中的普通 UDP 会被拒绝。虚拟 DNS 走物理出口，其他 53 端口流量先判断是否由 UniVPN 接管，未接管的 DNS 也走物理出口。不能把兼容 Clash YAML 理解为支持所有 Clash 节点协议。
- UniVPN 出口需要 TUN 已就绪、网关已认证且规则命中；其数据通道只承载 IPv4。匹配 UniVPN 的 IPv6 流量不会经该网关转发。

### 导入 UniVPN 网关

进入「配置 → UniVPN 站点与账号」，点击「导入站点账号」后自动打开已保存站点，也可随时点击「查看已保存站点」。列表显示网关、端口和用户名，可复制或补填用户名。用户名优先取 `[GLOBAL]` 下的非空 `UserName`，否则取 `ProfileUser`；两者都没有时明确显示未填写。手动补填保存在本工作区，后续检测未提供用户名时继续保留。补填后可选择「手动连接」或「按需连接」。手动连接保持到主动断开；按需模式先待命，命中该出口的应用流量才触发认证，五分钟无实际流量后断开并继续待命。认证失败暂停，不自动反复尝试。密码和验证码仅用于当前运行会话；关闭按需、停止代理或退出时清除，不写入配置。已实现公开记录的 Legacy HTTPS 登录与 v1 双 TLS 通道 IPv4 子集。Windows 已在受控实际 Legacy 网关完成账号认证、IPv4 参数分配和数据通道 DNS 往返；验证未改动本机网络接入。兼容范围限于已实现的协议子集，不支持的额外认证或终端合规要求会明确失败。私有 CA 网关可先检查证书，核对完整 SHA-256 指纹后仅固定该站点证书；默认仍使用系统 TLS 校验。证书过期、指纹变化或两条通道身份不同都会拒绝，不能用关闭全局证书验证处理。认证成功表示网关隧道已建立，系统流量是否接入以独立状态为准。

「连接」提供实时连接、连接记录和运行日志三个视图。连接结束后从实时视图移除；短连接和拒绝结果仍保留在记录中。运行日志保留诊断摘要，不写入原始订阅 URL、认证内容或本机文件路径，也不自动落盘。没有本工作台流量时，不能将外部 UniVPN 或 Clash 的连接显示成这里的连接。

![UniVPN 站点详情：显示网关、端口和可编辑的用户名](docs/images/windows-univpn-accounts.png)

![运行日志：查看导入、启动、热更新、转发与停止的实际记录](docs/images/windows-runtime-logs.png)

### 收起窗口和退出

最小化或关闭会收起到可用的托盘图标，代理继续运行。单击或双击图标、托盘右键选择「打开工作台」，或再次启动同一路径的程序，都可恢复窗口。托盘不可用时保留普通窗口行为，避免程序隐藏后无法找回。右上角「窗口菜单 → 退出程序」和托盘「退出 RoutingStudio」会正常退出；首次保存未命名规则时直接存入工作区。

![窗口菜单：最小化到托盘或正常退出](docs/images/windows-window-menu.png)

## 构建与测试

需要 PowerShell 7、Flutter 3.44.6、.NET 10 SDK，以及配置了「使用 C++ 的桌面开发」工作负载的 Visual Studio。Windows Release 通过已固定版本的 WiX CLI 生成 MSI，不生成需要上传的 ZIP。

```powershell
flutter pub get --enforce-lockfile
dart analyze lib test tool --fatal-infos
$env:ROUTINGSTUDIO_TEST_SNAPSHOTS = (Resolve-Path test/fixtures).Path
flutter test --no-pub
.\tool\Build-WindowsBundle.ps1
```

Windows 打包所需的 Wintun 由 `tool/Stage-Wintun.ps1` 准备。缓存缺失时，脚本从 [Wintun 许可锁](licenses/Wintun-0.14.1.lock.json) 固定的官方 HTTPS URL 自动下载，不跟随重定向。ZIP 的 SHA-256 验证通过后才写入 `build/native-driver`，供本轮多次暂存复用；每次展开前仍会校验。暂存也核验 DLL 和许可原文的散列，并要求 DLL 的 Authenticode 签名状态为 `Valid`、签名者为 WireGuard LLC。ZIP 只留在本轮构建缓存，随 `build` 回收，不进入便携目录或 MSI。

Windows 打包同时用 `tool/Stage-WinDivert.ps1` 暂存 [锁定的 WinDivert 2.2.2-A 官方包](licenses/WinDivert-2.2.2.lock.json)，核验 ZIP、DLL、SYS 和原许可散列，以及 SYS 的 Authenticode 签名。便携目录和 MSI 都包含这两个二进制、原许可及[对应源码与重链接说明](licenses/WinDivert-2.2.2-SOURCE.md)；ZIP 和构建依赖锁不随包交付。独立 CI 的驱动加载探针只验证可加载和关闭，不能作为显式绑定物理 IP 的应用流量已接管的证据。

本地免安装验收使用 `tool/Export-WindowsPortable.ps1`。传入 Flutter Release 的 `-FlutterBundle`、本轮自包含桥接的 `-BridgePublish`、同一次 `dotnet restore` 生成的 `project.assets.json`（`-RestoreAssets`），以及 `build` 下尚不存在的 `-OutputDirectory`。脚本核对桥接实际使用的 .NET 版本和还原结果，生成完整运行目录及逐文件 `SHA256SUMS`。

CI 用 `.\tool\Build-WindowsBundle.ps1 -BuildNativeTests` 构建托盘、窗口与程序启动测试，并用 `.\Build-Release.ps1` 生成 `build/release/windows` 下的 MSI 和 SHA-256。MSI 只含运行文件和许可；校验覆盖实际安装路径、桥接依赖、包内本机路径与常见凭据格式。只在 GitHub 托管的临时 runner 安装、测试、卸载。个人电脑可运行 `tool/Verify-WindowsRelease.ps1` 只读核对 MSI 数据库和散列，或用解包工具检查实际文件，无需运行 Windows 安装器。

发布构建临时用 `package:` URI 标记 Flutter 生成的注册文件，避免把构建机用户名写进 AOT；构建退出后恢复原配置。若 MSBuild 报路径过长，对唯一源码目录使用临时盘符映射。测试快照来自隔离回环联调；运行中的工作区、测试日志和本地订阅不得进入版本库。

### Android 构建与验收

Android 界面使用 Flutter 官方中文本地化与系统无衬线字体，统一中文字号、字重和行高，不额外打包整套字体。排版回归覆盖 320–480dp、最高两倍系统字号及键盘展开后的表单滚动。以下为 Flutter 组件离屏渲染的演示工作区，不能代替真机或 VPN 流量验收。

<p>
  <img src="docs/images/android-home.png" alt="安卓首页：中文字体、连接状态与配置入口" width="270" />
  <img src="docs/images/android-account.png" alt="安卓账号页：网关、端口和用户名分行显示" width="270" />
</p>

Android 新构建使用 Kotlin 与 Android 原生 API，通过 `VpnService` 和系统 TCP 栈转发，不链接旧 Go、Mihomo 或 EasyTier 核心。支持 `DIRECT`、`REJECT`、HTTP/HTTPS CONNECT、SOCKS5，以及应用包名、域名、网段和端口规则；未命中规则默认拒绝。仅支持 TCP 和内建 DNS；普通 UDP、QUIC、ICMP、IP 分片及配置中未实现的功能会明确拒绝，不静默改成直连。不能把它理解为完整 Clash 协议兼容。

「应用范围」决定哪些应用进入 VPN，规则决定进入后使用哪个出口。选择应用、导入配置、确认预览后再连接；应用外流量保持 Android 原有路径。RoutingStudio 自身 UID 仅用于受控的 TUN 回程；公网出口套接字必须经过 `protect()`。启动必须完成 TUN 双向随机挑战，才能显示已连接；监听成功不能代替该检查。Android 同一用户只允许一个活动系统 VPN，启动时遵循系统授权流程。

导入配置只接受当前支持的字段和出口协议，失败或取消不会覆盖原配置，不下载远程资源。使用 `PROCESS-NAME` 时填写 Android 包名。两个应用访问同一个网站但走不同出口时，可以按应用与域名组合：

```yaml
rules:
  - 'AND,((PROCESS-NAME,com.example.first),(DOMAIN,example.com)),Outlet-A'
  - 'AND,((PROCESS-NAME,com.example.second),(DOMAIN,example.com)),Outlet-B'
  - MATCH,REJECT
```

上面仅为规则片段；完整配置还需要对应的 HTTP/HTTPS/SOCKS5 节点和内建 DNS。`proxy-groups`、远程提供器及其他节点协议目前未实现，导入时拒绝。不要直接把桌面配置视为 Android 可用配置。

Android 的「UniVPN 账号 → 选择 INI 文件」可预览站点与用户名并保存到应用私有存储，不读取另一个应用的私有数据，不导入密码。**Android 尚未实现 UniVPN 直连。**账号导入不会增加可用 VPN 出口，不能当作认证成功。

构建使用 Flutter 3.44.6、Gradle 9.1.0、JDK 17、Android SDK 36、Build Tools 36.0.0 与 NDK 28.2.13676358。Gradle 的版本和校验值固定在 `android/gradle/wrapper/gradle-wrapper.properties`；APK 版本从 `pubspec.yaml` 读取。无需 Go、gomobile 或第三方代理 AAR。

```powershell
flutter pub get --enforce-lockfile
.\tool\Test-AndroidTunnel.ps1 -KotlinHome $kotlinHome -JavaHome $jdkHome -AndroidJar $androidJar
.\tool\Build-AndroidApks.ps1 -Gradle $gradleExecutable -NoticesFile $noticesFile -NoticesSha256 $noticesSha256
```

`.github/workflows/android-release.yml` 在 GitHub 托管 Android 模拟器上验证实际应用流量、按应用和目标分流、直连与代理出口、TLS 拒绝、未选应用、拒绝规则及停止恢复。只有真实 TUN 验收通过才上传两种架构的未签名构建资产。本机不运行模拟器、不切换网络。最终验证结果以对应提交的 Actions 记录为准。

Gradle 只输出未签名 APK。正式密钥保留在本机受保护目录，不能上传到 GitHub runner。维护者在本机签名并运行 `tool/Stage-AndroidRelease.ps1`、`tool/Verify-AndroidRelease.ps1`；检查签名、版本、ABI、16 KiB 对齐、许可和隐私后，发布原始 APK 及 `.sha256`。用户只下载对应架构的一个 APK，ARM64 手机通常选择 `arm64-v8a`。

联合发版从 `main` 手动运行 `Release`，选择 `Combined` 并输入版本标签。Android 流量验收与 Windows 安装卸载验收通过后，Windows 资产进入私有草稿；本机签名 Android APK，核对 `tool/Verify-CombinedRelease.ps1` 要求的六项资产及源码提交后才公开。Release 不上传 ZIP，不将旧包改名为新版本。

Android 的旧 Go 核心与旧版许可锁仅用于历史版本维护；旧标签仍保留对应源码。新包不会链接这些核心，不能用历史 APK 作为新版本验收证据。

## 卸载与维护

- 在 Windows「设置 → 应用 → 已安装的应用」中卸载。卸载会保留独立工作区数据；不用时可以手动删除 `%LOCALAPPDATA%\RoutingStudio\bridge\workspace`，不要删除 Clash 自己的配置。
- 开发从 `feature/*` 或 `fix/*` 分支提交 PR，不直接推送 `main`。发布流程、验证要求和信息脱敏规则见 [贡献指南](CONTRIBUTING.md)。

## 许可

RoutingStudio 自有代码和文档按 [MIT](LICENSE) 许可发布。Windows 包在 `data/flutter_assets/NOTICES.Z` 中保留 Flutter 及其依赖的许可声明，并附带 .NET 运行时的 `licenses/.NET-LICENSE.TXT` 和 `licenses/.NET-THIRD-PARTY-NOTICES.TXT`。

Windows 包的 `bridge/native/wintun.dll` 是 WireGuard LLC 官方 Wintun 0.14.1 预编译 DLL，适用随包的 `licenses/Wintun-Prebuilt-LICENSE.txt`。根据第 3(d) 条，未经事先书面同意，仅可将未修改的 DLL 随只通过 `wintun.h` 许可 API 使用它的软件一并分发。Windows 版的协议认证与分流由 RoutingStudio 实现，Wintun 仅提供虚拟网卡。

Windows 包中的 WinDivert 2.2.2-A 按 LGPLv3 分发，原许可见 `licenses/WinDivert-2.2.2-LICENSE.txt`，[取源与重链接方式](licenses/WinDivert-2.2.2-SOURCE.md)随包提供。WinDivert 提供包捕获和注入接口；协议、认证和分流由 RoutingStudio 自有代码实现。

包含 Mihomo 的历史 Android APK 不按纯 MIT 分发；正式包的对应源码入口和第三方声明随该版提供。发布要求见[贡献指南](CONTRIBUTING.md#发版)。
