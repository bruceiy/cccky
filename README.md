<img src="assets/mark.png" width="68" alt="cccky">

# cccky Codex 悬浮窗

**V3.1.6 · Windows 10 / 11 · 中文界面**

在桌面查看 Codex 当前模型、任务状态、生成速度和上下文占用。鼠标悬停可展开速度曲线、首字延迟和缓存命中率。打开本机看板，还能查看每日用量、对比模型、设置单价并估算费用。

## 下载与启动

在 GitHub 仓库首页点击 **Code → Download ZIP**，完整解压后打开 **Windows** 文件夹。以下两个程序任选一个即可，不需要编译源码，也不需要另装 Node.js。

| 文件 | 适合谁 |
| --- | --- |
| [cccky-Codex-HUD.exe](Windows/cccky-Codex-HUD.exe) | **免安装**。双击直接运行，可单独复制到其他文件夹。 |
| [cccky-Codex-Setup.exe](Windows/cccky-Codex-Setup.exe) | **安装版**。按提示安装到当前用户目录，可创建桌面快捷方式。 |

如只想下载一个程序，点击上表文件名，在 GitHub 文件页选择 **Download raw file**。请核对来源，文件校验值见 [SHA256SUMS.txt](Windows/SHA256SUMS.txt)。两个程序均未做代码签名。

需要 Windows 的 .NET Framework 4.8 运行环境。要显示实际数据，请在同一台电脑的同一 Windows 用户下运行 Codex，并至少开始一次本地任务。悬浮窗无需另填 API 密钥。

## 界面预览

下图为示例数据。

![极简悬浮条](docs/compact.png)

![悬停展开后的悬浮条](docs/expanded.png)

## 日常使用

- **显示或隐藏**　按 Ctrl + Alt + U。找不到悬浮条时，从系统托盘菜单选择「把悬浮条移回主屏」。
- **移动**　按住鼠标左键拖动。右键可切换极简模式、修改设置或退出。
- **跟随会话**　默认跟随当前 Codex 窗口。也可以锁定指定会话，或跟随最近活跃的会话。
- **查看统计**　右键打开看板。默认地址为 `http://127.0.0.1:8724/`。端口冲突时在设置里更换端口，退出后重新启动。
- **估算费用**　在「费用估算」中输入和日志完全一致的模型名，按每百万 Token 填写未缓存输入、缓存读取和输出单价。三项填全后才计费，免费项填 0。请统一币种。估算结果仅供参考。

## 数据与隐私

程序读取当前用户的本机会话记录，默认目录为 `%USERPROFILE%\.codex\sessions`。若使用自定义数据目录，请让悬浮窗和 Codex 使用相同的 `CODEX_HOME`，该目录下应有 `sessions` 子目录。

配置、窗口位置、运行日志和汇总缓存保存在当前用户的 `%LOCALAPPDATA%\codex-usage-hud`。模型单价保存在当前浏览器的看板站点中。切换浏览器或端口后可能需要重新设置单价。共享截图、导出表格或日志前请检查会话标题和工作目录。

**索引模式** 表示详细日志暂时不可读。若本机索引可用，悬浮条会显示模型和累计 Token，并持续重试。此时无法确认速度和上下文占用，历史统计及费用也可能不完整。仅使用网页版或远程环境、未在本机生成兼容日志时，无法显示完整指标。

## 从源码构建

在 Windows 中运行根目录的 `build.cmd`。使用 Windows PowerShell 和 .NET Framework 自带的 C# 编译器，输出位于 `dist`。仓库中的 `Windows` 目录存放预编译的 V3.1.6，重新构建不会覆盖它。

- `src/` 包含桌面应用、安装程序和看板源码。
- `assets/` 包含图标和程序名称。
- `tests/` 包含桌面、同步、界面和插件测试。运行根目录下的 `tests\run-desktop-tests.ps1`、`tests\run-sync-tests.ps1`、`tests\run-ui-tests.ps1` 可检查桌面版。
- `plugins/` 是可选的 Node.js 工具，桌面版无需安装。使用前请确认 8724 端口未被占用。

## 许可

MIT。第三方独立项目，与 OpenAI 无官方关联。
