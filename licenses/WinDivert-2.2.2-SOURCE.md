# WinDivert 2.2.2 对应源码与重新链接

WinDivert 2.2.2-A 来自 [上游官方发布](https://github.com/basil00/WinDivert/releases/tag/v2.2.2)，与 [固定提交的完整源码和上游构建脚本](https://github.com/basil00/WinDivert/tree/1789526ecfb9ff5397c94f9f54c1a3dc2fb60440) 对应。二进制和上游原许可见 [依赖锁](WinDivert-2.2.2.lock.json) 与 [原许可文本](WinDivert-2.2.2-LICENSE.txt)。上游提供 LGPLv3 或 GPLv2 双许可；RoutingStudio 如随应用分发该组件，选用 LGPLv3。

本轮只在 CI 暂存官方 DLL、驱动和原许可，验证驱动能否加载。协议、认证和分流由 RoutingStudio 自有 MIT 源码实现。正式分发组合产物时，应随该版提供 WinDivert 的完整对应源码和构建脚本，以及同一发行提交的完整 RoutingStudio 源码、构建脚本和复现所需的锁定输入，使用户可按 LGPLv3 §4(d)(0) 从源码重新生成与修改后库组合的应用。仅附上游首页、二进制或 SHA-256 不构成该路径。

官方暂存和运行时验证使用固定散列，因此不能承诺把自编译 DLL 直接放进已交付安装目录就能被接受。使用修改版时，用户在自己的源码构建中选择接口兼容的 WinDivert、重新生成对应的依赖锁，再构建合并后的应用。官方发布的锁和系统安全设置保持不变；自编译 SYS 仍须满足目标 Windows 的内核驱动签名和加载策略。
