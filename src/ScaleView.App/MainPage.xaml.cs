using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using ScaleView.App.Services;
using ScaleView.App.ViewModels;
using ScaleView.Core.Interop;
using ScaleView.Core.Services;
using System.Collections.Specialized;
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
		ViewModel.Items.CollectionChanged += Items_CollectionChanged;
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

	private void ExplorerItemsRepeater_ElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
	{
		if (args.Element is FrameworkElement { DataContext: ExplorerItemViewModel item })
		{
			StartThumbnailLoad(args.Element, item);
		}
	}

	private void ExplorerItemsRepeater_ElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
	{
		StopThumbnailLoad(args.Element);
	}

	private void Items_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs args)
	{
		if (args.NewItems is null)
		{
			return;
		}

		foreach (ExplorerItemViewModel item in args.NewItems)
		{
			var index = ViewModel.Items.IndexOf(item);
			if (index >= 0 && ExplorerItemsRepeater.TryGetElement(index) is { } element)
			{
				StartThumbnailLoad(element, item);
			}
		}
	}

	private void StartThumbnailLoad(UIElement element, ExplorerItemViewModel item)
	{
		if (item.HasThumbnail)
		{
			return;
		}

		if (_realizedThumbnails.TryGetValue(element, out var current) && ReferenceEquals(current.Item, item))
		{
			return;
		}

		StopThumbnailLoad(element);
		var cancellation = new CancellationTokenSource();
		PropertyChangedEventHandler handler = (_, eventArgs) =>
		{
			if (eventArgs.PropertyName == nameof(ExplorerItemViewModel.Thumbnail) &&
				FindVisualChild<Image>(element) is { } image)
			{
				FadeInThumbnail(image);
			}
		};
		_realizedThumbnails[element] = new RealizedThumbnail(item, cancellation, handler);
		item.PropertyChanged += handler;
		_ = LoadThumbnailAsync(item, cancellation);
	}

	private async Task LoadThumbnailAsync(ExplorerItemViewModel item, CancellationTokenSource cancellation)
	{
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
			ViewModel.ErrorMessage = $"Thumbnail failed for '{item.Name}': {exception.Message}";
		}
	}

	private void StopThumbnailLoad(UIElement element)
	{
		if (_realizedThumbnails.Remove(element, out var realized))
		{
			realized.Item.PropertyChanged -= realized.PropertyChangedHandler;
			realized.Cancellation.Cancel();
			realized.Cancellation.Dispose();
		}
	}

	private async void Item_RightTapped(object sender, RightTappedRoutedEventArgs args)
	{
		if (sender is not FrameworkElement { DataContext: ExplorerItemViewModel item } || XamlRoot is null)
		{
			return;
		}

		args.Handled = true;
		try
		{
			var mainWindow = ((App)Application.Current).MainWindow ?? throw new InvalidOperationException("The application window is unavailable.");
			var owner = WinRT.Interop.WindowNative.GetWindowHandle(mainWindow);
			var position = args.GetPosition(null);
			var scale = XamlRoot.RasterizationScale;
			var screenPoint = NativeShellInterop.ClientToScreen(
				owner,
				checked((int)Math.Round(position.X * scale)),
				checked((int)Math.Round(position.Y * scale)));

			await Task.Run(() => NativeShellInterop.ShowContextMenu(owner, item.FullPath, screenPoint.X, screenPoint.Y));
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
