using System;
using System.Globalization;
using System.Windows.Data;

namespace BackupSoftwareManagment.Infrastructure
{
    /// <summary>将文件字节数转换为易读容量，仅用于显示。</summary>
    public sealed class FileSizeConverter : IValueConverter
    {
        private static readonly string[] Units = { "B", "KB", "MB", "GB", "TB", "PB", "EB" };

        /// <summary>使用 1024 进位显示字节数；空值显示为空，不改变原始数值。</summary>
        /// <param name="value">文件的字节数，允许空值。</param>
        /// <param name="targetType">绑定目标类型。</param>
        /// <param name="parameter">未使用的参数。</param>
        /// <param name="culture">数字显示的区域信息。</param>
        /// <returns>带单位的容量文本；非字节数返回空文本。</returns>
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is not long bytes)
            {
                return string.Empty;
            }

            double size = bytes;
            int unit = 0;
            while (size >= 1024 && unit < Units.Length - 1)
            {
                size /= 1024;
                unit++;
            }
            return unit == 0 ? $"{bytes.ToString(culture)} B" : $"{size.ToString("0.##", culture)} {Units[unit]}";
        }

        /// <summary>容量只读，不将显示文本写回源字节数。</summary>
        /// <param name="value">显示值。</param>
        /// <param name="targetType">绑定源类型。</param>
        /// <param name="parameter">未使用的参数。</param>
        /// <param name="culture">数字显示的区域信息。</param>
        /// <returns>Binding.DoNothing，保持源值。</returns>
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return Binding.DoNothing;
        }
    }
}
