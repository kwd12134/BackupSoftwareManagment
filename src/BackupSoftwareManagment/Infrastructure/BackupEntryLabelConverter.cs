using System;
using System.Globalization;
using System.Windows.Data;
using BackupSoftwareManagment.Core.Backups;
using BackupSoftwareManagment.Core.Restores;

namespace BackupSoftwareManagment.Infrastructure
{
    /// <summary>将范围和恢复条目的类型及处理结果转换为中文显示，不参与业务判断。</summary>
    public sealed class BackupEntryLabelConverter : IValueConverter
    {
        /// <summary>转换只读范围及恢复计划列表中的枚举标签。</summary>
        /// <param name="value">范围、恢复类型或处理状态。</param>
        /// <param name="targetType">绑定目标类型。</param>
        /// <param name="parameter">本转换器不使用参数。</param>
        /// <param name="culture">界面区域信息。</param>
        /// <returns>对应的中文标签，其他值保持原样。</returns>
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is ScopeEntryKind kind)
            {
                return kind == ScopeEntryKind.File ? "文件" : "目录";
            }
            if (value is ScopeEntryDisposition disposition)
            {
                switch (disposition)
                {
                    case ScopeEntryDisposition.Included: return "纳入";
                    case ScopeEntryDisposition.Excluded: return "排除";
                    default: return "需处理";
                }
            }
            if (value is RestoreEntryKind restoreKind)
            {
                return restoreKind == RestoreEntryKind.File ? "文件" : "目录";
            }
            if (value is RestoreAction action)
            {
                switch (action)
                {
                    case RestoreAction.Keep: return "保留";
                    case RestoreAction.Replace: return "覆盖";
                    case RestoreAction.Add: return "补回";
                    case RestoreAction.Remove: return "移出";
                    case RestoreAction.CreateDirectory: return "创建目录";
                    case RestoreAction.RemoveDirectory: return "移除空目录";
                }
            }
            return value;
        }

        /// <summary>只读标签不反向修改源枚举。</summary>
        /// <param name="value">显示值。</param>
        /// <param name="targetType">绑定源类型。</param>
        /// <param name="parameter">未使用的参数。</param>
        /// <param name="culture">界面区域信息。</param>
        /// <returns>Binding.DoNothing，保持源值。</returns>
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return Binding.DoNothing;
        }
    }
}
