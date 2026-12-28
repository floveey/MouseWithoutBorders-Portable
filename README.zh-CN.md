<p align="center">
  <a href="README.md">English</a> | <strong>简体中文</strong>
</p>

<p align="center">
  <img src="docs/images/app-icon.png" width="112" alt="Mouse Without Borders 松绿与青柠色箭头图标">
</p>

<h1 align="center">Mouse Without Borders Portable</h1>

<p align="center">
  在最多四台 Windows 电脑之间共用一套鼠标和键盘。<br>
  把指针移到屏幕边缘即可切换电脑，键盘会跟随指针。
</p>

<p align="center">
  <a href="https://github.com/floveey/MouseWithoutBorders-Portable/releases/latest/download/MouseWithoutBorders.exe"><strong>下载适用于 Windows x64 的 MouseWithoutBorders.exe</strong></a><br>
  版本 1.3.9 · 单个 EXE · 内置 .NET 10<br>
  <a href="#快速上手">安装设置</a> ·
  <a href="#日常使用">日常使用</a> ·
  <a href="#更新">更新</a> ·
  <a href="https://github.com/floveey/MouseWithoutBorders-Portable/releases/latest">发布说明</a> ·
  <a href="https://github.com/floveey/MouseWithoutBorders-Portable/releases/latest/download/MouseWithoutBorders.exe.sha256">SHA-256</a>
</p>

<p align="center">
  <a href="docs/images/machine-setup.png"><img src="docs/images/machine-setup.png" width="730" alt="电脑设置：左侧一台台式机，右侧两台已连接的电脑"></a>
  <br><sub>拖动电脑磁贴，使其与桌面上的屏幕摆放一致。截图为旧版英文界面示意；当前界面默认简体中文、采用扁平磁贴，并跟随 Windows 深浅色主题。</sub>
</p>

在台式机上复制一个链接，把指针滑到笔记本上粘贴；再把文件夹拖回来。方式相同。每台电脑保留自己的屏幕和应用。

## 快速上手

### 选择运行方式

在每台电脑上[下载 EXE](https://github.com/floveey/MouseWithoutBorders-Portable/releases/latest/download/MouseWithoutBorders.exe)，并将它们连接到同一个可信网络。无需另外安装 PowerToys 或 .NET。

首次打开 EXE 时，你会看到两个选项。

<p align="center">
  <a href="docs/images/welcome.png"><img src="docs/images/welcome.png" width="656" alt="首次启动界面：在此便携运行与为我安装、安装位置，以及可选的开机启动和桌面快捷方式"></a>
  <br><sub>截图为旧版英文界面；当前版本的选项相同。</sub>
</p>

| 选择 | 说明 |
| --- | --- |
| **在此便携运行** | 从当前文件夹运行，设置保存在 EXE 旁边。请选择一个可写的文件夹，可以跳过安装选项。 |
| **为我安装** | 将应用复制到你选择的文件夹，并加入 Windows 开始菜单。可以添加桌面快捷方式，并设置为登录时自动启动。 |

你可以在一台电脑上便携运行，在另一台上安装。每台电脑都会记住自己的选择。

<details>
<summary>之后还能安装便携版吗？</summary>

可以。打开**设置 → 安装 → 为我安装**。你的配对密钥、电脑布局和偏好设置会一并迁移。

<p align="center">
  <a href="docs/images/portable-install.png"><img src="docs/images/portable-install.png" width="656" alt="在保留设置的前提下安装现有的便携版"></a>
  <br><sub>截图为旧版英文界面。</sub>
</p>

默认安装文件夹为 `%LOCALAPPDATA%\Programs\Mouse Without Borders`。安装后，可在**设置 → 安装**中更改**随 Windows 启动**或卸载应用。

</details>

### 连接你的电脑

界面默认简体中文。如需切换为英文，使用设置窗口顶部的语言选择器（首次启动窗口也有）；切换即时生效。设置与文件传输窗口跟随 Windows 应用主题（浅色或深色），并尊重 Windows 高对比度。

1. **打开电脑设置。** 在每台电脑上，右键单击 Windows 时钟旁的 Mouse Without Borders 图标，选择**设置**。
2. **共用一个配对密钥。** 在第一台电脑上点击**新建密钥**，再点击**显示文本**。在其他电脑上输入同一个密钥，注意区分大小写。请妥善保管，不要外泄。
3. **添加其他电脑。** 在每台电脑上勾选一个空磁贴，输入另一台电脑的 Windows 设备名称。在该电脑上查看标有**这台电脑**的磁贴即可找到它的名称。
4. **与桌面摆放一致。** 在每台电脑上把磁贴拖成相同的顺序。如果笔记本在台式机右侧，就把它的磁贴放在右侧。在每台电脑上点击**应用**。

看到**已连接**后，把指针穿过共用边缘即可切换；从同一边缘移回即可返回。

如果 MWB 无法按名称找到某台电脑，可以在**设置 → IP 映射**中[输入它的本地 IP 地址](docs/RELEASE_1.2.7.md#adding-a-mapping)。

## 日常使用

- **切换并打字。** 移到另一块屏幕，点击文档即可开始输入。可以从任意一台电脑开始。
- **复制粘贴。** 复制文本或截屏，移到另一台电脑，按 **Ctrl+V**。
- **快速回到本机。** 如需快捷键，在**设置 → 其他选项**中启用**返回这台电脑**。在该键盘上按 **Ctrl+Alt+Home** 即可把控制权带回来。

### 查看哪些电脑已连接

看 Windows 时钟旁的两个箭头。悬停可查看哪些电脑在线。

| 托盘图标 | 连接状态 |
| :---: | --- |
| <img src="docs/images/tray-idle.png" width="24" alt="纯绿色箭头"> | **纯绿色**表示没有其他电脑连接。 |
| <img src="docs/images/tray-live.png" width="24" alt="青柠色箭头配绿色边缘"> | **青柠色**表示至少有一台其他电脑已连接。 |

最后一个连接断开后，图标会等待三秒再变色。快速重连不会让它闪烁，你也可以立即使用本地鼠标和键盘。

MWB 默认安静运行。打开**设置 → 网络**可查看哪些电脑何时连接或断开。如需偶尔的 Windows 提醒，在**其他选项**中打开**显示后台通知**。

右键单击托盘图标可打开**设置**、**文件传输**、**关于**或**退出**。接收文件后，**打开上次接收的文件夹**可直接定位到它们。

### 文件传输

把文件或文件夹拖过屏幕边缘，放入一个已打开的文件资源管理器文件夹。拖到其他位置则使用接收电脑的默认文件夹，初始为 `Desktop\MouseWithoutBorders`。原文件保留在原处。

在资源管理器中复制的文件会留在该电脑上，即使你把指针移到另一块屏幕。例如，你可以跨电脑粘贴截图；要发送已保存的 PNG，请把它拖过去。

<p align="center">
  <a href="docs/images/file-transfers.png"><img src="docs/images/file-transfers.png" width="760" alt="文件传输窗口：传出与传入文件夹、进度、已完成文件的打开与清除操作，以及撤销清除"></a>
  <br><sub>蓝色表示发送来源，绿色表示接收文件保存位置。截图为旧版英文界面；当前文件传输窗口跟随 Windows 深浅色主题。</sub>
</p>

选择**打开**查看已完成的文件，或**打开文件夹**在资源管理器中定位。对于程序、脚本、快捷方式和不熟悉的文件类型，**打开**会在资源管理器中选中该文件。

**清除**将已完成的文件或文件夹从列表移除。**清除已完成**在确认后整理整个列表。点击**撤销清除**可逐次撤销操作，即使你清除了整个列表。文件仍保留在磁盘上。

在倒计时期间点击任意位置可保持窗口打开，或在设置中选择**文件传输**将其带回。如果重启 MWB 时有未完成的传输，打开同一窗口，准备好后选择**继续**。

在**设置 → 其他选项**中选择不同的接收文件夹。暂停、继续和恢复中断的复制，见[文件传输指南](docs/FILE_TRANSFERS.md)。

<details>
<summary>想了解连接情况？</summary>

打开**设置 → 网络**，比较最近一分钟的响应时间。每台已连接电脑有自己的颜色。点击一行高亮该电脑的曲线，再次点击同一行取消高亮。

<p align="center">
  <a href="docs/images/network.png"><img src="docs/images/network.png" width="730" alt="共用的往返延迟图、每台电脑的读数行和最近连接记录"></a>
  <br><sub>截图为旧版英文界面。</sub>
</p>

**迷你日志**包含连接错误和详细读数。**自动使用 UDP 传输移动**位于**设置 → 其他选项**。[如何阅读网络页](docs/RELEASE_1.2.6.md#reading-the-network-tab)

</details>

## 更新

在**设置 → 关于 → 检查更新**中检查，或访问 [GitHub Releases](https://github.com/floveey/MouseWithoutBorders-Portable/releases/latest)。完成所有传输后，右键单击托盘图标并选择**退出**。

- **便携版**：只替换其现有文件夹中的 `MouseWithoutBorders.exe`。
- **已安装版**：从另一个文件夹运行新 EXE，选择**为我安装**，并选择现有的安装文件夹。

可以逐台更新。全部更新后，文件复制可保持在你的设备范围内。[旧版本临时副本的位置](docs/RELEASE_1.2.5.md#old-clipboard-copies)

保留每台电脑的 `MouseWithoutBorders.prefs.json` 和恢复文件。偏好设置包含该电脑的身份和共用密钥。

## 关于本项目

这是 Microsoft PowerToys Mouse Without Borders 的独立分支，默认在普通 Windows 桌面运行，无需 Windows 服务。可选的系统服务模式（设置 → 安装，需要管理员批准）可在 Windows 登录、锁屏和 UAC 界面继续共享，见 [docs/SERVICE_MODE.md](docs/SERVICE_MODE.md)。界面默认简体中文，可在设置顶部切换为英文；设置与文件传输跟随 Windows 深浅色应用主题并尊重高对比度，采用扁平电脑磁贴和圆角卡片。文件传输保留可暂停、继续和重排的队列，未完成的传输可在重启后继续。设置 → 关于可导出用于反馈的诊断 zip；其中绝不包含配对密钥或剪贴板内容。EXE 未签名，Windows 可能显示 SmartScreen 提示。

Mouse Without Borders 由 Truong Do 创建。Microsoft 和 PowerToys 贡献者开发了上游版本。本版本由 `floveey` 维护，基于 `aeae1` 的便携分支。Microsoft 不为本分支背书，也不维护本分支。

[项目历史](docs/README.md) · [开发](docs/DEVELOPMENT.md) · [Windows 构建](https://github.com/floveey/MouseWithoutBorders-Portable/actions/workflows/build.yml) · [上游变更](docs/UPSTREAM_SYNC.md) · [AI 辅助](docs/AI_ASSISTANCE.md)

[贡献](CONTRIBUTING.md) · [安全](SECURITY.md) · [行为准则](CODE_OF_CONDUCT.md) · [MIT 许可证](LICENSE) · [第三方声明](NOTICE.md)

## 代码签名政策

发布版本由本仓库打了标签的提交在公开的 GitHub Actions 中构建。本项目曾通过 SignPath Foundation 开源计划申请免费代码签名，但申请未获批准，因此发布版本目前未签名，Windows 可能显示 SmartScreen 提示。项目在获得更广泛的公众认可后可能重新申请；在已签名版本发布之前，请用公布的 SHA-256 校验和核对下载文件。

团队角色：`floveey` 是本项目的作者、审查者和批准者。外部拉取请求由维护者在合并前审查，每次签名请求都需要批准者手动批准。

隐私：本程序仅在用户用共用配对密钥配对的电脑之间传输键盘、鼠标、剪贴板和文件数据。除非用户或安装、操作本程序的人明确要求，否则不会向其他联网系统传输任何信息。本程序没有遥测。
