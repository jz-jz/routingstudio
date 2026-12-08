# 参与 RoutingStudio

## 提交变更

1. 从最新的 `main` 创建 `feature/<需求名>`。外部贡献者可先 Fork。通过 PR 向 `main` 提交。
2. 每个 PR 解决一个问题。提交标题使用 `feat:`、`fix:`、`docs:` 或 `chore:` 加简洁摘要。
3. 运行 `git diff --check` 和与改动相关的检查。PR 写清用户可见变化、验证结果和仍有的限制。界面改动附脱敏截图。 [开发与验证](docs/development.md)
4. 等 CI 通过并完成审阅后，由维护者合并。

用脱敏日志、截图和演示配置说明问题。提交前检查真实订阅、网关、账号、密钥、用户目录和工作邮箱是否混入 diff 或附件。源码仓库只跟踪必要输入，安装包通过 GitHub Releases 分发。新增第三方组件须核对再分发条款，并随包附原始许可。

项目只维护一份源码。构建与测试暂存在 `build`，最终验收包放在 `outputs`，维护工具放在 `.tools`，正式签名输入放在受保护的 `.private`。打包暂存使用 `build/.tmp`，在 `finally` 中用 `tool/Recycle-BuildStage.ps1` 回收。验证最新产物后回收本次生成的中间文件。

## 发版

1. PR 合并且对应 `main` 提交通过 CI 后，在 **Actions → Release → Run workflow** 选择 `main` 和 **Combined**，输入与 `pubspec.yaml` 对应的 `vMAJOR.MINOR.PATCH`。手动运行此工作流才会开始联合发版。
2. 联合工作流先在托管模拟器验收 Android 流量，再在托管 Windows runner 验收 TUN 和安装卸载。Windows 步骤生成带 MSI 与校验文件的草稿。流量能力以对应提交的验收为准，回环检查不能替代真实网卡或真实网关验证。
3. 在受保护的本地环境签名 ARM64 和 x86_64 APK，并上传它们与各自的 `.sha256`。草稿应有六项二进制相关资产，包含 MSI、两种 APK 和三份同名校验文件。正式密钥与密码保存在本地。
4. 从同一个草稿回下载六项资产并核对。标签、提交、签名、许可和资产均通过核验后公开发布说明与下载入口。发行说明聚焦当前能力、安装要求和适用边界。

若 Windows 草稿步骤中断，重跑同一发行工作流，用同一提交的已登记草稿补齐缺失附件。发现标签、提交或资产不一致时停止处理。上传 APK 后直接核验完整草稿。

APK 内置 UTF-8 第三方声明必须链接固定版本的对应源码。用实际版本号替换 `<版本>`，保留开头两行的格式：

```text
RoutingStudio <版本> Android - Third-Party Notices
Corresponding Source: https://github.com/jz-jz/routingstudio/tree/v<版本>
```

用同一标签的脚本核对草稿。预期散列取自已审阅的构建，签名指纹取自正式签名证书。

```powershell
.\tool\Verify-CombinedRelease.ps1 -Directory $downloadDirectory -Tag $releaseTag `
  -WindowsSha256 $reviewedMsi -Arm64Sha256 $reviewedArm64 -X64Sha256 $reviewedX64 `
  -AndroidSignerSha256 $pinnedReleaseCertificate -NoticesSha256 $reviewedNotices `
  -BuildTools $androidBuildTools -ReadElf $readElf
```

清理旧发行前，先确认新正式版的安装包和校验文件均可下载，并核对升级测试是否还依赖旧安装包。保留已分发制品引用的源码标签、锁定输入与许可。
