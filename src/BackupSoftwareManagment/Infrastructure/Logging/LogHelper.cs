using System;
using System.Collections;
using System.IO;
using System.Xml;
using BackupSoftwareManagment.Core.Logging;
using log4net;
using log4net.Config;
using log4net.Repository;
using log4net.Repository.Hierarchy;
using log4net.Util;

namespace BackupSoftwareManagment.Infrastructure.Logging
{
    /// <summary>
    /// 使用独立 log4net 仓库写入本工具的运行、错误及操作日志。
    /// 由应用启动层创建并在退出时释放，释放后不再调用写入方法。
    /// </summary>
    public sealed class LogHelper : IApplicationLogger, IDisposable
    {
        private readonly ILoggerRepository _repository;
        private readonly ILog _infoLogger;
        private readonly ILog _debugLogger;
        private readonly ILog _warnLogger;
        private readonly ILog _errorLogger;
        private readonly ILog _fatalLogger;
        private readonly ILog _modifyLogger;

        /// <summary>
        /// 加载工具自己的 XML 日志配置，在指定目录创建日志输出并检查初始化结果。
        /// 不修改默认日志仓库、全局上下文或原始配置文件；初始化失败时释放已创建的输出并向启动层报告异常。
        /// </summary>
        /// <param name="configurationFilePath">工具独立 log4net 配置文件的完整路径。</param>
        /// <param name="logDirectory">本工具日志根目录，配置中的文件路径相对于此目录。</param>
        public LogHelper(string configurationFilePath, string logDirectory)
        {
            XmlElement configuration = LoadConfiguration(configurationFilePath, logDirectory);
            _repository = LogManager.CreateRepository($"BackupSoftwareManagment.{Guid.NewGuid():N}", typeof(Hierarchy));

            try
            {
                ICollection messages = XmlConfigurator.Configure(_repository, configuration);
                ValidateConfiguration(messages);

                _infoLogger = GetConfiguredLogger("loginfo");
                _debugLogger = GetConfiguredLogger("logdebug");
                _warnLogger = GetConfiguredLogger("logwarn");
                _errorLogger = GetConfiguredLogger("logerror");
                _fatalLogger = GetConfiguredLogger("logfatal");
                _modifyLogger = GetConfiguredLogger("LogModify");
            }
            catch
            {
                _repository.Shutdown();
                throw;
            }
        }

        /// <summary>
        /// 将应用运行信息写入运行日志。
        /// </summary>
        /// <param name="message">需要记录的运行信息。</param>
        public void WriteLogInfo(string message)
        {
            _infoLogger.Info(message);
        }

        /// <summary>
        /// 按配置的日志级别将调试信息写入运行日志。
        /// </summary>
        /// <param name="message">需要记录的调试信息。</param>
        public void WriteLogDebug(string message)
        {
            _debugLogger.Debug(message);
        }

        /// <summary>
        /// 将需要关注的运行情况写入运行日志。
        /// </summary>
        /// <param name="message">警告原因及相关操作信息。</param>
        public void WriteLogWarn(string message)
        {
            _warnLogger.Warn(message);
        }

        /// <summary>
        /// 将操作失败的原因和异常详细信息写入错误日志。
        /// </summary>
        /// <param name="message">失败的操作、对象及必要上下文。</param>
        /// <param name="exception">导致本次失败的异常。</param>
        public void WriteLogError(string message, Exception exception)
        {
            _errorLogger.Error(message, exception);
        }

        /// <summary>
        /// 将导致应用无法继续运行的故障和异常详细信息写入错误日志。
        /// </summary>
        /// <param name="message">故障所处的阶段及必要上下文。</param>
        /// <param name="exception">导致应用无法继续运行的异常。</param>
        public void WriteLogFatal(string message, Exception exception)
        {
            _fatalLogger.Fatal(message, exception);
        }

        /// <summary>
        /// 将用户操作或设置修改写入独立操作日志，不写入备份或恢复进度。
        /// </summary>
        /// <param name="message">操作对象、变更及执行结果。</param>
        public void WriteLogModify(string message)
        {
            _modifyLogger.Info(message);
        }

        /// <summary>
        /// 关闭当前实例拥有的日志输出并释放文件，不关闭其他日志仓库。
        /// </summary>
        public void Dispose()
        {
            _repository.Shutdown();
        }

        /// <summary>
        /// 读取独立 XML 配置并在内存中解析日志路径，同时创建日志根目录；不改写配置文件。
        /// </summary>
        /// <param name="configurationFilePath">日志配置文件的完整路径。</param>
        /// <param name="logDirectory">配置文件路径所依据的日志根目录。</param>
        /// <returns>可用于配置独立日志仓库的 log4net 根元素。</returns>
        private static XmlElement LoadConfiguration(string configurationFilePath, string logDirectory)
        {
            XmlDocument document = new XmlDocument();
            document.Load(configurationFilePath);
            XmlElement? configuration = document.DocumentElement;

            if (configuration == null || configuration.Name != "log4net")
            {
                throw new InvalidDataException("日志配置必须包含 log4net 根元素。");
            }

            string logRoot = Path.GetFullPath(logDirectory);
            Directory.CreateDirectory(logRoot);

            foreach (XmlElement fileElement in configuration.SelectNodes("appender/file")!)
            {
                string filePath = Path.Combine(logRoot, fileElement.GetAttribute("value"));
                fileElement.SetAttribute("value", filePath);
            }

            return configuration;
        }

        /// <summary>
        /// 检查 log4net 初始化时收集的诊断，拒绝配置警告、错误和没有日志输出的状态。
        /// </summary>
        /// <param name="messages">本次仓库配置产生的内部诊断消息。</param>
        private void ValidateConfiguration(ICollection messages)
        {
            foreach (LogLog message in messages)
            {
                if (message.Prefix.Contains("ERROR", StringComparison.Ordinal) || message.Prefix.Contains("WARN", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"日志初始化失败：{message.Message}", message.Exception);
                }
            }

            if (!_repository.Configured || _repository.GetAppenders().Length == 0)
            {
                throw new InvalidOperationException("日志初始化失败：配置中没有有效的日志输出。");
            }
        }

        /// <summary>
        /// 取得当前仓库中的具名日志入口，并确认它已配置直接输出，防止名称错误导致日志静默丢失。
        /// </summary>
        /// <param name="name">独立 XML 配置中定义的日志名称。</param>
        /// <returns>具有直接输出配置的日志入口。</returns>
        private ILog GetConfiguredLogger(string name)
        {
            ILog logger = LogManager.GetLogger(_repository.Name, name);
            Logger configuredLogger = (Logger)logger.Logger;

            if (configuredLogger.Appenders.Count == 0)
            {
                throw new InvalidOperationException($"日志初始化失败：日志入口 {name} 未配置输出。");
            }

            return logger;
        }
    }
}
