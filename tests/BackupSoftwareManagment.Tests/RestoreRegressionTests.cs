using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BackupSoftwareManagment.Core.Backups;
using BackupSoftwareManagment.Core.Models;
using BackupSoftwareManagment.Core.Restores;
using BackupSoftwareManagment.Core.Services;

namespace BackupSoftwareManagment.Tests
{
    /// <summary>在独立临时目录中验证历史恢复与故障还原的真实文件效果。</summary>
    internal sealed class RestoreRegressionTests
    {
        private readonly string _directory;
        private int _passed;

        /// <summary>绑定本次运行的独立恢复测试目录。</summary>
        /// <param name="directory">本次 GUID 验证目录下的子目录。</param>
        internal RestoreRegressionTests(string directory)
        {
            _directory = directory;
        }

        /// <summary>依次执行恢复计划、数据保护和失败还原的真实文件回归。</summary>
        /// <returns>实际通过的具名检查数量。</returns>
        internal int Run()
        {
            VerifyRestoreAndProtectedRecords();
            VerifySingleFileScope();
            VerifyMissingSelections();
            VerifyExtraDirectories();
            VerifyCorruptSnapshot();
            VerifyCurrentExclusionConflict();
            VerifyExecutableAndIdentityBlocking();
            VerifyRunningAssociatedProgram();
            VerifyCatalogProfileChanges();
            VerifyStalePlan();
            VerifyTemporaryNameCollision();
            VerifyNativeFailureAfterMutation();
            VerifyBeforeImageFailure();
            VerifyUnchangedFilesInBeforeSnapshot();
            VerifyCancellationRollback();
            VerifyAddedAndRemovedRollback();
            VerifyBlockedRollbackRetry();
            VerifyProcessInterruption("intent");
            VerifyProcessInterruption("completed");
            VerifyProcessInterruption("written");
            VerifyProcessInterruption("temporary");
            VerifyReplacedTemporaryIdentity();
            VerifyUnpublishedStagingInterruption();
            VerifyPreparingWithoutPointer();
            VerifyRemovedDirectoryInterruption();
            VerifyInterruptedExternalChange();
            VerifyDamagedPendingRecord();
            VerifyTamperedPendingPath();
            VerifyTamperedTransactionPath();
            VerifyMissingPendingPointer();
            VerifyPendingProfileIdentity();
            VerifyLateSnapshotOrProfileChange(false);
            VerifyLateSnapshotOrProfileChange(true);
            VerifyUndo();
            VerifyUndoConflict();
            return _passed;
        }

        /// <summary>验证覆盖、补回和额外文件移出，并逐字节检查排除生产记录和未选择文件。</summary>
        private void VerifyRestoreAndProtectedRecords()
        {
            Fixture fixture = CreateFixture("restore-protected");
            Write(fixture.Root, @"Config\settings.cfg", "修改后的设备配置");
            File.Delete(Path.Combine(fixture.Root, @"Config\recipe.cfg"));
            Write(fixture.Root, @"Config\extra.cfg", "备份之后新增的配置");
            Write(fixture.Root, @"Config\Records\production.csv", "需要保留的新生产记录");
            Write(fixture.Root, "outside.cfg", "未选择目录之外的文件");
            byte[] records = File.ReadAllBytes(Path.Combine(fixture.Root, @"Config\Records\production.csv"));
            byte[] outside = File.ReadAllBytes(Path.Combine(fixture.Root, "outside.cfg"));

            RestorePlan plan = Prepare(fixture);
            Check(plan.Success, "完整历史和目标生成恢复计划：" + plan.Message);
            Check(HasAction(plan, @"Config\settings.cfg", RestoreAction.Replace), "修改的配置列为覆盖");
            Check(HasAction(plan, @"Config\recipe.cfg", RestoreAction.Add), "缺少的配方列为补回");
            Check(HasAction(plan, @"Config\extra.cfg", RestoreAction.Remove), "冻结目录内新增配置列为移出");
            RestoreResult result = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None);
            Check(result.Success, "按预览完成历史恢复：" + result.Message);
            Check(Read(fixture.Root, @"Config\settings.cfg") == "原始设备配置", "配置字节恢复为历史版本");
            Check(Read(fixture.Root, @"Config\recipe.cfg") == "原始产品配方", "缺失配方按历史补回");
            Check(!File.Exists(Path.Combine(fixture.Root, @"Config\extra.cfg")), "新增配置已从原目录移出");
            Check(records.SequenceEqual(File.ReadAllBytes(Path.Combine(fixture.Root, @"Config\Records\production.csv"))), "已排除的生产记录保持原样");
            Check(outside.SequenceEqual(File.ReadAllBytes(Path.Combine(fixture.Root, "outside.cfg"))), "未选中的文件保持原样");
        }

        /// <summary>验证仅选单文件时不处理其兄弟文件，包括备份后新增的同级文件。</summary>
        private void VerifySingleFileScope()
        {
            Fixture fixture = CreateFixture("single-file", true);
            Write(fixture.Root, "standalone.cfg", "修改后的单文件");
            Write(fixture.Root, "sibling.cfg", "不应移出的兄弟文件");
            RestorePlan plan = Prepare(fixture);
            Check(plan.Success, "单文件范围生成恢复计划：" + plan.Message);
            RestoreResult result = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None);
            Check(result.Success && Read(fixture.Root, "standalone.cfg") == "原始单文件", "单文件恢复历史字节：" + result.Message);
            Check(Read(fixture.Root, "sibling.cfg") == "不应移出的兄弟文件", "单文件恢复不处理兄弟文件");
        }

        /// <summary>所有显式包含文件或目录均缺失时仍可按历史创建实体。</summary>
        private void VerifyMissingSelections()
        {
            Fixture file = CreateFixture("missing-single", true);
            File.Delete(Path.Combine(file.Root, "standalone.cfg"));
            RestorePlan filePlan = Prepare(file);
            Check(filePlan.Success && HasAction(filePlan, "standalone.cfg", RestoreAction.Add), "显式单文件缺失时预览补回");
            RestoreResult fileResult = file.Restores.Execute(file.Library, file.Profile, file.Profiles, filePlan, CancellationToken.None);
            Check(fileResult.Success && Read(file.Root, "standalone.cfg") == "原始单文件", "显式单文件缺失后恢复内容");

            Fixture directory = CreateFixture("missing-directory");
            File.Delete(Path.Combine(directory.Root, @"Config\settings.cfg"));
            File.Delete(Path.Combine(directory.Root, @"Config\recipe.cfg"));
            File.Delete(Path.Combine(directory.Root, @"Config\Records\production.csv"));
            Directory.Delete(Path.Combine(directory.Root, @"Config\Records"));
            Directory.Delete(Path.Combine(directory.Root, "Config"));
            RestorePlan directoryPlan = Prepare(directory);
            Check(directoryPlan.Success && HasAction(directoryPlan, "Config", RestoreAction.CreateDirectory), "显式目录缺失时预览重新创建");
            RestoreResult directoryResult = directory.Restores.Execute(directory.Library, directory.Profile, directory.Profiles, directoryPlan, CancellationToken.None);
            Check(directoryResult.Success && Read(directory.Root, @"Config\settings.cfg") == "原始设备配置" && Read(directory.Root, @"Config\recipe.cfg") == "原始产品配方", "显式目录缺失后恢复全部历史文件");
        }

        /// <summary>清理历史范围中新加的空目录，同时保留排除生产记录及其父目录；撤销重建原有目录。</summary>
        private void VerifyExtraDirectories()
        {
            Fixture fixture = CreateFixture("extra-directories");
            Directory.CreateDirectory(Path.Combine(fixture.Root, @"Config\Temporary\Nested"));
            Write(fixture.Root, @"Config\Temporary\extra.cfg", "新增配置");
            Write(fixture.Root, @"Config\NewProtected\production.csv", "新增生产记录");
            Write(fixture.Root, @"Config\NewProtected\extra.cfg", "应移出的配置");
            RestorePlan plan = Prepare(fixture);
            Check(plan.Success && HasAction(plan, @"Config\Temporary\Nested", RestoreAction.RemoveDirectory) && HasAction(plan, @"Config\Temporary", RestoreAction.RemoveDirectory), "额外嵌套目录列入由深到浅清理计划");
            Check(!HasAction(plan, @"Config\NewProtected", RestoreAction.RemoveDirectory), "包含排除生产记录的父目录不进入清理计划");
            RestoreResult restored = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None);
            Check(restored.Success, "额外目录及配置恢复成功：" + restored.Message);
            Check(!Directory.Exists(Path.Combine(fixture.Root, @"Config\Temporary")), "历史没有的嵌套空目录已移除");
            Check(Directory.Exists(Path.Combine(fixture.Root, @"Config\NewProtected")) && Read(fixture.Root, @"Config\NewProtected\production.csv") == "新增生产记录" && !File.Exists(Path.Combine(fixture.Root, @"Config\NewProtected\extra.cfg")), "排除生产记录和父目录保留，其余新增配置移出");
            RestoreResult undone = fixture.Restores.UndoLast(fixture.Library, fixture.Profile, fixture.Profiles, CancellationToken.None);
            Check(undone.Success && Directory.Exists(Path.Combine(fixture.Root, @"Config\Temporary\Nested")) && Read(fixture.Root, @"Config\Temporary\extra.cfg") == "新增配置", "撤销时重建移出的嵌套目录和文件：" + undone.Message);
            Check(Read(fixture.Root, @"Config\NewProtected\production.csv") == "新增生产记录", "撤销仍不修改排除的生产记录");
        }

        /// <summary>篡改快照负载后禁止恢复，目标文件字节保持不变。</summary>
        private void VerifyCorruptSnapshot()
        {
            Fixture fixture = CreateFixture("corrupt");
            Write(fixture.Root, @"Config\settings.cfg", "不能被损坏历史覆盖");
            string payload = Path.Combine(fixture.SnapshotDirectory, "payload", @"Config\settings.cfg");
            File.WriteAllText(payload, "篡改后的负载", new UTF8Encoding(false));
            byte[] before = File.ReadAllBytes(Path.Combine(fixture.Root, @"Config\settings.cfg"));
            RestorePlan plan = Prepare(fixture);
            Check(!plan.Success, "历史负载损坏时拒绝生成可执行恢复计划");
            Check(before.SequenceEqual(File.ReadAllBytes(Path.Combine(fixture.Root, @"Config\settings.cfg"))), "历史损坏时目标内容不变");
        }

        /// <summary>当前档案新增排除项时阻止历史范围覆盖该文件。</summary>
        private void VerifyCurrentExclusionConflict()
        {
            Fixture fixture = CreateFixture("new-exclusion");
            Write(fixture.Root, @"Config\settings.cfg", "当前需要保护的配置");
            fixture.Profile.Scope.ExcludedPaths.Add(@"Config\settings.cfg");
            RestorePlan plan = Prepare(fixture);
            Check(!plan.Success, "当前新增排除项与历史范围冲突时禁止恢复");
            Check(Read(fixture.Root, @"Config\settings.cfg") == "当前需要保护的配置", "冲突计划没有修改新增排除项");
        }

        /// <summary>检查范围内新增 exe、其他档案及根目录更换不会造成误恢复。</summary>
        private void VerifyExecutableAndIdentityBlocking()
        {
            Fixture executable = CreateFixture("new-executable");
            Write(executable.Root, @"Config\unexpected.exe", "不可处理的程序文件夹具");
            RestorePlan executablePlan = Prepare(executable);
            Check(!executablePlan.Success && Read(executable.Root, @"Config\unexpected.exe") == "不可处理的程序文件夹具", "范围内新增 exe 阻断恢复并保留其字节");

            Fixture identity = CreateFixture("different-identity");
            SoftwareProfile other = new SoftwareProfile { Name = "其他档案", RootDirectory = identity.Root, Scope = identity.Profile.Scope };
            RestorePlan wrongProfile = identity.Planner.Prepare(identity.Library, other, new[] { other }, identity.SnapshotId, CancellationToken.None);
            Check(!wrongProfile.Success, "其他档案不能使用该历史快照");
            string reboundRoot = Path.Combine(_directory, "different-identity", "rebound");
            Directory.CreateDirectory(reboundRoot);
            identity.Profile.RootDirectory = reboundRoot;
            RestorePlan wrongRoot = Prepare(identity);
            Check(!wrongRoot.Success && !Directory.EnumerateFileSystemEntries(reboundRoot).Any(), "根目录重新绑定时不静默写入新的目标");
        }

        /// <summary>关联的测试程序正在运行时禁止恢复，不结束该程序。</summary>
        private void VerifyRunningAssociatedProgram()
        {
            Fixture fixture = CreateFixture("associated-process");
            string programDirectory = Path.Combine(fixture.Root, "test-app");
            Directory.CreateDirectory(programDirectory);
            foreach (string source in Directory.GetFiles(AppContext.BaseDirectory))
            {
                string extension = Path.GetExtension(source);
                if (extension == ".exe" || extension == ".dll" || extension == ".json")
                {
                    File.Copy(source, Path.Combine(programDirectory, Path.GetFileName(source)), false);
                }
            }
            fixture.Profile.ExecutablePath = Path.Combine(programDirectory, "BackupSoftwareManagment.Tests.exe");
            Write(fixture.Root, @"Config\settings.cfg", "运行中的程序配置");
            RestorePlan plan = Prepare(fixture);
            Check(plan.Success, "关联程序检查场景生成恢复计划：" + plan.Message);
            ProcessStartInfo start = new ProcessStartInfo(fixture.Profile.ExecutablePath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = programDirectory
            };
            start.ArgumentList.Add("--hold-process");
            using Process worker = Process.Start(start)!;
            try
            {
                Task<string?> ready = worker.StandardOutput.ReadLineAsync();
                Check(ready.Wait(10000) && ready.Result == "TEST-WORKER-READY", "专用关联测试程序已启动");
                RestoreResult result = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None);
                Check(!result.Success && !worker.HasExited, "关联程序运行中阻止恢复且不关闭程序");
                Check(Read(fixture.Root, @"Config\settings.cfg") == "运行中的程序配置", "关联程序运行时目标内容不变");
            }
            finally
            {
                if (!worker.HasExited)
                {
                    worker.StandardInput.WriteLine("exit");
                    worker.StandardInput.Flush();
                    if (!worker.WaitForExit(5000))
                    {
                        worker.Kill(true);
                        worker.WaitForExit(5000);
                    }
                }
            }
        }

        /// <summary>相同档案 ID 的目录、关联程序或范围在当前目录列表中改变时拒绝旧参数。</summary>
        private void VerifyCatalogProfileChanges()
        {
            Fixture fixture = CreateFixture("changed-profile");
            string otherRoot = Path.Combine(_directory, "changed-profile", "another-root");
            Directory.CreateDirectory(otherRoot);
            SoftwareProfile changedRoot = new SoftwareProfile { Id = fixture.Profile.Id, Name = fixture.Profile.Name, RootDirectory = otherRoot, Scope = fixture.Profile.Scope };
            RestorePlan rootPlan = fixture.Planner.Prepare(fixture.Library, fixture.Profile, new[] { changedRoot }, fixture.SnapshotId, CancellationToken.None);
            Check(!rootPlan.Success, "目录列表中同 ID 的根目录变化时阻止旧档案恢复");

            Write(fixture.Root, "associated.exe", "关联程序测试夹具");
            SoftwareProfile changedExe = new SoftwareProfile { Id = fixture.Profile.Id, Name = fixture.Profile.Name, RootDirectory = fixture.Root, ExecutablePath = Path.Combine(fixture.Root, "associated.exe"), Scope = fixture.Profile.Scope };
            RestorePlan exePlan = fixture.Planner.Prepare(fixture.Library, fixture.Profile, new[] { changedExe }, fixture.SnapshotId, CancellationToken.None);
            Check(!exePlan.Success, "目录列表中同 ID 的关联程序变化时阻止旧档案恢复");

            BackupScope changedScope = new BackupScope();
            changedScope.IncludedDirectories.Add("Config");
            changedScope.ExcludedPaths.Add(@"Config\Records");
            changedScope.ExcludedPaths.Add(@"Config\settings.cfg");
            SoftwareProfile changedRules = new SoftwareProfile { Id = fixture.Profile.Id, Name = fixture.Profile.Name, RootDirectory = fixture.Root, Scope = changedScope };
            RestorePlan scopePlan = fixture.Planner.Prepare(fixture.Library, fixture.Profile, new[] { changedRules }, fixture.SnapshotId, CancellationToken.None);
            Check(!scopePlan.Success, "目录列表中同 ID 的范围变化时阻止旧档案恢复");
        }

        /// <summary>目标在预览之后变化时拒绝执行旧计划，不覆盖新内容。</summary>
        private void VerifyStalePlan()
        {
            Fixture fixture = CreateFixture("stale-preview");
            Write(fixture.Root, @"Config\settings.cfg", "预览时配置");
            RestorePlan plan = Prepare(fixture);
            Check(plan.Success, "目标变化前生成恢复预览：" + plan.Message);
            Write(fixture.Root, @"Config\settings.cfg", "预览后由外部修改");
            RestoreResult result = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None);
            Check(!result.Success, "目标预览后变化拒绝执行");
            Check(Read(fixture.Root, @"Config\settings.cfg") == "预览后由外部修改", "旧预览不会覆盖外部新内容");
        }

        /// <summary>恢复临时文件发生同名碰撞时不得覆盖或删除外部文件。</summary>
        private void VerifyTemporaryNameCollision()
        {
            Fixture fixture = CreateFixture("temporary-name-collision");
            Write(fixture.Root, @"Config\settings.cfg", "原始目标配置");
            RestorePlan plan = Prepare(fixture);
            Check(plan.Success, "临时文件碰撞场景生成恢复预览：" + plan.Message);
            TemporaryCollisionProgress progress = new TemporaryCollisionProgress(fixture.Root, fixture.Library);
            RestoreResult result = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None, progress);
            Check(progress.Triggered && !result.Success, "临时文件同名冲突会阻止恢复");
            Check(progress.Path.Length > 0 && File.Exists(progress.Path) && File.ReadAllText(progress.Path, Encoding.UTF8) == "其他程序创建的文件", "失败与还原不删除其他程序的同名文件");
            Check(Read(fixture.Root, @"Config\settings.cfg") == "原始目标配置", "临时文件冲突时保留原目标");
        }

        /// <summary>首项已恢复后在下个原生创建点制造名称碰撞，确认 Win32 失败进入还原流程。</summary>
        private void VerifyNativeFailureAfterMutation()
        {
            Fixture fixture = CreateFixture("native-failure-after-mutation");
            Write(fixture.Root, @"Config\recipe.cfg", "恢复前配方");
            Write(fixture.Root, @"Config\settings.cfg", "恢复前配置");
            RestorePlan plan = Prepare(fixture);
            Check(plan.Success, "原生失败场景生成恢复预览：" + plan.Message);
            TemporaryCollisionProgress progress = new TemporaryCollisionProgress(fixture.Root, fixture.Library, 2);
            RestoreResult result = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None, progress);
            Check(progress.Triggered && !result.Success && (result.RolledBack || result.Pending), "部分目标已修改后原生名称冲突返回已还原或待处理：" + result.Message);
            Check(File.Exists(progress.Path) && File.ReadAllText(progress.Path, Encoding.UTF8) == "其他程序创建的文件", "原生失败不删除外部同名文件");
            File.Delete(progress.Path);
            if (result.Pending)
            {
                RestoreResult retried = fixture.Restores.RollbackPending(fixture.Profiles);
                Check(retried.RolledBack && !retried.Pending, "解除原生名称冲突后可完成还原：" + retried.Message);
            }
            Check(Read(fixture.Root, @"Config\recipe.cfg") == "恢复前配方" && Read(fixture.Root, @"Config\settings.cfg") == "恢复前配置", "原生异常处理后两份目标恢复原字节");
        }

        /// <summary>恢复前镜像损坏时禁止进入目标修改阶段。</summary>
        private void VerifyBeforeImageFailure()
        {
            Fixture fixture = CreateFixture("before-image-failure");
            Write(fixture.Root, @"Config\settings.cfg", "恢复前配置");
            Write(fixture.Root, @"Config\recipe.cfg", "恢复前配方");
            RestorePlan plan = Prepare(fixture);
            Check(plan.Success, "恢复前快照故障场景生成预览：" + plan.Message);
            DamageBeforeProgress progress = new DamageBeforeProgress(fixture.Library);
            RestoreResult result = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None, progress);
            Check(progress.Triggered && !result.Success, "恢复前快照校验失败时禁止恢复：" + result.Message);
            Check(Read(fixture.Root, @"Config\settings.cfg") == "恢复前配置" && Read(fixture.Root, @"Config\recipe.cfg") == "恢复前配方", "恢复前快照损坏时目标字节保持不变");
        }

        /// <summary>完整恢复前快照保全内容相同的文件以及需要覆盖的文件。</summary>
        private void VerifyUnchangedFilesInBeforeSnapshot()
        {
            Fixture fixture = CreateFixture("keep-before-image");
            Write(fixture.Root, @"Config\settings.cfg", "恢复前修改配置");
            RestorePlan plan = Prepare(fixture);
            Check(plan.Success && HasAction(plan, @"Config\recipe.cfg", RestoreAction.Keep), "恢复预览包含内容相同的配方");
            RestoreResult result = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None);
            Check(result.Success && result.OperationDirectory != null, "包含保留项的恢复成功：" + result.Message);
            string[] images = Directory.GetFiles(Path.Combine(result.OperationDirectory!, "before"));
            Check(images.Any(path => File.ReadAllText(path, Encoding.UTF8) == "原始产品配方"), "恢复前快照保全未改变的 Keep 配方");
            Check(images.Any(path => File.ReadAllText(path, Encoding.UTF8) == "恢复前修改配置"), "恢复前快照保全将被覆盖的配置");
        }

        /// <summary>在首个文件恢复后请求取消，验证已修改项按恢复前快照还原。</summary>
        private void VerifyCancellationRollback()
        {
            Fixture fixture = CreateFixture("cancel-rollback");
            Write(fixture.Root, @"Config\settings.cfg", "恢复前配置");
            Write(fixture.Root, @"Config\recipe.cfg", "恢复前配方");
            RestorePlan plan = Prepare(fixture);
            Check(plan.Success, "取消场景生成恢复计划：" + plan.Message);
            using CancellationTokenSource cancellation = new CancellationTokenSource();
            using RestoreProgress progress = new RestoreProgress(fixture.Root, cancellation, false);
            RestoreResult result = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, cancellation.Token, progress);
            Check(progress.Triggered && !result.Success && result.RolledBack && !result.Pending, "恢复写入后取消并完成自动还原：" + result.Message);
            Check(Read(fixture.Root, @"Config\settings.cfg") == "恢复前配置" && Read(fixture.Root, @"Config\recipe.cfg") == "恢复前配方", "取消后所有配置回到恢复前内容");
        }

        /// <summary>已补回及移出的文件在后续取消时都恢复为操作前存在状态。</summary>
        private void VerifyAddedAndRemovedRollback()
        {
            Fixture fixture = CreateFixture("mixed-rollback");
            Write(fixture.Root, @"Config\settings.cfg", "恢复前修改配置");
            File.Delete(Path.Combine(fixture.Root, @"Config\recipe.cfg"));
            Write(fixture.Root, @"Config\extra.cfg", "恢复前多出的配置");
            RestorePlan plan = Prepare(fixture);
            Check(plan.Success && HasAction(plan, @"Config\recipe.cfg", RestoreAction.Add) && HasAction(plan, @"Config\extra.cfg", RestoreAction.Remove), "混合回滚夹具包含补回和移出动作");
            using CancellationTokenSource cancellation = new CancellationTokenSource();
            using RestoreProgress progress = new RestoreProgress(fixture.Root, cancellation, false, 2);
            RestoreResult result = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, cancellation.Token, progress);
            Check(progress.Triggered && !result.Success && result.RolledBack && !result.Pending, "多个文件操作后取消可完成还原：" + result.Message);
            Check(!File.Exists(Path.Combine(fixture.Root, @"Config\recipe.cfg")), "回滚移除原本不存在、恢复时补回的配方");
            Check(Read(fixture.Root, @"Config\extra.cfg") == "恢复前多出的配置", "回滚恢复曾从原目录移出的配置");
            Check(Read(fixture.Root, @"Config\settings.cfg") == "恢复前修改配置", "回滚保留操作前配置内容");
        }

        /// <summary>还原文件被独占时保留待处理记录，解除占用后可重试还原。</summary>
        private void VerifyBlockedRollbackRetry()
        {
            Fixture fixture = CreateFixture("rollback-locked");
            Write(fixture.Root, @"Config\settings.cfg", "锁定场景原配置");
            Write(fixture.Root, @"Config\recipe.cfg", "锁定场景原配方");
            RestorePlan plan = Prepare(fixture);
            Check(plan.Success, "锁定场景生成恢复计划：" + plan.Message);
            using CancellationTokenSource cancellation = new CancellationTokenSource();
            using RestoreProgress progress = new RestoreProgress(fixture.Root, cancellation, true);
            RestoreResult result = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, cancellation.Token, progress);
            Check(progress.Triggered && !result.Success && result.Pending, "还原遇到独占文件时进入待处理：" + result.Message);
            Check(fixture.Restores.GetPending().HasPending, "待处理状态可由独立查询读取");
            progress.ReleaseLock();
            ScopeScanResult blockedScan = fixture.Scanner.Scan(fixture.Profile, fixture.Profiles, CancellationToken.None);
            BackupResult blockedBackup = fixture.Snapshots.Create(fixture.Library, blockedScan, fixture.Profiles, "", "test", CancellationToken.None);
            Check(!blockedBackup.Success, "有待处理恢复时阻止新备份");
            RestoreResult retried = fixture.Restores.RollbackPending(fixture.Profiles);
            Check(retried.RolledBack && !retried.Pending, "释放文件占用后可重试并完成还原：" + retried.Message);
            Check(Read(fixture.Root, @"Config\settings.cfg") == "锁定场景原配置" && Read(fixture.Root, @"Config\recipe.cfg") == "锁定场景原配方", "重试后目标回到恢复前内容");
            Check(!fixture.Restores.GetPending().HasPending, "完成还原后解除待处理状态");
        }

        /// <summary>完成恢复后撤销，确认覆盖、补回、移出三种动作均恢复至原先状态。</summary>
        private void VerifyUndo()
        {
            Fixture fixture = CreateFixture("undo");
            Write(fixture.Root, @"Config\settings.cfg", "撤销时应找回的配置");
            File.Delete(Path.Combine(fixture.Root, @"Config\recipe.cfg"));
            Write(fixture.Root, @"Config\extra.cfg", "撤销时应找回的新增文件");
            RestorePlan plan = Prepare(fixture);
            Check(plan.Success, "撤销场景生成恢复预览：" + plan.Message);
            RestoreResult restored = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None);
            Check(restored.Success, "撤销场景先完成真实恢复：" + restored.Message);
            RestoreResult undone = fixture.Restores.UndoLast(fixture.Library, fixture.Profile, fixture.Profiles, CancellationToken.None);
            Check(undone.Success && !undone.Pending, "已完成恢复可撤销：" + undone.Message);
            Check(Read(fixture.Root, @"Config\settings.cfg") == "撤销时应找回的配置", "撤销找回覆盖前配置");
            Check(!File.Exists(Path.Combine(fixture.Root, @"Config\recipe.cfg")), "撤销移除恢复时补回的文件");
            Check(Read(fixture.Root, @"Config\extra.cfg") == "撤销时应找回的新增文件", "撤销找回恢复时移出的文件");
        }

        /// <summary>恢复后目标又被外部修改时阻止撤销，不覆盖新变化。</summary>
        private void VerifyUndoConflict()
        {
            Fixture fixture = CreateFixture("undo-conflict");
            Write(fixture.Root, @"Config\settings.cfg", "恢复前配置");
            RestorePlan plan = Prepare(fixture);
            RestoreResult restored = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None);
            Check(restored.Success, "撤销冲突场景先完成真实恢复：" + restored.Message);
            Write(fixture.Root, @"Config\settings.cfg", "恢复后人工修改的数据");
            RestoreResult undone = fixture.Restores.UndoLast(fixture.Library, fixture.Profile, fixture.Profiles, CancellationToken.None);
            Check(!undone.Success, "外部修改导致撤销冲突时拒绝执行");
            Check(Read(fixture.Root, @"Config\settings.cfg") == "恢复后人工修改的数据", "撤销冲突时不覆盖外部新数据");
        }

        /// <summary>终止专用子进程模拟中断，再用新的服务实例读取事务并恢复原始文件。</summary>
        /// <param name="checkpoint">可选意图落盘、临时文件创建、目标写入或完成标记等中断节点。</param>
        private void VerifyProcessInterruption(string checkpoint)
        {
            Fixture fixture = CreateFixture("process-interruption-" + checkpoint);
            Write(fixture.Root, @"Config\settings.cfg", "中断前配置");
            Write(fixture.Root, @"Config\recipe.cfg", "中断前配方");
            StopRestoreWorkerAtCheckpoint(fixture, checkpoint);
            RestoreService restarted = CreateRestartedService(fixture);
            Check(restarted.GetPending().HasPending, checkpoint + "：新服务实例识别中断事务");
            RestoreResult rollback = restarted.RollbackPending(fixture.Profiles);
            Check(rollback.RolledBack && !rollback.Pending, checkpoint + "：中断后恢复前状态还原成功：" + rollback.Message);
            Check(Read(fixture.Root, @"Config\settings.cfg") == "中断前配置" && Read(fixture.Root, @"Config\recipe.cfg") == "中断前配方", checkpoint + "：实际目标文件均回到中断前内容");
        }

        /// <summary>恢复临时文件被外部替换时，重启还原不得删除具有不同身份的文件。</summary>
        private void VerifyReplacedTemporaryIdentity()
        {
            Fixture fixture = CreateFixture("replaced-temporary");
            Write(fixture.Root, @"Config\settings.cfg", "恢复前配置");
            StopRestoreWorkerAtCheckpoint(fixture, "temporary");
            string operation = Directory.EnumerateDirectories(Path.Combine(fixture.Library, "restore-operations")).Single();
            JsonObject journal = JsonNode.Parse(File.ReadAllText(Path.Combine(operation, "transaction.json"), Encoding.UTF8))!.AsObject();
            JsonObject entry = journal["Entries"]!.AsArray().Select(item => item!.AsObject()).First(item => (bool?)item["TemporaryCreated"] == true);
            string relative = (string)entry["RelativePath"]!;
            string temporary = Path.Combine(fixture.Root, Path.GetDirectoryName(relative) ?? string.Empty, (string)entry["TemporaryName"]!);
            Check(File.Exists(temporary), "子进程中断后遗留已登记的临时文件");
            string external = Path.Combine(fixture.Root, "external-created.tmp");
            File.WriteAllText(external, "外部进程创建的文件", new UTF8Encoding(false));
            File.Delete(temporary);
            File.Move(external, temporary);
            RestoreService restarted = CreateRestartedService(fixture);
            RestoreResult result = restarted.RollbackPending(fixture.Profiles);
            Check(!result.RolledBack && result.Pending, "临时路径被外部不同文件替换时阻断还原");
            Check(File.Exists(temporary) && File.ReadAllText(temporary, Encoding.UTF8) == "外部进程创建的文件", "还原不删除身份不符的外部文件");
        }

        /// <summary>事务仅存在暂存目录时进程中断，不把未发布暂存作为待处理事务。</summary>
        private void VerifyUnpublishedStagingInterruption()
        {
            Fixture fixture = CreateFixture("interrupted-staging");
            Write(fixture.Root, @"Config\settings.cfg", "暂存中断前配置");
            StopRestoreWorkerAtCheckpoint(fixture, "staging");
            RestoreService restarted = CreateRestartedService(fixture);
            Check(!restarted.GetPending(fixture.Library, fixture.Profiles).HasPending, "未发布事务暂存不中断正常任务");
            Check(Read(fixture.Root, @"Config\settings.cfg") == "暂存中断前配置", "事务暂存阶段中断没有修改目标");
            ScopeScanResult scan = fixture.Scanner.Scan(fixture.Profile, fixture.Profiles, CancellationToken.None);
            BackupResult backup = fixture.Snapshots.Create(fixture.Library, scan, fixture.Profiles, "", "test", CancellationToken.None);
            Check(backup.Success, "未发布暂存不阻止后续备份：" + backup.Message);
        }

        /// <summary>事务已落盘但指针尚未创建时，重启可从备份库识别并安全结束。</summary>
        private void VerifyPreparingWithoutPointer()
        {
            Fixture fixture = CreateFixture("interrupted-preparing");
            Write(fixture.Root, @"Config\settings.cfg", "尚未修改的配置");
            StopRestoreWorkerAtCheckpoint(fixture, "preparing");
            Check(!File.Exists(Path.Combine(fixture.DataDirectory, "restore-pending.json")), "准备阶段中断确实发生在指针创建之前");
            RestoreService restarted = CreateRestartedService(fixture);
            Check(restarted.GetPending(fixture.Library).HasPending, "从库发现无指针的 Preparing 事务");
            RestoreResult rollback = restarted.RollbackPending(fixture.Profiles, libraryDirectory: fixture.Library);
            Check(rollback.RolledBack && !rollback.Pending, "无指针的 Preparing 事务可安全结束：" + rollback.Message);
            Check(Read(fixture.Root, @"Config\settings.cfg") == "尚未修改的配置", "准备阶段中断及处理均不修改目标");
        }

        /// <summary>移除新增目录后中断时，重启还原能重建原有空目录。</summary>
        private void VerifyRemovedDirectoryInterruption()
        {
            Fixture fixture = CreateFixture("interrupted-removed-directory");
            Directory.CreateDirectory(Path.Combine(fixture.Root, @"Config\Temporary\Nested"));
            StopRestoreWorkerAtCheckpoint(fixture, "removed-directory");
            Check(!Directory.Exists(Path.Combine(fixture.Root, @"Config\Temporary\Nested")), "中断实际发生在嵌套目录移除之后");
            RestoreService restarted = CreateRestartedService(fixture);
            RestoreResult rollback = restarted.RollbackPending(fixture.Profiles);
            Check(rollback.RolledBack && !rollback.Pending, "移除目录后中断可还原：" + rollback.Message);
            Check(Directory.Exists(Path.Combine(fixture.Root, @"Config\Temporary\Nested")), "中断还原重建操作前存在的空目录");
        }

        /// <summary>中断后的目标又被外部改写时保留当前数据并保持待处理。</summary>
        private void VerifyInterruptedExternalChange()
        {
            Fixture fixture = CreateFixture("interrupted-external-change");
            Write(fixture.Root, @"Config\settings.cfg", "中断前配置");
            Write(fixture.Root, @"Config\recipe.cfg", "中断前配方");
            StopRestoreWorkerAtCheckpoint(fixture, "written");
            Write(fixture.Root, @"Config\recipe.cfg", "中断后其他程序的新数据");
            RestoreService restarted = CreateRestartedService(fixture);
            RestoreResult rollback = restarted.RollbackPending(fixture.Profiles);
            Check(!rollback.RolledBack && rollback.Pending && restarted.GetPending().HasPending, "中断后发生外部修改时停止自动还原");
            Check(Read(fixture.Root, @"Config\recipe.cfg") == "中断后其他程序的新数据", "中断冲突不覆盖其他程序的新数据");
        }

        /// <summary>待处理指针损坏时保留损坏字节并阻止新的文件修改。</summary>
        private void VerifyDamagedPendingRecord()
        {
            Fixture fixture = CreateFixture("damaged-pending");
            Write(fixture.Root, @"Config\settings.cfg", "中断前配置");
            StopRestoreWorkerAtCheckpoint(fixture, "intent");
            string pointer = Path.Combine(fixture.DataDirectory, "restore-pending.json");
            byte[] damaged = Encoding.UTF8.GetBytes("{invalid restore pointer");
            File.WriteAllBytes(pointer, damaged);
            RestoreService restarted = CreateRestartedService(fixture);
            Check(restarted.GetPending().HasPending, "损坏的待处理指针仍被视为阻断");
            RestoreResult rollback = restarted.RollbackPending(fixture.Profiles);
            Check(!rollback.RolledBack && rollback.Pending, "指针损坏时不猜测事务或报告已还原");
            ScopeScanResult scan = fixture.Scanner.Scan(fixture.Profile, fixture.Profiles, CancellationToken.None);
            BackupResult backup = fixture.Snapshots.Create(fixture.Library, scan, fixture.Profiles, "", "test", CancellationToken.None);
            Check(!backup.Success && damaged.SequenceEqual(File.ReadAllBytes(pointer)), "指针损坏时阻止备份并保全原始证据");
        }

        /// <summary>待处理指针被改成其他备份库时拒绝向错误位置操作。</summary>
        private void VerifyTamperedPendingPath()
        {
            Fixture fixture = CreateFixture("tampered-pointer");
            Write(fixture.Root, @"Config\settings.cfg", "指针篡改前配置");
            StopRestoreWorkerAtCheckpoint(fixture, "intent");
            string otherLibrary = Path.Combine(_directory, "tampered-pointer", "other-library");
            Directory.CreateDirectory(otherLibrary);
            Write(otherLibrary, "sentinel.cfg", "其他库文件");
            string pointerPath = Path.Combine(fixture.DataDirectory, "restore-pending.json");
            JsonObject pointer = JsonNode.Parse(File.ReadAllText(pointerPath, Encoding.UTF8))!.AsObject();
            pointer["LibraryDirectory"] = otherLibrary;
            File.WriteAllText(pointerPath, pointer.ToJsonString(), new UTF8Encoding(false));
            byte[] tampered = File.ReadAllBytes(pointerPath);
            RestoreService restarted = CreateRestartedService(fixture);
            RestoreResult result = restarted.RollbackPending(fixture.Profiles);
            Check(!result.RolledBack && result.Pending, "指针指向错误库时保持待处理");
            Check(Read(fixture.Root, @"Config\settings.cfg") == "指针篡改前配置" && Read(otherLibrary, "sentinel.cfg") == "其他库文件", "指针路径篡改不修改原目标或其他库文件");
            Check(tampered.SequenceEqual(File.ReadAllBytes(pointerPath)), "指针路径篡改时保留原始证据");
        }

        /// <summary>事务目标路径被篡改时不向篡改目标或原软件目录写入。</summary>
        private void VerifyTamperedTransactionPath()
        {
            Fixture fixture = CreateFixture("tampered-transaction");
            Write(fixture.Root, @"Config\settings.cfg", "事务原目标配置");
            StopRestoreWorkerAtCheckpoint(fixture, "intent");
            string operation = Directory.EnumerateDirectories(Path.Combine(fixture.Library, "restore-operations")).Single();
            string journalPath = Path.Combine(operation, "transaction.json");
            JsonObject journal = JsonNode.Parse(File.ReadAllText(journalPath, Encoding.UTF8))!.AsObject();
            string otherRoot = Path.Combine(_directory, "tampered-transaction", "other");
            Directory.CreateDirectory(otherRoot);
            Write(otherRoot, @"Config\settings.cfg", "不属于该事务的目标");
            journal["RootDirectory"] = otherRoot;
            File.WriteAllText(journalPath, journal.ToJsonString(), new UTF8Encoding(false));
            byte[] tampered = File.ReadAllBytes(journalPath);
            RestoreService restarted = CreateRestartedService(fixture);
            PendingRestoreResult description = restarted.GetPending(fixture.Library, fixture.Profiles);
            Check(description.HasPending && !description.CanRollback, "事务身份被篡改时禁用确认还原");
            RestoreResult result = restarted.RollbackPending(fixture.Profiles);
            Check(!result.RolledBack && result.Pending, "事务目标被篡改时保持待处理并阻止自动还原");
            Check(Read(fixture.Root, @"Config\settings.cfg") == "事务原目标配置" && Read(otherRoot, @"Config\settings.cfg") == "不属于该事务的目标", "事务路径篡改不修改两个目录的数据");
            Check(tampered.SequenceEqual(File.ReadAllBytes(journalPath)), "事务路径篡改时保留原始证据");
        }

        /// <summary>指针丢失时仍能通过备份库内的事务记录阻断并还原。</summary>
        private void VerifyMissingPendingPointer()
        {
            Fixture fixture = CreateFixture("missing-pending-pointer");
            Write(fixture.Root, @"Config\settings.cfg", "中断前配置");
            StopRestoreWorkerAtCheckpoint(fixture, "written");
            File.Delete(Path.Combine(fixture.DataDirectory, "restore-pending.json"));
            RestoreService restarted = CreateRestartedService(fixture);
            Check(restarted.GetPending(fixture.Library).HasPending, "待处理指针缺失时可从原备份库发现未完成事务");
            ScopeScanResult scan = fixture.Scanner.Scan(fixture.Profile, fixture.Profiles, CancellationToken.None);
            BackupResult backup = fixture.Snapshots.Create(fixture.Library, scan, fixture.Profiles, "", "test", CancellationToken.None);
            Check(!backup.Success, "指针缺失但库中存在未完成事务时仍阻止备份");
            RestoreResult rollback = restarted.RollbackPending(fixture.Profiles, libraryDirectory: fixture.Library);
            Check(rollback.RolledBack && !rollback.Pending, "指针缺失时依据库内事务还原：" + rollback.Message);
            Check(Read(fixture.Root, @"Config\settings.cfg") == "中断前配置", "指针缺失时仍找回恢复前内容");
        }

        /// <summary>多档案场景准确显示事务所属目标；档案不匹配时禁止自动还原。</summary>
        private void VerifyPendingProfileIdentity()
        {
            Fixture fixture = CreateFixture("pending-profile-identity");
            Write(fixture.Root, @"Config\settings.cfg", "中断前配置");
            StopRestoreWorkerAtCheckpoint(fixture, "intent");
            string otherRoot = Path.Combine(_directory, "pending-profile-identity", "other-software");
            Directory.CreateDirectory(otherRoot);
            SoftwareProfile other = new SoftwareProfile { Name = "其他软件", RootDirectory = otherRoot };
            RestoreService restarted = CreateRestartedService(fixture);
            PendingRestoreResult correct = restarted.GetPending(fixture.Library, new[] { other, fixture.Profile });
            Check(correct.HasPending && correct.CanRollback && correct.ProfileName == fixture.Profile.Name && string.Equals(correct.TargetDirectory, fixture.Root, StringComparison.OrdinalIgnoreCase) && string.Equals(correct.LibraryDirectory, fixture.Library, StringComparison.OrdinalIgnoreCase), "当前档案为其他软件时仍展示事务原软件、目录与备份库");
            PendingRestoreResult wrong = restarted.GetPending(fixture.Library, new[] { other });
            Check(wrong.HasPending && !wrong.CanRollback, "档案集合缺少原档案时不允许确认还原");
            RestoreResult denied = restarted.RollbackPending(new[] { other }, libraryDirectory: fixture.Library);
            Check(denied.Pending && !denied.RolledBack && Read(fixture.Root, @"Config\settings.cfg") == "中断前配置", "错档案不会修改原目标");
        }

        /// <summary>最后一项目标写入后档案或历史清单变化，不得宣称恢复成功。</summary>
        /// <param name="changeProfile">true 修改档案；false 修改历史清单中的版本文本。</param>
        private void VerifyLateSnapshotOrProfileChange(bool changeProfile)
        {
            Fixture fixture = CreateFixture(changeProfile ? "late-profile-change" : "late-manifest-change");
            Write(fixture.Root, @"Config\recipe.cfg", "恢复前配方");
            Write(fixture.Root, @"Config\settings.cfg", "恢复前配置");
            RestorePlan plan = Prepare(fixture);
            string manifestPath = Path.Combine(fixture.SnapshotDirectory, "manifest.json");
            byte[] manifest = File.ReadAllBytes(manifestPath);
            string originalName = fixture.Profile.Name;
            LateChangeProgress progress = new LateChangeProgress(fixture, changeProfile);
            RestoreResult result = fixture.Restores.Execute(fixture.Library, fixture.Profile, fixture.Profiles, plan, CancellationToken.None, progress);
            Check(progress.Triggered && !result.Success, "恢复末尾历史或档案变化不能报告成功：" + result.Message);
            Check(Read(fixture.Root, @"Config\recipe.cfg") == "恢复前配方" && Read(fixture.Root, @"Config\settings.cfg") == "恢复前配置", "末尾身份变化后已尝试还原原目标");
            File.WriteAllBytes(manifestPath, manifest);
            fixture.Profile.Name = originalName;
            if (result.Pending)
            {
                RestoreResult retried = fixture.Restores.RollbackPending(fixture.Profiles);
                Check(retried.RolledBack && !retried.Pending, "恢复原身份后可完成未决还原：" + retried.Message);
            }
        }

        /// <summary>启动本套测试子进程，到指定事务节点后仅终止该子进程。</summary>
        /// <param name="fixture">专用临时目录及快照。</param>
        /// <param name="checkpoint">本套测试约定的事务进度节点。</param>
        private static void StopRestoreWorkerAtCheckpoint(Fixture fixture, string checkpoint)
        {
            ProcessStartInfo start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "BackupSoftwareManagment.Tests.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            start.ArgumentList.Add("--restore-crash-worker");
            start.ArgumentList.Add(fixture.Root);
            start.ArgumentList.Add(fixture.Library);
            start.ArgumentList.Add(fixture.DataDirectory);
            start.ArgumentList.Add(fixture.Profile.Id.ToString("N"));
            start.ArgumentList.Add(fixture.SnapshotId.ToString("N"));
            start.ArgumentList.Add(checkpoint);
            using Process child = Process.Start(start)!;
            try
            {
                Task<string?> ready = child.StandardOutput.ReadLineAsync();
                if (!ready.Wait(15000) || ready.Result != "RESTORE-CHECKPOINT")
                {
                    throw new InvalidOperationException("恢复中断夹具未到达指定节点：" + checkpoint);
                }

                child.Kill(true);
                if (!child.WaitForExit(10000))
                {
                    throw new InvalidOperationException("测试子进程无法结束：" + checkpoint);
                }
            }
            finally
            {
                if (!child.HasExited)
                {
                    child.Kill(true);
                    child.WaitForExit(10000);
                }
            }

        }

        /// <summary>以相同的隔离工具数据目录重建服务，模拟工具重启。</summary>
        /// <param name="fixture">已存在的专用测试目录。</param>
        /// <returns>不依赖之前实例内存状态的恢复服务。</returns>
        private static RestoreService CreateRestartedService(Fixture fixture)
        {
            RestoreGate gate = new RestoreGate(fixture.DataDirectory);
            ProfileValidator validator = new ProfileValidator(fixture.DataDirectory);
            ScopeScanner scanner = new ScopeScanner(validator);
            BackupLibraryValidator libraryValidator = new BackupLibraryValidator(validator, fixture.DataDirectory);
            SnapshotService snapshots = new SnapshotService(scanner, libraryValidator, gate);
            RestorePlanner planner = new RestorePlanner(scanner, snapshots, libraryValidator);
            return new RestoreService(planner, snapshots, libraryValidator, gate);
        }

        /// <summary>只由本套回归启动，在指定恢复进度节点停住等待父进程终止。</summary>
        /// <param name="args">测试根目录、库、工具数据、档案与快照 ID 及指定节点。</param>
        /// <returns>若父进程没有终止，返回服务结果；参数无效返回 2。</returns>
        internal static int RunCrashWorker(string[] args)
        {
            string root = Path.GetFullPath(args[1]);
            string library = Path.GetFullPath(args[2]);
            string data = Path.GetFullPath(args[3]);
            string testBase = Path.GetFullPath(@"F:\Codex-临时工作").TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!root.StartsWith(testBase, StringComparison.OrdinalIgnoreCase) || !library.StartsWith(testBase, StringComparison.OrdinalIgnoreCase) || !data.StartsWith(testBase, StringComparison.OrdinalIgnoreCase) || !Guid.TryParseExact(args[4], "N", out Guid profileId) || !Guid.TryParseExact(args[5], "N", out Guid snapshotId) || (args[6] != "staging" && args[6] != "preparing" && args[6] != "intent" && args[6] != "temporary" && args[6] != "written" && args[6] != "completed" && args[6] != "removed-directory"))
            {
                return 2;
            }

            SoftwareProfile profile = new SoftwareProfile { Id = profileId, Name = Path.GetFileName(Path.GetDirectoryName(root))!, RootDirectory = root };
            profile.Scope.IncludedDirectories.Add("Config");
            profile.Scope.ExcludedPaths.Add(@"Config\Records");
            profile.Scope.ExcludedPatterns.Add("*.csv");
            SoftwareProfile[] profiles = new[] { profile };
            ProfileValidator validator = new ProfileValidator(data);
            ScopeScanner scanner = new ScopeScanner(validator);
            BackupLibraryValidator libraryValidator = new BackupLibraryValidator(validator, data);
            RestoreGate gate = new RestoreGate(data);
            SnapshotService snapshots = new SnapshotService(scanner, libraryValidator, gate);
            RestorePlanner planner = new RestorePlanner(scanner, snapshots, libraryValidator);
            RestoreService restores = new RestoreService(planner, snapshots, libraryValidator, gate);
            RestorePlan plan = planner.Prepare(library, profile, profiles, snapshotId, CancellationToken.None);
            if (!plan.Success)
            {
                Console.Error.WriteLine(plan.Message);
                return 1;
            }

            RestoreResult result = restores.Execute(library, profile, profiles, plan, CancellationToken.None, new CrashProgress(args[6]));
            Console.Error.WriteLine(result.Message);
            return 1;
        }

        /// <summary>创建隔离的软件目录和真实备份，并在需要时使用单文件冻结范围。</summary>
        /// <param name="name">当前验证场景的独立目录名。</param>
        /// <param name="singleFile">只备份一个显式文件时为 true。</param>
        /// <returns>包含真实服务、档案和历史快照的独立夹具。</returns>
        private Fixture CreateFixture(string name, bool singleFile = false)
        {
            string root = Path.Combine(_directory, name, "software");
            string library = Path.Combine(_directory, name, "library");
            string data = Path.Combine(_directory, name, "tool-data");
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(library);
            Directory.CreateDirectory(data);
            Write(root, @"Config\settings.cfg", "原始设备配置");
            Write(root, @"Config\recipe.cfg", "原始产品配方");
            Write(root, @"Config\Records\production.csv", "原有生产记录");
            Write(root, "standalone.cfg", "原始单文件");

            SoftwareProfile profile = new SoftwareProfile { Name = name, RootDirectory = root };
            if (singleFile)
            {
                profile.Scope.IncludedFiles.Add("standalone.cfg");
            }
            else
            {
                profile.Scope.IncludedDirectories.Add("Config");
                profile.Scope.ExcludedPaths.Add(@"Config\Records");
                profile.Scope.ExcludedPatterns.Add("*.csv");
            }

            SoftwareProfile[] profiles = new[] { profile };
            ProfileValidator profileValidator = new ProfileValidator(data);
            ScopeScanner scanner = new ScopeScanner(profileValidator);
            BackupLibraryValidator libraryValidator = new BackupLibraryValidator(profileValidator, data);
            RestoreGate gate = new RestoreGate(data);
            SnapshotService snapshots = new SnapshotService(scanner, libraryValidator, gate);
            RestorePlanner planner = new RestorePlanner(scanner, snapshots, libraryValidator);
            RestoreService restores = new RestoreService(planner, snapshots, libraryValidator, gate);
            ScopeScanResult scan = scanner.Scan(profile, profiles, CancellationToken.None);
            BackupResult backup = snapshots.Create(library, scan, profiles, "回归夹具", "test", CancellationToken.None);
            Check(backup.Success && backup.SnapshotDirectory != null, name + "：创建完整历史快照：" + backup.Message);
            SnapshotHistoryResult history = snapshots.LoadHistory(library, profile.Id);
            Check(history.Success && history.Entries.Count == 1 && history.Entries[0].Manifest != null, name + "：真实历史可读取");
            return new Fixture { Root = root, Library = library, DataDirectory = data, Profile = profile, Profiles = profiles, Scanner = scanner, Snapshots = snapshots, Planner = planner, Restores = restores, SnapshotDirectory = backup.SnapshotDirectory!, SnapshotId = history.Entries[0].SnapshotId };
        }

        /// <summary>使用当前档案和指定历史生成恢复预览。</summary>
        /// <param name="fixture">本场景的真实服务与历史。</param>
        /// <returns>可执行计划或带原因的失败计划。</returns>
        private static RestorePlan Prepare(Fixture fixture)
        {
            return fixture.Planner.Prepare(fixture.Library, fixture.Profile, fixture.Profiles, fixture.SnapshotId, CancellationToken.None);
        }

        /// <summary>检查计划中某个相对路径是否具有预期动作。</summary>
        /// <param name="plan">恢复预览。</param>
        /// <param name="path">预期的相对路径。</param>
        /// <param name="action">预期的恢复动作。</param>
        /// <returns>存在匹配项时为 true。</returns>
        private static bool HasAction(RestorePlan plan, string path, RestoreAction action)
        {
            return plan.Entries.Any(entry => string.Equals(entry.RelativePath, path, StringComparison.OrdinalIgnoreCase) && entry.Action == action);
        }

        /// <summary>在夹具根目录内创建父目录并写入 UTF-8 文件。</summary>
        /// <param name="root">当前测试软件根目录。</param>
        /// <param name="relative">夹具内相对文件路径。</param>
        /// <param name="content">要写入的文本。</param>
        private static void Write(string root, string relative, string content)
        {
            string path = Path.Combine(root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content, new UTF8Encoding(false));
        }

        /// <summary>从夹具根目录读取 UTF-8 文本。</summary>
        /// <param name="root">当前测试软件根目录。</param>
        /// <param name="relative">夹具内相对文件路径。</param>
        /// <returns>原样读取的文本。</returns>
        private static string Read(string root, string relative)
        {
            return File.ReadAllText(Path.Combine(root, relative), Encoding.UTF8);
        }

        /// <summary>检查一个独立业务断言并累加通过数量，失败时保留全部测试文件。</summary>
        /// <param name="condition">实际验证结果。</param>
        /// <param name="description">便于定位的中文说明。</param>
        private void Check(bool condition, string description)
        {
            if (!condition)
            {
                throw new InvalidOperationException("恢复回归失败：" + description);
            }

            _passed++;
            Console.WriteLine("PASS: " + description);
        }

        /// <summary>保存每个测试的隔离目录、服务和真实快照身份。</summary>
        private sealed class Fixture
        {
            internal string Root { get; init; } = string.Empty;
            internal string Library { get; init; } = string.Empty;
            internal string DataDirectory { get; init; } = string.Empty;
            internal SoftwareProfile Profile { get; init; } = null!;
            internal IReadOnlyList<SoftwareProfile> Profiles { get; init; } = Array.Empty<SoftwareProfile>();
            internal ScopeScanner Scanner { get; init; } = null!;
            internal SnapshotService Snapshots { get; init; } = null!;
            internal RestorePlanner Planner { get; init; } = null!;
            internal RestoreService Restores { get; init; } = null!;
            internal string SnapshotDirectory { get; init; } = string.Empty;
            internal Guid SnapshotId { get; init; }
        }

        /// <summary>测试子进程到达指定真实事务进度后同步停住，供父进程模拟断电中断。</summary>
        private sealed class CrashProgress : IProgress<BackupProgress>
        {
            private readonly string _prefix;

            /// <summary>指定要暂停的已落盘事务节点。</summary>
            /// <param name="checkpoint">本套测试约定的事务进度节点。</param>
            internal CrashProgress(string checkpoint)
            {
                if (checkpoint == "staging")
                {
                    _prefix = "已暂存恢复事务";
                }
                else if (checkpoint == "preparing")
                {
                    _prefix = "已创建恢复事务";
                }
                else if (checkpoint == "intent")
                {
                    _prefix = "准备恢复：";
                }
                else if (checkpoint == "written")
                {
                    _prefix = "已写入目标：";
                }
                else if (checkpoint == "temporary")
                {
                    _prefix = "已创建临时文件：";
                }
                else if (checkpoint == "removed-directory")
                {
                    _prefix = @"已写入目标：Config\Temporary\Nested";
                }
                else
                {
                    _prefix = "已恢复：";
                }
            }

            /// <summary>匹配目标节点时向父进程报告并等待终止。</summary>
            /// <param name="value">恢复服务报告的进度。</param>
            public void Report(BackupProgress value)
            {
                if (!value.Message.StartsWith(_prefix, StringComparison.Ordinal))
                {
                    return;
                }

                Console.WriteLine("RESTORE-CHECKPOINT");
                Console.Out.Flush();
                Console.ReadLine();
            }
        }

        /// <summary>损坏本测试已保存的一个恢复前镜像，验证尚未完成保全时不会写目标。</summary>
        private sealed class DamageBeforeProgress : IProgress<BackupProgress>
        {
            private readonly string _library;

            /// <summary>绑定独立测试库。</summary>
            /// <param name="library">当前场景的临时备份库。</param>
            internal DamageBeforeProgress(string library)
            {
                _library = library;
            }

            internal bool Triggered { get; private set; }

            /// <summary>在首个镜像保存完成后破坏该文件，不修改目标软件目录。</summary>
            /// <param name="value">恢复服务的同步进度。</param>
            public void Report(BackupProgress value)
            {
                if (Triggered || !value.Message.StartsWith("已保存恢复前文件：", StringComparison.Ordinal))
                {
                    return;
                }

                string operations = Path.Combine(_library, "restore-operations");
                string operation = Directory.EnumerateDirectories(operations).Single();
                string firstImage = Directory.EnumerateFiles(Path.Combine(operation, "before")).First();
                File.WriteAllText(firstImage, "损坏的恢复前镜像", new UTF8Encoding(false));
                Triggered = true;
            }
        }

        /// <summary>在目标替换意图落盘后制造与计划临时路径同名的外部文件。</summary>
        private sealed class TemporaryCollisionProgress : IProgress<BackupProgress>
        {
            private readonly string _root;
            private readonly string _library;
            private readonly int _triggerAfter;
            private int _count;

            /// <summary>绑定测试目标和事务目录。</summary>
            /// <param name="root">测试软件根目录。</param>
            /// <param name="library">测试备份库。</param>
            /// <param name="triggerAfter">第几个恢复文件意图产生后制造冲突。</param>
            internal TemporaryCollisionProgress(string root, string library, int triggerAfter = 1)
            {
                _root = root;
                _library = library;
                _triggerAfter = triggerAfter;
            }

            internal bool Triggered { get; private set; }
            internal string Path { get; private set; } = string.Empty;

            /// <summary>从已落盘意图读取临时文件名并创建同名外部文件。</summary>
            /// <param name="value">恢复服务的同步进度。</param>
            public void Report(BackupProgress value)
            {
                const string prefix = "准备恢复：";
                if (Triggered || !value.Message.StartsWith(prefix, StringComparison.Ordinal))
                {
                    return;
                }

                _count++;
                if (_count < _triggerAfter)
                {
                    return;
                }
                string relative = value.Message.Substring(prefix.Length);
                string operation = Directory.EnumerateDirectories(System.IO.Path.Combine(_library, "restore-operations")).Single();
                JsonObject journal = JsonNode.Parse(File.ReadAllText(System.IO.Path.Combine(operation, "transaction.json"), Encoding.UTF8))!.AsObject();
                JsonObject entry = journal["Entries"]!.AsArray().Select(item => item!.AsObject()).First(item => string.Equals((string?)item["RelativePath"], relative, StringComparison.OrdinalIgnoreCase));
                string name = (string)entry["TemporaryName"]!;
                string parent = System.IO.Path.GetDirectoryName(relative) ?? string.Empty;
                Path = System.IO.Path.Combine(_root, parent, name);
                File.WriteAllText(Path, "其他程序创建的文件", new UTF8Encoding(false));
                Triggered = true;
            }
        }

        /// <summary>所有目标写入后改变档案或历史版本，验证最后的身份复核。</summary>
        private sealed class LateChangeProgress : IProgress<BackupProgress>
        {
            private readonly Fixture _fixture;
            private readonly bool _changeProfile;
            private int _completed;

            /// <summary>绑定隔离夹具及要改变的身份来源。</summary>
            /// <param name="fixture">当前独立恢复夹具。</param>
            /// <param name="changeProfile">true 修改档案名称；false 修改快照版本。</param>
            internal LateChangeProgress(Fixture fixture, bool changeProfile)
            {
                _fixture = fixture;
                _changeProfile = changeProfile;
            }

            internal bool Triggered { get; private set; }

            /// <summary>第二个文件恢复完成后执行一次身份修改。</summary>
            /// <param name="value">同步恢复进度。</param>
            public void Report(BackupProgress value)
            {
                if (Triggered || !value.Message.StartsWith("已恢复：", StringComparison.Ordinal))
                {
                    return;
                }
                _completed++;
                if (_completed < 2)
                {
                    return;
                }

                if (_changeProfile)
                {
                    _fixture.Profile.Name = "外部更改的名称";
                }
                else
                {
                    string manifestPath = Path.Combine(_fixture.SnapshotDirectory, "manifest.json");
                    JsonObject manifest = JsonNode.Parse(File.ReadAllText(manifestPath, Encoding.UTF8))!.AsObject();
                    manifest["ToolVersion"] = "external-change";
                    File.WriteAllText(manifestPath, manifest.ToJsonString(), new UTF8Encoding(false));
                }
                Triggered = true;
            }
        }

        /// <summary>在首项真实恢复完成后同步取消，并可锁住该文件验证还原失败。</summary>
        private sealed class RestoreProgress : IProgress<BackupProgress>, IDisposable
        {
            private readonly string _root;
            private readonly CancellationTokenSource _cancellation;
            private readonly bool _lockFile;
            private readonly int _afterCompletions;
            private int _completed;
            private FileStream? _heldFile;

            /// <summary>绑定当前夹具和取消请求，不启动额外线程。</summary>
            /// <param name="root">测试软件根目录。</param>
            /// <param name="cancellation">要在真实文件恢复后取消的令牌源。</param>
            /// <param name="lockFile">是否独占刚恢复的文件，模拟还原失败。</param>
            /// <param name="afterCompletions">收到多少项文件恢复完成进度后触发。</param>
            internal RestoreProgress(string root, CancellationTokenSource cancellation, bool lockFile, int afterCompletions = 1)
            {
                _root = root;
                _cancellation = cancellation;
                _lockFile = lockFile;
                _afterCompletions = afterCompletions;
            }

            internal bool Triggered { get; private set; }

            /// <summary>在首个恢复完成进度点注入真实取消及可选文件独占。</summary>
            /// <param name="value">服务同步报告的进度信息。</param>
            public void Report(BackupProgress value)
            {
                const string prefix = "已恢复：";
                if (Triggered || !value.Message.StartsWith(prefix, StringComparison.Ordinal))
                {
                    return;
                }

                _completed++;
                if (_completed < _afterCompletions)
                {
                    return;
                }

                string path = Path.Combine(_root, value.Message.Substring(prefix.Length));
                if (_lockFile && File.Exists(path))
                {
                    _heldFile = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                }
                Triggered = true;
                _cancellation.Cancel();
            }

            /// <summary>解除本测试持有的独占文件句柄。</summary>
            internal void ReleaseLock()
            {
                _heldFile?.Dispose();
                _heldFile = null;
            }

            /// <summary>释放测试创建的文件句柄。</summary>
            public void Dispose()
            {
                ReleaseLock();
            }
        }
    }
}
