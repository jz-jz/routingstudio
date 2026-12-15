# 开发与验证

[日常使用](../README.md) · [分支、签名与发版](../CONTRIBUTING.md)

## Windows

使用 PowerShell 7、Flutter 3.44.6、.NET 10 SDK 和带「使用 C++ 的桌面开发」工作负载的 Visual Studio。目标架构为 x64。WiX CLI 版本由项目工具锁固定。

```powershell
flutter pub get --enforce-lockfile
dart analyze lib test tool --fatal-infos
$env:ROUTINGSTUDIO_TEST_SNAPSHOTS = (Resolve-Path test/fixtures).Path
flutter test --no-pub
.\tool\Test-NativeCore.ps1
.\tool\Build-WindowsBundle.ps1
```

| 任务 | 脚本 |
| --- | --- |
| 生成 MSI 与 SHA-256 | `Build-Release.ps1`，输出到 `build/release/windows` |
| 只读检查 MSI | `tool/Verify-WindowsRelease.ps1` |
| 导出免安装版 | `tool/Export-WindowsPortable.ps1`，传入同次构建的 Flutter Release、桥接 publish 和 `project.assets.json` |
| 系统流量、回包注入与停止恢复 | `tool/Test-WindowsCapture.ps1`，在托管 Windows runner 验收 |
| 真实升级与失败回滚 | `tool/Test-WindowsUpdateLifecycle.ps1`，在托管 Windows runner 验收 |
| 真实 SSH 连续性 | `tool/Test-WindowsSshContinuity.ps1`，输入已授权服务器、账号、密钥路径及可选 manual HTTP 入口 |

本机网络回环使用明确选定的 `manual` 模式。TUN、驱动、系统代理和安装卸载由一次性 GitHub 托管 runner 验证。升级测试使用固定校验值的 3.6.0 和 3.8.1 安装包，覆盖免安装及 MSI 的迁入和回滚。清理旧发行前先检查该依赖。

原生回归包含 WinDivert 启动关闭失败、接收超时后的模块保留和恢复重试，以及真实子进程的最终退出码检查。`tool/Test-WindowsRuntime.ps1 -Bridge <完整包中的桥接程序> -Application <主程序>` 使用独立 manual 工作区验证界面分离、重接原宿主、启停、最终收尾及维护重开后的宿主路径；`tool/Test-WindowsFrame.ps1` 验证窗口与版本指针并统一回收暂存。这些测试不代替真实 TUN 验收。

SSH 连续性测试复用当前用户已信任的主机密钥，关闭 `ServerAliveInterval` 和 `TCPKeepAlive`，在同一真实 SSH 会话中验证至少 90 秒空闲、随机挑战、双向各 1 MiB 的 SHA-256 及正常 EOF。远端需提供 POSIX `sh`、`sha256sum`、`dd` 和 `/dev/zero`，测试不在远端写文件。结果只输出阶段、耗时及固定错误分类，密钥和认证日志不进入交付物。直连和 manual 入口需分别验证，且结果不代替 TUN 路径验收。

托管 Windows runner 的 `tool/Test-WindowsSshCaptureFixture.ps1` 用临时 OpenSSH 服务，经真实 TUN、NAT 和产品的 HTTP CONNECT 出口验证 SSH 连续性。该场景只覆盖合成目标和临时出口的额外真实协议回归。用户原先指定的出口和断连现场需另行验证。

驱动暂存在 `build`，打包前核对官方来源、散列、签名及原始许可。使用 [Wintun 锁文件](../licenses/Wintun-0.14.1.lock.json)和 [WinDivert 锁文件](../licenses/WinDivert-2.2.2.lock.json)固定输入。遇到 Windows 长路径限制时，用临时盘符映射当前项目。

## Android

使用 Flutter 3.44.6、Gradle 9.1.0、JDK 17、Android SDK 36、Build Tools 36.0.0 和 NDK 28.2.13676358。Gradle 版本与散列由 wrapper 固定，安装包版本读取 `pubspec.yaml`。Flutter 负责界面，Kotlin 与 Android 原生 API 负责流量接入。

```powershell
flutter pub get --enforce-lockfile
.\tool\Test-AndroidTunnel.ps1 -KotlinHome $kotlinHome -JavaHome $jdkHome -AndroidJar $androidJar
.\tool\Build-AndroidApks.ps1 -Gradle $gradleExecutable -NoticesFile $noticesFile -NoticesSha256 $noticesSha256
```

命令使用本次核对过的工具、许可文件和声明散列。Gradle 输出 ARM64 和 x86_64 未签名 APK。正式签名后，使用 `Stage-AndroidRelease.ps1` 和 `Verify-AndroidRelease.ps1` 核对版本、签名、ABI、16 KiB 对齐、许可及包内隐私。

`.github/workflows/android-release.yml` 在托管模拟器中让独立应用实际发起连接，检查应用范围、目标匹配、出口、拒绝和停止恢复。协议回环和连接界面各自验证，系统接入还须通过真实 TUN 数据收发。

### 配置与命令回归

- Windows：在有未保存策略组选择时发起导入确认，旧配置和当前草稿都应保留。校验应使用界面当前候选，不应为校验自动写入工作区。规则热应用和真实撤网仍分别验收。
- Windows 连接记录：分别检查新版宿主和热更新后仍在运行的旧宿主。正常关闭应保留在历史中，不计入“仅拦截/失败”；匹配前失败和兜底拒绝不能显示为规则命中。确认 UDP 规则拒绝与出口不支持 UDP 的提示不同，真实超时仍可筛出。
- Android：带原生通道验证 IPv6 与策略组写入，在未连接和已连接时均应正常返回。连接记录查询超时不能取消其他命令，晚到的旧回复不能结束下一次查询。比较导入配置中正常与行末有空格的 IPv6 值，两者的应用结果应一致。
- Android 保存与应用：在配置写入成功后模拟服务断开或重载超时，快捷规则、策略组、IPv6 和订阅应提示已保存但未确认应用。配置页只重读已保存值，不重复写入或自动重连；写入失败时不得提示已保存。
- Windows 启动边界：系统代理可能先指向本地入口。经该入口命中 UniVPN 的新连接等待接入发布，取消或失败时结束等待，不回落直连。网络恢复重试后须先完成更新事务核验再开放启动。验收用同一应用、同一目标对照启动前的直连及启动后经 HTTP／SOCKS5 的新连接；本机回环不代替真实 TUN、PAC 或企业分域 DNS。
- Windows 自动认证：只为明确授权且密码已保存的认证域和 TLS 名称保存非秘密授权。验证停止（包括代际旧连接清理）、重新启动后首次命中、等待验证码、忘记凭据或撤销授权、配置身份变化、同一站点连接只启动一次。合成协议测试不代替真实网关验收。

## 协议与流量边界

| 项目 | Windows | Android |
| --- | --- | --- |
| 系统接入 | Wintun 和 WinDivert，默认 TUN。按进程匹配，并覆盖经身份核实的子进程。 | `VpnService` 按选定应用接入。应用范围外使用原网络。 |
| IPv6 | 支持 IPv6 TCP 与直连 UDP。工作区可跟随或覆盖导入配置。 | 支持 IPv6 TCP 与直连 UDP。工作区可跟随或覆盖导入配置。 |
| 代理出口 | HTTP、SOCKS5 支持 TCP。另可选直连、拒绝或 UniVPN。 | HTTP/HTTPS CONNECT、SOCKS5 支持 TCP。另可选直连、拒绝或 UniVPN。 |
| 配置 | 自建规则优先，导入规则按源配置顺序匹配。 | 兼容部分 YAML 和手动 `select` 策略组，当前不支持远程规则提供器。 |
| 其他流量 | UDP 仅支持直连；ICMP、IP 分片及不支持的 IPv6 扩展头不转发。 | 内建 DNS 独立处理。UDP 仅支持直连；ICMP、分片及不支持的 IPv6 扩展头不转发。 |

启动成功须通过网卡双向随机挑战。停止、启动失败、取消和异常退出按资源归属进行恢复。启用 IPv6 后，IPv6 连通性仍取决于物理网络和实际出口。对原生 IPv6 的验收需证明 IPv6 目标的真实收发。

### UniVPN

Windows 端 UniVPN 内部 TCP 流的握手、空闲与收尾跟随所属会话的报文映射，普通 NAT、UDP 和按需认证的空闲策略不变。

当前实现覆盖公开记录的 Legacy 与 v1 的 IPv4 子集。协议资料描述 IPv4 参数和数据通道，尚未确认 IPv6 租约、路由和数据协商。网关外层 TLS 的地址族与隧道承载的地址族独立。 [Legacy/V1 观察记录](https://github.com/NixaVulpi/UniSpoke/blob/e8df112053ba3e8585109cbc8fee6c66561e4d29/docs/protocol.md) · [V1 协议记录](https://github.com/Bruce-lhq/univpn-connect/blob/b66035ccbeec739bc4a079dc19ee8471e2d385d8/docs/protocol.md)

IPv6 连接的原始地址仍参与规则匹配。可信 DNS 或 TLS SNI 识别出的双栈域名，可尝试经已选 UniVPN 会话连接 A 记录。纯 IPv6 目标返回明确失败。认证兼容范围以相应平台真实网关验收为准。

导入仅增加可选出口，保留现有配置的默认规则。纯 UniVPN 配置未匹配时选择直连。密码与验证码只在当前认证会话使用。私有证书需核对完整 SHA-256 指纹并限定到对应站点；证书过期、指纹变化或通道身份不一致时拒绝连接。

## 更新与恢复

新版 Windows 宿主在复用更新缓存或开始安装前，会重新在线核对正式版、安装包及 SHA-256。无法核验时不安装；恢复网络后可重新检查。热交接暂时保留旧宿主时，需正常退出并重新打开，才会启用新版宿主的检查。

Windows 从固定 GitHub 仓库的正式 Release 读取更新，核对版本、包名、体积和 SHA-256。从 3.8.1 或更早版本迁入时由旧版更新助手重启应用，执行文件清单替换或 Windows Installer 事务。支持热交接的宿主先显示并核验候选窗口，再提交版本指针和路由核心，已有连接和宿主保持运行。正常退出重开后，稳定入口启动指针目录中的新版宿主，继续使用稳定目录中的用户工作区。仅回收有本程序归属记录且无进程占用的退役版本。Android 还核对包名、versionCode、ABI 和当前安装签名，由系统确认安装。

免安装更新中断且程序目录暂缺时，先退出目标目录下的工作台和桥接进程，再核对事务目录 `plan.json` 的 `Target`。在确认归属后，以原运行权限运行事务保留的助手：

```powershell
& "$stage\payload\bridge\RoutingBridge.exe" --apply-update "$stage\plan.json"
```

`$stage` 指 Windows 本地应用数据中 `RoutingStudio.Updates` 下对应的事务目录。助手只恢复能够核验归属的安装，无法确认状态时保留事务。

## 许可与对应源码

自有代码采用 [MIT](../LICENSE)。发行包保留 Flutter 与 .NET 的许可声明。Wintun 预编译 DLL 按原始许可再分发；WinDivert 2.2.2-A 按 LGPLv3 分发。 [WinDivert 对应源码及重链接说明](../licenses/WinDivert-2.2.2-SOURCE.md)

Android 的第三方声明链接到与 APK 一致的固定版本标签。保留已经分发的制品所依赖的标签、对应源码、锁定输入和许可。 [联合发版流程](../CONTRIBUTING.md#发版)
