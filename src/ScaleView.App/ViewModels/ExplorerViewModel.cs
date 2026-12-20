using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using ScaleView.Core.Interop;
using ScaleView.Core.Models;
using ScaleView.Core.Services;

namespace ScaleView.App.ViewModels;

public sealed partial class ExplorerViewModel : ObservableObject
{
	private readonly DirectoryScannerService _scanner;
	private readonly StorageCacheService _storageCache;
	private readonly ILicenseService _licenseService;
	private readonly DispatcherQueue _dispatcherQueue;
	private readonly DispatcherQueueTimer _scaleTimer;
	private readonly Dictionary<string, ExplorerItemViewModel> _itemsByPath = new(StringComparer.OrdinalIgnoreCase);
	private readonly Stack<string> _backHistory = [];
	private readonly Stack<string> _forwardHistory = [];
	private CancellationTokenSource? _scanCancellation;
	private bool _isNavigatingHistory;

	public ExplorerViewModel(
		DirectoryScannerService scanner,
		DispatcherQueue dispatcherQueue,
		StorageCacheService storageCache,
		ILicenseService licenseService)
	{
		_scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
		ArgumentNullException.ThrowIfNull(dispatcherQueue);
		_dispatcherQueue = dispatcherQueue;
		_storageCache = storageCache ?? throw new ArgumentNullException(nameof(storageCache));
		_licenseService = licenseService ?? throw new ArgumentNullException(nameof(licenseService));
		_licenseService.LicenseChanged += LicenseService_LicenseChanged;
		_scaleTimer = dispatcherQueue.CreateTimer();
		_scaleTimer.Interval = TimeSpan.FromMilliseconds(150);
		_scaleTimer.IsRepeating = false;
		_scaleTimer.Tick += (_, _) =>
		{
			RecalculateIconSizes();
			UpdateTotalSize();
			ItemCountLabel = $"{Items.Count:N0} items";
		};
		CurrentPath = string.Empty;
		SortBySize = true;
		UsePhysicalSizeOnDisk = true;
		TotalDirectorySizeFormatted = "0 B";
		ItemCountLabel = "0 items";
		ErrorMessage = string.Empty;
	}

	public ExplorerItemCollection Items { get; } = [];
	public ObservableCollection<BreadcrumbSegment> BreadcrumbSegments { get; } = [];
	public event EventHandler? ItemSizesChanged;
	public string SortModeLabel => SortBySize ? "Sort: Size" : "Sort: Name";
	public string SizeModeLabel => UsePhysicalSizeOnDisk ? "Physical size" : "Logical size";
	public bool IsProUnlocked => _licenseService.IsProUnlocked;
	public bool IsFreeTier => !IsProUnlocked;
	public string LicenseTierLabel => IsProUnlocked ? "Pro" : "Free";
#if DEBUG
	public bool IsDebugBuild => true;
#else
	public bool IsDebugBuild => false;
#endif
	public bool DebugForcePro
	{
		get => _licenseService.DebugForcePro;
		set
		{
			if (_licenseService.DebugForcePro != value)
			{
				_licenseService.DebugForcePro = value;
				OnPropertyChanged();
			}
		}
	}
	public string ScalingCurveLabel => $"Scaling: {ScalingCurve}";

	private IconScalingCurve _scalingCurve = IconScalingCurve.Standard;
	public IconScalingCurve ScalingCurve
	{
		get => _scalingCurve;
		set
		{
			if (SetProperty(ref _scalingCurve, value))
			{
				OnScalingCurveChanged(value);
			}
		}
	}

	[ObservableProperty]
	public partial string CurrentPath { get; set; }

	[ObservableProperty]
	public partial bool SortBySize { get; set; }

	[ObservableProperty]
	public partial bool UsePhysicalSizeOnDisk { get; set; }

	[ObservableProperty]
	public partial bool IsScanning { get; set; }

	[ObservableProperty]
	public partial string TotalDirectorySizeFormatted { get; set; }

	[ObservableProperty]
	public partial string ItemCountLabel { get; set; }

	[ObservableProperty]
	public partial string ErrorMessage { get; set; }

	[ObservableProperty]
	public partial bool CanGoBack { get; set; }

	[ObservableProperty]
	public partial bool CanGoForward { get; set; }

	partial void OnSortBySizeChanged(bool value)
	{
		OnPropertyChanged(nameof(SortModeLabel));
		SortItems();
	}

	private void OnScalingCurveChanged(IconScalingCurve value)
	{
		if (!IsProUnlocked && value != IconScalingCurve.Standard)
		{
			ScalingCurve = IconScalingCurve.Standard;
			return;
		}

		OnPropertyChanged(nameof(ScalingCurveLabel));
		RecalculateIconSizes();
	}

	partial void OnUsePhysicalSizeOnDiskChanged(bool value)
	{
		OnPropertyChanged(nameof(SizeModeLabel));
		foreach (var item in Items)
		{
			item.UpdateSizeMode(value);
		}
		UpdateTotalSize();
		ScheduleScaleRecalculation();
		SortItems();
	}

	public Task<bool> PurchaseProAsync() => _licenseService.PurchaseProAsync();

	[RelayCommand]
	private async Task NavigateToAsync(string path)
	{
		await NavigateToPathAsync(path, addHistory: true);
	}

	[RelayCommand]
	private async Task OpenItemAsync(ExplorerItemViewModel? item)
	{
		if (item is null)
		{
			return;
		}

		if (item.IsDirectory)
		{
			await NavigateToPathAsync(item.FullPath, addHistory: true);
			return;
		}

		var launchPath = NormalizeItemPath(item.FullPath);
		try
		{
			var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(launchPath);
			if (await Windows.System.Launcher.LaunchFileAsync(file))
			{
				return;
			}
		}
		catch (Exception exception) when (exception is not OperationCanceledException)
		{
			Debug.WriteLine($"WinRT could not launch '{launchPath}'; trying the Windows shell: {exception}");
		}

		try
		{
			Process.Start(new ProcessStartInfo(launchPath) { UseShellExecute = true });
		}
		catch (Exception exception)
		{
			ErrorMessage = $"Unable to open '{item.Name}': {exception.Message}";
		}
	}

	[RelayCommand]
	private async Task GoBackAsync()
	{
		if (_backHistory.Count == 0)
		{
			return;
		}

		_isNavigatingHistory = true;
		try
		{
			var previous = _backHistory.Pop();
			_forwardHistory.Push(CurrentPath);
			UpdateHistoryCommands();
			await NavigateToPathAsync(previous, addHistory: false);
		}
		finally
		{
			_isNavigatingHistory = false;
		}
	}

	[RelayCommand]
	private async Task GoForwardAsync()
	{
		if (_forwardHistory.Count == 0)
		{
			return;
		}

		_isNavigatingHistory = true;
		try
		{
			var next = _forwardHistory.Pop();
			_backHistory.Push(CurrentPath);
			UpdateHistoryCommands();
			await NavigateToPathAsync(next, addHistory: false);
		}
		finally
		{
			_isNavigatingHistory = false;
		}
	}

	[RelayCommand]
	private async Task GoUpAsync()
	{
		if (string.IsNullOrEmpty(CurrentPath))
		{
			return;
		}

		var parent = Directory.GetParent(CurrentPath)?.FullName;
		if (parent is not null)
		{
			await NavigateToPathAsync(parent, addHistory: true);
		}
	}

	[RelayCommand]
	private async Task RefreshAsync()
	{
		if (!string.IsNullOrEmpty(CurrentPath))
		{
			await NavigateToPathAsync(CurrentPath, addHistory: false);
		}
	}

	[RelayCommand]
	private void CancelScan() => _scanCancellation?.Cancel();

	[RelayCommand]
	private void ToggleSort() => SortBySize = !SortBySize;

	[RelayCommand]
	private void ToggleSizeMode() => UsePhysicalSizeOnDisk = !UsePhysicalSizeOnDisk;

	public async Task InitializeAsync()
	{
		var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
		var startPath = Directory.Exists(pictures) ? pictures : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		await NavigateToPathAsync(startPath, addHistory: false);
	}

	private async Task NavigateToPathAsync(string path, bool addHistory)
	{
		string fullPath;
		try
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(path);
			fullPath = Path.GetFullPath(path);
		}
		catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
		{
			ErrorMessage = $"Invalid folder path: {exception.Message}";
			return;
		}

		if (!Directory.Exists(fullPath))
		{
			ErrorMessage = $"The folder does not exist or is unavailable: {fullPath}";
			return;
		}

		_scanCancellation?.Cancel();
		var scanCancellation = new CancellationTokenSource();
		_scanCancellation = scanCancellation;
		var cancellationToken = scanCancellation.Token;
		if (addHistory && !_isNavigatingHistory && !string.IsNullOrEmpty(CurrentPath) &&
			!string.Equals(CurrentPath, fullPath, StringComparison.OrdinalIgnoreCase))
		{
			_backHistory.Push(CurrentPath);
			_forwardHistory.Clear();
		}

		CurrentPath = fullPath;
		UpdateHistoryCommands();
		UpdateBreadcrumbs(fullPath);
		ErrorMessage = string.Empty;
		IsScanning = true;
		Items.Clear();
		_itemsByPath.Clear();
		TotalDirectorySizeFormatted = "0 B";
		ItemCountLabel = "0 items";
		ScheduleScaleRecalculation();
		var itemsFinalized = false;

		try
		{
			if (IsProUnlocked)
			{
				try
				{
					var cachedNodes = await _storageCache.TryGetCachedChildrenAsync(fullPath, cancellationToken);
					foreach (var cached in cachedNodes)
					{
						var item = new ExplorerItemViewModel(cached.Node);
						item.UpdateSizeMode(UsePhysicalSizeOnDisk);
						item.UpdateMediaComposition(cached.MediaComposition);
						_itemsByPath[NormalizeItemPath(cached.Node.FullPath)] = item;
						Items.Add(item);
					}
					UpdateTotalSize();
					ItemCountLabel = $"{Items.Count:N0} items";
					SortItems();
					ScheduleScaleRecalculation();

					if (TryGetDriveLetter(fullPath, out var driveLetter))
					{
						var cacheIsCurrent = await _storageCache.SyncVolumeDeltasAsync(driveLetter, fullPath, cancellationToken);
						if (!cacheIsCurrent)
						{
							Items.Clear();
							_itemsByPath.Clear();
							TotalDirectorySizeFormatted = "0 B";
							ItemCountLabel = "0 items";
						}
					}
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					throw;
				}
				catch (Exception exception)
				{
					Debug.WriteLine($"Pro cache verification failed for '{fullPath}': {exception}");
					ErrorMessage = $"Pro cache unavailable; refreshing from disk: {exception.Message}";
				}
			}

			var cacheScan = IsProUnlocked;
			var scannedNodes = cacheScan ? new Dictionary<string, FileSystemNode>(StringComparer.OrdinalIgnoreCase) : null;
			var scanCheckpoint = cacheScan && TryGetDriveLetter(fullPath, out var scanDriveLetter)
				? await _storageCache.QueryVolumeCheckpointAsync(scanDriveLetter, cancellationToken)
				: null;
			var scanCompleted = false;
			var scanIncomplete = false;
			await foreach (var node in _scanner.ScanDirectoryAsync(fullPath, recursive: true, cancellationToken))
			{
				if (cancellationToken.IsCancellationRequested)
				{
					break;
				}

				var itemPath = NormalizeItemPath(node.FullPath);
				scanIncomplete |= !node.IsScanComplete;
				if (scannedNodes is not null)
				{
					scannedNodes[itemPath] = node;
				}

				if (_itemsByPath.TryGetValue(itemPath, out var existing))
				{
					existing.UpdateNode(node);
					existing.UpdateSizeMode(UsePhysicalSizeOnDisk);
				}
				else
				{
					var item = new ExplorerItemViewModel(node);
					item.UpdateSizeMode(UsePhysicalSizeOnDisk);
					_itemsByPath.Add(itemPath, item);
					Items.Add(item);
				}

				ScheduleScaleRecalculation();
			}
			scanCompleted = !cancellationToken.IsCancellationRequested;
			_scaleTimer.Stop();
			ItemCountLabel = $"{Items.Count:N0} items";
			UpdateTotalSize();
			RecalculateIconSizes();
			SortItems();
			itemsFinalized = true;
			if (scanCompleted && scanIncomplete)
			{
				ErrorMessage = "Some content could not be read; folder sizes may be incomplete. An elevated run may provide broader access, but Windows can still protect some system data.";
			}

			if (IsProUnlocked && scanCompleted && !scanIncomplete && scannedNodes is not null)
			{
				try
				{
					var scanNodes = scannedNodes.Values.ToArray();
					var compositions = await Task.Run(async () =>
					{
						await _storageCache.ReplaceScanAsync(fullPath, scanNodes,
							_scanner.ScanDescendantFilesAsync(fullPath, cancellationToken), cancellationToken);
						var results = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
						foreach (var node in scanNodes.Where(node => node.IsDirectory))
						{
							results[node.FullPath] = await _storageCache.GetMediaCompositionAsync(node.FullPath, cancellationToken);
						}
						if (scanCheckpoint is { } checkpoint)
						{
							await _storageCache.SaveVolumeCheckpointAsync(checkpoint, cancellationToken);
						}
						return results;
					}, cancellationToken);
					cancellationToken.ThrowIfCancellationRequested();
					if (IsProUnlocked)
					{
						foreach (var item in Items.Where(item => item.IsDirectory))
						{
							if (compositions.TryGetValue(item.FullPath, out var composition))
							{
								item.UpdateMediaComposition(composition);
							}
						}
					}
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
				}
				catch (Exception exception)
				{
					Debug.WriteLine($"Could not update Pro cache for '{fullPath}': {exception}");
					ErrorMessage = $"The live scan completed, but the Pro cache could not be updated: {exception.Message}";
				}
			}
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
		}
		catch (Exception exception)
		{
			ErrorMessage = $"Unable to scan '{fullPath}': {exception.Message}";
		}
		finally
		{
			if (ReferenceEquals(_scanCancellation, scanCancellation))
			{
				_scaleTimer.Stop();
				if (!itemsFinalized)
				{
					ItemCountLabel = $"{Items.Count:N0} items";
					UpdateTotalSize();
					SortItems();
				}

				IsScanning = false;
				RecalculateIconSizes();
				_scanCancellation = null;
			}
			scanCancellation.Dispose();
		}
	}

	private void UpdateBreadcrumbs(string path)
	{
		BreadcrumbSegments.Clear();
		var root = Path.GetPathRoot(path) ?? path;
		var current = root;
		BreadcrumbSegments.Add(new BreadcrumbSegment(root, root));
		foreach (var segment in path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
		{
			current = Path.Combine(current, segment);
			BreadcrumbSegments.Add(new BreadcrumbSegment(segment, current));
		}
	}

	private void UpdateTotalSize()
	{
		ulong total = 0;
		foreach (var item in Items)
		{
			total = SaturatingAdd(total, item.GetSize(UsePhysicalSizeOnDisk));
		}

		TotalDirectorySizeFormatted = FormatSize(total);
	}

	private void RecalculateIconSizes()
	{
		if (Items.Count == 0)
		{
			return;
		}

		var minimum = ulong.MaxValue;
		ulong maximum = 0;
		foreach (var item in Items)
		{
			var size = item.GetSize(UsePhysicalSizeOnDisk);
			minimum = Math.Min(minimum, size);
			maximum = Math.Max(maximum, size);
		}

		var sizesChanged = false;
		var curve = IsProUnlocked ? ScalingCurve : IconScalingCurve.Standard;
		foreach (var item in Items)
		{
			var scaledSize = IconScaleCalculator.Calculate(item.GetSize(UsePhysicalSizeOnDisk), minimum, maximum, curve);
			if (item.ScaledSizePx != scaledSize)
			{
				item.ScaledSizePx = scaledSize;
				sizesChanged = true;
			}
		}

		if (sizesChanged)
		{
			ItemSizesChanged?.Invoke(this, EventArgs.Empty);
		}
	}

	private void LicenseService_LicenseChanged(object? sender, EventArgs args)
	{
		void UpdateLicenseBindings()
		{
			OnPropertyChanged(nameof(IsProUnlocked));
			OnPropertyChanged(nameof(IsFreeTier));
			OnPropertyChanged(nameof(LicenseTierLabel));
			OnPropertyChanged(nameof(DebugForcePro));
			if (!IsProUnlocked)
			{
				ScalingCurve = IconScalingCurve.Standard;
				foreach (var item in Items)
				{
					item.UpdateMediaComposition(null);
				}
			}
			else if (!string.IsNullOrEmpty(CurrentPath))
			{
				_ = NavigateToPathAsync(CurrentPath, addHistory: false);
			}
			RecalculateIconSizes();
		}

		if (_dispatcherQueue.HasThreadAccess)
		{
			UpdateLicenseBindings();
		}
		else if (!_dispatcherQueue.TryEnqueue(UpdateLicenseBindings))
		{
			Debug.WriteLine("Could not apply a license change because the UI dispatcher is unavailable.");
		}
	}

	private static bool TryGetDriveLetter(string path, out char driveLetter)
	{
		var root = Path.GetPathRoot(NormalizeItemPath(path));
		if (root is { Length: >= 2 } && root[1] == ':')
		{
			driveLetter = root[0];
			return true;
		}

		driveLetter = default;
		return false;
	}

	private static string NormalizeItemPath(string path)
	{
		const string uncPrefix = "\\\\?\\UNC\\";
		const string extendedPrefix = "\\\\?\\";
		if (path.StartsWith(uncPrefix, StringComparison.OrdinalIgnoreCase))
		{
			return "\\\\" + path[uncPrefix.Length..];
		}
		return path.StartsWith(extendedPrefix, StringComparison.OrdinalIgnoreCase) ? path[extendedPrefix.Length..] : path;
	}

	private void ScheduleScaleRecalculation()
	{
		if (!_scaleTimer.IsRunning)
		{
			_scaleTimer.Start();
		}
	}

	private void SortItems()
	{
		var sorted = SortBySize
			? Items.OrderByDescending(item => item.GetSize(UsePhysicalSizeOnDisk)).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray()
			: Items.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();

		if (!Items.SequenceEqual(sorted))
		{
			Items.ReplaceAll(sorted);
		}
	}

	private void UpdateHistoryCommands()
	{
		CanGoBack = _backHistory.Count > 0;
		CanGoForward = _forwardHistory.Count > 0;
		GoBackCommand.NotifyCanExecuteChanged();
		GoForwardCommand.NotifyCanExecuteChanged();
	}

	private static ulong SaturatingAdd(ulong left, ulong right) => ulong.MaxValue - left < right ? ulong.MaxValue : left + right;

	private static string FormatSize(ulong size)
	{
		string[] units = ["B", "KB", "MB", "GB", "TB"];
		double value = size;
		var unit = 0;
		while (value >= 1024 && unit < units.Length - 1)
		{
			value /= 1024;
			unit++;
		}

		return unit == 0 ? $"{value:N0} {units[unit]}" : $"{value:N1} {units[unit]}";
	}
}
