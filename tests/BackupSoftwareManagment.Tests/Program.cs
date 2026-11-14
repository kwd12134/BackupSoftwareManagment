using System;
using System.IO;

namespace BackupSoftwareManagment.Tests
{
    /// <summary>
    /// 运行无第三方测试框架的档案、备份与恢复 Core 回归，只在指定测试根目录下新建本次独立目录。
    /// </summary>
    internal static class Program
    {
        /// <summary>
        /// 解析测试根目录并运行档案、备份及恢复真实文件回归；不删除既有目录，不访问生产配置或修改系统映射。
        /// </summary>
        /// <param name="args">可选参数 --test-root 及一个绝对目录；--hold-process 与 --restore-crash-worker 仅用于本套测试启动的隐藏子进程。</param>
        /// <returns>全部通过返回 0；参数或运行环境不符返回 2；回归失败返回 1。</returns>
        private static int Main(string[] args)
        {
            if (args.Length == 1 && args[0] == "--hold-process")
            {
                return HoldTestProcess();
            }

            if ((args.Length == 7 || args.Length == 8) && args[0] == "--restore-crash-worker")
            {
                return RestoreRegressionTests.RunCrashWorker(args);
            }

            string testRoot = @"F:\Codex-临时工作\BackupSoftwareManagment-Stage3-20261113\tests";
            if (args.Length != 0)
            {
                if (args.Length != 2 || args[0] != "--test-root" || !Path.IsPathFullyQualified(args[1]))
                {
                    Console.Error.WriteLine("参数应为：--test-root 绝对目录路径。");
                    return 2;
                }

                testRoot = args[1];
            }

            if (!OperatingSystem.IsWindows())
            {
                Console.Error.WriteLine("本回归包含 Windows 实体路径校验，请在 Windows 上运行。");
                return 2;
            }

            try
            {
                string runDirectory = Path.Combine(Path.GetFullPath(testRoot), Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(runDirectory);
                Console.WriteLine($"本次验证目录：{runDirectory}");
                CoreRegressionTests tests = new CoreRegressionTests(runDirectory);
                int passed = tests.Run();
                BackupRegressionTests backupTests = new BackupRegressionTests(Path.Combine(runDirectory, "backups"));
                passed += backupTests.Run();
                RestoreRegressionTests restoreTests = new RestoreRegressionTests(Path.Combine(runDirectory, "restores"));
                passed += restoreTests.Run();
                Console.WriteLine($"全部通过，共 {passed} 项。验证文件保留在本次目录，未自动清理。");
                return 0;
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine(exception);
                return 1;
            }
        }

        /// <summary>向本套测试父进程报告已启动，等待标准输入通知后正常退出，不访问软件数据或启动其他进程。</summary>
        /// <returns>收到退出通知后返回零。</returns>
        private static int HoldTestProcess()
        {
            Console.WriteLine("TEST-WORKER-READY");
            Console.Out.Flush();
            Console.ReadLine();
            return 0;
        }
    }
}
