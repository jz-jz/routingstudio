# 开发与验证

本文记录构建、验收与协议范围。日常使用见 [README](../README.md)，分支和发版流程见[贡献指南](../CONTRIBUTING.md)。

## Windows

构建需要 PowerShell 7、Flutter 3.44.6、.NET 10 SDK，以及安装「使用 C++ 的桌面开发」工作负载的 Visual Studio。发布目标为 x64；WiX CLI 版本由项目工具锁固定。

```powershell
flutter pub get --enforce-lockfile
dart analyze lib test tool --fatal-infos
$env:ROUTINGSTUDIO_TEST_SNAPSHOTS = (Resolve-Path test/fixtures).Path
flutter test --no-pub
.\tool\Test-NativeCore.ps1
.\tool\Build-WindowsBundle.ps1
```

本机必须显式使用 `manual` 流量接入模式，不创建 TUN、不装卸驱动、不改变系统网络。系统分流与安装卸载仅在 GitHub 托管临时 Windows runner 验收。回环与编译通过不能代替真实 TUN 验收。

- CI 用 `Build-WindowsBundle.ps1 -BuildNativeTests` 构建托盘、窗口及程序启动测试，使用 `Test-WindowsCapture.ps1` 验证真实报文转发、反向注入、应用规则和停止恢复。
- `Build-Release.ps1` 在 `build/release/windows` 生成 MSI 与 SHA-256；发行包只含运行文件和必需许可，不含用户工作区。
- `Verify-WindowsRelease.ps1` 可只读核对 MSI 数据库与散列。本机检查包时使用它或只读解包，不运行安装器。
- 免安装导出使用 `Export-WindowsPortable.ps1`：传入同次构建的 Flutter Release、桥接 publish 和 `project.assets.json`，输出到 `build` 下尚不存在的目录。脚本核对运行时版本并生成完整目录与逐文件 `SHA256SUMS`。

### 驱动与打包

`Stage-Wintun.ps1` 按 [Wintun 锁文件](../licenses/Wintun-0.14.1.lock.json)的官方 HTTPS 地址取固定包，不跟随重定向；校验 ZIP、DLL、许可散列，要求 DLL 的 Authenticode 签名有效且签名者为 WireGuard LLC。

`Stage-WinDivert.ps1` 按 [WinDivert 锁文件](../licenses/WinDivert-2.2.2.lock.json)核对 ZIP、DLL、SYS 与许可散列，并核验 SYS 签名。包内保留原始许可与[源码及重链接说明](../licenses/WinDivert-2.2.2-SOURCE.md)。单独的驱动加载探针不能证明应用流量已被接管。

驱动下载与展开缓存只在本轮 `build` 保留，不进入发行包。Flutter AOT 构建临时把生成的注册文件改为 `package:` URI，退出后恢复，避免记录构建机用户名。长路径问题用临时盘符映射唯一源码目录，不复制项目。

## Android

当前版本使用自研 Kotlin 核心与 Android 原生 API，不链接历史 Go、Mihomo 或 EasyTier 核心；无需 Go、gomobile 或第三方代理 AAR。

构建需要 Flutter 3.44.6、Gradle 9.1.0、JDK 17、Android SDK 36、Build Tools 36.0.0 和 NDK 28.2.13676358。Gradle 版本与校验值固定在 `android/gradle/wrapper/gradle-wrapper.properties`，版本号从 `pubspec.yaml` 读取。新包仅构建 ARM64 与 x86_64。

```powershell
flutter pub get --enforce-lockfile
.\tool\Test-AndroidTunnel.ps1 -KotlinHome $kotlinHome -JavaHome $jdkHome -AndroidJar $androidJar
.\tool\Build-AndroidApks.ps1 -Gradle $gradleExecutable -NoticesFile $noticesFile -NoticesSha256 $noticesSha256
```

命令中的路径和声明散列应来自本次已核对的真实工具与许可输入。

界面采用 Flutter 官方中文本地化和系统无衬线字体，不额外打包整套字体。排版回归覆盖 320–480dp、最高两倍字号与键盘展开后的滚动；离屏组件图片不能代替真机或 VPN 流量验收。

`.github/workflows/android-release.yml` 在托管模拟器验证实际应用流量、按应用与目标分流、直连与代理出口、TLS 拒绝、未选应用、拒绝规则及停止恢复。真实 TUN 验收通过后才上传两种架构的未签名资产。本机不运行模拟器或切换网络。

Gradle 只输出未签名 APK。正式密钥保留在本机受保护目录，不上传到 runner。本机签名后使用 `Stage-AndroidRelease.ps1` 与 `Verify-AndroidRelease.ps1` 检查签名、版本、ABI、16 KiB 对齐、许可和隐私；正式发布上传原始 APK 与校验文件，不上传 ZIP。

## 协议与流量边界

### Windows 流量

- 默认 TUN 处理受支持的 IPv4/IPv6 TCP 与 UDP。IPv6 还取决于配置、物理出口和上游；进入 TUN 的 ICMP、IP 分片及不支持的 IPv6 扩展头不会转发。
- 出口包括 `DIRECT`、`REJECT`、HTTP、SOCKS5 和 UniVPN IPv4 子集。HTTP/SOCKS5 上游只转发 TCP，命中它们的普通 UDP 会明确拒绝。虚拟 DNS 使用物理出口；其他 53 端口流量先判断 UniVPN 接管，未接管的 DNS 使用物理出口。
- 进程规则覆盖该进程和经 Windows 身份核实的子进程，连接页仍显示真实发起进程。选择应用不会启动 TUN，也不表示 TUN 只捕获选中的应用。
- TUN 对旧 HTTP CONNECT 和无认证 SOCKS5 按最终网站与端口选路，隔离旧代理认证信息。普通绝对地址 HTTP 通过本应用的默认入口处理；TUN 直连路径保留原始目标。加密的旧代理无法解密，应在应用中改用本工具入口。
- 配置关闭 IPv6 时，内建 DNS 对 AAAA 返回空回答；旧 IPv6 连接的 TLS SNI 域名可交由 IPv4 HTTP/SOCKS5 上游解析，仍执行原始地址拒绝规则。普通 HTTP、无域名 IPv6 及本地 IPv6 拨号仍受限制，不自动开启系统 IPv6 或切换出口。
- 系统接入必须通过真实网卡双向随机挑战。启动失败、取消、停止与异常退出均清理本次资源；只管理本次网卡、路由、防火墙与代理租约，恢复前核对归属。

### UniVPN

导入账号仅增加规则可选出口；纯 UniVPN 工作区未匹配流量使用 DIRECT，不生成全局 UniVPN 规则。已有 YAML 的默认规则保持不变。

当前 UniVPN 通道是已验证的 IPv4 子集。已核对的 [Legacy/V1 观察记录](https://github.com/NixaVulpi/UniSpoke/blob/e8df112053ba3e8585109cbc8fee6c66561e4d29/docs/protocol.md) 和 [V1 文档](https://github.com/Bruce-lhq/univpn-connect/blob/b66035ccbeec739bc4a079dc19ee8471e2d385d8/docs/protocol.md) 未定义或验证 IPv6 租约、路由及数据协商；不能据此推定厂商完整协议不支持 IPv6，也不能把网关外层 TLS 使用 IPv6 等同于承载内层 IPv6。仅放宽包格式检查无法提供原生 IPv6。

透明 IPv6 TCP 的原始地址仍参与规则判断。仅当域名来自无歧义且未过期的 DNS 记录或有效 TLS SNI，才允许在选定 UniVPN 会话中连接其 A 记录；未核验 HTTP Host 不改写原始目标。纯 IPv6 字面目标或无 A 记录名称显示明确能力码，不伪造 IPv4 地址或静默直连。其他出口的 IPv6 支持独立于此限制，工作区可显式覆盖导入配置的 IPv6 开关，原 YAML 不变。

Windows 已实现公开记录的 Legacy HTTPS 登录和 v1 双 TLS 通道 IPv4 子集。受控实际 Legacy 网关验证包括账号认证、IPv4 参数分配及数据通道 DNS 往返，验证未改变本机网络。不能据此声称完整企业 VPN 或所有网关兼容；额外认证与终端合规要求未实现时明确失败。

UniVPN 出口需要 TUN 就绪、网关已认证并命中规则；数据通道仅承载 IPv4，匹配它的 IPv6 不会经网关转发。手动连接保持到主动断开，按需连接命中时认证、五分钟无流量断开，失败后暂停而不反复认证。密码和验证码不持久化，关闭按需、停止代理与退出时清除。

站点用户名优先取 INI 的非空 `[GLOBAL] UserName`，其次 `ProfileUser`；缺失时明确显示未填写。手工补填保存在独立工作区，后续导入未提供用户名时保留。私有 CA 可经用户核对完整 SHA-256 指纹后仅固定站点证书；过期、指纹变化或双通道身份不一致均拒绝，默认仍使用系统 TLS 校验。

### Android 流量

通过 `VpnService` 和系统 TCP 栈转发，支持 `DIRECT`、`REJECT`、HTTP/HTTPS CONNECT、SOCKS5，以及应用包名、域名、网段和端口规则；未命中规则默认拒绝。仅支持 TCP 与内建 DNS，普通 UDP、QUIC、ICMP、分片和未实现的配置不会静默直连。

「应用范围」决定哪些应用进入 VPN，规则决定其出口；应用外流量不变。RoutingStudio 自身 UID 只用于受控 TUN 回程，公网套接字必须经过 `protect()`。启动以 TUN 双向随机挑战通过为准。

导入只接受当前支持的字段与协议，不下载远程资源；失败或取消不覆盖原配置。`proxy-groups`、远程提供器和其他节点协议当前拒绝。应用规则的 `PROCESS-NAME` 填 Android 包名；不同应用访问同域名的规则片段示例：

```yaml
rules:
  - 'AND,((PROCESS-NAME,com.example.first),(DOMAIN,example.com)),Outlet-A'
  - 'AND,((PROCESS-NAME,com.example.second),(DOMAIN,example.com)),Outlet-B'
  - MATCH,REJECT
```

完整配置还需要受支持的代理节点和内建 DNS，不能直接使用桌面配置。Android 的 INI 导入仅保存站点与用户名到应用私有存储，不读取其他应用私有数据、不导入密码；尚不支持 UniVPN 认证或直连。

## 应用更新与恢复

Windows 更新只读取固定 GitHub 仓库的正式 Release，核对版本、资产名、体积与 SHA-256；MSI/CAB 以数据方式展开，不运行安装器来解包。免安装更新按运行文件清单替换，保留工作区和未知用户文件；安装版使用 Windows Installer 事务。主窗口首帧、桥接状态和网络恢复确认后才提交，启动失败则回滚。共享驱动或文件仍被占用时，不强制停止其他程序或服务。

Windows `tool/Test-WindowsUpdatePackage.ps1` 只读检查真实更新包与文件保留；`tool/Test-WindowsUpdateLifecycle.ps1` 仅在托管 runner 从固定的 3.6.0 验收两种分发方式的实际升级、窗口确认和崩溃回滚。安装卸载回归还验证登录启动开关、不同工作目录启动及卸载清理自有登记。

便携目录交换的两次重命名之间若断电，程序目录可能暂缺。更新事务、完整候选与旧版备份保留在本机；不要直接删除它们。先退出目标目录的所有工作台和桥接进程，再以原运行权限，在对应 `%LOCALAPPDATA%\RoutingStudio.Updates\<事务目录>` 使用保留的助手尝试恢复：

```powershell
& "$stage\payload\bridge\RoutingBridge.exe" --apply-update "$stage\plan.json"
```

`$stage` 为所属事务目录；先核对 `plan.json` 的 `Target`。助手只恢复已经核验归属的旧版，不能确认 Windows Installer 状态时保留事务并阻止再次更新，不自动猜测或移动文件。

Android 更新额外核对包名、递增 versionCode、当前安装签名与实际原生 ABI；系统始终要求安装确认。开机恢复默认关闭，仅复用已保存配置与既有 VPN 授权，检测到其他 VPN 时跳过。配置通过 AtomicFile 提交/恢复，并用进程内锁与文件锁串行化多实例、VPN 独立进程的读写，避免恢复过程干扰正在提交的写入。

## 许可与对应源码

自有代码采用 MIT。Windows 保留 Flutter 的 `data/flutter_assets/NOTICES.Z`、.NET 的 `licenses/.NET-LICENSE.TXT` 与 `licenses/.NET-THIRD-PARTY-NOTICES.TXT`。

Wintun 0.14.1 预编译 DLL 的使用与再分发受原许可约束。按第 3(d) 条，未经事先书面同意，仅可把未修改 DLL 随只通过 `wintun.h` 许可 API 使用它的软件分发。WinDivert 2.2.2-A 按 LGPLv3 分发，发行包保留原许可及对应源码与重链接说明。

当前 Android 包保留经核对的第三方声明，标题与对应源码 URL 必须匹配固定版本标签。历史含 Mihomo 的 APK 不按纯 MIT 分发；其实现、锁定输入及许可维护工具保留在历史发行标签。清理主分支废弃构建链不改变既有发行义务，不删除历史标签或对应源码。

联合发版、六项资产校验、草稿重试与维护输入要求统一见[贡献指南](../CONTRIBUTING.md#发版)。
