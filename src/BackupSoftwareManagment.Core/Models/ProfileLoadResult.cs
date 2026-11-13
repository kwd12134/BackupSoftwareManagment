using System.Collections.Generic;

namespace BackupSoftwareManagment.Core.Models
{
    /// <summary>
    /// 表示档案加载结果；失败时不提供可编辑档案，避免将损坏文件误认为首次使用。
    /// </summary>
    public sealed class ProfileLoadResult
    {
        /// <summary>
        /// 创建已经明确成功或失败的加载结果，不执行文件操作。
        /// </summary>
        /// <param name="success">本次加载是否完成并通过校验。</param>
        /// <param name="message">结果说明，失败时包含不能继续编辑的原因。</param>
        /// <param name="revision">原始主文件的 SHA-256；首次使用或失败时为空字符串。</param>
        /// <param name="profiles">成功加载的档案；失败时为空集合。</param>
        private ProfileLoadResult(bool success, string message, string revision, List<SoftwareProfile> profiles)
        {
            Success = success;
            Message = message;
            Revision = revision;
            Profiles = profiles;
        }

        /// <summary>获取本次加载是否成功。</summary>
        public bool Success { get; }

        /// <summary>获取本次加载的结果说明。</summary>
        public string Message { get; }

        /// <summary>获取保存时需要传回的主文件版本标识。</summary>
        public string Revision { get; }

        /// <summary>获取通过完整校验的档案集合；失败时为空集合且界面应禁止编辑。</summary>
        public List<SoftwareProfile> Profiles { get; }

        /// <summary>
        /// 创建加载成功的结果，保留已校验档案及其原始文件版本。
        /// </summary>
        /// <param name="profiles">已经通过格式和业务校验的档案集合。</param>
        /// <param name="revision">原始主文件的 SHA-256；真正首次使用时为空字符串。</param>
        /// <returns>允许使用和编辑档案的成功结果。</returns>
        public static ProfileLoadResult Succeeded(List<SoftwareProfile> profiles, string revision)
        {
            return new ProfileLoadResult(true, string.Empty, revision, profiles);
        }

        /// <summary>
        /// 创建不可编辑的失败结果，不向调用方暴露部分加载的档案。
        /// </summary>
        /// <param name="message">档案不能加载的原因。</param>
        /// <returns>档案集合和版本均为空的失败结果。</returns>
        public static ProfileLoadResult Failed(string message)
        {
            return new ProfileLoadResult(false, message, string.Empty, new List<SoftwareProfile>());
        }
    }
}
