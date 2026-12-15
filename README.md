<h1 align="center">
  <img src="docs/images/routingstudio.svg" alt="RoutingStudio · Windows 与 Android 分流工具" width="100%">
</h1>

<p align="center">
  <strong>给不同应用选出口，查清每条连接走了哪条规则。</strong><br>
  按应用、域名、IP 或端口分流，选择直连、代理节点、UniVPN 或拒绝连接。
</p>

<p align="center">
  <strong><a href="https://github.com/jz-jz/routingstudio/releases/latest">下载最新版 ↗</a></strong>
  &nbsp; · &nbsp; <a href="#快速开始">快速开始</a>
  &nbsp; · &nbsp; <a href="#使用-univpn">UniVPN</a>
  &nbsp; · &nbsp; <a href="#排查连接">排查连接</a>
  &nbsp; · &nbsp; <a href="docs/development.md">开发文档</a>
</p>

<p align="center">
  <a href="docs/images/windows-rules.png"><img src="docs/images/windows-rules.png" width="71%" alt="Windows 规则页：查看应用、配置的出口和本次会话的命中情况"></a>
  <a href="docs/images/android-home.png"><img src="docs/images/android-home.png" width="26.6%" alt="Android 首页：连接状态、Clash 配置与 UniVPN 账号"></a>
</p>

## 下载

在 [GitHub Releases](https://github.com/jz-jz/routingstudio/releases/latest) 的 **Assets** 中，按文件名末尾选择安装包：

| 设备 | 系统要求 | 文件名末尾 |
| :--- | :--- | :--- |
| Windows 电脑 | Windows 10 2004 或更新版本，x64 | `Windows-x64.msi` |
| 大多数 Android 手机和平板 | Android 10+，ARM64 | `Android-arm64-v8a.apk` |
| x86_64 设备或模拟器 | Android 10+，x86_64 | `Android-x86_64.apk` |

Windows MSI 目前没有 Authenticode 签名。请同时下载同名 `.sha256` 文件，安装前核对散列。各版本支持的功能以发行说明为准。

<details>
<summary>如何校验安装包？</summary>

在下载目录打开终端，将 `<文件名>` 换成完整的安装包文件名。比较命令输出与同名 `.sha256` 中的散列；不一致时请勿安装。

- PowerShell：`Get-FileHash "<文件名>" -Algorithm SHA256`
- Linux：`sha256sum "<文件名>"`

</details>

## 快速开始

例如，工作应用走 UniVPN，浏览器访问指定网站时走代理节点，其余流量沿用原配置。先给一个应用设规则，再从这个应用发起**新连接**，就能核对实际出口。

### Windows

1. **导入配置。** 打开「配置」，点「预览本机配置」查看检测到的 Clash Verge Rev 配置，或点「手动选文件」选择 YAML。核对后确认导入。
2. **指定出口。** 在「规则」点「选择应用」或「新建规则」，选择应用、匹配条件和出口。
3. **启动分流。** 保留默认的「系统分流 · TUN」，点「启动代理」或「保存并启动」，确认管理员授权。无需逐个设置应用代理。
4. **核对结果。** 从目标应用访问网站，在「连接」查看命中的规则和实际出口。运行中修改规则后点「保存并应用」，再发起新连接。

<details>
<summary>规则优先级、本机配置变更与仅本地入口</summary>

- **规则顺序。** 自定义规则优先，之后按原顺序匹配 Clash 规则。两类规则都可逐条启停，保存后保留开关状态。
- **重新导入。** 只改 Clash 的监听端口、日志设置、YAML 注释或映射字段顺序，无需再次确认。规则、节点或策略组变化后，重新预览并确认导入。
- **应用归属。** 应用规则也匹配已核实的子进程。按应用或进程搜索连接，在详情中查看来源。已有连接仍在复用旧代理时，来源可能无法确认；规则检查不会断开连接或改动其他应用的代理设置。
- **仅本地入口。** 高级模式下，需将「代理地址」填入目标应用。监听成功不代表系统流量已接入。需要系统分流或使用 UniVPN 出口时，选择 TUN。

</details>

### Android

1. **导入配置。** 在「Clash 配置」选择本机 YAML，或在「Clash 订阅」导入受支持的 HTTPS 订阅。
2. **选择应用。** 在「应用范围」勾选需要分流的应用并保存，再点「添加分流规则」设置条件和出口。范围外的应用仍使用原网络。
3. **启动 VPN。** 点「启动 VPN」并确认系统授权。同一 Android 用户一次只能使用一个系统 VPN。
4. **核对结果。** 从所选应用发起新连接，在「最近连接」刷新，查看应用、目标和出口。也可以从这里添加快捷规则。

## 使用 UniVPN

**导入站点不等于所有流量都走 UniVPN。** 导入只会增加可选出口，保留原配置的默认规则。只导入 UniVPN 时，未匹配的流量默认直连。

1. 在 Windows「配置 → UniVPN 站点与账号」或 Android「UniVPN 账号」导入站点文件，核对站点和用户名。
2. 为工作应用或指定域名选择对应的 UniVPN 账号作为出口。Windows 使用 TUN，Android 需先启动 VPN。
3. 选择「手动连接」或「按需连接」。按需模式在规则命中时认证，空闲后断开。认证失败时，命中该出口的连接会报错，不会自动改走直连。

<details>
<summary>证书、密码与隧道 DNS</summary>

- **证书。** 系统不信任证书或已固定的指纹发生变化时，先通过管理员提供的可信渠道核对完整 SHA-256 指纹，再确认信任。过期证书不能确认。Windows 仅提示 TLS 服务名不匹配时，可修正服务名后手动重试。证书失败不会自动重复认证。
- **凭据。** Windows 可选「记住密码」，通过当前用户的 Windows 凭据管理器保存，可更新或忘记。验证码和票据不持久化。Android 密码和验证码仅用于当前会话。
- **自动认证。** Windows 可以为指定站点的已保存认证配置启用自动认证。停止代理会断开旧连接；下次启动 TUN 后，规则命中该站点才用对应凭据重新登录。网关要求验证码或证书确认时仍需人工处理。
- **DNS。** Android 提示网关未提供 DNS 时，在「认证选项 → 隧道 DNS」填写管理员提供的 IPv4 DNS 地址。查询经该 UniVPN 通道发送，不会自动交给当前网络的 DNS。

</details>

## IPv6 与兼容范围

- **Clash 配置**仅支持部分字段和节点协议。两端支持 HTTP/HTTPS CONNECT、SOCKS5 的 TCP 出口。UDP 仅支持直连，选到不支持的出口时会明确拒绝。
- **IPv6** 支持 TCP、直连 UDP 和 A/AAAA 查询，仍需网络和所选出口支持。可在 Windows「配置 → 分流与接入 → IPv6 转发」或 Android「规则与策略组 → 系统分流 IPv6」启用。
- **UniVPN** 当前仅承载 IPv4。识别到双栈域名时，可尝试经同一通道连接其 IPv4 地址。纯 IPv6 目标需要支持 IPv6 的出口。

[查看协议与流量边界 →](docs/development.md#协议与流量边界)

## 后台与更新

- **Windows** 收起到托盘后继续运行。常规界面和路由核心更新可在连接期间应用，新连接使用新版核心，已有连接保持原出口。正常退出再打开，才会启用新版宿主和驱动。首次迁入常驻宿主需要正常退出一次。登录启动只打开工作台。
- **Android** 在「应用更新与启动」检查更新或开启开机恢复，由系统确认安装。开机恢复需要已授权的 VPN 和有效配置，检测到其他 VPN 时会跳过。

## 排查连接

**先看目标应用的连接记录。** 「检测出口 IP」只反映检测请求走的出口，检测服务会看到该请求的公网 IP。

| 现象 | 先检查 |
| :--- | :--- |
| 启动后没有应用记录 | Windows 查看 TUN 自检结果；仅本地入口需检查应用内的代理地址。Android 核对「应用范围」，再从目标应用发起新连接。 |
| 出口 IP 还是本机 IP | 在连接详情核对命中规则。走 `DIRECT` 时显示本机公网出口是正常的。 |
| UniVPN 已待命，访问仍失败 | 查看连接是否命中对应账号、认证是否成功。若提示 IPv6 能力不足，确认目标有 IPv4 地址或更换出口。 |
| Windows 启动时回滚 | 在「连接 → 运行日志」查看首条失败原因。 |
| Windows 停止后提示恢复未确认 | 查看资源阶段和错误码，点「重试恢复」。确认网卡、物理捕获、系统代理和防火墙已交还后再启动。 |

[报告问题](https://github.com/jz-jz/routingstudio/issues)时，请附平台、版本、所选模式和脱敏日志。不要提交真实订阅、网关、账号或密钥。

---

[开发与验证](docs/development.md) · [参与贡献](CONTRIBUTING.md) · [MIT 许可](LICENSE) · [第三方许可与对应源码](docs/development.md#许可与对应源码)

RoutingStudio 自有代码与文档采用 MIT 许可。第三方组件使用各自许可，声明随包分发。
