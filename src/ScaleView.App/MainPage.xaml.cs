using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using ScaleView.App.Services;
using ScaleView.App.ViewModels;
using ScaleView.Core.Interop;
using ScaleView.Core.Services;
using System.ComponentModel;
using System.Diagnostics;

namespace ScaleView.App;

public sealed partial class MainPage : Page
{
	private readonly ShellThumbnailService _thumbnailService;
	private readonly Dictionary<UIElement, RealizedThumbnail> _realizedThumbnails = [];
	private bool _initialized;

	public MainPage()
	{
		InitializeComponent();
		_thumbnailService = new ShellThumbnailService(DispatcherQueue);
		ViewModel = new ExplorerViewModel(new DirectoryScannerService(), DispatcherQueue);
		DataContext = ViewModel;
		Unloaded += Page_Unloaded;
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

	private async void ExplorerItemsRepeater_ElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
	{
		if (args.Element is not FrameworkElement { DataContext: ExplorerItemViewModel item })
		{
			return;
		}

		var cancellation = new CancellationTokenSource();
		PropertyChangedEventHandler handler = (_, eventArgs) =>
		{
			if (eventArgs.PropertyName == nameof(ExplorerItemViewModel.Thumbnail) &&
				FindVisualChild<Image>(args.Element) is { } image)
			{
				FadeInThumbnail(image);
			}
		};
		var realized = new RealizedThumbnail(item, cancellation, handler);
		_realizedThumbnails[args.Element] = realized;
		item.PropertyChanged += handler;
		try
		{
			await item.LoadThumbnailAsync(_thumbnailService, cancellation.Token);
		}
		catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
		{
		}
		catch (Exception exception)
		{
			Debug.WriteLine($"Thumbnail load failed for '{item.FullPath}': {exception}");
		}
	}

	private void ExplorerItemsRepeater_ElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
	{
		if (_realizedThumbnails.Remove(args.Element, out var realized))
		{
			realized.Item.PropertyChanged -= realized.PropertyChangedHandler;
			realized.Cancellation.Cancel();
			realized.Cancellation.Dispose();
		}
	}

	private void Item_RightTapped(object sender, RightTappedRoutedEventArgs args)
	{
		if (sender is not FrameworkElement { DataContext: ExplorerItemViewModel item } || XamlRoot is null)
		{
			return;
		}

		try
		{
			var mainWindow = ((App)Application.Current).MainWindow ?? throw new InvalidOperationException("The application window is unavailable.");
			var owner = WinRT.Interop.WindowNative.GetWindowHandle(mainWindow);
			var position = TransformToVisual(null).TransformPoint(args.GetPosition(this));
			var scale = XamlRoot.RasterizationScale;
			var screenPoint = NativeShellInterop.ClientToScreen(
				owner,
				checked((int)Math.Round(position.X * scale)),
				checked((int)Math.Round(position.Y * scale)));

			NativeShellInterop.ShowContextMenu(owner, item.FullPath, screenPoint.X, screenPoint.Y);
			args.Handled = true;
		}
		catch (Exception exception)
		{
			ViewModel.ErrorMessage = $"Unable to show the shell context menu: {exception.Message}";
		}
		finally
		{
			if (!File.Exists(item.FullPath) && !Directory.Exists(item.FullPath))
			{
				ViewModel.RefreshCommand.Execute(null);
			}
		}
	}

	private void Page_Unloaded(object sender, RoutedEventArgs args)
	{
		foreach (var (element, realized) in _realizedThumbnails.ToArray())
		{
			realized.Item.PropertyChanged -= realized.PropertyChangedHandler;
			realized.Cancellation.Cancel();
			realized.Cancellation.Dispose();
			_realizedThumbnails.Remove(element);
		}

		_thumbnailService.Dispose();
	}

	private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
	{
		for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
		{
			var child = VisualTreeHelper.GetChild(parent, index);
			if (child is T match)
			{
				return match;
			}

			if (FindVisualChild<T>(child) is { } descendant)
			{
				return descendant;
			}
		}

		return null;
	}

	private static void FadeInThumbnail(Image image)
	{
		image.Opacity = 0;
		var animation = new DoubleAnimation
		{
			From = 0,
			To = 1,
			Duration = new Duration(TimeSpan.FromMilliseconds(220))
		};
		Storyboard.SetTarget(animation, image);
		Storyboard.SetTargetProperty(animation, "Opacity");
		var storyboard = new Storyboard();
		storyboard.Children.Add(animation);
		storyboard.Begin();
	}

	private sealed record RealizedThumbnail(ExplorerItemViewModel Item, CancellationTokenSource Cancellation, PropertyChangedEventHandler PropertyChangedHandler);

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
