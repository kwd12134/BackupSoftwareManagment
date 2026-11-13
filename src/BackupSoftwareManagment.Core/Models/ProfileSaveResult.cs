namespace BackupSoftwareManagment.Core.Models
{
    /// <summary>
    /// 表示档案保存结果；只有成功后才提供可用于下一次保存的新文件版本。
    /// </summary>
    public sealed class ProfileSaveResult
    {
        /// <summary>
        /// 创建明确的保存结果，不执行文件操作。
        /// </summary>
        /// <param name="success">主文件是否已经成功写入。</param>
        /// <param name="message">保存结果说明。</param>
        /// <param name="revision">成功后的主文件 SHA-256；失败时为空字符串。</param>
        private ProfileSaveResult(bool success, string message, string revision)
        {
            Success = success;
            Message = message;
            Revision = revision;
        }

        /// <summary>获取档案是否已经成功保存。</summary>
        public bool Success { get; }

        /// <summary>获取保存失败等结果说明。</summary>
        public string Message { get; }

        /// <summary>获取下一次保存应使用的主文件版本，失败时为空字符串。</summary>
        public string Revision { get; }

        /// <summary>
        /// 创建保存成功的结果，供调用方更新当前文件版本。
        /// </summary>
        /// <param name="revision">已经落盘的主文件 SHA-256。</param>
        /// <returns>包含新文件版本的成功结果。</returns>
        public static ProfileSaveResult Succeeded(string revision)
        {
            return new ProfileSaveResult(true, string.Empty, revision);
        }

        /// <summary>
        /// 创建保存失败的结果，调用方应保留当前编辑内容和原有版本。
        /// </summary>
        /// <param name="message">本次保存未完成的原因。</param>
        /// <returns>不包含新文件版本的失败结果。</returns>
        public static ProfileSaveResult Failed(string message)
        {
            return new ProfileSaveResult(false, message, string.Empty);
        }
    }
}
