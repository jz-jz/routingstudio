# RoutingStudio

**一款不接管系统网络的 Windows 图形化代理工作台。** 只让明确配置了本地代理地址的应用进入分流；其他应用继续使用原有网络。

[下载 Windows 版](https://github.com/jz-jz/routingstudio/releases/latest) · [快速开始](#快速开始) · [参与开发](CONTRIBUTING.md) · [MIT 许可](LICENSE)

![RoutingStudio 分流规则工作台：规则列表旁显示所选规则的匹配条件和出口](docs/images/windows-rules.png)

## 能做什么

- **发现并导入 Clash 配置**：识别当前用户的 Clash Verge Rev 配置，也支持手动选 YAML；先看摘要再确认，不修改原文件，不自动启动代理。
- **自动发现 UniVPN 站点**：导入后可查看、复制网关和账号；本地配置没有用户名时可补填，重新打开仍保留。可以选择启动时自动导入。当前只管理站点和账号信息，没有实现 UniVPN 协议、网关认证或隧道。
- **按规则选出口**：已接入本地代理的连接，从上到下匹配进程名、应用入口、域名后缀或 IP／端口。选择应用不会自动将它接入代理。
- **本地入口与连接诊断**：使用独立的 Mihomo 实例和 `127.0.0.1` 代理入口，在「连接」查看实际出口和失败原因。不切换系统代理或系统 VPN。
- **实时连接与运行日志**：查看实际应用、目标、出口、规则及上下行字节，保留短连接记录；启动、监听、导入、热更新和失败日志在内存中保留最新 200 条，可搜索和复制。监控范围仅为本工作台代理。
- **一体化窗口**：顶部导航同时提供拖动区域和窗口按钮，移除原生标题栏，保留边缘缩放、最大化和系统菜单，不增加窗口管理插件。
- **Windows 托盘**：通知区域图标可用时，最小化或关闭窗口会收起工作台，已运行的独立代理继续运行。图标提示当前代理状态；双击图标、选择「打开工作台」或再次启动同一路径的程序，可唤回原窗口。要结束程序，使用托盘菜单「退出 RoutingStudio」，并按应用提示确认。
- **运行中热更新**：编辑、排序和导入规则、导入配置或调整入口端口后，点击「保存并应用」。先校验新配置再加载，核心进程保持运行，新连接使用新规则，已有连接继续传输；校验失败时保留原配置。
- **出口 IP 对照**：在「代理地址」检测所选入口与本机当前网络的出口。检测会访问 `https://api.ipify.org/`，该网站会看到请求的公网 IP。命中 `DIRECT` 时 IP 可能相同，检测入口不能证明浏览器已接入。

本轮 GitHub Release 只发布 **Windows x64**，安装包不包含 Mihomo、订阅或用户配置。Android 源码保留作开发和维护；本轮不发布 APK，也不声明 Android 已验收。

## 快速开始

1. 从 [Releases](https://github.com/jz-jz/routingstudio/releases/latest) 下载 `RoutingStudio-<版本>-Windows-x64.msi` 和对应的 `.sha256` 文件。运行 `Get-FileHash .\RoutingStudio-<版本>-Windows-x64.msi -Algorithm SHA256`，确认散列一致后再安装。当前安装包没有 Authenticode 签名；散列校验不等同于签名。

   本地验收使用完整免安装文件夹，双击 `RoutingStudio.exe` 即可；移动时一起保留 DLL、`data`、`bridge`。需要检查 MSI 时只解包核对，不在个人电脑上试装或卸载。
2. 在「配置」点击「预览本机配置」，或手动选择可信的 Clash YAML；确认后直接进入「规则」。点击「选择应用」搜索正在运行的程序，也可选择 exe 文件，再指定出口。新增或修改规则后点击「保存并启动」，自动保存到工作区，无需先选规则文件。Windows 自动寻找已安装的 Clash Verge 核心文件；找不到时可手动选择可信的 [Mihomo](https://github.com/MetaCubeX/mihomo/releases) 核心。

Windows 需要在目标应用中填写「代理地址」中的本地 HTTP/SOCKS5 地址。接入默认入口的连接会按真实进程名匹配应用规则，也兼容原有应用专用入口。「检查这条规则」会打开筛选后的连接记录，显示访问目标、核心实际命中规则及出口。界面区分等待流量、已观察到匹配、规则拒绝和出口失败；停止后保留的记录会标为上次会话，不作为新规则已生效的证据。

![Windows 应用选择：搜索程序或从 exe 文件选择](docs/images/windows-application-picker.png)

   ![RoutingStudio 配置页：左侧可导入 Clash 配置，右侧可选择 Mihomo 核心](docs/images/windows-configuration.png)

3. 点击「启动代理」。在「代理地址」复制「默认入口」，填进目标应用的 HTTP 或 SOCKS5 代理设置，然后在目标应用里重新打开网站，通过 RoutingStudio 的「连接」查看实际出口。导入的原规则自动匹配，不需要一条条启用；停用或绕过这个入口的应用不会被接管。

   要覆盖某条原规则时，在运行中新增或编辑规则并选择出口，点击「保存并应用」即可热更新。自建规则按列表顺序优先匹配。默认入口支持已接入流量的真实进程名，应用专用入口可直接指定应用规则；两者都需要应用主动接入。已有连接保持原出口，要检查新规则，应从目标应用建立新连接。更换核心程序时才需要先停止代理。

   Windows 导入后，可在「配置」查看当前订阅来源和 YAML 节点提供器，在「规则 → 查看 Clash 原规则」按顺序查看只读规则。自建规则仍单独编辑并优先生效。只有从 Clash Verge Rev 当前远程配置导入时才记录订阅来源名称；手选 YAML 不会关联订阅链接。RoutingStudio 不复制订阅 URL 或令牌，不同步其他订阅，也不自动刷新订阅。

   ![RoutingStudio 代理地址页：默认和独立应用入口均显示回环地址和复制按钮](docs/images/windows-proxy-addresses.png)

以上截图来自演示工作区，端口、应用入口和配置文件名仅供示例。缺少 Microsoft Visual C++ x64 运行库时，请先从 Microsoft 安装。

### 导入 UniVPN 网关

进入「配置 → UniVPN 站点与账号」，点击「导入站点账号」后自动打开已保存站点，也可随时点击「查看已保存站点」。列表显示网关、端口和用户名，可复制或补填用户名。用户名优先取 `[GLOBAL]` 下的非空 `UserName`，否则取 `ProfileUser`；两者都没有时明确显示未填写。手动补填保存在本工作区，后续检测未提供用户名时继续保留。站点信息不代表已验证的登录身份，当前版本不建立 UniVPN 隧道，不保存密码或证书，也不修改原 UniVPN 文件。

「连接」提供实时连接、连接记录和运行日志三个视图。实时数据从独立核心的本机认证接口获取，连接结束后从实时视图移除；短连接和拒绝结果仍保留在记录中。运行日志保留诊断摘要，不写入原始订阅 URL、认证内容或本机文件路径，也不自动落盘。没有本工作台流量时，不能将外部 UniVPN 或 Clash 的连接显示成这里的连接。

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

本地免安装验收使用 `tool/Export-WindowsPortable.ps1`。传入 Flutter Release 的 `-FlutterBundle`、本轮自包含桥接的 `-BridgePublish`、同一次 `dotnet restore` 生成的 `project.assets.json`（`-RestoreAssets`），以及 `build` 下尚不存在的 `-OutputDirectory`。脚本核对桥接中实际使用的 .NET 版本和还原结果，复制对应许可，生成完整运行文件夹及逐文件 `SHA256SUMS`。

CI 用 `.\tool\Build-WindowsBundle.ps1 -BuildNativeTests` 构建托盘、窗口与程序启动测试，并用 `.\Build-Release.ps1` 生成 `build/release/windows` 下的 MSI 和 SHA-256。MSI 只含运行文件和许可；校验覆盖实际安装路径、桥接依赖、包内本机路径与常见凭据格式。只在 GitHub 托管的临时 runner 安装、测试、卸载。个人电脑可运行 `tool/Verify-WindowsRelease.ps1` 只读核对 MSI 数据库和散列，或用解包工具检查实际文件，无需运行 Windows 安装器。

发布构建临时用 `package:` URI 标记 Flutter 生成的注册文件，避免把构建机用户名写进 AOT；构建退出后恢复原配置。若 MSBuild 报路径过长，对唯一源码目录使用临时盘符映射。复现联调时，把桥接程序、可信 Mihomo 核心和空测试目录路径传给 `dart run tool/bridge_smoke.dart`。测试快照来自隔离回环联调；运行中的工作区、测试日志和本地订阅不得进入版本库。

### Android 开发检查

本轮不发布 Android APK。历史 APK、对应源码锁定资料和私有许可审查稿仅作维护输入，不随本轮发布，也不能用作当前版本验收证据。开发版已连接 Flutter 文件选择、按应用授权范围及原生 VPN 前台服务。选择 Clash YAML 后离线检查语法、支持的设置、分流规则是否存在及 DNS 是否开启，并预览可选代理出口数量；取消或检查失败不覆盖原配置，只有确认才保存。不显示节点认证信息，也不启动 VPN 或下载远程资源。规则和节点的完整检查仍在启动时进行。Android 同一用户下只能有一个活动的系统 VPN；不要在使用 UniVPN 或其他 VPN 的设备上启动此原型。手机端不会读取 UniVPN 凭据，也未接入 UniVPN 协议。用本地 Kotlin 编译器、JDK 17 或以上版本，以及 Android SDK 的 `android.jar` 运行会话检查：

```powershell
.\tool\Test-AndroidTunnel.ps1 -KotlinHome $kotlinHome -JavaHome $jdkHome -AndroidJar $androidJar
```

会话只接收用户选中的应用，不允许选中 RoutingStudio 自身或共享 UID 应用。核心借用系统分配的 TUN 文件描述符；若核心需要拥有描述符，必须先复制。出站套接字必须先通过 VPN 排除回调；失败后不得继续拨号。核心停止时须停止使用 TUN 和会话回调，随后会话关闭原始描述符。授权撤销、启动失败和断开重连均需在隔离设备上验证，不能由编译通过代替。

候选核心兼容一部分 Clash 配置：节点、策略组、规则、子规则、Hosts 和 DNS。它拒绝其他顶层字段，禁止配置打开监听端口；没有匹配规则的流量默认拒绝，无法归属到所选应用的连接不进入规则引擎。Android 需配置一个位于 TUN 网段内的虚拟 DNS 地址。核心使用进程级状态，前台服务运行在专用 `:vpn` 进程；停止后退出该进程，下次连接不会复用旧核心。没有充分设备验证前，不开启 Always-on VPN、开机自启动或后台自动重连。服务仅接收显式选择的应用范围，导入配置保存在应用私有且不参与备份的目录。

Android 上的 EasyTier 节点仅用于出站；带监听、映射监听、共享本地网段或启用本机作为出口的配置会被拒绝。

在 `android/engines/mihomo` 使用 Go 1.27.4 验证候选核心。生成本地开发 AAR 时需 Android SDK、NDK 28 与 JDK，并提前安装固定版本的 `gomobile` 和 `gobind`。产物存入仓库忽略的 `build`，不提交、不上传：

```powershell
go mod verify
go test -tags 'cmfa,with_gvisor' -mod=readonly ./...
go install golang.org/x/mobile/cmd/gomobile@v0.0.0-20261117202452-47699113848a golang.org/x/mobile/cmd/gobind@v0.0.0-20261117202452-47699113848a
New-Item -ItemType Directory -Force ../../../build | Out-Null
gomobile bind '-target=android/arm64,android/amd64' -androidapi 29 -tags 'cmfa,with_gvisor' -javapkg com.routingstudio.engine -o ../../../build/routingstudio-mihomo-dev.aar .
```

从仓库根运行 `tool/Test-AndroidMihomoBinding.ps1` 可以复核 AAR 的两种 ABI，并用生成的绑定、API 36 的 `android.jar`、Flutter Android embedding 和 AndroidX `lifecycle-common-jvm` 编译 Kotlin 服务与 Activity。`debug` 和 `profile` 变体使用上述开发 AAR；`release` 要求一个独立的精简绑定，不回退到开发 AAR：

```powershell
.\tool\Build-AndroidReleaseCore.ps1 -EasyTierRebuild $rebuiltEasyTierGo
```

该脚本通过工作区内临时 Go 模块源构建，只纳入列明的路由核心源码，避免 gomobile 把本机绝对路径写入 Go 构建元数据；临时源码归档和 AAR 都不上传。构建标识依赖源码文件的字节哈希，因此应从 Git 干净检出，不要手动转换路由核心文件的换行。从仓库根分别构建两个独立安装包，不需要额外的 ZIP：

```powershell
flutter pub get --enforce-lockfile
.\tool\Build-AndroidApks.ps1 -Gradle $gradleExecutable -NoticesFile $noticesFile -NoticesSha256 $noticesSha256
```

使用 Flutter 3.44.6、Gradle 9.1.0、JDK 17、Android SDK Platform 36、Build Tools 36.0.0 和 NDK 28.2.13676358。`$gradleExecutable` 指向经过校验的 Gradle 发行版中的 `bin/gradle.bat`；发行版校验值见 `android/gradle/wrapper/gradle-wrapper.properties`。打包脚本仅在编译期间给生成的 Dart 注册文件分配 `package:` URI，以免 AOT 库携带开发机用户名；完成或失败后恢复生成配置。不要与 `flutter pub get` 或其他 Flutter 构建并行运行。APK 版本从 `pubspec.yaml` 读取，不使用 `local.properties` 中可能过期的版本。

`$noticesFile` 指向该版审核后的 UTF-8 第三方声明文本，`$noticesSha256` 是审查记录中的 SHA-256。打包脚本只把该文件加入 APK 资源；两个 APK 中均应包含 `assets/routingstudio-licenses/THIRD-PARTY-NOTICES.txt`。Android 首页右上角「开源许可」可离线查看该文件和 Flutter 依赖许可，不需要开启或断开 VPN。正式包还须符合[贡献指南](CONTRIBUTING.md#发版)中的对应源码声明格式。校验不能代替许可、归属声明和对应源码的审查。

未来 Android 发布需要包含对应 Android 源码的新标签；既有的 Windows 标签不补传 APK。

Gradle 输出未签名包，不配置发布私钥，也不使用调试密钥代签。完成许可和设备验收后，维护者在受控环境使用同一正式密钥签名，只暂存 `RoutingStudio-<版本>-Android-arm64-v8a.apk`、`RoutingStudio-<版本>-Android-x86_64.apk` 及各自的 `.sha256` 文件。用户只下载与设备匹配的一个 APK：ARM64 手机通常选 `arm64-v8a`；`x86_64` 用于对应设备或模拟器。

在 Windows PowerShell 7 的受控签名进程中使用 `tool/Stage-AndroidRelease.ps1`。`-UnsignedDirectory` 指向 Gradle 的 `build/app/outputs/apk/release`，传入已审阅的两个未签名 APK 的 SHA-256、同一份声明的 `-NoticesSha256`、预先固定的签名证书指纹、密钥库、别名及工具路径。密码从该进程的 `ROUTINGSTUDIO_ANDROID_STORE_PASSWORD` 和可选的 `ROUTINGSTUDIO_ANDROID_KEY_PASSWORD` 注入，不写入命令或仓库。脚本从 `pubspec.yaml` 读取版本；只有两个 APK 均通过验证，才会创建新的 `-OutputDirectory`。失败时不要发布 `.android-release-unverified-*` 暂存目录。此步骤不上传文件。

维护者可在签名前运行 `tool/Test-AndroidReleaseStaging.ps1`，用同一组未签名 APK、`-NoticesSha256` 和 Android 工具复测成功、拒绝错误输入及不覆盖已有目录。测试自己生成一次性证书，所有产物仅留在忽略的 `build` 目录，不使用正式私钥。

可单独运行 `tool/Verify-AndroidRelease.ps1` 复核签名后的暂存目录。`-VersionName` 和 `-VersionCode` 传入 `pubspec.yaml` 的版本和基础构建号；脚本分别校验 `arm64-v8a`（基础值加 2000）和 `x86_64`（基础值加 4000）。还须传入预先固定的签名证书指纹、`-NoticesSha256`、Build Tools 目录、NDK `llvm-readelf.exe` 和 `go.exe` 路径。检查覆盖 APK 哈希、声明文件、实际架构、AOT 与 Go 库、16 KiB ZIP/ELF 对齐、核心调试符号、本机模块路径和合并清单。APK 各条目的文件名和解压内容（含 Flutter 的压缩许可清单）若包含 Windows 用户目录，校验会失败；错误只报告条目序号，不打印匹配内容。可用 `tool/Test-AndroidPayloadPrivacy.ps1` 复核该检测规则；这不取代其他隐私检查。只做本地联调时，通用包仍可用 `-ApkName` 单独验证。通过脚本只代表包结构和签名符合要求，不代表真机网络或许可已验收。

发布校验会从两个 APK 的原生库读取 Go 构建信息，重新计算当前路由核心源码包的 `h1:` 校验和，并核对目标架构、构建参数、`go.mod` 替换和 `go.sum` 哈希。需要交付审查证据时，可传入新建的 `-CoreInventoryPath`（必须在发布目录之外）：清单记录每个 APK 和核心库的 SHA-256、源码文件哈希及实际链接的 Go 模块。它只覆盖 Go 路由核心，不是完整 APK 的依赖清单。

为该版本的 Go 源码生成索引时，将上述 APK 清单传给 `tool/Export-AndroidGoSourceIndex.ps1`，指定 `-CoreInventoryPath`、尚不存在的 `-OutputPath` 和 `-Go`。脚本按 Go 源码锁核对所有匹配模块，输出精确版本、校验和、Go 代理取源地址及 EasyTier 重建入口；缓存备齐时可加 `-Offline`。索引不打包上传源码压缩包，也不能替代发布者提供对应源码和构建脚本。

`$rebuiltEasyTierGo` 指向重建文件目录。以 `core.autocrlf=false` 克隆 [EasyTier 上游仓库](https://github.com/EasyTier/EasyTier)，检出 `android/engines/mihomo/easytier-release.json` 的 `sourceCommit`，并从 [crates.io](https://crates.io/crates/hickory-proto/0.25.2) 取得 `hickory-proto-0.25.2.crate`。在 Windows PowerShell 7 中从干净源码生成发布输入：

```powershell
.\tool\Rebuild-AndroidEasyTier.ps1 -EasyTierSource $cleanEasyTierCheckout -OutputDirectory $rebuiltEasyTierGo `
  -HickorySourceArchive $hickoryCrate -WasmOpt $wasmOpt -Protoc $protoc -ProtocGenGo $protocGenGo
```

使用 Rust 1.95.0 的 `wasm32-wasip1` 目标、Binaryen 131、`protoc` 35.1 和 `protoc-gen-go` 1.36.11。参数传入已核对的可执行文件；Go 1.27.4 和 `gofmt` 在 `PATH`。缓存已备齐时可用 `-Offline`，并用 `-CargoTargetDirectory` 复用 Cargo 构建缓存。脚本核对两份补丁、原始和修订后的 `Cargo.lock` 及 Hickory 源码包，再在独立目录应用补丁，不改上游源码。输出目录必须尚不存在；只导出锁中指定的七个文件。WASM 或完整 Go 模块校验和不匹配时停止，不回退到上游预编译文件。开发 AAR 和正式构建不能互换。

#### 本地替换并重新链接 EasyTier

要测试自己的 EasyTier 改动，在独立的 EasyTier 源码检出中修改。只改 Go 代码时，可将原发布重建的七个文件放到该检出的 `easytier-go` 对应位置；若改了 Rust 核心或协议定义，先提交到自己的本地检出，再按其 `easytier-go/README.md` 中的生成步骤重新生成 WASM 和绑定。不要改 RoutingStudio 的发布锁来替代此流程。

```powershell
.\tool\Build-AndroidRelinkCore.ps1 -EasyTierModule $customEasyTierGo -OutputDirectory $newOutputDirectory
```

脚本在 `build` 下创建临时构建模块，只输出面向本机测试的 `routingstudio-mihomo-dev.aar`。在干净的 RoutingStudio 工作区，把该文件复制到 `build/routingstudio-mihomo-dev.aar`，然后在隔离设备上运行 `flutter run --debug`。不要覆盖正在使用的开发核心；本地重链接产物的 Go 构建元数据含有替换模块的绝对路径，不要上传。Release 构建仍读取独立的 `routingstudio-mihomo-release.aar`，发布校验拒绝使用本地模块替换。此流程不需要正式签名密钥。

Mihomo 采用 GPL‑3.0；候选 AAR 未加入 Windows MSI 或公开 Release。不能把包含该核心的 APK 当作仅 MIT 的产物发布。Android 的 `go.mod` 固定 `go-lzo` 到[上游明确声明 GPL‑2.0‑or‑later 的提交](https://github.com/rasky/go-lzo/commit/ad21c35a111113348567708a4db74f998be1a4c3)；该提交只改动 README，不改变压缩实现。发布前还需核对 EasyTier 重建依赖、Flutter/Android 依赖及其他非 Go 资产，并确认组合产物的许可、声明与对应源码交付；内核通过校验不等于完成这些事项。

**隔离模拟器流量检查：**用 `tool/New-AndroidTrafficProbes.ps1` 构建两个测试 APK，只安装到专用 Android SDK 模拟器。使用独立 ADB 端口和目标序列号运行 `tool/Test-AndroidTraffic.ps1`，先检查 `baseline`。在 RoutingStudio 导入 `tool/test/android-traffic-probe.yml` 并只选择 `Probe selected`，授权连接后检查 `connected`，断开后检查 `disconnected`。再把 `Probe selected` 和 `Probe excluded` 都加入范围，重新连接一次后运行 `dual-outbound`：两个应用访问同一域名和端口时应分别走两个 SOCKS5 出口，访问无匹配规则的地址时应被拒绝。测试后端和两个转发器只绑定本机回环；测试 APK 与本地调试签名不用于发布。这验证的是单个系统 VPN 会话里的多出口分流，不是两个系统 VPN 同时接管系统流量。

在 Android 上，「应用范围」决定哪些应用的流量进入 RoutingStudio；YAML 中的 `rules` 决定进来后去哪个出口。导入配置并选择应用后，在 VPN 停止时打开「添加分流规则」，选一个应用或填写域名（含子域名），再从现有节点、策略组、直连和拒绝中选择出口。两项都填时必须同时匹配；不选单个应用时，规则仍只对「应用范围」中的应用生效。保存会把规则添加在应用私有配置的最前面，不改原 YAML，不启动 VPN。可重新导入原配置恢复规则；使用 YAML 锚点共享的规则列表仍需手动编辑。

手写 `PROCESS-NAME` 时使用应用包名，不用桌面图标显示名。要让两个应用访问同一个网站时选不同出口，可以在已有配置中按应用和域名组合匹配，出口名称必须与 `proxies` 或 `proxy-groups` 中的名称一致：

```yaml
rules:
  - 'AND,((PROCESS-NAME,com.example.first),(DOMAIN,example.com)),Outlet-A'
  - 'AND,((PROCESS-NAME,com.example.second),(DOMAIN,example.com)),Outlet-B'
  - MATCH,REJECT
```

上面是规则片段，不是可直接导入的完整配置；完整文件仍需已审阅的节点和启用的 `dns`。将具体规则放在兜底规则前，并在「应用范围」勾选两个应用。

**Android 导入 UniVPN 账号：**在「UniVPN 账号 → 选择 INI 文件」选择你导出的站点文件。应用预览网关、端口和配置中记录的用户名，字段优先级与 Windows 相同。没有用户名时可手动补填；点击「保存到本机」才写入应用私有存储。此功能不使用 UniVPN SDK，不会导入或保存密码、令牌、证书，也不会读取另一个应用的私有数据、修改原文件或现有 VPN。

**UniVPN 直连尚未实现。**账号导入不等于通过网关认证，也不会增加分流出口。免厂商 SDK 的直连需要先核实目标网关支持的协议和认证方式，再在获准的测试网关上验证流量能进入同一个系统 VPN 会话；不绕过证书验证或多因素认证。

## 卸载与维护

- 在 Windows「设置 → 应用 → 已安装的应用」中卸载。卸载会保留独立工作区数据；不用时可以手动删除 `%LOCALAPPDATA%\RoutingStudio\bridge\workspace`，不要删除 Clash 自己的配置。
- 开发从 `feature/*` 或 `fix/*` 分支提交 PR，不直接推送 `main`。发布流程、验证要求和信息脱敏规则见 [贡献指南](CONTRIBUTING.md)。

## 许可

RoutingStudio 自有代码和文档按 [MIT](LICENSE) 许可发布。第三方组件各自保留原许可和声明，例如 [YamlDotNet](licenses/YamlDotNet-LICENSE.txt)。

Windows 安装包不内置 Mihomo，用户另行安装的核心保留其原许可。包含 Mihomo 的 Android APK 不按纯 MIT 分发；正式包的对应源码入口和第三方声明随该版提供。发布要求见[贡献指南](CONTRIBUTING.md#发版)。
