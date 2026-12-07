# RoutingStudio

Windows 与 Android 图形化分流工作台。按应用、域名和地址选择出口，查看实际连接与规则命中。

[下载安装包](https://github.com/jz-jz/routingstudio/releases/latest) · [快速开始](#快速开始) · [开发与验证](docs/development.md) · [参与贡献](CONTRIBUTING.md) · [MIT 许可](LICENSE)

![Windows 规则工作台：选择应用、编辑条件和出口](docs/images/windows-rules.png)

## 主要功能

| 功能 | 使用方式 |
| --- | --- |
| 应用与域名分流 | 选择程序或填写域名、IP、端口，再指定代理、直连或拒绝；Windows 覆盖经身份核实的子进程。 |
| 配置导入 | Windows 可预览本机 Clash Verge Rev 配置或选择 YAML；确认后导入，自建规则优先生效。 |
| UniVPN 账号 | Windows 支持站点导入、证书核对、手动及按需连接；密码与验证码只用于当前会话。 |
| 连接诊断 | 查看实际来源、目标、出口、命中规则、流量及失败原因；日志可搜索和复制。 |
| 快捷分流 | 从已识别连接或日志选择域名、应用及出口；相同条件更新并置顶，`DIRECT` 明确显示为直连。 |
| 规则热更新 | Windows 运行时点击「保存并应用」；新连接使用新规则，已有连接继续传输。 |
| 版本更新 | 手动检查、下载和更新，也可启用自动更新；校验通过且安全退出后替换，保留工作区。 |
| 开机启动 | Windows 登录时打开工作台；Android 可选在已授权且配置完整时开机恢复 VPN，均默认关闭。 |
| 托盘运行 | Windows 关闭或最小化后收起到可用托盘；从托盘或窗口菜单正常退出。 |

## 快速开始

### Windows

1. 从 [Releases](https://github.com/jz-jz/routingstudio/releases/latest) 下载 x64 MSI 和同名 `.sha256`，使用下方命令核对 SHA-256 后安装。安装包目前没有 Authenticode 签名，散列校验不等同于签名。

   ```powershell
   Get-FileHash .\RoutingStudio-<版本>-Windows-x64.msi -Algorithm SHA256
   ```

   本地免安装版需保留完整文件夹，运行 `RoutingStudio.exe`；移动时一并保留 DLL、`data`、`bridge` 和 `licenses`。
2. 在「配置」预览本机配置或选择可信 YAML，核对摘要后确认。到「规则」选择应用或新增条件，并指定出口。
3. 在「配置 → 分流与接入」选择模式，再「保存并启动」。默认 **系统分流 · TUN** 需要 Windows 10 2004 及以上 x64 和管理员权限；真实双向自检通过后才显示生效。**仅本地入口 · 高级** 需要把「代理地址」填入目标应用，不接管系统网络。
4. 在「连接」核对实际命中与失败原因。修改规则后「保存并应用」。结束使用时从托盘或窗口菜单退出；关闭窗口可能只是收起到托盘。

![选择正在运行的应用，或从 exe 文件选择](docs/images/windows-application-picker.png)

策略组可在「配置 → 策略组选项」切换；`DIRECT` 表示使用本机出口。Clash 原规则只读，自建规则单独编辑。导入不会复制订阅 URL 或令牌，也不会自动刷新订阅。

「配置 → 应用更新」支持免安装版原地更新及安装版升级。自动模式在启动和每隔 24 小时检查；分流、账号会话或检测仍在运行时等待手动重启，不自动断开。登录启动只打开工作台，TUN 仍需管理员授权，Windows 的启动应用设置也可以停用登记项。

「配置 → 分流与接入 → IPv6 转发」可跟随导入配置、启用或禁用 IPv6。导入配置若为 `ipv6: false`，界面会明确显示；选择启用只覆盖当前工作区，原 YAML 保持不变。运行中修改后「保存并应用」。

### Android

1. 下载对应架构的 APK 与校验文件；ARM64 手机通常选择 `arm64-v8a`。仅安装可信来源并核对 SHA-256 的包。
2. 在「应用范围」选择进入 VPN 的应用，导入受支持的配置并确认预览，再按系统提示授权连接。规则决定所选应用流量的出口，应用范围外保持原网络路径。
3. 查看连接状态和实际流量；停止后恢复原网络。Android 同一用户只能运行一个系统 VPN。

「最近连接」可快捷保存应用或域名规则，下次重连生效。「应用更新与启动」管理更新和开机恢复；自动更新在打开应用时检查和下载，VPN 停止后仍须在 Android 系统界面确认安装。首次安装来源授权需要手动操作。

<p>
  <img src="docs/images/android-home.png" alt="Android 首页：连接状态和配置入口" width="270" />
  <img src="docs/images/android-account.png" alt="Android 账号页：网关、端口与用户名" width="270" />
</p>

截图使用演示工作区。Android 图片为 Flutter 组件渲染，不能代替真机或 VPN 验收。

### UniVPN

导入只增加可选出口，不会自动把所有流量送入 UniVPN。在应用或域名规则中选择对应账号即可；纯 UniVPN 工作区的未匹配流量默认直连，已有外部配置的默认规则保持原语义。

Windows 在「配置 → UniVPN 站点与账号」导入并核对网关、端口和用户名，再手动连接或启用按需连接。按需模式仅在规则命中后认证，空闲五分钟断开；认证失败会暂停。私有 CA 网关需先核对完整 SHA-256 证书指纹，再仅固定该站点证书。

认证成功与系统分流生效分别显示。Android 当前只能导入站点与用户名，**尚不支持 UniVPN 直连**。

Windows 支持 IPv6 直连及受支持的代理。UniVPN 当前使用 IPv4 协议子集；已识别的双栈域名可通过同一 UniVPN 出口连接 A 记录，纯 IPv6 目标明确报错。原始地址拒绝规则仍生效，不静默改走直连。这不等于 UniVPN 原生 IPv6，详见[协议边界](docs/development.md#univpn)。

## 支持范围

| 平台 | 已实现范围与限制 |
| --- | --- |
| Windows | 自研核心支持 `DIRECT`、`REJECT`、HTTP、SOCKS5 及 UniVPN IPv4 子集。HTTP/SOCKS5 仅转发 TCP；TUN 的 UDP、IPv6 和 DNS 还有协议限制，见[详细边界](docs/development.md#协议与流量边界)。 |
| Android | 自研 Kotlin 核心支持 TCP、内建 DNS，以及直连、拒绝、HTTP/HTTPS CONNECT、SOCKS5。普通 UDP/QUIC、ICMP、远程提供器和策略组未实现，不支持的配置明确拒绝。 |
| 兼容与验证 | 兼容部分 Clash YAML 不等于支持所有 Clash 协议。Windows 已在受控实际 Legacy 网关验证登录、IPv4 参数和数据通道 DNS 往返；其他网关与完整企业认证能力不能据此推定。各版验证以对应提交的 CI 和发行记录为准。 |

运行日志在内存保留最新 200 条，不自动落盘；不包含密码、验证码或原始订阅 URL。识别出的目标域名和程序路径用于快捷分流，仅保留在本机内存中。只统计 RoutingStudio 实际处理的流量。出口检测访问 `https://api.ipify.org/`，对方会看到请求公网 IP；该检测不能证明其他应用已接入。

## 开发与维护

构建环境、测试命令、驱动校验和协议细节见[开发与验证](docs/development.md)；分支、公开信息和联合发版流程见[贡献指南](CONTRIBUTING.md)。本机只做明确选择的手动代理回环、编译及只读包检查，系统网络与安装卸载验收在隔离 runner 进行。

Windows 在「设置 → 应用」卸载，独立工作区数据会保留。确认不再需要后可手动移除 `%LOCALAPPDATA%\RoutingStudio\bridge\workspace`，不要删除其他工具的配置。

## 许可

自有代码与文档采用 [MIT](LICENSE)。发行包保留 Flutter、.NET 及其他依赖声明。Wintun 0.14.1 使用随包的原始预编译许可；WinDivert 2.2.2-A 按 LGPLv3 分发，参见[源码与重链接说明](licenses/WinDivert-2.2.2-SOURCE.md)。驱动许可不随项目改为 MIT。

历史 Android 第三方核心的对应源码、锁定输入与许可仍由相应版本标签提供；新版 Kotlin 包不链接这些核心。详见[许可与对应源码](docs/development.md#许可与对应源码)。
