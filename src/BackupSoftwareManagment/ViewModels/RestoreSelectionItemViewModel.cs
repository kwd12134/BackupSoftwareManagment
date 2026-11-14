using System;
using Prism.Mvvm;

namespace BackupSoftwareManagment.ViewModels
{
    /// <summary>展示历史清单中的一个可勾选文件或目录；目录覆盖子项不等于子项被单独勾选。</summary>
    public sealed class RestoreSelectionItemViewModel : BindableBase
    {
        private bool _isExplicitlySelected;
        private bool _isCoveredByDirectory;
        private bool _isPartiallySelected;

        /// <summary>创建一个未勾选的历史文件或目录，不读取目标文件系统。</summary>
        /// <param name="relativePath">历史清单中的相对路径；点号表示软件根目录。</param>
        /// <param name="isDirectory">表示目录时为 true，否则为文件。</param>
        /// <param name="length">文件字节数；目录使用 null。</param>
        /// <param name="lastWriteTimeUtc">备份时的文件 UTC 修改时间；目录使用 null。</param>
        /// <param name="sha256">历史文件哈希；目录使用空字符串。</param>
        internal RestoreSelectionItemViewModel(string relativePath, bool isDirectory, long? length, DateTime? lastWriteTimeUtc, string sha256)
        {
            RelativePath = relativePath;
            IsDirectory = isDirectory;
            Length = length;
            LastWriteTimeUtc = lastWriteTimeUtc;
            Sha256 = sha256;
        }

        /// <summary>显式勾选发生变化时通知所属恢复工作区更新范围。</summary>
        internal event EventHandler? SelectionChanged;
        /// <summary>请求从已选择的父目录中移除本条目及其子项。</summary>
        internal event EventHandler? CoveredSelectionRemovalRequested;

        /// <summary>获取历史清单中的相对路径。</summary>
        public string RelativePath { get; }
        /// <summary>获取该条目是否是目录。</summary>
        public bool IsDirectory { get; }
        /// <summary>获取文件大小；目录没有文件大小。</summary>
        public long? Length { get; }
        /// <summary>获取历史文件最后修改 UTC 时间；目录没有该值。</summary>
        public DateTime? LastWriteTimeUtc { get; }
        /// <summary>获取历史文件 SHA-256；目录为空字符串。</summary>
        public string Sha256 { get; }
        /// <summary>获取清晰显示的文件类型。</summary>
        public string KindLabel => IsDirectory ? "目录" : "文件";
        /// <summary>获取用于显示的路径；根目录使用中文说明。</summary>
        public string DisplayPath => RelativePath == "." ? "软件根目录（整个备份范围）" : RelativePath;
        /// <summary>获取勾选的来源，避免把父目录包含误认为单独选择。</summary>
        public string SelectionLabel => _isCoveredByDirectory ? "已包含于所选目录，可单独取消" : _isPartiallySelected ? "部分选中" : IsDirectory ? "勾选目录内历史有效范围" : "可单独勾选";
        /// <summary>获取或设置界面三态；部分选中的目录点击后选中整个目录，实际范围仍由显式勾选计算。</summary>
        public bool? DisplayIsChecked
        {
            get => IsChecked ? true : _isPartiallySelected ? null : false;
            set => IsChecked = _isPartiallySelected || value == true;
        }
        /// <summary>获取或设置界面勾选状态；取消已被父目录覆盖的条目时请求工作区拆分选区。</summary>
        public bool IsChecked
        {
            get => _isExplicitlySelected || _isCoveredByDirectory;
            set
            {
                if (_isCoveredByDirectory)
                {
                    if (!value)
                    {
                        CoveredSelectionRemovalRequested?.Invoke(this, EventArgs.Empty);
                    }
                    return;
                }
                if (SetProperty(ref _isExplicitlySelected, value))
                {
                    RaisePropertyChanged(nameof(DisplayIsChecked));
                    SelectionChanged?.Invoke(this, EventArgs.Empty);
                }
            }
        }

        /// <summary>获取是否由用户显式勾选，不包含父目录覆盖。</summary>
        internal bool IsExplicitlySelected => _isExplicitlySelected;
        /// <summary>获取是否被另一已选目录包含。</summary>
        internal bool IsCoveredByDirectory => _isCoveredByDirectory;

        /// <summary>更新父目录覆盖状态并刷新勾选和可编辑状态，不改变显式选择。</summary>
        /// <param name="covered">条目位于其他已选目录内时为 true。</param>
        internal void SetCoveredByDirectory(bool covered)
        {
            if (_isCoveredByDirectory != covered)
            {
                _isCoveredByDirectory = covered;
                RaisePropertyChanged(nameof(IsChecked));
                RaisePropertyChanged(nameof(DisplayIsChecked));
                RaisePropertyChanged(nameof(SelectionLabel));
            }
        }

        /// <summary>更新目录的部分选中提示，不改变实际恢复范围。</summary>
        /// <param name="partiallySelected">目录自身未选中但存在已选后代时为 true。</param>
        internal void SetPartiallySelected(bool partiallySelected)
        {
            if (_isPartiallySelected != partiallySelected)
            {
                _isPartiallySelected = partiallySelected;
                RaisePropertyChanged(nameof(DisplayIsChecked));
                RaisePropertyChanged(nameof(SelectionLabel));
            }
        }

        /// <summary>清除显式勾选；供清空命令统一更新范围时使用。</summary>
        internal void ClearSelection()
        {
            if (_isExplicitlySelected)
            {
                _isExplicitlySelected = false;
                RaisePropertyChanged(nameof(IsChecked));
                RaisePropertyChanged(nameof(DisplayIsChecked));
            }
        }
    }
}
