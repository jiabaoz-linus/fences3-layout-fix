# Fences 3 多屏布局修复

接上外屏、拔掉显示器或切换远程桌面分辨率时，Fences 3 有时会把桌面分区挤在一起，或把最下面一排图标截断。这个修复会将分区放回 Windows 当前的主显示器，按主屏的像素分辨率和缩放分别保存布局。

- 分区宽度按桌面图标的实际横向间距计算，可用空间足够时每行正好放 **3 个图标**。
- 分区高度按完整图标行调整。切换屏幕后，整组分区在可用工作区内垂直居中，计算时会留出标题和任务栏的空间。
- 如果桌面上各有一个名为 `Tools` 和 `Coding` 的分区，空间允许时 `Coding` 显示 **2–3 行**，`Tools` 至少多一行。名称忽略大小写。其他名称使用通用布局。

## 新电脑上使用内嵌版

内嵌版随 Fences 自己处理显示器变化，无需额外的登录启动项。仓库提供修复源码和本地构建工具。请先在 Windows 10/11 x64 上安装自己的 **Stardock Fences 3.1.8.5**，创建分区，开启 Fences 设置中的「按屏幕分辨率保存分区位置」及「让分区跟随主显示器」选项，并在 Fences 中保存一份布局快照。

1. 从本仓库下载源码 ZIP 并解压，在解压目录打开 **PowerShell 7.2 或更高版本**。准备 .NET 8 SDK（含运行时和 C# 编译器）、Windows 的 .NET Framework 4.x 以及指定版本的 ILSpy 命令行工具。

   ```powershell
   dotnet tool install --global ilspycmd --version 9.1.0.7988
   .\Manage-FencesLayouts.ps1 -Action Test
   .\embedded\Build-Embedded.ps1
   ```

2. 默认从 Fences 的标准安装目录读取原版 `Fences.exe`，生成 `build\embedded\Fences.exe`。自定义安装目录可传 `-OriginalExe`，保留同一安装目录里的配套 DLL。脚本检查原版 SHA-256 和每处修改前后的摘要。支持的原版 SHA-256 为 `63C2B5CF4FEB5155C675FAF4826A088368781ED2BB1E28B3B651F704C87B8545`。
3. 关闭 Fences 设置窗口，把安装目录的原版 `Fences.exe` 备份到其他目录，然后将生成的同名文件复制到安装目录。Windows 可能要求管理员确认。若以前启用过本项目的独立助手，运行 `.\Manage-FencesLayouts.ps1 -Action Disable`，由内嵌版接管。
4. 接上或断开一个显示器，检查分区是否回到主屏，并切回原分辨率检查恢复效果。如果只改了 Windows 缩放、布局暂未刷新，可在 Fences 安装目录运行 `.\Fences.exe /changedresolutions`。

要恢复原版，关闭 Fences 设置窗口，将备份的原版程序复制回安装目录；需要恢复原布局时，在 Fences 中选择之前保存的快照。

## 使用独立布局助手

如果希望保留现有 Fences 程序文件，可在已安装 Fences 3 的 Windows x64 电脑上使用独立助手。先开启上述布局选项，把分区摆在主屏上并保存快照，然后在解压目录运行下列命令。安装后，助手随当前 Windows 用户登录启动。

```powershell
.\Manage-FencesLayouts.ps1 -Action Install
.\Manage-FencesLayouts.ps1 -Action Status
```

| 操作 | 命令 |
| --- | --- |
| 预览当前桌面的图标行和分区尺寸 | `.\Manage-FencesLayouts.ps1 -Action PreviewRows` |
| 从新版源码更新已安装的助手 | `.\Manage-FencesLayouts.ps1 -Action Update` |
| 停止助手并移除它的登录启动项 | `.\Manage-FencesLayouts.ps1 -Action Disable` |
| 运行模拟布局测试 | `.\Manage-FencesLayouts.ps1 -Action Test` |

## 布局数据与验证

每台电脑根据自己的分区生成配置，保存位置为 `%LOCALAPPDATA%\FencesPrimaryLayouts\profiles`。在新电脑上重新创建自己的 Fences 分区并执行上述步骤即可。助手产生的注册表备份和日志也保存在本机。反馈显示问题时，请提供分辨率、缩放比例、任务栏位置和预期图标行数即可。

仓库中的测试使用虚构分区，覆盖 1080p、1440p 和 4K 各搭配 100%、125%、150%、175%、200% 缩放，并检查三图标宽度、整行高度、上方或下方任务栏、垂直居中、负坐标副屏和布局保存后再读取。实际可见行数受到屏幕可用高度、图标大小以及分区数量影响。
