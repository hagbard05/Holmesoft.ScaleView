using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using ScaleView.App.Services;
using ScaleView.App.ViewModels;
using ScaleView.Core.Interop;
using ScaleView.Core.Services;
using System.Reflection;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;

namespace ScaleView.App;

public sealed partial class MainPage : Page
{
	private readonly ShellThumbnailService _thumbnailService;
	private readonly StorageCacheService _storageCache;
	private readonly LicenseService _licenseService;
	private readonly Dictionary<UIElement, RealizedThumbnail> _realizedThumbnails = [];
	private bool _initialized;

	public MainPage()
	{
		InitializeComponent();
		_thumbnailService = new ShellThumbnailService(DispatcherQueue);
		_storageCache = new StorageCacheService();
		var proStoreId = typeof(App).Assembly
			.GetCustomAttributes<AssemblyMetadataAttribute>()
			.FirstOrDefault(attribute => attribute.Key == "ScaleView.ProStoreId")?.Value;
		_licenseService = new LicenseService(proStoreId);
		ViewModel = new ExplorerViewModel(new DirectoryScannerService(), DispatcherQueue, _storageCache, _licenseService);
		ViewModel.ItemSizesChanged += ViewModel_ItemSizesChanged;
		DataContext = ViewModel;
		ViewModel.Items.CollectionChanged += Items_CollectionChanged;
		Unloaded += Page_Unloaded;
		Loaded += Page_Loaded;
	}

	public ExplorerViewModel ViewModel { get; }

	private void ViewModel_ItemSizesChanged(object? sender, EventArgs args)
	{
		ExplorerItemsRepeater.InvalidateMeasure();
	}

	private async void Page_Loaded(object sender, RoutedEventArgs args)
	{
		if (!_initialized)
		{
			_initialized = true;
			var window = ((App)Application.Current).MainWindow ?? throw new InvalidOperationException("The application window is unavailable.");
			var windowHandle = WinRT.Interop.WindowNative.GetWindowHandle(window);
			await _licenseService.InitializeAsync(windowHandle);
			if (_licenseService.LastError is { Length: > 0 } licenseError)
			{
				Debug.WriteLine(licenseError);
			}
			await ViewModel.InitializeAsync();
		}
	}

	private async void UpgradePro_Click(object sender, RoutedEventArgs args)
	{
		try
		{
			if (!await ViewModel.PurchaseProAsync())
			{
				ViewModel.ErrorMessage = _licenseService.LastError ?? "The Pro purchase could not be completed.";
			}
		}
		catch (Exception exception)
		{
			ViewModel.ErrorMessage = $"The Pro purchase could not be completed: {exception.Message}";
		}
	}

	private void ScalingCurve_Checked(object sender, RoutedEventArgs args)
	{
		if (DataContext is ExplorerViewModel viewModel &&
			sender is RadioButton { Tag: string value } &&
			Enum.TryParse<IconScalingCurve>(value, out var curve))
		{
			viewModel.ScalingCurve = curve;
		}
	}

	private void ItemButton_Click(object sender, RoutedEventArgs args)
	{
		if (FindExplorerItem(sender) is { } item)
		{
			ViewModel.OpenItemCommand.Execute(item);
		}
		else
		{
			Debug.WriteLine($"ItemButton_Click could not resolve an ExplorerItemViewModel for {sender.GetType().FullName}.");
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
		var elementIndex = sender.GetElementIndex(args.Element);
		if (elementIndex >= 0 && elementIndex < ViewModel.Items.Count)
		{
			var item = ViewModel.Items[elementIndex];
			Debug.WriteLine($"ItemsRepeater.ElementPrepared: '{item.FullPath}' (HasThumbnail={item.HasThumbnail}).");
			StartThumbnailLoad(args.Element, item);
		}
		else
		{
			Debug.WriteLine($"ItemsRepeater.ElementPrepared could not map element {args.Element.GetType().FullName} to an item (index={elementIndex}, itemCount={ViewModel.Items.Count}).");
		}
	}

	private void ExplorerItemsRepeater_ElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
	{
		StopThumbnailLoad(args.Element);
	}

	private void Items_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs args)
	{
		if (args.Action != NotifyCollectionChangedAction.Add || args.NewItems is null || args.NewStartingIndex < 0)
		{
			return;
		}

		for (var offset = 0; offset < args.NewItems.Count; offset++)
		{
			if (args.NewItems[offset] is ExplorerItemViewModel item &&
				ExplorerItemsRepeater.TryGetElement(args.NewStartingIndex + offset) is { } element)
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
		var realized = new RealizedThumbnail(item, cancellation, handler);
		_realizedThumbnails[element] = realized;
		item.PropertyChanged += handler;
		_ = LoadThumbnailAsync(realized);
	}

	private async Task LoadThumbnailAsync(RealizedThumbnail realized)
	{
		try
		{
			await realized.Item.LoadThumbnailAsync(_thumbnailService, realized.Cancellation.Token);
		}
		catch (OperationCanceledException) when (realized.Cancellation.IsCancellationRequested)
		{
		}
		catch (Exception exception)
		{
			Debug.WriteLine($"Thumbnail load failed for '{realized.Item.FullPath}': {exception}");
			ViewModel.ErrorMessage = $"Thumbnail failed for '{realized.Item.Name}': {exception.Message}";
		}
		finally
		{
			realized.DisposeCancellation();
		}
	}

	private void StopThumbnailLoad(UIElement element)
	{
		if (_realizedThumbnails.Remove(element, out var realized))
		{
			realized.Item.PropertyChanged -= realized.PropertyChangedHandler;
			realized.Cancel();
		}
	}

	private async void OnItemRightTapped(object sender, RightTappedRoutedEventArgs args)
	{
		var item = FindExplorerItem(sender) ?? FindExplorerItem(args.OriginalSource);
		Debug.WriteLine($"OnItemRightTapped: ExplorerItemViewModel found={item is not null}; sender={sender?.GetType().FullName ?? "<null>"}; originalSource={args.OriginalSource?.GetType().FullName ?? "<null>"}.");
		if (item is null || XamlRoot is null)
		{
			Debug.WriteLine($"OnItemRightTapped stopped: itemFound={item is not null}, XamlRootAvailable={XamlRoot is not null}.");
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
			Debug.WriteLine($"OnItemRightTapped: item='{item.FullPath}', scale={scale}, screen=({screenPoint.X},{screenPoint.Y}).");

			var result = await Task.Run(() => NativeShellInterop.ShowContextMenuWithResult(owner, item.FullPath, screenPoint.X, screenPoint.Y));
			Debug.WriteLine($"sv_show_context_menu('{item.FullPath}') returned SV_RESULT={result}.");
			if (result != 0)
			{
				throw new InvalidOperationException($"sv_show_context_menu returned SV_RESULT {result}.");
			}
		}
		catch (Exception exception)
		{
			Debug.WriteLine($"OnItemRightTapped failed for '{item.FullPath}': {exception}");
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

	private ExplorerItemViewModel? FindExplorerItem(object? source)
	{
		for (var element = source as DependencyObject; element is not null; element = VisualTreeHelper.GetParent(element))
		{
			if (element is FrameworkElement { DataContext: ExplorerItemViewModel item })
			{
				return item;
			}

			if (element is UIElement uiElement)
			{
				var index = ExplorerItemsRepeater.GetElementIndex(uiElement);
				if (index >= 0 && index < ViewModel.Items.Count)
				{
					return ViewModel.Items[index];
				}
			}
		}

		return null;
	}

	private void Page_Unloaded(object sender, RoutedEventArgs args)
	{
		foreach (var (element, realized) in _realizedThumbnails.ToArray())
		{
			realized.Item.PropertyChanged -= realized.PropertyChangedHandler;
			realized.Cancel();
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

	private sealed class RealizedThumbnail(
		ExplorerItemViewModel item,
		CancellationTokenSource cancellation,
		PropertyChangedEventHandler propertyChangedHandler)
	{
		private readonly object _cancellationLock = new();
		private bool _disposed;

		public ExplorerItemViewModel Item { get; } = item;
		public CancellationTokenSource Cancellation { get; } = cancellation;
		public PropertyChangedEventHandler PropertyChangedHandler { get; } = propertyChangedHandler;

		public void Cancel()
		{
			lock (_cancellationLock)
			{
				if (!_disposed)
				{
					Cancellation.Cancel();
				}
			}
		}

		public void DisposeCancellation()
		{
			lock (_cancellationLock)
			{
				if (!_disposed)
				{
					_disposed = true;
					Cancellation.Dispose();
				}
			}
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
