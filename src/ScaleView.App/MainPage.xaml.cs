using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using ScaleView.App.ViewModels;
using ScaleView.Core.Services;

namespace ScaleView.App;

public sealed partial class MainPage : Page
{
	private bool _initialized;

	public MainPage()
	{
		InitializeComponent();
		ViewModel = new ExplorerViewModel(new DirectoryScannerService(), DispatcherQueue);
		DataContext = ViewModel;
		Loaded += Page_Loaded;
	}

	public ExplorerViewModel ViewModel { get; }

	private async void Page_Loaded(object sender, RoutedEventArgs args)
	{
		if (!_initialized)
		{
			_initialized = true;
			await ViewModel.InitializeAsync();
		}
	}

	private void ItemButton_Click(object sender, RoutedEventArgs args)
	{
		if (sender is Button { DataContext: ExplorerItemViewModel item })
		{
			ViewModel.OpenItemCommand.Execute(item);
		}
	}

	private void Breadcrumb_ItemClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args)
	{
		if (args.Item is BreadcrumbSegment segment)
		{
			ViewModel.NavigateToCommand.Execute(segment.FullPath);
		}
	}

	private void TogglePathEditor_Click(object sender, RoutedEventArgs args)
	{
		PathBreadcrumb.Visibility = Visibility.Collapsed;
		PathEditor.Text = ViewModel.CurrentPath;
		PathEditor.Visibility = Visibility.Visible;
		PathEditor.Focus(FocusState.Programmatic);
		PathEditor.SelectAll();
	}

	private void RefreshCancelButton_Click(object sender, RoutedEventArgs args)
	{
		if (ViewModel.IsScanning)
		{
			ViewModel.CancelScanCommand.Execute(null);
		}
		else
		{
			ViewModel.RefreshCommand.Execute(null);
		}
	}

	private void EditPath_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
	{
		TogglePathEditor_Click(sender, new RoutedEventArgs());
		args.Handled = true;
	}

	private void PathEditor_KeyDown(object sender, KeyRoutedEventArgs args)
	{
		if (args.Key == Windows.System.VirtualKey.Enter)
		{
			PathEditor.Visibility = Visibility.Collapsed;
			PathBreadcrumb.Visibility = Visibility.Visible;
			ViewModel.NavigateToCommand.Execute(PathEditor.Text);
			args.Handled = true;
		}
		else if (args.Key == Windows.System.VirtualKey.Escape)
		{
			PathEditor.Visibility = Visibility.Collapsed;
			PathBreadcrumb.Visibility = Visibility.Visible;
			args.Handled = true;
		}
	}
}
