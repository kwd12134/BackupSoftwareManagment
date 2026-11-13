using System;
using System.IO;

namespace BackupSoftwareManagment.Tests
{
    /// <summary>
    /// 运行无第三方测试框架的 Core 回归，只在指定测试根目录下新建本次独立目录。
    /// </summary>
    internal static class Program
    {
        /// <summary>
        /// 解析测试根目录并运行真实文件回归；不删除既有目录，不访问生产配置或修改系统映射。
        /// </summary>
        /// <param name="args">可选参数 --test-root 及一个绝对目录。</param>
        /// <returns>全部通过返回 0；参数或运行环境不符返回 2；回归失败返回 1。</returns>
        private static int Main(string[] args)
        {
            string testRoot = @"F:\Codex-临时工作\BackupSoftwareManagment-Stage2-20261113\tests";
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
                Console.WriteLine($"全部通过，共 {passed} 项。验证文件保留在本次目录，未自动清理。");
                return 0;
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine(exception);
                return 1;
            }
        }
    }
}
