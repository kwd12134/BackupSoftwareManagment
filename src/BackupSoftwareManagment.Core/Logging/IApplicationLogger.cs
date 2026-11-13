using System;

namespace BackupSoftwareManagment.Core.Logging
{
    /// <summary>
    /// 提供应用诊断及操作记录入口，不承担备份清单或恢复进度的持久化职责。
    /// </summary>
    public interface IApplicationLogger
    {
        /// <summary>
        /// 记录应用运行信息。
        /// </summary>
        /// <param name="message">需要记录的运行信息。</param>
        void WriteLogInfo(string message);

        /// <summary>
        /// 记录诊断调试信息。
        /// </summary>
        /// <param name="message">需要记录的调试信息。</param>
        void WriteLogDebug(string message);

        /// <summary>
        /// 记录需要关注但尚未导致操作失败的情况。
        /// </summary>
        /// <param name="message">警告原因及相关操作信息。</param>
        void WriteLogWarn(string message);

        /// <summary>
        /// 记录本次操作失败的原因及技术异常。
        /// </summary>
        /// <param name="message">失败的操作、对象及必要上下文。</param>
        /// <param name="exception">导致本次失败的异常。</param>
        void WriteLogError(string message, Exception exception);

        /// <summary>
        /// 记录导致应用无法继续运行的异常。
        /// </summary>
        /// <param name="message">故障所处的阶段及必要上下文。</param>
        /// <param name="exception">导致应用无法继续运行的异常。</param>
        void WriteLogFatal(string message, Exception exception);

        /// <summary>
        /// 记录需要留存的用户操作或设置修改，不替代结构化恢复记录。
        /// </summary>
        /// <param name="message">操作对象、变更及执行结果。</param>
        void WriteLogModify(string message);
    }
}
