# 参与 RoutingStudio

## 分支与 Pull Request

1. 从最新 `main` 创建 `feature/<需求名>` 分支。外部贡献者可先 Fork；不要直接在 `main` 上开发、提交或推送。
2. 一个 PR 解决一个问题。提交标题用 `feat:`、`fix:`、`docs:` 或 `chore:` 加简洁摘要。不要混入格式化、构建输出或无关文件。
3. 提 PR 前检查 `git diff --check`，并按 [开发与验证](docs/development.md) 运行与改动相关的检查。PR 描述中写明变化、验证结果和剩余限制，界面改动附脱敏截图。
4. 等 CI 通过并完成审阅，由维护者将 PR 合并到 `main`。不重写共享历史。

## 公开信息边界

- 不提交真实订阅、节点配置、访问凭据、密钥、本机路径、内网地址、用户日志、压缩包或安装包。截图和复现配置只用演示数据。
- 提交问题前检查正文、附件和截图；敏感安全问题不要公开贴出可用凭据或内部环境资料。
- 第三方源码或二进制不自动采用项目的 MIT 许可。新增依赖前须核查许可、保留原有声明并明确再分发条件。

## 本地构建收尾

只维护一份源码项目。构建、测试和解包的中间文件统一暂存在 `build`，打包暂存目录使用 `build/.tmp`，通过 `finally` 调用 `tool/Recycle-BuildStage.ps1` 移到回收站。验证并交付最新安装包后回收整个构建目录和临时缓存；不保留副本项目、历史二进制、模拟器快照或失败构建日志。签名文件及当前版本的许可和源码锁定信息单独保护，不放在临时目录。

## 发版

维护者在 PR 合并、真实流量验收完成且对应提交的 `main` CI 通过后，在 **Actions → Release → Run workflow** 选择 `main` 和 **Combined**，输入与 `pubspec.yaml` 一致的 `vMAJOR.MINOR.PATCH`。推送标签不会启动发版。

联合工作流先在 GitHub 托管模拟器构建并验证 Android TCP 流量，再在一次性 Windows runner 验证 TUN、应用与安装卸载。Windows 脚本核对该 SHA 的主分支 CI、版本和标签，创建私有草稿并回下载复核 MSI。此时不能公开：还需在本机签名两个 APK，核对下面的六项资产并完成最终校验。签名密钥和密码不上传到 runner；构建产物不提交到 Git。

若 Windows 草稿步骤中断，应重跑原 Release run，保留原 SHA。只有登记的同提交草稿可续跑，只补缺失附件；标签冲突、已公开版本或不一致附件一律停止，不移动标签、不替换附件。APK 已上传后，直接重新核对完整草稿，不重跑只检查 Windows 两项资产的步骤。

个人电脑只做手动代理回环、免安装验收或解包检查，不执行 TUN、驱动、安装卸载或模拟器测试。协议回环不能代替真实网关认证；尚未通过真实验收的能力必须写清，不能在验收失败时合并并发正式版本。

Android 构建与[发布检查](docs/development.md#android)使用当前自研 Kotlin 核心。历史第三方核心的维护输入从对应发行标签取得，不在主分支保留废弃构建链。发布前还应完成：

1. 为 APK 提供与本版固定标签一致的对应源码、构建与安装说明、第三方许可声明。不能仅链接 `main` 或依赖首页。
2. 从公开源码和锁定输入能够构建自有签名版本；本机私有缓存、GitHub 登录和正式密钥不是编译所需输入。保持旧版本对应源码与许可入口可获取。
3. 只上传 Windows MSI、ARM64 APK、x86_64 APK 及各自的 SHA-256 文件，不上传 ZIP、调试 APK、旧包改名、原始配置或签名输入。

已审核的 APK 内置声明用 UTF-8（无 BOM）保存，前两行如下，将 `<版本>` 替换为不含 `v` 的发布版本号：

```text
RoutingStudio <版本> Android - Third-Party Notices
Corresponding Source: https://github.com/jz-jz/routingstudio/tree/v<版本>
```

联合发布校验会拒绝缺少本版标题或固定标签链接的声明；它不验证链接已公开，也不代替对应源码和许可审查。

完成检查后准备 Android 正式签名包，把两个 APK 和各自的 `.sha256` 附到同一草稿，不另传压缩包。重新下载草稿的全部六个附件到空目录，从同一标签检出运行：

```powershell
.\tool\Verify-CombinedRelease.ps1 -Directory $downloadDirectory -Tag $releaseTag `
  -WindowsSha256 $reviewedMsi -Arm64Sha256 $reviewedArm64 -X64Sha256 $reviewedX64 `
  -AndroidSignerSha256 $pinnedReleaseCertificate -NoticesSha256 $reviewedNotices `
  -BuildTools $androidBuildTools -ReadElf $readElf
```

哈希从已审阅的本地构建记录取值，签名指纹从本机正式签名证书记录取值，不从待验证的下载反推。校验通过后，维护者在草稿页面核对标签、发布说明及附件未变化，再手动发布。旧标签不补传新版 APK，二进制不提交到 Git 树。
