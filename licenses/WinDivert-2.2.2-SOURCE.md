# WinDivert 2.2.2 对应源码与重新链接

WinDivert 2.2.2-A 来自 [上游官方发布](https://github.com/basil00/WinDivert/releases/tag/v2.2.2)，与 [固定提交的完整源码和上游构建脚本](https://github.com/basil00/WinDivert/tree/1789526ecfb9ff5397c94f9f54c1a3dc2fb60440) 对应。Windows 包包含未修改的 WinDivert.dll、WinDivert64.sys 和 [上游原许可](WinDivert-2.2.2-LICENSE.txt)。上游提供 LGPLv3 或 GPLv2 双许可；RoutingStudio 按 LGPLv3 分发 WinDivert。MIT 许可仅适用于 RoutingStudio 自有代码和文档。

按 LGPLv3 §4(d)(0) 重新生成组合应用时，从**该包发行说明所列的固定提交**取得完整 RoutingStudio 源码；单独分发便携包时，也要随包提供其对应源码或该固定提交链接。完整应用源码包括 Flutter 界面、桥接源码、Windows 打包脚本、WiX 定义及依赖锁。按该提交的 README 准备锁定版本的 Flutter、.NET、WiX 和 Windows 构建工具，在源码根目录执行：

```powershell
flutter pub get --enforce-lockfile
.\tool\Build-WindowsBundle.ps1
.\Build-Release.ps1
```

如需重链接修改后的库，先从上述 WinDivert 固定源码构建接口兼容的库，然后在**自己的 RoutingStudio 源码副本**中让 `tool/Stage-WinDivert.ps1` 使用该构建输入，更新源码中的 `licenses/WinDivert-2.2.2.lock.json` 和编译进桥接程序的对应摘要，再按相同步骤重新构建组合应用。原版安装目录中直接替换 DLL 会因摘要不符而被拒绝；源码锁没有作为可编辑的运行时配置随包交付。未修改的官方 SYS 可继续使用原签名；自编译 SYS 必须满足目标 Windows 的驱动签名和加载策略。
