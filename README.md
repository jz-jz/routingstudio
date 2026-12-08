# RoutingStudio

RoutingStudio 按应用、域名、IP 或端口分流 Windows 和 Android 的流量。选择直连、代理节点、UniVPN 或拒绝后，可以查看每条连接实际命中的规则。

[下载安装包](https://github.com/jz-jz/routingstudio/releases/latest) · [快速开始](#快速开始) · [排查连接](#排查连接) · [开发与验证](docs/development.md) · [MIT 许可](LICENSE)

![Windows 规则页，显示应用规则、选定出口和实际命中情况](docs/images/windows-rules.png)

## 下载

| 设备 | 在发行页选择 | 系统要求 |
| --- | --- | --- |
| Windows 电脑 | `Windows-x64.msi` | Windows 10 2004 或更新版本，x64 |
| 大多数 Android 手机和平板 | `Android-arm64-v8a.apk` | Android 10 或更新版本，ARM64 |
| x86_64 Android 设备或模拟器 | `Android-x86_64.apk` | Android 10 或更新版本，x86_64 |

从 [GitHub Releases](https://github.com/jz-jz/routingstudio/releases/latest) 下载安装包和同名 `.sha256`。可用 `Get-FileHash <文件> -Algorithm SHA256` 或 `sha256sum <文件>` 比对散列。Windows MSI 目前没有 Authenticode 签名。各版本支持的功能以对应发行说明为准。

## 快速开始

| 步骤 | Windows | Android |
| --- | --- | --- |
| **1. 导入配置** | 在「配置」预览检测到的 Clash Verge Rev 配置，或选择 YAML，再确认导入。 | 在「Clash 配置」选择 YAML，或通过「Clash 订阅」导入受支持的 HTTPS 订阅。 |
| **2. 选应用和出口** | 在「规则」点「选择应用」或「新建规则」，选择配置中的出口。 | 在「应用范围」勾选进入 VPN 的应用，再用「添加分流规则」选条件与出口。 |
| **3. 启动** | 使用默认的「系统分流 · TUN」，点「启动代理」或「保存并启动」，确认管理员授权。 | 点「启动 VPN」，确认 Android 的 VPN 授权。同一 Android 用户同时只能使用一个系统 VPN。 |
| **4. 确认命中** | 从目标应用发起一次新连接，在「连接」查看规则和实际出口。 | 从已选应用发起一次新连接，在「最近连接」查看应用、目标与出口。 |

例如，可以让浏览器访问指定网站时使用代理节点，让工作应用使用 UniVPN，其余流量交给默认规则。Windows 上自建规则优先于导入规则，编辑后点「保存并应用」。Android 保存快捷规则后，新连接会使用更新后的规则。

![Android 当前首页：导入 Clash 配置和 UniVPN 账号，选择应用后启动](docs/images/android-home.png)

**仅本地入口**是 Windows 的高级模式。使用此模式时，将「代理地址」填入需要代理的应用。需要系统级接入时，选择默认的 TUN。

## 使用 UniVPN

1. 从 Windows 的「配置 → UniVPN 站点与账号」或 Android 的「UniVPN 账号」导入站点文件，核对站点和用户名。若系统不信任该站点的证书，先通过站点管理员提供的可信渠道核对完整 SHA-256 指纹。
2. 在所需的应用或域名规则里选择 UniVPN。导入只增加可选出口，保留原配置的默认规则。只导入 UniVPN 的工作区，未匹配流量默认直连。
3. 选择**手动连接**或**按需连接**。Android 需先启动 VPN。按需模式在规则命中时认证，空闲后断开。密码和验证码只用于当前会话。

Android 若提示网关未提供 DNS，在「认证选项 → 隧道 DNS」填写管理员提供的 IPv4 DNS 地址。查询经该 UniVPN 通道发送，不会自动交给当前网络的 DNS。

## IPv6 与兼容范围

Windows 的 TUN 和 Android 的 VPN 都支持 IPv6 TCP、直连 UDP 和 A/AAAA 域名查询。若导入配置禁用了 IPv6，可以在 Windows 的「配置 → 分流与接入 → IPv6 转发」或 Android 的「规则与策略组 → 系统分流 IPv6」启用。连接需要网络和所选出口也支持 IPv6。

当前 UniVPN 通道支持 IPv4。对于识别到的双栈域名，应用可经同一 UniVPN 出口连接其 IPv4 地址。**纯 IPv6 目标需要支持 IPv6 的出口。** [查看协议与流量边界](docs/development.md#协议与流量边界)

两端支持 HTTP/HTTPS CONNECT、SOCKS5 的 TCP 出口，以及 IPv4/IPv6 直连 UDP。UDP 选到不支持的出口时会明确拒绝。Clash 配置只兼容部分字段和节点协议，导入预览会报告不支持的配置。

## 后台与更新

- **Windows** 可收起到托盘继续运行，也可通过托盘或窗口菜单「退出程序」。在「配置」管理应用更新和登录启动。登录启动只打开工作台。
- **Android** 的「应用更新与启动」可检查新版及开启开机恢复。更新时由系统确认安装。开机恢复需要已有 VPN 授权和有效配置，检测到其他 VPN 时会跳过。

## 排查连接

| 现象 | 先检查 |
| --- | --- |
| 已监听，但目标应用没有连接记录 | Windows 查看 TUN 自检结果。若使用仅本地入口，检查应用内的代理地址。Android 检查该应用是否在「应用范围」。 |
| 出口 IP 还是本机 IP | 在对应连接核对命中规则。走 `DIRECT` 时会显示本机公网出口。「检测出口 IP」显示检测请求的出口。应用级分流以目标应用的连接记录为准。 |
| UniVPN 已待命，但访问失败 | 查看连接是否命中 UniVPN 和账号是否已认证。遇到 IPv6 能力提示，检查目标是否有 IPv4 地址，或为该目标选择支持 IPv6 的出口。 |
| Windows 启动时回滚 | 在「连接 → 运行日志」查看首条失败原因。报告问题时附平台、版本、所选模式和脱敏日志。 |

出口检测会向页面列出的检测服务发出请求，对方可看到该请求的公网 IP。

RoutingStudio 自有代码与文档采用 [MIT](LICENSE)。第三方组件使用各自许可，声明随包分发。 [开发与验证](docs/development.md) · [参与贡献](CONTRIBUTING.md) · [报告问题](https://github.com/jz-jz/routingstudio/issues)
