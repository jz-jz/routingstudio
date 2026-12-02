# RoutingStudio

RoutingStudio 是 Windows 图形化代理工作台，可读取本地 Clash 配置，按应用入口、域名或 IP／端口组合编排规则，再用独立的 Mihomo 处理指定应用的流量。它不会切换系统代理，也不会接管系统 VPN。

## 下载与使用

1. 在仓库的 **Releases** 中下载 `RoutingStudio-<版本>-Windows-x64.msi` 和对应的 `.sha256` 文件。安装包不包含用户配置、订阅或 Mihomo。
2. 用 `Get-FileHash .\RoutingStudio-<版本>-Windows-x64.msi -Algorithm SHA256` 核对 SHA‑256，再安装。安装和卸载都使用 Windows 标准流程。该版本未进行 Authenticode 签名；有校验值不等于已有数字签名。
3. 在「配置」一键导入 Clash Verge Rev 当前用户的配置，或手动选择 Clash 文件，并使用你信任的 Mihomo 核心。导入只读取本地文件，不自动启动，不改 Clash 原文件。
4. 点击「启动代理」，把「代理地址」中对应的 `127.0.0.1` 地址填进目标应用的 HTTP／SOCKS5 代理设置。通过「连接」查看该会话的实际出口或失败原因。

需要 Windows x64；如果系统缺少 Flutter Windows 所需的 Microsoft Visual C++ x64 运行库，须先从 Microsoft 安装。尚不提供 Android APK：Android 的 VPN 和按应用转发通路未实现。仓库不包含 Android 占位工程。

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

## 发布与卸载

- `main` 用于已验证的变更；发布标签使用 `vMAJOR.MINOR.PATCH`，须与 `pubspec.yaml` 一致。先验证本地构建和测试，再推送发布标签。GitHub Actions 从干净的 Windows 环境构建，在草稿里重新下载并核对 `.msi` 与 `.msi.sha256` 后才发布。不上传日常产物或本机编译的文件。
- 通过「设置 → 应用 → 已安装的应用」卸载。卸载不清除独立工作区数据；不再需要时可手动删除 `%LOCALAPPDATA%\RoutingStudio\bridge\workspace`。绝不要删除 Clash 自己的配置目录。
- 发行物包含第三方组件许可及通知。项目源码没有额外授予开源再分发许可。
