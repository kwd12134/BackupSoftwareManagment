using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace BackupSoftwareManagment.ViewModels
{
    /// <summary>用于将已准备好的完整列表一次通知给 WPF 视图。</summary>
    internal sealed class WorkspaceCollection<T> : ObservableCollection<T>
    {
        /// <summary>用完整列表替换当前内容，并发送一次集合重置通知。</summary>
        /// <param name="items">已准备好且与当前集合独立的条目。</param>
        public void ReplaceAll(IReadOnlyList<T> items)
        {
            if (Count == 0 && items.Count == 0)
            {
                return;
            }

            CheckReentrancy();
            Items.Clear();
            foreach (T item in items)
            {
                Items.Add(item);
            }
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }
}
