# Mouse Without Borders Portable 1.3.0

[下载 MouseWithoutBorders.exe（Windows x64）](https://github.com/floveey/MouseWithoutBorders-Portable/releases/download/mwb-v1.3.0/MouseWithoutBorders.exe) · [SHA-256](https://github.com/floveey/MouseWithoutBorders-Portable/releases/download/mwb-v1.3.0/MouseWithoutBorders.exe.sha256)

1.3.0 是这个版本线的第一个大更新：新增**可选 Windows 服务模式**（锁屏、登录界面、UAC 弹窗也能共享键鼠）、**简体中文 / English 界面切换**（默认简体中文）和**诊断导出**。仍然是单个 EXE、内含 .NET 10，不需要另外安装 PowerToys 或 .NET；加密传输、文件传输队列与断点续传、剪贴板同步、网络延迟页和原通信协议全部保留，没有新增网络端口、手机端服务或遥测。

## 新功能

### 可选服务模式（锁屏 / 登录 / UAC）

普通桌面模式在 Windows 锁屏、登录界面和 UAC 安全桌面上无法工作。开启服务模式后，同一个 EXE 会以 Windows 服务方式常驻（服务名 `MouseWithoutBorders.Portable.Service`，LocalSystem 账户、自动启动），开机冷启动后在登录界面就能用另一台电脑的键鼠输密码，锁屏和 UAC 弹窗时也能继续控制。

- **默认关闭**，不开启时行为与 1.2.7 完全一致，不会安装任何服务。
- 服务进程与桌面进程读写**同一份** `MouseWithoutBorders.prefs.json` 和配对密钥，开启后不需要重新配对。
- 剪贴板同步在锁屏/登录安全桌面上不工作，解锁后自动恢复。
- 不要与 PowerToys MWB 或其他 MWB 服务版在同一台电脑上同时启用服务模式。

启用步骤（两台电脑都要做）：

1. 先在普通桌面确认两台电脑已能正常切换、剪贴板和文件传输正常。
2. 打开**设置 → 安装（Installation）**，点击安装/启用服务，批准弹出的管理员 UAC 提示。
3. 依次测试：锁屏（Win+L）→ 登录界面 → 触发一个 UAC 弹窗 → 解锁 → 注销后重新登录 → 重启电脑，在登录界面用另一台电脑的键盘输入密码。

详细机制、日志位置见 [SERVICE_MODE.md](SERVICE_MODE.md)。

### 简体中文 / English 切换

界面默认简体中文，可在设置窗口顶部（以及首次启动窗口）切换为 English，切换即时生效并保存到配置。覆盖首次启动向导、托盘菜单、设置全部标签页、文件传输窗口、网络/延迟页和提示弹窗。旧配置升级后默认显示中文，需要英文时切换一次即可。

### 诊断导出

**设置 → 关于**（以及诊断日志窗口）可导出一个 zip，包含诊断报告、脱敏后的配置和服务日志尾部，用于反馈问题。导出**绝不包含**配对密钥和剪贴板内容；但会包含电脑名、IP 地址和本地路径，分享前请先检查一遍。

## 升级方法

1. 在两台电脑上完成正在进行的文件传输，右键托盘图标退出 MWB。
2. 便携版：只替换文件夹里的 `MouseWithoutBorders.exe`，保留 `MouseWithoutBorders.prefs.json` 和恢复文件，配对信息不丢失。
3. 已安装版：把下载的 EXE 放在另一个文件夹运行，选择 **Install for me** 并选原安装文件夹。
4. 两台电脑都升到 1.3.0 后，在**设置 → 关于**确认版本号为 **1.3.0**，先验证普通桌面切换，再按上面的步骤启用服务模式。

可以一台一台升级；建议两台都升到同一版本再启用服务模式。

## 风险提示

- **EXE 未签名**：Windows 可能弹出 SmartScreen 警告，点「更多信息 → 仍要运行」。代码签名正在并行申请中。
- **服务模式提权风险**：便携文件夹通常当前用户可写，而 LocalSystem 服务运行的是注册的那个 EXE。任何以你的账户运行的程序都可能替换该 EXE，并在下次服务启动时获得 SYSTEM 权限。仅建议在受信任的单用户电脑上启用；把文件夹放在固定本地位置（不要放移动硬盘/网络盘），确保其他账户不能写入；服务模式开启期间不要移动或删除该文件夹，移动后需在设置里修复注册。
- **实机验证**：锁屏/登录/UAC 行为已通过单元测试与 CI 冒烟检查，但仍需两台真实电脑验证；杀毒软件可能拦截服务安装或 SYSTEM 进程拉起，遇到拦截请先看日志再决定是否放行。

## 回滚方法

- 关闭服务模式：**设置 → 安装 → 卸载服务**，批准 UAC，普通桌面模式不受影响，配置和日志保留。
- 回退版本：退出 MWB，把 EXE 换回 1.2.7 即可；注意 1.3.0 新增的 `Language`、`UseService` 配置字段在旧版会被忽略，但若已启用服务模式，请先卸载服务再换回旧版 EXE。
- 排查日志：配置目录下的 `MouseWithoutBorders.service.log`，以及 `%TEMP%\MouseWithoutBorders\Logs\MouseWithoutBorders.log`。

## 致谢与许可证

Mouse Without Borders 由 Truong Do 创建，Microsoft 与 PowerToys 贡献者维护上游版本；便携版基于 aeae1 的 MouseWithoutBorders-Portable，服务模式与语言切换参考了 lyqcvb 的 MouseWithoutBorders-Standalone 的做法并独立适配。本版本由 floveey 维护，Microsoft 不为其背书。保留原 MIT 许可证与 Microsoft / aeae1 的版权声明。
