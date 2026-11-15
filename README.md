# BackupSoftwareManagment

本地配置备份管理软件，使用 C# WPF，面向 Windows 11。

- 项目目录：`F:\BackupSoftwareManagment`
- 项目名称：`BackupSoftwareManagment`
- 程序入口：`TeamAAS-BackupManagement.exe`
- 当前阶段：第四阶段，增加历史文件查看、恢复预览、恢复前快照、失败还原、撤销和中断处理。
- 框架：WPF `net10.0-windows`，Core `net10.0`。
- 正式发布目标：`F:\BackupSoftwareManagment\publish\win-x64`，Windows x64 自包含目录发布。
- 仓库：[KWD/BackupSoftwareManagment](http://49.235.130.76/KWD/BackupSoftwareManagment)，本地 `origin` 使用已确认可访问的不带端口地址。

当前可管理多个软件档案，选择包含文件/目录、排除文件/目录和通配规则，并预览真实范围、创建带文件哈希的目录快照、查看历史文件、检查完整性。历史支持手动删除和重要保护，不自动清理；程序 exe 继续使用原有方式备份。恢复时可勾选历史中的文件或文件夹，仅覆盖或补回备份时已有的内容，备份后新增的文件和目录默认保留；先保存并校验恢复前快照，失败时尝试还原，未完成事务会阻止新的文件修改。已完成的最近一次恢复可在核对无外部修改后撤销。

工具不能自动识别生产记录或区分配置文件中的生产字段。使用前必须将需要保留的生产文件排除，核对历史冻结范围与恢复预览，并退出被管理软件；文件完整性通过不代表设备现场可用。详细操作和恢复边界见 [第四阶段历史查看与恢复说明](docs/第四阶段历史查看与恢复说明.md)，保护和删除规则见 [历史管理说明](docs/历史管理说明.md)。

默认工具数据目录为 `%LOCALAPPDATA%\TeamAAS\BackupManagement`。档案保存至 `profiles/catalog.json`，保留 `catalog.previous.json`；读取损坏或不支持的格式时提示错误并禁用修改。日志在 `Logs` 下按 `Runtime`、`Error`、`Operation` 分类。

界面层使用 `Prism.Core 8.1.97` 的属性通知和命令、`Microsoft.Extensions.DependencyInjection 10.0.13` 及 `log4net 3.5.0`；Core 不引用这些包或 WPF。档案格式版本为 1，同一数据目录只允许一个工具进程持有；保存还会核对加载后的文件版本，拒绝覆盖已经变化的档案。

在 Windows 的 .NET 10 SDK 环境构建：

```powershell
dotnet build "F:\BackupSoftwareManagment\BackupSoftwareManagment.sln" --configuration Release -p:RestoreLockedMode=true --artifacts-path "F:\Codex-临时工作\BackupSoftwareManagment\artifacts"
```

WPF 项目固定声明 `win-x64` 还原目标，常规构建和 WinX64 发布共用稳定的依赖锁文件。调整依赖或目标平台时，先正常还原并审核锁文件，再执行上述锁定验证。

在 Windows 交互式桌面运行仓库内的回归测试；测试使用指定的独立目录，不操作现场软件和数据：

```powershell
dotnet run --project "F:\BackupSoftwareManagment\tests\BackupSoftwareManagment.Tests\BackupSoftwareManagment.Tests.csproj" --configuration Release -p:RestoreLockedMode=true --artifacts-path "F:\Codex-临时工作\BackupSoftwareManagment\core-test-build" -- --test-root "F:\Codex-临时工作\BackupSoftwareManagment\core-test-data"
dotnet run --project "F:\BackupSoftwareManagment\tests\BackupSoftwareManagment.WpfTests\BackupSoftwareManagment.WpfTests.csproj" --configuration Release -p:RestoreLockedMode=true --artifacts-path "F:\Codex-临时工作\BackupSoftwareManagment\wpf-test-build" -- --test-root "F:\Codex-临时工作\BackupSoftwareManagment\wpf-test-data"
```

WPF 测试通过隔离宿主和测试对话框验证界面及命令，不代替现场鼠标操作和设备验收。执行时请使用专用测试目录，不要指向生产软件或备份库。

使用发布目录启动；测试时可将工具自身数据重定向到专用临时目录：

```powershell
& "F:\BackupSoftwareManagment\publish\win-x64\TeamAAS-BackupManagement.exe" --data-directory "F:\Codex-临时工作\BackupSoftwareManagment\runtime-data"
```

2026-11-13 第二阶段已完成 Debug / Release 构建、Windows x64 自包含发布、54 项 Core 回归、43 项 MVVM 回归及 7 项实例锁和真实模态窗口验证。发布包已使用隔离数据启动并显示档案。原生选择器完整鼠标验收和短路径别名仍有验证限制，详见第二阶段说明第 6 节。部署需复制完整发布目录，不能只复制 exe。

第三阶段初始版本为 0.3.0，Debug / Release 构建及自包含发布通过，181 项文件回归和 26 项异步 MVVM 检查通过；实际窗口已完成临时文件预览、备份、历史展示和完整性检查。验证限制见第三阶段说明。

第三阶段修复版本 0.3.1 修复排除日志增删误阻止备份，以及扫描副本的包含规则未统一规范化问题。其 207 项文件回归和 26 项异步界面检查记录见 [第三阶段修复记录](docs/第三阶段备份一致性与包含路径修复记录.md)。

当前备份流程与验证记录见 [第三阶段范围预览与备份说明](docs/第三阶段范围预览与备份说明.md)。档案操作与格式基线见 [第二阶段档案管理说明](docs/第二阶段档案管理说明.md)，基础日志及发布方式见 [第一阶段架构与维护说明](docs/第一阶段架构与维护说明.md)；后续功能范围见 [第一版需求与架构方案](docs/第一版需求与架构方案.md)。
