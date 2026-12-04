# 参与 RoutingStudio

## 分支与 Pull Request

1. 从最新 `main` 创建 `feature/<需求名>` 或 `fix/<问题名>` 分支。外部贡献者可先 Fork；不要直接在 `main` 上开发、提交或推送。
2. 一个 PR 解决一个问题。提交标题用 `feat:`、`fix:`、`docs:` 或 `chore:` 加简洁摘要。不要混入格式化、构建输出或无关文件。
3. 提 PR 前检查 `git diff --check`，并按 [README](README.md#构建与测试) 运行与改动相关的检查。PR 描述中写明变化、验证结果和剩余限制，界面改动附脱敏截图。
4. 等 CI 通过并完成审阅，由维护者将 PR 合并到 `main`。不重写共享历史。

## 公开信息边界

- 不提交真实订阅、节点配置、访问凭据、密钥、本机路径、内网地址、用户日志、压缩包或安装包。截图和复现配置只用演示数据。
- 提交问题前检查正文、附件和截图；敏感安全问题不要公开贴出可用凭据或内部环境资料。
- 第三方源码或二进制不自动采用项目的 MIT 许可。新增依赖前须核查许可、保留原有声明并明确再分发条件。

## 本地构建收尾

只维护一份源码项目。构建、测试和解包的中间文件统一暂存在 `build`，打包暂存目录使用 `build/.tmp`，通过 `finally` 调用 `tool/Recycle-BuildStage.ps1` 移到回收站。验证并交付最新安装包后回收整个构建目录和临时缓存；不保留副本项目、历史二进制、模拟器快照或失败构建日志。签名文件及当前版本的许可和源码锁定信息单独保护，不放在临时目录。

## 发版

维护者在 PR 合并、验收完成且对应提交的 `main` CI 通过后，在 **Actions → Release → Run workflow** 选择 `main` 和 **Windows**，输入与 `pubspec.yaml` 一致的 `vMAJOR.MINOR.PATCH`。推送标签不会启动发版。工作流核对提交仍在 `main` 历史中、该 SHA 的主分支 CI 已通过，已有同名标签必须指向该提交。随后在同一 SHA 上重新构建并验证，创建标签和 Windows 草稿，回下载复核后才公开。手工上传的附件只有 `.msi` 和 `.msi.sha256`；Android 源码是否存在不改变本轮发布范围。

若上传或草稿验证中断，应重跑原 Release run，保留原 SHA。只有本流程登记的同提交草稿可续跑：已有 MSI 按登记散列验证并重新试装，只补缺失附件；标签冲突、已公开版本、其他草稿和不一致附件一律停止。工作流不移动标签、不替换附件。

PR、合并后的 `main` CI 和发布均在 GitHub 托管的一次性 Windows 环境运行分析、Flutter 测试、原生托盘与窗口测试和 MSI 检查。检查覆盖每用户安装、开始菜单快捷方式、实际程序启动和唤回、桥接进程，以及卸载移除程序并保留工作区。个人电脑只做免安装验收或解包检查，不执行安装或卸载。上述检查不代替真实代理连接测试。

涉及 Android 原生核心的 PR 会在独立的 GitHub 托管 Windows 运行器从固定的公开源码重建 EasyTier WASI 和双架构 AAR，检查归档隐私并输出两份原生库的 SHA-256。工作流不上传构建文件、不签名、不发布；通过也不等于 APK 或 UniVPN 真机验收通过。

本轮不发布 Android APK。历史 APK、源码锁定资料和私有许可审查稿只作维护输入，不加入本轮 Git 树或附件。未来联合发布需使用另行准备的新标签和独立草稿，从该标签的干净检出完成 [Android 发布检查](README.md#android-开发检查)和设备验收，并完成以下源码与许可检查：

1. 在发布说明中为 APK 标出**对应源码**入口，指向本次发布的固定标签，而不是 `main`。该入口须提供与 APK 匹配的项目源码、构建和安装说明、最终许可声明，以及锁定的第三方源码位置与校验信息（包括 EasyTier 的 WASI 重建输入）。用于打包的声明须与发布版本一致；仅有依赖列表、哈希或上游项目首页不算完成。
2. 不用 GitHub 登录、开发机私有缓存或发布私钥，从公开入口获取源码，核对所用输入并验证能构建和安装自有签名的版本。发布者须保持对应源码可获取；第三方地址失效时须提供匹配内容的公开替代入口。另行核对组合 APK 的许可、归属声明及重链接要求，不用 MIT 概括整个 APK。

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
  -BuildTools $androidBuildTools -ReadElf $readElf -Go $go
```

哈希从已审阅的本地构建记录取值，签名指纹从审批过的正式证书记录取值，不从待验证的下载反推。校验通过后，维护者在草稿页面核对标签、发布说明及附件未变化，再手动发布。旧标签不补传新版 APK，二进制不提交到 Git 树。
