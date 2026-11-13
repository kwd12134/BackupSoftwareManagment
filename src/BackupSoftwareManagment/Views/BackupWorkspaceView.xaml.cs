using System.Windows.Controls;

namespace BackupSoftwareManagment.Views
{
    /// <summary>承载预览与备份区域；业务状态由外部注入的 ViewModel 提供。</summary>
    public partial class BackupWorkspaceView : UserControl
    {
        /// <summary>加载界面资源，不创建服务或访问软件目录。</summary>
        public BackupWorkspaceView()
        {
            InitializeComponent();
        }
    }
}
