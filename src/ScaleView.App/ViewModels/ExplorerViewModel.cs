using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using ScaleView.Core.Models;
using ScaleView.Core.Services;

namespace ScaleView.App.ViewModels;

public sealed partial class ExplorerViewModel : ObservableObject
{
	private readonly DirectoryScannerService _scanner;
	private readonly DispatcherQueueTimer _scaleTimer;
	private readonly Dictionary<string, ExplorerItemViewModel> _itemsByPath = new(StringComparer.OrdinalIgnoreCase);
	private readonly Stack<string> _backHistory = [];
	private readonly Stack<string> _forwardHistory = [];
	private CancellationTokenSource? _scanCancellation;
	private bool _isNavigatingHistory;

	public ExplorerViewModel(DirectoryScannerService scanner, DispatcherQueue dispatcherQueue)
	{
		_scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
		ArgumentNullException.ThrowIfNull(dispatcherQueue);
		_scaleTimer = dispatcherQueue.CreateTimer();
		_scaleTimer.Interval = TimeSpan.FromMilliseconds(150);
		_scaleTimer.IsRepeating = false;
		_scaleTimer.Tick += (_, _) => RecalculateIconSizes();
		CurrentPath = string.Empty;
		SortBySize = true;
		UsePhysicalSizeOnDisk = true;
		TotalDirectorySizeFormatted = "0 B";
		ItemCountLabel = "0 items";
		ErrorMessage = string.Empty;
	}

	public ObservableCollection<ExplorerItemViewModel> Items { get; } = [];
	public ObservableCollection<BreadcrumbSegment> BreadcrumbSegments { get; } = [];
	public string SortModeLabel => SortBySize ? "Sort: Size" : "Sort: Name";
	public string SizeModeLabel => UsePhysicalSizeOnDisk ? "Physical size" : "Logical size";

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

		var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(item.FullPath);
		if (!await Windows.System.Launcher.LaunchFileAsync(file))
		{
			Process.Start(new ProcessStartInfo(item.FullPath) { UseShellExecute = true });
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
		_scanCancellation?.Dispose();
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

		try
		{
			await foreach (var node in _scanner.ScanDirectoryAsync(fullPath, recursive: true, cancellationToken))
			{
				if (cancellationToken.IsCancellationRequested)
				{
					break;
				}

				if (_itemsByPath.TryGetValue(node.FullPath, out var existing))
				{
					existing.UpdateNode(node);
					existing.UpdateSizeMode(UsePhysicalSizeOnDisk);
				}
				else
				{
					var item = new ExplorerItemViewModel(node);
					_itemsByPath.Add(node.FullPath, item);
					Items.Add(item);
				}

				ItemCountLabel = $"{Items.Count:N0} items";
				UpdateTotalSize();
				SortItems();
				ScheduleScaleRecalculation();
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
				IsScanning = false;
				RecalculateIconSizes();
				scanCancellation.Dispose();
				_scanCancellation = null;
			}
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
		_scaleTimer.Stop();
		if (Items.Count == 0)
		{
			return;
		}

		var sizes = Items.Select(item => item.GetSize(UsePhysicalSizeOnDisk)).ToArray();
		var minimum = sizes.Min();
		var maximum = sizes.Max();
		foreach (var item in Items)
		{
			item.ScaledSizePx = IconScaleCalculator.Calculate(item.GetSize(UsePhysicalSizeOnDisk), minimum, maximum);
		}
	}

	private void ScheduleScaleRecalculation()
	{
		_scaleTimer.Stop();
		_scaleTimer.Start();
	}

	private void SortItems()
	{
		var sorted = SortBySize
			? Items.OrderByDescending(item => item.GetSize(UsePhysicalSizeOnDisk)).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray()
			: Items.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();

		for (var index = 0; index < sorted.Length; index++)
		{
			var currentIndex = Items.IndexOf(sorted[index]);
			if (currentIndex != index)
			{
				Items.Move(currentIndex, index);
			}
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
