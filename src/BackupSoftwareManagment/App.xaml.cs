using System;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using BackupSoftwareManagment.Core.Logging;
using BackupSoftwareManagment.Core.Backups;
using BackupSoftwareManagment.Core.Restores;
using BackupSoftwareManagment.Core.Services;
using BackupSoftwareManagment.Core.Storage;
using BackupSoftwareManagment.Infrastructure;
using BackupSoftwareManagment.Infrastructure.Dialogs;
using BackupSoftwareManagment.Infrastructure.Logging;
using BackupSoftwareManagment.ViewModels;
using BackupSoftwareManagment.Views;
using Microsoft.Extensions.DependencyInjection;

namespace BackupSoftwareManagment
{
    /// <summary>
    /// 工具启动入口，集中创建日志、注册服务和显示主窗口，负责结束时释放自身资源。
    /// </summary>
    public partial class App : Application
    {
        private ServiceProvider? _services;
        private LogHelper? _logger;
        private ApplicationPaths? _paths;
        private FileStream? _instanceLock;

        /// <summary>
        /// 取得数据目录独占锁后初始化日志、档案服务与容器；初始化失败时明确提示并退出。
        /// </summary>
        /// <param name="e">启动参数，支持使用 --data-directory 指定工具自己的绝对数据目录。</param>
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            if (!TryGetDataDirectory(e.Args, out string dataDirectory))
            {
                MessageBox.Show("启动参数应为：--data-directory 绝对目录路径。未指定参数时使用当前用户的本地应用数据目录。", "启动参数不正确", MessageBoxButton.OK, MessageBoxImage.Warning);
                Shutdown(1);
                return;
            }

            try
            {
                _paths = new ApplicationPaths(dataDirectory);
                if (!TryAcquireInstanceLock(_paths.DataDirectory))
                {
                    MessageBox.Show("该数据目录已由另一个备份管理窗口使用，请切换到已有窗口。", "程序已运行", MessageBoxButton.OK, MessageBoxImage.Information);
                    Shutdown(1);
                    return;
                }

                _logger = new LogHelper(_paths.LogConfigurationFile, _paths.LogDirectory);
                DispatcherUnhandledException += OnDispatcherUnhandledException;
                AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;

                ServiceCollection services = new ServiceCollection();
                RegisterServices(services, _paths, _logger);
                _services = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

                _logger.WriteLogInfo($"工具启动。版本：{typeof(App).Assembly.GetName().Version}；数据目录：{_paths.DataDirectory}");
                MainWindow = _services.GetRequiredService<MainWindow>();
                MainWindow.Show();
            }
            catch (Exception exception)
            {
                _logger?.WriteLogFatal("工具初始化失败。", exception);
                MessageBox.Show($"工具未能启动。\n{exception.Message}\n\n请检查日志配置和工具数据目录访问权限。", "启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
            }
        }

        /// <summary>
        /// 创建工具数据目录并持有独占文件句柄，防止多个进程同时修改同一套档案；仅共享冲突返回 false。
        /// </summary>
        /// <param name="dataDirectory">工具自身的绝对数据目录。</param>
        /// <returns>成功持有句柄时为 true，已有进程持有该文件时为 false；其他文件系统故障向启动边界抛出。</returns>
        private bool TryAcquireInstanceLock(string dataDirectory)
        {
            Directory.CreateDirectory(dataDirectory);

            try
            {
                _instanceLock = new FileStream(Path.Combine(dataDirectory, "session.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                return true;
            }
            catch (IOException exception) when ((exception.HResult & 0xFFFF) == 32 || (exception.HResult & 0xFFFF) == 33)
            {
                return false;
            }
        }

        /// <summary>
        /// 解析可选的数据目录参数；只检查启动参数格式，不创建文件或尝试修复无效路径。
        /// </summary>
        /// <param name="arguments">命令行参数。</param>
        /// <param name="dataDirectory">成功时为工具数据目录的绝对路径。</param>
        /// <returns>参数符合格式时返回 true，否则返回 false。</returns>
        private static bool TryGetDataDirectory(string[] arguments, out string dataDirectory)
        {
            dataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TeamAAS", "BackupManagement");
            if (arguments.Length == 0)
            {
                return true;
            }

            if (arguments.Length != 2 || arguments[0] != "--data-directory" || !Path.IsPathFullyQualified(arguments[1]))
            {
                return false;
            }

            dataDirectory = arguments[1];
            return true;
        }

        /// <summary>
        /// 在唯一组合入口注册本阶段依赖；界面构造注入依赖，不在业务方法中查找全局容器。
        /// </summary>
        /// <param name="services">应用服务注册集合。</param>
        /// <param name="paths">工具自身路径。</param>
        /// <param name="logger">由 App 创建和释放的日志实例。</param>
        private static void RegisterServices(IServiceCollection services, ApplicationPaths paths, IApplicationLogger logger)
        {
            services.AddSingleton(paths);
            services.AddSingleton(logger);
            ProfileValidator validator = new ProfileValidator(paths.DataDirectory);
            services.AddSingleton(validator);
            services.AddSingleton(new ProfileCatalogStore(paths.ProfilesDirectory, validator));
            services.AddSingleton(new BackupSettingsStore(paths.DataDirectory));
            services.AddSingleton(new BackupLibraryValidator(validator, paths.DataDirectory));
            services.AddSingleton(new RestoreGate(paths.DataDirectory));
            services.AddSingleton<ScopeScanner>();
            services.AddSingleton<SnapshotService>();
            services.AddSingleton<RestorePlanner>();
            services.AddSingleton<RestoreService>();
            services.AddSingleton<IUserDialogs, UserDialogs>();
            services.AddSingleton<BackupWorkspaceViewModel>();
            services.AddSingleton<MainWindowViewModel>();
            services.AddSingleton<MainWindow>();
        }

        /// <summary>
        /// 记录界面线程未处理异常并结束进程，不把未知错误标记为已恢复后继续运行。
        /// </summary>
        /// <param name="sender">触发异常的调度器。</param>
        /// <param name="e">未处理异常及 WPF 处理标志。</param>
        private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            _logger!.WriteLogFatal("界面发生未处理异常，工具将退出。", e.Exception);
            MessageBox.Show($"工具发生未处理错误，将退出。\n{e.Exception.Message}\n\n日志目录：{_paths!.LogDirectory}", "运行错误", MessageBoxButton.OK, MessageBoxImage.Error);
            e.Handled = true;
            Shutdown(1);
        }

        /// <summary>
        /// 在运行时终止前记录后台线程未处理异常，并尽可能关闭日志文件；不改变终止策略。
        /// </summary>
        /// <param name="sender">当前应用程序域。</param>
        /// <param name="e">异常对象及运行时是否正在终止的信息。</param>
        private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            if (e.ExceptionObject is Exception exception)
            {
                _logger!.WriteLogFatal("后台线程发生未处理异常。", exception);
            }
            else
            {
                _logger!.WriteLogWarn($"应用程序域收到非 Exception 异常对象：{e.ExceptionObject}");
            }

            if (e.IsTerminating)
            {
                _logger!.Dispose();
            }
        }

        /// <summary>
        /// 取消全局异常订阅，记录退出并释放容器、日志和数据目录独占句柄。
        /// </summary>
        /// <param name="e">退出码等退出信息。</param>
        protected override void OnExit(ExitEventArgs e)
        {
            DispatcherUnhandledException -= OnDispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException -= OnDomainUnhandledException;
            _logger?.WriteLogInfo($"工具退出。退出码：{e.ApplicationExitCode}");

            try
            {
                _services?.Dispose();
            }
            finally
            {
                _logger?.Dispose();
                _instanceLock?.Dispose();
                base.OnExit(e);
            }
        }
    }
}
