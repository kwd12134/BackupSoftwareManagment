# BackupSoftwareManagment

本地配置备份管理软件，使用 C# WPF，面向 Windows 11。

- 项目目录：`F:\BackupSoftwareManagment`
- 项目名称：`BackupSoftwareManagment`
- 程序入口：`TeamAAS-BackupManagement.exe`
- 当前阶段：第三阶段，增加真实范围预览、备份库设置、目录快照和只读历史检查。
- 框架：WPF `net10.0-windows`，Core `net10.0`。
- 正式发布目标：`F:\BackupSoftwareManagment\publish\win-x64`，Windows x64 自包含目录发布。
- 仓库：[KWD/BackupSoftwareManagment](http://49.235.130.76/KWD/BackupSoftwareManagment)，本地 `origin` 使用已确认可访问的不带端口地址。

当前可管理多个软件档案，选择包含文件/目录、排除文件/目录和通配规则，并预览真实范围、创建带文件哈希的目录快照、读取历史和检查完整性。编辑使用独立草稿，移除档案保留原软件目录及历史。恢复、撤销、重要保护维护与历史删除尚未接入；程序 exe 继续使用原有方式备份。

默认工具数据目录为 `%LOCALAPPDATA%\TeamAAS\BackupManagement`。档案保存至 `profiles/catalog.json`，保留 `catalog.previous.json`；读取损坏或不支持的格式时提示错误并禁用修改。日志在 `Logs` 下按 `Runtime`、`Error`、`Operation` 分类。

界面层使用 `Prism.Core 8.1.97` 的属性通知和命令、`Microsoft.Extensions.DependencyInjection 10.0.13` 及 `log4net 3.5.0`；Core 不引用这些包或 WPF。档案格式版本为 1，同一数据目录只允许一个工具进程持有；保存还会核对加载后的文件版本，拒绝覆盖已经变化的档案。

在 Windows 的 .NET 10 SDK 环境构建：

```powershell
dotnet build "F:\BackupSoftwareManagment\BackupSoftwareManagment.sln" --configuration Release -p:RestoreLockedMode=true --artifacts-path "F:\Codex-临时工作\BackupSoftwareManagment\artifacts"
```

WPF 项目固定声明 `win-x64` 还原目标，常规构建和 WinX64 发布共用稳定的依赖锁文件。调整依赖或目标平台时，先正常还原并审核锁文件，再执行上述锁定验证。

使用发布目录启动；测试时可将工具自身数据重定向到专用临时目录：

```powershell
& "F:\BackupSoftwareManagment\publish\win-x64\TeamAAS-BackupManagement.exe" --data-directory "F:\Codex-临时工作\BackupSoftwareManagment\runtime-data"
```

2026-11-13 第二阶段已完成 Debug / Release 构建、Windows x64 自包含发布、54 项 Core 回归、43 项 MVVM 回归及 7 项实例锁和真实模态窗口验证。发布包已使用隔离数据启动并显示档案。原生选择器完整鼠标验收和短路径别名仍有验证限制，详见第二阶段说明第 6 节。部署需复制完整发布目录，不能只复制 exe。

第三阶段初始版本为 0.3.0，Debug / Release 构建及自包含发布通过，181 项文件回归和 26 项异步 MVVM 检查通过；实际窗口已完成临时文件预览、备份、历史展示和完整性检查。验证限制见第三阶段说明。

当前修复版本为 0.3.1，修复排除日志增删误阻止备份，以及扫描副本的包含规则未统一规范化问题。207 项文件回归和 26 项异步界面检查通过；真实 8.3 用例仍受本机卷条件限制。对应回归和验证记录见 [第三阶段修复记录](docs/第三阶段备份一致性与包含路径修复记录.md)。

当前备份流程与验证记录见 [第三阶段范围预览与备份说明](docs/第三阶段范围预览与备份说明.md)。档案操作与格式基线见 [第二阶段档案管理说明](docs/第二阶段档案管理说明.md)，基础日志及发布方式见 [第一阶段架构与维护说明](docs/第一阶段架构与维护说明.md)；后续功能范围见 [第一版需求与架构方案](docs/第一版需求与架构方案.md)。
