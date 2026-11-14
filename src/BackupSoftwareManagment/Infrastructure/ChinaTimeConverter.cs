using System;
using System.Globalization;
using System.Windows.Data;

namespace BackupSoftwareManagment.Infrastructure
{
    /// <summary>将历史记录的 UTC 时间转换为中国标准时间，仅用于界面显示。</summary>
    public sealed class ChinaTimeConverter : IValueConverter
    {
        private static readonly TimeZoneInfo ChinaTimeZone = TimeZoneInfo.CreateCustomTimeZone("UTC+08", TimeSpan.FromHours(8), "中国标准时间", "中国标准时间");

        /// <summary>将 UTC 时间转换为固定 UTC+8，不受设备系统时区影响。</summary>
        /// <param name="utc">以 UTC 保存的时间。</param>
        /// <returns>中国标准时间，超出时间范围时按平台规则截至边界。</returns>
        public static DateTime ToChinaTime(DateTime utc)
        {
            return TimeZoneInfo.ConvertTimeFromUtc(utc, ChinaTimeZone);
        }

        /// <summary>将 UTC 时间转换为中国标准时间；其他绑定值保持原样。</summary>
        /// <param name="value">历史记录的 UTC 时间。</param>
        /// <param name="targetType">绑定目标类型。</param>
        /// <param name="parameter">未使用的参数。</param>
        /// <param name="culture">界面区域信息。</param>
        /// <returns>中国标准时间或原始绑定值。</returns>
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return value is DateTime time ? ToChinaTime(time) : value;
        }

        /// <summary>历史时间只读，不反向修改原始 UTC 值。</summary>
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
