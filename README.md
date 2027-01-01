# Prysm Folder (AppFolder) · 桌面收纳篮

一个轻量、原生风格的 Windows 桌面收纳工具：把手机式的「应用文件夹」带进桌面。纯 C# / WinForms / Win32 COM 编写，不依赖 .NET 以外的第三方运行时，可直接用 Windows 自带的 .NET Framework 4.8 编译器离线构建。

## 功能特性

- **桌面悬浮收纳篮**：纯净纯色面板（固定外观，不透出桌面杂乱色块；悬停打开与动画可在设置面板开关）、DPI 自适应、平滑动画与悬停展开。
- **统一横版布局与圆角风格**：采用原版 8 列横版网格（固定版式，无多余比例开关）；圆角风格支持「圆润 / 更锐利」切换。
- **桌面小图标**：与篮子风格一致的柔和磨砂小图标，按内部应用实时生成 2×2 / 3×3 预览。
- **拖放收纳**：把快捷方式或文件拖进篮子即可收编；支持直接拖进资源管理器图标对应的篮子（通过自研 COM `IDropTarget` 插件 `PrysmDrop.dll`）。
- **防丢与自愈**：基于 NTFS File ID 跟踪文件移动；保存采用原子替换与多版本合并保护，异常中断有 Journal 日志恢复，绝不静默丢快捷方式。
- **桌面自动整理与保护**：支持自动收纳桌面散落项、保留白名单（`KeepDesktop`）、共享引用防误删、删除保护。
- **外观定制**：「圆润 / 更锐利」圆角切换、自定义图标预览缓存、多显示器 / 多 DPI 支持。
- **数据安全**：配置失败回滚、外部改动合并、防重入保存、日志自动脱敏与 512 KB 自动轮转；后台守护空闲 6 秒后自动回收工作集，降低常驻内存占用。

## 目录结构

```
PrysmFolder.cs        主程序完整 C# 源码（桌面篮子、UI、动画、收纳与恢复逻辑）
PrysmDrop.cs          资源管理器右键拖入处理 DLL（COM IDropTarget / IPersistFile）
app.manifest          应用程序清单（PerMonitorV2 DPI、长路径支持）
build.bat             一键离线编译脚本（调用系统自带 csc.exe）
install.ps1           安装/覆盖更新脚本（自动备份、哈希校验、仅保留最近 3 份回滚备份）
assets/PrysmFolder.ico  程序图标
tests/                COM 拖放接口只读测试（绝不调用 Drop、绝不移动真实文件）
```

## 下载安装（免编译）

直接到 [Releases](https://github.com/szz678066-pixel/Prysm-AppFolder/releases/latest) 下载 **`Prysm-Folder-Setup-v1.0.15.exe`** 双击运行即可（安装到当前用户目录，无需管理员权限，也不受 PowerShell 执行策略限制）。也可以下载源码 ZIP 包，解压后运行其中的 `install.ps1`。

静默安装（可用于脚本部署，默认不创建桌面快捷方式；需要时追加 `--shortcut`）：
```
Prysm-Folder-Setup-v1.0.15.exe --silent
Prysm-Folder-Setup-v1.0.15.exe --silent --shortcut
```

## 从源码构建

环境要求：**Windows 10 / 11**（自带 .NET Framework 4.8，无需安装 Visual Studio）。

双击或在命令行运行：

```bat
build.bat
```

编译产物：
- `Prysm Folder.exe` — 主程序（GUI 程序，支持 `--watch` 常驻悬停守护、`--install` 注册 COM 拖放处理、`--uninstall` 卸载注册）
- `PrysmDrop.dll` — 资源管理器拖放 COM 处理模块

### 构建单文件安装包

```bat
build-installer.bat
```
生成 `Prysm-Folder-Setup-v1.0.15.exe`（源码位于 `installer/Installer.cs`，内嵌刚编译出的主程序与拖放 DLL）。

## 安装与卸载

安装到当前用户目录（`%LOCALAPPDATA%\Programs\Prysm Folder`）并注册 COM 拖放支持（仅写 HKCU，无需管理员权限）：

```powershell
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

或手动注册：
```powershell
.\"Prysm Folder.exe" --install
```

## 运行测试

编译后运行 COM 接口冒烟测试（只读注册表与内存模拟拖动，不会触发真实文件移动）：

```powershell
powershell -ExecutionPolicy Bypass -File .\tests\Test-DropHandler.ps1
```

## 许可证

[MIT](LICENSE)
