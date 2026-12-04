using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace ScaleView.App.ViewModels;

public sealed class ExplorerItemCollection : ObservableCollection<ExplorerItemViewModel>
{
	public void ReplaceAll(IReadOnlyCollection<ExplorerItemViewModel> items)
	{
		ArgumentNullException.ThrowIfNull(items);
		var snapshot = items.ToArray();
		CheckReentrancy();

		Items.Clear();
		foreach (var item in snapshot)
		{
			Items.Add(item);
		}

		OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
		OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
		OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
	}
}