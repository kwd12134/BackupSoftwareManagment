using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using BackupSoftwareManagment.Core.Models;
using BackupSoftwareManagment.Core.Services;
using BackupSoftwareManagment.Core.Storage;

namespace BackupSoftwareManagment.Tests
{
    /// <summary>
    /// 使用本次专用目录验证档案持久化、外部修改保护和手动范围边界，不执行备份恢复业务。
    /// </summary>
    internal sealed class CoreRegressionTests
    {
        private readonly string _directory;
        private int _passed;
        private int _invalidCaseNumber;
        private string _validJson = string.Empty;

        /// <summary>
        /// 绑定已由入口新建的本次测试目录，不扫描或清理其他路径。
        /// </summary>
        /// <param name="directory">本次 GUID 测试目录的完整路径。</param>
        internal CoreRegressionTests(string directory)
        {
            _directory = directory;
        }

        /// <summary>
        /// 依次运行真实读写及校验场景，任一断言失败即抛出异常并保留所有证据。
        /// </summary>
        /// <returns>通过的具名检查数量。</returns>
        internal int Run()
        {
            VerifyRoundTripAndPreviousVersion();
            VerifyRevisionConflicts();
            VerifyInvalidCatalogs();
            VerifyMissingPrimaryArtifacts();
            VerifyLockedPrimary();
            VerifyPathValidation();
            VerifyReparsePoints();
            VerifyShortPathAliases();
            return _passed;
        }

        /// <summary>
        /// 验证首次读取、多档案中文往返、规则保存、编辑 ID、上一版本和删除档案对源目录的影响。
        /// </summary>
        private void VerifyRoundTripAndPreviousVersion()
        {
            string caseDirectory = Path.Combine(_directory, "round-trip");
            ProfileCatalogStore store = CreateStore(caseDirectory);
            ProfileLoadResult initial = store.Load();
            Check(initial.Success && initial.Profiles.Count == 0 && initial.Revision == string.Empty && !Directory.Exists(caseDirectory), "首次加载为空且不创建目录");

            List<SoftwareProfile> profiles = CreateProfiles();
            Guid firstId = profiles[0].Id;
            string sourceDirectory = profiles[0].RootDirectory;
            Directory.CreateDirectory(sourceDirectory);
            string sourceFile = Path.Combine(sourceDirectory, "生产记录.db");
            File.WriteAllText(sourceFile, "不可被档案编辑或删除改变的源数据", Encoding.UTF8);
            byte[] sourceBytes = File.ReadAllBytes(sourceFile);

            ProfileSaveResult firstSave = store.Save(profiles, initial.Revision);
            Check(firstSave.Success, "首次完整保存成功");
            string primaryPath = GetPrimaryPath(caseDirectory);
            byte[] firstBytes = File.ReadAllBytes(primaryPath);
            _validJson = Encoding.UTF8.GetString(firstBytes);
            Check(_validJson.Contains("设备甲", StringComparison.Ordinal) && _validJson.Contains("校准", StringComparison.Ordinal), "JSON 中中文可直接阅读");

            ProfileLoadResult reopened = CreateStore(caseDirectory).Load();
            BackupScope restoredScope = reopened.Profiles[0].Scope;
            Check(reopened.Success && reopened.Profiles.Count == 2 && reopened.Revision == GetRevision(firstBytes), "新存储实例重新打开多个档案并返回文件字节版本");
            Check(restoredScope.IncludedFiles.SequenceEqual(profiles[0].Scope.IncludedFiles) && restoredScope.IncludedDirectories.SequenceEqual(profiles[0].Scope.IncludedDirectories) && restoredScope.ExcludedPaths.SequenceEqual(profiles[0].Scope.ExcludedPaths) && restoredScope.ExcludedPatterns.SequenceEqual(profiles[0].Scope.ExcludedPatterns), "四种手动范围规则完整往返");

            reopened.Profiles[0].Name = "设备甲修改后";
            ProfileSaveResult edited = store.Save(reopened.Profiles, reopened.Revision);
            Check(edited.Success && store.Load().Profiles[0].Id == firstId, "编辑档案名称后固定 ID 不变");
            string previousPath = GetPreviousPath(caseDirectory);
            Check(File.ReadAllBytes(previousPath).SequenceEqual(firstBytes), "第二次保存保留第一版完整原始字节");

            byte[] editedBytes = File.ReadAllBytes(primaryPath);
            reopened.Profiles.RemoveAt(0);
            ProfileSaveResult deleted = store.Save(reopened.Profiles, edited.Revision);
            Check(deleted.Success && store.Load().Profiles.Count == 1 && File.ReadAllBytes(sourceFile).SequenceEqual(sourceBytes), "删除档案仅更新工具 JSON，保留受管目录及生产文件");
            Check(File.ReadAllBytes(previousPath).SequenceEqual(editedBytes), "上一版本始终为最近一次成功保存前的主文件");
            Check(!Directory.EnumerateFiles(Path.GetDirectoryName(primaryPath)!, "catalog.*.tmp").Any(), "保存成功后不遗留本轮临时文件");
        }

        /// <summary>
        /// 验证旧版本、载入后外部改写和删除不会被保存覆盖，上一版本也保持不变。
        /// </summary>
        private void VerifyRevisionConflicts()
        {
            string caseDirectory = Path.Combine(_directory, "revision");
            ProfileCatalogStore store = CreateStore(caseDirectory);
            List<SoftwareProfile> profiles = CreateProfiles();
            ProfileSaveResult first = store.Save(profiles, string.Empty);
            profiles[0].Name = "新的名称";
            ProfileSaveResult second = store.Save(profiles, first.Revision);
            string primaryPath = GetPrimaryPath(caseDirectory);
            string previousPath = GetPreviousPath(caseDirectory);
            byte[] primaryBytes = File.ReadAllBytes(primaryPath);
            byte[] previousBytes = File.ReadAllBytes(previousPath);

            ProfileSaveResult stale = store.Save(profiles, first.Revision);
            Check(!stale.Success && File.ReadAllBytes(primaryPath).SequenceEqual(primaryBytes) && File.ReadAllBytes(previousPath).SequenceEqual(previousBytes), "过期版本保存被拒绝，主文件和上一版本不变");

            File.AppendAllText(primaryPath, Environment.NewLine, Encoding.UTF8);
            byte[] externalBytes = File.ReadAllBytes(primaryPath);
            ProfileSaveResult external = store.Save(profiles, second.Revision);
            Check(!external.Success && File.ReadAllBytes(primaryPath).SequenceEqual(externalBytes) && File.ReadAllBytes(previousPath).SequenceEqual(previousBytes), "外部只改空白也触发字节版本冲突并保留原文件");

            ProfileLoadResult latest = store.Load();
            File.Delete(primaryPath);
            ProfileSaveResult missing = store.Save(profiles, latest.Revision);
            Check(!missing.Success && !File.Exists(primaryPath) && File.ReadAllBytes(previousPath).SequenceEqual(previousBytes), "载入后主文件被删除时拒绝重新覆盖建立");
        }

        /// <summary>
        /// 使用真实损坏文件验证格式、必需字段、集合、版本及路径异常均明确失败且不被自动改写。
        /// </summary>
        private void VerifyInvalidCatalogs()
        {
            VerifyRejectedJson("{", "坏 JSON");
            VerifyRejectedJson("null", "根对象为 null");

            JsonObject missingVersion = ParseValidCatalog();
            missingVersion.Remove("FormatVersion");
            VerifyRejectedJson(missingVersion.ToJsonString(), "缺少格式版本");

            JsonObject missingProfiles = ParseValidCatalog();
            missingProfiles.Remove("Profiles");
            VerifyRejectedJson(missingProfiles.ToJsonString(), "缺少档案集合");

            JsonObject nullProfiles = ParseValidCatalog();
            nullProfiles["Profiles"] = null;
            VerifyRejectedJson(nullProfiles.ToJsonString(), "档案集合为 null");

            JsonObject nullProfile = ParseValidCatalog();
            nullProfile["Profiles"]!.AsArray()[0] = null;
            VerifyRejectedJson(nullProfile.ToJsonString(), "档案元素为 null");

            JsonObject missingId = ParseValidCatalog();
            missingId["Profiles"]!.AsArray()[0]!.AsObject().Remove("Id");
            VerifyRejectedJson(missingId.ToJsonString(), "缺少 ID 不得自动生成新档案");

            JsonObject nullName = ParseValidCatalog();
            nullName["Profiles"]!.AsArray()[0]!["Name"] = null;
            VerifyRejectedJson(nullName.ToJsonString(), "必要名称为 null");

            JsonObject nullScope = ParseValidCatalog();
            nullScope["Profiles"]!.AsArray()[0]!["Scope"] = null;
            VerifyRejectedJson(nullScope.ToJsonString(), "范围为 null");

            JsonObject missingRule = ParseValidCatalog();
            missingRule["Profiles"]!.AsArray()[0]!["Scope"]!.AsObject().Remove("ExcludedPatterns");
            VerifyRejectedJson(missingRule.ToJsonString(), "缺少排除规则字段");

            JsonObject nullRules = ParseValidCatalog();
            nullRules["Profiles"]!.AsArray()[0]!["Scope"]!["IncludedFiles"] = null;
            VerifyRejectedJson(nullRules.ToJsonString(), "规则集合为 null");

            JsonObject nullRule = ParseValidCatalog();
            nullRule["Profiles"]!.AsArray()[0]!["Scope"]!["IncludedFiles"]!.AsArray()[0] = null;
            VerifyRejectedJson(nullRule.ToJsonString(), "规则元素为 null");

            JsonObject duplicateId = ParseValidCatalog();
            JsonArray duplicateProfiles = duplicateId["Profiles"]!.AsArray();
            duplicateProfiles[1]!["Id"] = duplicateProfiles[0]!["Id"]!.GetValue<string>();
            VerifyRejectedJson(duplicateId.ToJsonString(), "重复 ID");

            JsonObject futureVersion = ParseValidCatalog();
            futureVersion["FormatVersion"] = 2;
            VerifyRejectedJson(futureVersion.ToJsonString(), "未来格式版本");

            JsonObject unknownField = ParseValidCatalog();
            unknownField["FutureSetting"] = true;
            VerifyRejectedJson(unknownField.ToJsonString(), "未知字段不得降级丢弃");

            JsonObject illegalRelativePath = ParseValidCatalog();
            illegalRelativePath["Profiles"]!.AsArray()[0]!["Scope"]!["IncludedFiles"]!.AsArray()[0] = "..\\outside.cfg";
            VerifyRejectedJson(illegalRelativePath.ToJsonString(), "范围路径越界");

            VerifyRejectedJson("{\"FormatVersion\":1,\"FormatVersion\":1,\"Profiles\":[]}", "重复 JSON 字段");
        }

        /// <summary>
        /// 验证主文件缺失但存在上一版本或临时文件时不得被视为首次空档案，也不得自动恢复。
        /// </summary>
        private void VerifyMissingPrimaryArtifacts()
        {
            foreach (string artifactName in new[] { "catalog.previous.json", "catalog.interrupted.tmp" })
            {
                string caseDirectory = Path.Combine(_directory, "artifact-" + artifactName);
                string primaryPath = GetPrimaryPath(caseDirectory);
                Directory.CreateDirectory(Path.GetDirectoryName(primaryPath)!);
                string artifactPath = Path.Combine(Path.GetDirectoryName(primaryPath)!, artifactName);
                File.WriteAllText(artifactPath, _validJson, Encoding.UTF8);
                byte[] artifactBytes = File.ReadAllBytes(artifactPath);
                ProfileCatalogStore store = CreateStore(caseDirectory);
                ProfileLoadResult load = store.Load();
                ProfileSaveResult save = store.Save(CreateProfiles(), string.Empty);
                Check(!load.Success && load.Profiles.Count == 0 && !save.Success && !File.Exists(primaryPath) && File.ReadAllBytes(artifactPath).SequenceEqual(artifactBytes), $"只有 {artifactName} 时阻止加载编辑和重新保存");
            }
        }

        /// <summary>
        /// 通过真实独占句柄验证主文件读取和上一版本替换失败时技术异常向上传播，原始文件保持不变。
        /// </summary>
        private void VerifyLockedPrimary()
        {
            string caseDirectory = Path.Combine(_directory, "locked-primary");
            ProfileCatalogStore store = CreateStore(caseDirectory);
            List<SoftwareProfile> profiles = CreateProfiles();
            ProfileSaveResult saved = store.Save(profiles, string.Empty);
            string primaryPath = GetPrimaryPath(caseDirectory);
            byte[] original = File.ReadAllBytes(primaryPath);
            bool loadFailed = false;
            bool saveFailed = false;

            using (FileStream locked = new FileStream(primaryPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                try
                {
                    store.Load();
                }
                catch (IOException)
                {
                    loadFailed = true;
                }

                try
                {
                    store.Save(profiles, saved.Revision);
                }
                catch (IOException)
                {
                    saveFailed = true;
                }
            }

            Check(loadFailed && saveFailed && File.ReadAllBytes(primaryPath).SequenceEqual(original), "主文件被独占时加载和保存不静默成功且字节不变");

            ProfileSaveResult second = store.Save(profiles, saved.Revision);
            string previousPath = GetPreviousPath(caseDirectory);
            byte[] currentBytes = File.ReadAllBytes(primaryPath);
            byte[] previousBytes = File.ReadAllBytes(previousPath);
            bool replaceFailed = false;
            profiles[0].Name = "本次不能提交的修改";

            using (FileStream lockedPrevious = new FileStream(previousPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                try
                {
                    store.Save(profiles, second.Revision);
                }
                catch (IOException)
                {
                    replaceFailed = true;
                }
                catch (UnauthorizedAccessException)
                {
                    replaceFailed = true;
                }
            }

            Check(replaceFailed && File.ReadAllBytes(primaryPath).SequenceEqual(currentBytes) && File.ReadAllBytes(previousPath).SequenceEqual(previousBytes), "上一版本被占用导致最终替换失败时主文件和上一版本均保全");
            Check(store.Load().Success && Directory.EnumerateFiles(Path.GetDirectoryName(primaryPath)!, "catalog.*.tmp").Any(), "替换失败保留临时文件但仍可加载有效主文件");
        }

        /// <summary>
        /// 验证离线集合可读、根目录和数据目录冲突、越界与 exe 规则及真实选择路径转相对路径。
        /// </summary>
        private void VerifyPathValidation()
        {
            string dataDirectory = Path.Combine(_directory, "validation-data");
            ProfileValidator validator = new ProfileValidator(dataDirectory);
            List<SoftwareProfile> offline = CreateProfiles();
            offline[0].RootDirectory = Path.Combine(_directory, "offline-a");
            offline[1].RootDirectory = Path.Combine(_directory, "offline-b");
            Check(validator.ValidateCatalog(offline).IsValid && !Directory.Exists(offline[0].RootDirectory), "离线根目录仍可执行集合校验");

            offline[1].RootDirectory = Path.Combine(offline[0].RootDirectory, "child");
            Check(!validator.ValidateCatalog(offline).IsValid, "重叠软件根目录被拒绝");
            offline[1].RootDirectory = Path.Combine(_directory, "offline-b");
            offline[0].RootDirectory = dataDirectory;
            Check(!validator.ValidateCatalog(offline).IsValid, "软件根目录与工具数据目录重叠被拒绝");

            offline[0].RootDirectory = Path.Combine(_directory, "offline-a");
            offline[0].Scope.IncludedFiles[0] = "..\\outside.cfg";
            Check(!validator.ValidateCatalog(offline).IsValid, "父路径穿越不能成为包含规则");
            offline[0].Scope.IncludedFiles[0] = "program.EXE";
            Check(!validator.ValidateCatalog(offline).IsValid, "直接包含 exe 文件被拒绝且大小写无关");

            string selectedRoot = Path.Combine(_directory, "picker-root");
            string configDirectory = Path.Combine(selectedRoot, "Config");
            Directory.CreateDirectory(configDirectory);
            string selectedFile = Path.Combine(configDirectory, "参数.cfg");
            File.WriteAllText(selectedFile, "验证配置", Encoding.UTF8);
            ValidationResult selected = validator.TryGetRelativePath(selectedRoot, selectedFile, false, out string relativePath);
            Check(selected.IsValid && relativePath == Path.Combine("Config", "参数.cfg"), "真实文件选择转换为根目录内相对路径");
            ValidationResult rootSelected = validator.TryGetRelativePath(selectedRoot, selectedRoot, true, out string rootRelative);
            Check(rootSelected.IsValid && rootRelative == ".", "明确选择整个根目录使用点号范围");

            string executable = Path.Combine(selectedRoot, "program.exe");
            File.WriteAllText(executable, "测试占位文件，不执行", Encoding.UTF8);
            ValidationResult executableSelection = validator.TryGetRelativePath(selectedRoot, executable, false, out string executableRelative);
            Check(executableSelection.IsValid && executableRelative == "program.exe", "通用选择器允许将 exe 转为相对路径用于排除");
            SoftwareProfile executableProfile = new SoftwareProfile { Name = "错误包含程序", RootDirectory = selectedRoot };
            executableProfile.Scope.IncludedFiles.Add(executableRelative);
            Check(!validator.Validate(executableProfile, Array.Empty<SoftwareProfile>()).IsValid, "实际选择的 exe 不能通过包含范围保存校验");

            string outside = Path.Combine(_directory, "outside.cfg");
            File.WriteAllText(outside, "范围外测试数据", Encoding.UTF8);
            Check(!validator.TryGetRelativePath(selectedRoot, outside, false, out string unused).IsValid, "文件选择入口拒绝根目录之外文件");

            SoftwareProfile emptyScope = new SoftwareProfile { Name = "空范围软件", RootDirectory = selectedRoot };
            Check(validator.Validate(emptyScope, Array.Empty<SoftwareProfile>()).IsValid, "已存在根目录可以保存空范围档案");
        }

        /// <summary>
        /// 在本轮专用目录创建 junction，验证根、祖先及手工选择路径均拒绝重解析点，不递归扫描未选中内容。
        /// </summary>
        private void VerifyReparsePoints()
        {
            string caseDirectory = Path.Combine(_directory, "junctions");
            string rootDirectory = Path.Combine(caseDirectory, "managed-root");
            string outsideDirectory = Path.Combine(caseDirectory, "outside-root");
            string parentDirectory = Path.Combine(caseDirectory, "real-parent");
            Directory.CreateDirectory(rootDirectory);
            Directory.CreateDirectory(outsideDirectory);
            Directory.CreateDirectory(Path.Combine(parentDirectory, "child"));
            File.WriteAllText(Path.Combine(outsideDirectory, "outside.cfg"), "范围外测试配置", Encoding.UTF8);
            ProfileValidator validator = new ProfileValidator(Path.Combine(caseDirectory, "tool-data"));

            string rootJunction = Path.Combine(caseDirectory, "linked-root");
            CreateJunction(rootJunction, rootDirectory);
            SoftwareProfile linkedRoot = new SoftwareProfile { Name = "链接根目录", RootDirectory = rootJunction };
            Check(!validator.Validate(linkedRoot, Array.Empty<SoftwareProfile>()).IsValid, "软件根目录本身为 junction 时被拒绝");

            string parentJunction = Path.Combine(caseDirectory, "linked-parent");
            CreateJunction(parentJunction, parentDirectory);
            SoftwareProfile linkedAncestor = new SoftwareProfile { Name = "链接祖先目录", RootDirectory = Path.Combine(parentJunction, "child") };
            Check(!validator.Validate(linkedAncestor, Array.Empty<SoftwareProfile>()).IsValid, "软件根目录祖先为 junction 时被拒绝");

            string outsideJunction = Path.Combine(rootDirectory, "outside-link");
            CreateJunction(outsideJunction, outsideDirectory);
            SoftwareProfile includedDirectory = new SoftwareProfile { Name = "包含链接目录", RootDirectory = rootDirectory };
            includedDirectory.Scope.IncludedDirectories.Add("outside-link");
            Check(!validator.Validate(includedDirectory, Array.Empty<SoftwareProfile>()).IsValid, "包含目录链接指向根外时被拒绝");

            SoftwareProfile includedFile = new SoftwareProfile { Name = "包含链接下文件", RootDirectory = rootDirectory };
            includedFile.Scope.IncludedFiles.Add(Path.Combine("outside-link", "outside.cfg"));
            Check(!validator.Validate(includedFile, Array.Empty<SoftwareProfile>()).IsValid, "包含文件祖先链接指向根外时被拒绝");

            SoftwareProfile excludedDirectory = new SoftwareProfile { Name = "排除链接目录", RootDirectory = rootDirectory };
            excludedDirectory.Scope.ExcludedPaths.Add("outside-link");
            Check(!validator.Validate(excludedDirectory, Array.Empty<SoftwareProfile>()).IsValid, "排除路径本身为根外链接时被拒绝");
            excludedDirectory.Scope.ExcludedPaths[0] = Path.Combine("outside-link", "future.log");
            Check(!validator.Validate(excludedDirectory, Array.Empty<SoftwareProfile>()).IsValid, "尚不存在的排除路径祖先为根外链接时被拒绝");

            Check(!validator.TryGetRelativePath(rootDirectory, Path.Combine(outsideJunction, "outside.cfg"), isDirectory: false, relativePath: out _).IsValid, "选择器拒绝通过链接选择根外文件");
            SoftwareProfile unselectedLink = new SoftwareProfile { Name = "未选择链接内容", RootDirectory = rootDirectory };
            Check(validator.Validate(unselectedLink, Array.Empty<SoftwareProfile>()).IsValid, "空范围校验不递归扫描根目录内未选中的链接");
        }

        /// <summary>
        /// 使用系统已分配的 8.3 别名验证路径归一、档案重复和工具目录重叠；系统未提供别名时明确输出跳过。
        /// </summary>
        private void VerifyShortPathAliases()
        {
            string caseDirectory = Path.Combine(_directory, "short-path-aliases");
            string rootDirectory = Path.Combine(caseDirectory, "Managed Software Long Directory");
            string configDirectory = Path.Combine(rootDirectory, "Configuration Long Directory");
            Directory.CreateDirectory(configDirectory);
            string selectedFile = Path.Combine(configDirectory, "Long Configuration Name.cfg");
            File.WriteAllText(selectedFile, "短路径测试配置", Encoding.UTF8);
            string shortRoot = GetShortPath(rootDirectory);
            if (string.Equals(shortRoot, rootDirectory, StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("SKIP: 当前卷未为测试根目录提供不同的 8.3 路径；未验证短路径归一及别名重叠。");
                return;
            }

            ProfileValidator validator = new ProfileValidator(Path.Combine(caseDirectory, "tool-data"));
            SoftwareProfile aliasedRoot = new SoftwareProfile { Name = "短路径软件", RootDirectory = shortRoot };
            Check(validator.Validate(aliasedRoot, Array.Empty<SoftwareProfile>()).IsValid && string.Equals(aliasedRoot.RootDirectory, rootDirectory, StringComparison.OrdinalIgnoreCase), "8.3 软件根目录规范化为真实长路径");
            string shortFile = GetShortPath(selectedFile);
            ValidationResult selection = validator.TryGetRelativePath(shortRoot, shortFile, isDirectory: false, relativePath: out string relativePath);
            Check(selection.IsValid && relativePath == Path.Combine("Configuration Long Directory", "Long Configuration Name.cfg"), "8.3 根目录和文件选择返回规范化相对长路径");

            SoftwareProfile duplicateRoot = new SoftwareProfile { Name = "同目录另一档案", RootDirectory = shortRoot };
            Check(!validator.Validate(duplicateRoot, new[] { aliasedRoot }).IsValid, "8.3 别名不能绕过已有软件根目录重复检查");

            string dataDirectory = Path.Combine(caseDirectory, "Tool Data Long Directory");
            Directory.CreateDirectory(dataDirectory);
            string shortData = GetShortPath(dataDirectory);
            if (string.Equals(shortData, dataDirectory, StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("SKIP: 当前卷未为工具数据目录提供不同的 8.3 路径；未验证工具目录别名重叠。");
                return;
            }

            SoftwareProfile aliasedDataRoot = new SoftwareProfile { Name = "工具目录别名", RootDirectory = shortData };
            ProfileValidator longDataValidator = new ProfileValidator(dataDirectory);
            Check(!longDataValidator.Validate(aliasedDataRoot, Array.Empty<SoftwareProfile>()).IsValid, "软件根目录使用工具数据目录的 8.3 别名时拒绝重叠");
            SoftwareProfile longDataRoot = new SoftwareProfile { Name = "工具目录长路径", RootDirectory = dataDirectory };
            ProfileValidator shortDataValidator = new ProfileValidator(shortData);
            Check(!shortDataValidator.Validate(longDataRoot, Array.Empty<SoftwareProfile>()).IsValid, "工具数据目录使用 8.3 别名时仍拒绝软件根目录重叠");
        }

        /// <summary>
        /// 通过隐藏的 Windows PowerShell 创建测试 junction；参数按 PowerShell 字符串转义并编码，不建立全局映射。
        /// </summary>
        /// <param name="junctionPath">本轮 GUID 目录内尚不存在的链接路径。</param>
        /// <param name="targetPath">本轮 GUID 目录内已创建的目标目录。</param>
        private static void CreateJunction(string junctionPath, string targetPath)
        {
            string command = "New-Item -ItemType Junction -Path '" + junctionPath.Replace("'", "''") + "' -Target '" + targetPath.Replace("'", "''") + "' -ErrorAction Stop | Out-Null";
            ProcessStartInfo startInfo = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"),
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardError = true
            };
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-NonInteractive");
            startInfo.ArgumentList.Add("-EncodedCommand");
            startInfo.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(command)));
            using Process process = Process.Start(startInfo)!;
            string error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode != 0 || (File.GetAttributes(junctionPath) & FileAttributes.ReparsePoint) == 0)
            {
                throw new InvalidOperationException("未能创建测试 junction：" + error);
            }
        }

        /// <summary>
        /// 查询现有实体的系统短路径；未分配短名时保留系统返回的长路径，不更改卷设置。
        /// </summary>
        /// <param name="path">已存在的测试实体绝对路径。</param>
        /// <returns>系统返回的短路径或原长路径。</returns>
        private static string GetShortPath(string path)
        {
            StringBuilder buffer = new StringBuilder(512);
            uint length = GetShortPathNameW(path, buffer, (uint)buffer.Capacity);
            if (length >= buffer.Capacity)
            {
                buffer = new StringBuilder(checked((int)length + 1));
                length = GetShortPathNameW(path, buffer, (uint)buffer.Capacity);
            }

            if (length == 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            return buffer.ToString();
        }

        /// <summary>
        /// 调用 Windows 短路径查询接口，不创建短名或修改文件系统设置。
        /// </summary>
        /// <param name="longPath">已存在实体的路径。</param>
        /// <param name="shortPath">接收系统路径的缓冲区。</param>
        /// <param name="bufferLength">缓冲区字符容量。</param>
        /// <returns>成功时为路径长度，缓冲区不足时为所需容量，失败时为零。</returns>
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern uint GetShortPathNameW(string longPath, StringBuilder shortPath, uint bufferLength);

        /// <summary>
        /// 创建独立案例使用的存储服务，目录仅在保存或本案例明确写入时才创建。
        /// </summary>
        /// <param name="caseDirectory">本次 GUID 目录下的案例目录。</param>
        /// <returns>使用案例自身数据目录的存储实例。</returns>
        private static ProfileCatalogStore CreateStore(string caseDirectory)
        {
            string dataDirectory = Path.Combine(caseDirectory, "tool-data");
            return new ProfileCatalogStore(Path.Combine(dataDirectory, "profiles"), new ProfileValidator(dataDirectory));
        }

        /// <summary>
        /// 创建具有中文、可选字段和四种规则的两个独立档案，不创建其根目录。
        /// </summary>
        /// <returns>用于真实往返验证的档案集合。</returns>
        private List<SoftwareProfile> CreateProfiles()
        {
            SoftwareProfile first = new SoftwareProfile
            {
                Name = "设备甲",
                RootDirectory = Path.Combine(_directory, "managed-a"),
                Notes = "参数与校准",
                Scope = new BackupScope
                {
                    IncludedFiles = new List<string> { "Config\\参数.cfg" },
                    IncludedDirectories = new List<string> { "Calibration" },
                    ExcludedPaths = new List<string> { "Calibration\\历史" },
                    ExcludedPatterns = new List<string> { "*.db", "*.db-wal" }
                }
            };
            SoftwareProfile second = new SoftwareProfile { Name = "设备乙", RootDirectory = Path.Combine(_directory, "managed-b") };
            return new List<SoftwareProfile> { first, second };
        }

        /// <summary>
        /// 重新解析成功保存的格式基线，供单个错误场景修改，不共享可变 JSON 节点。
        /// </summary>
        /// <returns>独立的有效档案 JSON 对象。</returns>
        private JsonObject ParseValidCatalog()
        {
            return JsonNode.Parse(_validJson)!.AsObject();
        }

        /// <summary>
        /// 写入一个损坏主文件和上一版本，检查加载及持有当前哈希的保存均拒绝且原始字节保持不变。
        /// </summary>
        /// <param name="json">当前错误场景的主文件内容。</param>
        /// <param name="description">需要验证的实际损坏条件。</param>
        private void VerifyRejectedJson(string json, string description)
        {
            _invalidCaseNumber++;
            string caseDirectory = Path.Combine(_directory, $"invalid-{_invalidCaseNumber}");
            string primaryPath = GetPrimaryPath(caseDirectory);
            string previousPath = GetPreviousPath(caseDirectory);
            Directory.CreateDirectory(Path.GetDirectoryName(primaryPath)!);
            File.WriteAllText(primaryPath, json, new UTF8Encoding(false));
            File.WriteAllText(previousPath, _validJson, new UTF8Encoding(false));
            byte[] original = File.ReadAllBytes(primaryPath);
            byte[] previous = File.ReadAllBytes(previousPath);
            ProfileCatalogStore store = CreateStore(caseDirectory);
            ProfileLoadResult loaded = store.Load();
            ProfileSaveResult saved = store.Save(CreateProfiles(), GetRevision(original));
            Check(!loaded.Success && loaded.Profiles.Count == 0 && !saved.Success && File.ReadAllBytes(primaryPath).SequenceEqual(original) && File.ReadAllBytes(previousPath).SequenceEqual(previous), $"{description}：明确失败且保留主文件与上一版本");
        }

        /// <summary>
        /// 取得案例主文件位置，不创建路径。
        /// </summary>
        /// <param name="caseDirectory">当前案例目录。</param>
        /// <returns>主文件的完整路径。</returns>
        private static string GetPrimaryPath(string caseDirectory)
        {
            return Path.Combine(caseDirectory, "tool-data", "profiles", "catalog.json");
        }

        /// <summary>
        /// 取得案例上一版本文件位置，不创建路径。
        /// </summary>
        /// <param name="caseDirectory">当前案例目录。</param>
        /// <returns>上一版本文件的完整路径。</returns>
        private static string GetPreviousPath(string caseDirectory)
        {
            return Path.Combine(caseDirectory, "tool-data", "profiles", "catalog.previous.json");
        }

        /// <summary>
        /// 按公开的文件版本契约计算原始字节哈希，用于模拟外部修改和校验保存结果。
        /// </summary>
        /// <param name="content">完整文件字节。</param>
        /// <returns>SHA-256 十六进制版本。</returns>
        private static string GetRevision(byte[] content)
        {
            return Convert.ToHexString(SHA256.HashData(content));
        }

        /// <summary>
        /// 记录一个具名检查；不满足条件时中止本轮回归并保留文件现场。
        /// </summary>
        /// <param name="condition">当前行为是否符合预期。</param>
        /// <param name="description">失败时用于定位场景的说明。</param>
        private void Check(bool condition, string description)
        {
            if (!condition)
            {
                throw new InvalidOperationException(description);
            }

            _passed++;
            Console.WriteLine($"PASS {_passed}: {description}");
        }
    }
}
