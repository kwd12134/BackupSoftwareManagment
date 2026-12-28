# TeamAAS 备份管理 · BackupSoftwareManagment

在一台 Windows 电脑上管理多个软件的配置、产品配方和标定文件。每次备份都会保存文件清单和 SHA-256 校验值。恢复时可以只勾选一个文件或一个目录，保留备份后新增的内容。

**接入已有软件不需要修改它的代码。** 在备份工具里为它新建一份档案，选定软件根目录和备份范围即可。只要参数已经保存为本地文件，工具就能按文件管理，与原软件使用的开发语言无关。

| 你的需求 | 接入方式 |
| --- | --- |
| 给已有软件配置备份，能单独恢复一份配方 | [在界面中添加软件](#在界面中添加软件) |
| 在原软件的维护菜单中打开备份工具 | [从其他程序启动工具](#从其他程序启动工具) |
| 在自己的 .NET 10 项目里实现预览和备份 | [调用 Core 的 C# 示例](docs/接入其他程序.md) |

> **范围限制**　当前版本不备份或恢复 `.exe`，也不会自动识别生产记录。工具按整个文件恢复。如果一份配置里同时保存参数和生产计数，恢复该文件会一起覆盖计数。应先将这类文件排除，或让原软件分开保存。

## 部署到 Windows

如果已经拿到 Windows x64 发布包，把**整个发布目录**复制到本机，例如 `D:\Tools\BackupManagement`，运行 `TeamAAS-BackupManagement.exe`。目录内包含运行时、DLL 和 `log4net.config`，只复制 EXE 无法正常运行。

从源码部署时，在 Windows 开发机上安装 .NET 10 SDK 或兼容版本。从仓库根目录运行以下 PowerShell 命令，生成自包含目录 `publish\win-x64`。

```powershell
dotnet publish ".\src\BackupSoftwareManagment\BackupSoftwareManagment.csproj" -c Release -p:PublishProfile=WinX64 -p:RestoreLockedMode=true
```

## 在界面中添加软件

假设要管理下面这套检测软件。目标是备份设备参数、产品配方和相机标定，保留现场的生产记录与日志。

```text
D:\StationApp\
├── StationApp.exe
├── Config\Machine.json
├── Products\A01\Recipe.json
├── Calibration\Camera.xml
├── Records\Production.csv
└── Log\Runtime.log
```

1. 在左侧「软件列表」点「新增」，填写软件名称，例如「检测工位 A」。点「选择目录…」，将「软件根目录」设为 `D:\StationApp`。
2. 如需检查主程序是否退出，在「关联程序」中选择 `D:\StationApp\StationApp.exe`。工具在备份和恢复前检查它是否已退出，备份时记录版本及校验值。关联程序不会把 EXE 加入备份。只管理普通文件夹时可留空。
3. 在「包含目录」点「添加目录…」，依次选中 `Config`、`Products`、`Calibration`。只需要一个文件时，用「指定文件 → 添加文件…」。点「保存档案」。
4. 另建一个本机目录，例如 `D:\StationBackups`。在「备份与恢复」点「选择备份库…」，选择这个目录。第二套软件重复建档即可，可共用同一个备份库。

**目录怎么选？** 各软件根目录、备份库和工具数据目录应彼此独立，不能相同或互为父子目录。请使用本机实际目录，避开网络盘、UNC 路径和目录链接。备份库放在 `D:\StationApp\Backups` 会被拒绝。

### 要从整个文件夹选取内容时

在「包含目录」点「加入根目录」，列表中的 `.` 代表递归扫描整个软件目录。只填写软件根目录、留空包含范围，不会自动全选。

- 本例需在「手动排除规则」输入 `*.exe`，点「添加规则」。它会排除各层目录中的 EXE，`StationApp.exe.config` 仍可纳入。
- 在「排除范围」点「添加排除目录…」，分别选择 `Records` 和 `Log`。排除项优先，工具不会展开已排除的目录。
- 点「保存档案」后重新预览。整目录方式也会纳入其他未排除的内容。只需要上述三个目录时，直接选它们更容易核对。

### 创建第一份备份

1. 在被管理软件里保存参数并正常退出。工具只读取已经写入磁盘的文件，无法保存内存中的修改。
2. 选中档案，点「预览范围」。在「实际范围预览」核对示例中的三个目标文件均为「纳入」，生产记录和日志未纳入。
3. 出现「范围扫描完成，可创建备份」后，填入可选备注，例如「更换相机前」，点「创建备份」并确认。
4. 在「备份历史」选中新记录，点「检查完整性」。重要版本可点「标记重要」防止误删。历史由用户手动管理，不会按时间或数量自动清理。

若「创建备份」是灰色，先检查「需处理」条目、包含范围和未完成的恢复操作。调整排除项或源文件发生变化后需重新预览。**更换备份库不会改变扫描范围，也不会搬迁旧备份。**

### 只恢复一份配方

1. 保存参数并退出被管理软件。选择原档案和原备份库，在「备份历史」点「加载历史」，按时间（UTC+8）、备注和备份 ID 核对版本。
2. 在「历史文件」点「清空勾选」，只勾选 `Products\A01\Recipe.json`。搜索只过滤显示，隐藏的已选项仍会参与恢复。
3. 在「恢复预览与处理」点「生成恢复预览」，核对目标路径和覆盖、补回清单。确认后点「恢复所选历史」。工具先保存并校验恢复前快照，再执行写入。
4. 重新打开检测软件，核对配方、参数和标定。文件完整性检查不能代替现场验证。

恢复失败时工具会尝试还原。中途断电后如提示存在未完成操作，先核对目标和备份库，再按界面提示「还原未完成操作」。选错版本时，可在相关文件未再次发生变化的前提下尝试「撤销最近恢复」。

## 从其他程序启动工具

例如在现有 C# 软件的「维护 → 备份管理」按钮事件中加入以下语句。把路径改为实际发布位置，启动异常交给原程序的日志与提示逻辑处理。

```csharp
using var backupWindow = System.Diagnostics.Process.Start(@"D:\Tools\BackupManagement\TeamAAS-BackupManagement.exe");
```

这段代码只打开独立窗口。启动后先正常退出被管理软件，再在工具中执行备份或恢复。无需等待工具进程退出，进程启动成功也不代表备份已完成。建议同时保留桌面快捷方式，方便原软件无法启动时直接恢复。

默认数据目录为 `%LOCALAPPDATA%\TeamAAS\BackupManagement`。要给测试环境使用独立档案，可指定绝对路径。

```powershell
& "D:\Tools\BackupManagement\TeamAAS-BackupManagement.exe" --data-directory "D:\BackupDemo\ToolData"
```

`--data-directory` 指定的是**工具数据目录**，其中包含 `profiles\catalog.json`、`settings.json` 和 `Logs`。备份文件放在界面选择的**备份库**。当前命令行只接受无参数启动或这一组参数，不支持指定档案、静默备份或自动恢复。

同一数据目录只允许一个工具实例。切换 Windows 用户或数据目录后，看到的档案可能不同。请保留原档案和备份库，历史按档案 ID 归属，删除后重建同名档案无法接续原历史。恢复时还会核对原软件根目录。

## 开发与验证

WPF 界面面向 `net10.0-windows`，通过 [App.RegisterServices](src/BackupSoftwareManagment/App.xaml.cs) 组合服务。[Core](src/BackupSoftwareManagment.Core) 面向 `net10.0`，不依赖 WPF。依赖版本及锁文件见 [界面项目](src/BackupSoftwareManagment/BackupSoftwareManagment.csproj) 和 [packages.lock.json](src/BackupSoftwareManagment/packages.lock.json)。

在仓库根目录构建。以下回归命令只用于独立测试目录，请勿指向生产软件或备份库。

```powershell
dotnet build ".\BackupSoftwareManagment.sln" -c Release -p:RestoreLockedMode=true
```

WPF 回归需要 Windows 交互式桌面，使用隔离宿主和测试对话框。

```powershell
dotnet run --project ".\tests\BackupSoftwareManagment.WpfTests\BackupSoftwareManagment.WpfTests.csproj" -c Release -p:RestoreLockedMode=true -- --test-root "$env:TEMP\BackupManagement\WpfTests"
```

Core 回归中的中断恢复子进程只接受 `F:\Codex-临时工作` 下的测试目录。没有对应盘符时仍可单独构建和运行 WPF 回归。

```powershell
dotnet run --project ".\tests\BackupSoftwareManagment.Tests\BackupSoftwareManagment.Tests.csproj" -c Release -p:RestoreLockedMode=true -- --test-root "F:\Codex-临时工作\BackupSoftwareManagment\core-test-data"
```

## 相关文档

- [历史保护与删除](docs/历史管理说明.md) · [选择性恢复、撤销和中断处理](docs/第四阶段历史查看与恢复说明.md)
- [档案格式](docs/第二阶段档案管理说明.md) · [范围匹配与快照](docs/第三阶段范围预览与备份说明.md) · [备份一致性修复记录](docs/第三阶段备份一致性与包含路径修复记录.md)
- [需求与架构方案](docs/第一版需求与架构方案.md) · [架构、日志与发布配置](docs/第一阶段架构与维护说明.md)

阶段文档记录各版本当时的实现和验证结果，接入步骤以本页为准。
