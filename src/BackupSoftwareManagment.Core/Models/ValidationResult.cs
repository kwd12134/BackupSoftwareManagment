namespace BackupSoftwareManagment.Core.Models
{
    /// <summary>
    /// 表达档案或路径的预期校验结果，不承载文件系统技术异常。
    /// </summary>
    public sealed class ValidationResult
    {
        /// <summary>
        /// 创建不可变校验结果，不执行日志或文件操作。
        /// </summary>
        /// <param name="isValid">校验是否通过。</param>
        /// <param name="message">未通过时的原因；通过时为空字符串。</param>
        private ValidationResult(bool isValid, string message)
        {
            IsValid = isValid;
            Message = message;
        }

        /// <summary>获取校验是否通过。</summary>
        public bool IsValid { get; }

        /// <summary>获取未通过的原因；通过时为空字符串。</summary>
        public string Message { get; }

        /// <summary>
        /// 返回通过的校验结果。
        /// </summary>
        /// <returns>IsValid 为 true、Message 为空的结果。</returns>
        public static ValidationResult Valid()
        {
            return new ValidationResult(true, string.Empty);
        }

        /// <summary>
        /// 返回包含具体原因的预期校验失败，不抛出业务异常。
        /// </summary>
        /// <param name="message">向用户说明的校验失败原因。</param>
        /// <returns>IsValid 为 false 的结果。</returns>
        public static ValidationResult Invalid(string message)
        {
            return new ValidationResult(false, message);
        }
    }
}
