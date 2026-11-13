using System;
using System.Globalization;
using System.Windows.Data;
using BackupSoftwareManagment.Core.Backups;

namespace BackupSoftwareManagment.Infrastructure
{
    /// <summary>将范围条目的类型及处理结果转换为中文显示，不参与业务判断。</summary>
    public sealed class BackupEntryLabelConverter : IValueConverter
    {
        /// <summary>转换只读范围列表中的枚举标签。</summary>
        /// <param name="value">范围类型或处理状态。</param>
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
