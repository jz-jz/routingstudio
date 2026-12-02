# RoutingStudio

**一款不接管系统网络的 Windows 图形化代理工作台。** 只让明确配置了本地代理地址的应用进入分流；其他应用继续使用原有网络。

[下载 Windows 版](https://github.com/jz-jz/routingstudio/releases/latest) · [快速开始](#快速开始) · [参与开发](CONTRIBUTING.md) · [MIT 许可](LICENSE)

![RoutingStudio 分流规则工作台：规则列表旁显示所选规则的匹配条件和出口](docs/images/windows-rules.png)

## 能做什么

- **发现并导入 Clash 配置**：识别当前用户的 Clash Verge Rev 配置，也支持手动选 YAML；不修改原文件，不自动启动代理。
- **自动发现 UniVPN 站点**：可一键保存本机网关地址和端口，也可选择启动时自动导入；不导入凭据，不连接 VPN。
- **按规则选出口**：从上到下匹配应用入口、域名后缀或 IP／端口。应用入口由目标应用主动使用，不是透明识别进程。
- **本地入口与连接诊断**：使用独立的 Mihomo 实例和 `127.0.0.1` 代理入口，在「连接」查看实际出口和失败原因。不切换系统代理或系统 VPN。

目前发布 **Windows x64** 版，尚无 Android APK；不会替代 UniVPN。安装包不包含 Mihomo、订阅或用户配置。

## 快速开始

1. 从 [Releases](https://github.com/jz-jz/routingstudio/releases/latest) 下载 `RoutingStudio-<版本>-Windows-x64.msi` 和对应的 `.sha256` 文件。运行 `Get-FileHash .\RoutingStudio-<版本>-Windows-x64.msi -Algorithm SHA256`，确认散列一致后再安装。当前安装包没有 Authenticode 签名；散列校验不等同于签名。
2. 在「配置」点击「一键导入」，或手动选择可信的 Clash YAML，再选择你信任的 [Mihomo](https://github.com/MetaCubeX/mihomo/releases) Windows 核心。若发现的是 Clash Verge Rev 原始配置，导入不会包含合并覆写。

   ![RoutingStudio 配置页：左侧可导入 Clash 配置，右侧可选择 Mihomo 核心](docs/images/windows-configuration.png)

3. 到「规则」设置匹配条件和出口，然后点击「启动代理」。在「代理地址」复制实际显示的入口，填进目标应用的 HTTP 或 SOCKS5 代理设置。

   ![RoutingStudio 代理地址页：默认和独立应用入口均显示回环地址和复制按钮](docs/images/windows-proxy-addresses.png)

以上截图来自演示工作区，端口、应用入口和配置文件名仅供示例。缺少 Microsoft Visual C++ x64 运行库时，请先从 Microsoft 安装。

### 导入 UniVPN 网关

进入「配置 → UniVPN 站点」。点击「导入网关」保存发现的站点，也可勾选「启动时自动导入」。支持 Windows UniVPN 用户配置中含 `GatewayAddress` 和 `GatewayPort` 的站点文件。仅将这两个字段保存在 RoutingStudio 工作区，不提取账号、密码或证书，不修改原文件，也不将 UniVPN 作为分流出口。

## 构建与测试

需要 Flutter 3.44.6、.NET 10 SDK，以及配置了「使用 C++ 的桌面开发」工作负载的 Visual Studio。Windows Release 通过已固定版本的 WiX CLI 生成 MSI，不生成需要上传的 ZIP。

```powershell
flutter pub get --enforce-lockfile
dart analyze lib test tool --fatal-infos
$env:ROUTINGSTUDIO_TEST_SNAPSHOTS = (Resolve-Path test/fixtures).Path
flutter test --no-pub
flutter build windows --release --no-pub
.\Build-Release.ps1
```

`dist` 包含 MSI 和 SHA‑256。需要复现联调时，把桥接程序、可信 Mihomo 核心和空测试目录路径传给 `dart run tool/bridge_smoke.dart`。测试快照来自隔离回环联调，不含真实用户配置；不要把运行中的工作区、测试日志或本地订阅加入版本库。

## 卸载与维护

- 在 Windows「设置 → 应用 → 已安装的应用」中卸载。卸载会保留独立工作区数据；不用时可以手动删除 `%LOCALAPPDATA%\RoutingStudio\bridge\workspace`，不要删除 Clash 自己的配置。
- 开发从 `feature/*` 或 `fix/*` 分支提交 PR，不直接推送 `main`。发布流程、验证要求和信息脱敏规则见 [贡献指南](CONTRIBUTING.md)。

## 许可

RoutingStudio 自有代码和文档按 [MIT](LICENSE) 许可发布。第三方组件各自保留原许可和声明，例如 [YamlDotNet](licenses/YamlDotNet-LICENSE.txt)。用户另行安装的 Mihomo 不由本项目分发，其许可不变。
