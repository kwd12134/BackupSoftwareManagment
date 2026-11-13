# BackupSoftwareManagment

本地配置备份管理软件，使用 C# WPF，面向 Windows 11。

- 项目目录：`F:\BackupSoftwareManagment`
- 项目名称：`BackupSoftwareManagment`
- 程序入口：`TeamAAS-BackupManagement.exe`
- 当前阶段：第一阶段工程骨架已搭建，包括 WPF 窗口、MVVM、启动组合、Core 基础模型和日志。
- 框架：WPF `net10.0-windows`，Core `net10.0`。
- 正式发布目标：`F:\BackupSoftwareManagment\publish\win-x64`，Windows x64 自包含目录发布。
- 仓库：[KWD/BackupSoftwareManagment](http://49.235.130.76/KWD/BackupSoftwareManagment)，本地 `origin` 使用已确认可访问的不带端口地址。

第一版计划管理本机多个软件目录，由用户选择根目录、备份范围及排除项，各软件独立保存历史。备份、恢复、撤销、重要历史保护和档案持久化均未实现；程序 exe 继续使用原有方式备份。

当前界面显示空的软件列表、空的备份历史、实际工具版本及日志路径，唯一操作命令是“打开日志目录”。默认日志目录为 `%LOCALAPPDATA%\TeamAAS\BackupManagement\Logs`，运行、错误和用户操作分别写入 `Runtime`、`Error`、`Operation`。

界面层使用 `Prism.Core 8.1.97` 的属性通知和命令、`Microsoft.Extensions.DependencyInjection 10.0.13` 及 `log4net 3.5.0`；Core 不引用这些包或 WPF。当前未承诺稳定的持久化格式，也未实现多实例及单任务保护，业务功能接入前需补齐对应约束。

在 Windows 的 .NET 10 SDK 环境构建：

```powershell
dotnet build "F:\BackupSoftwareManagment\BackupSoftwareManagment.sln" --configuration Release -p:RestoreLockedMode=true --artifacts-path "F:\Codex-临时工作\BackupSoftwareManagment\artifacts"
```

WPF 项目固定声明 `win-x64` 还原目标，常规构建和 WinX64 发布共用稳定的依赖锁文件。调整依赖或目标平台时，先正常还原并审核锁文件，再执行上述锁定验证。

使用发布目录启动；测试时可将工具自身数据重定向到专用临时目录：

```powershell
& "F:\BackupSoftwareManagment\publish\win-x64\TeamAAS-BackupManagement.exe" --data-directory "F:\Codex-临时工作\BackupSoftwareManagment\runtime-data"
```

2026-11-13 已完成 Debug 构建、Release 自包含发布、基础窗口启动、日志目录命令、日志独立验证及 WPF 绑定验证。详细证据和限制见维护说明第 8 节。部署需复制完整发布目录，不能只复制 exe。

工程职责、日志配置、命令入口及发布命令见 [第一阶段架构与维护说明](docs/第一阶段架构与维护说明.md)。后续功能与范围约定见 [第一版需求与架构方案](docs/第一版需求与架构方案.md)。
