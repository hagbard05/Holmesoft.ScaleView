using System.Globalization;
using System.Diagnostics;
using Microsoft.UI.Xaml.Media;
using ScaleView.App.Services;
using ScaleView.Core.Models;
using ScaleView.Core.Services;

namespace ScaleView.App.ViewModels;

public sealed class ExplorerItemViewModel : CommunityToolkit.Mvvm.ComponentModel.ObservableObject, ISizableItem
{
	private FileSystemNode _node;
	private double _scaledSizePx = IconScaleCalculator.MinimumIconSize;

	public ExplorerItemViewModel(FileSystemNode node)
	{
		_node = node ?? throw new ArgumentNullException(nameof(node));
	}

	public string Name => _node.Name;
	public string FullPath => _node.FullPath;
	public bool IsDirectory => _node.IsDirectory;
	public bool IsCloudPlaceholder => _node.IsCloudPlaceholder;
	public bool IsPhysicalSizeKnown => _node.IsPhysicalSizeKnown;
	public bool IsScanComplete => _node.IsScanComplete;
	public ulong LogicalSize => _node.LogicalSize;
	public ulong PhysicalSizeOnDisk => _node.PhysicalSizeOnDisk;
	public ulong ChildCount => _node.ChildCount;
	public string Glyph => IsDirectory ? "\uE8B7" : "\uE8A5";
	public double CardWidth => Math.Max(176.0, ScaledSizePx);
	public double ScaledSizePx
	{
		get => _scaledSizePx;
		internal set
		{
			if (SetProperty(ref _scaledSizePx, Math.Clamp(value, IconScaleCalculator.MinimumIconSize, IconScaleCalculator.MaximumIconSize)))
			{
				OnPropertyChanged(nameof(CardWidth));
			}
		}
	}

	public string FormattedSize => FormatSize(_usePhysicalSizeOnDisk ? PhysicalSizeOnDisk : LogicalSize);
	public string TooltipText => string.Join(Environment.NewLine,
		Name,
		$"Logical size: {LogicalSize.ToString("N0", CultureInfo.InvariantCulture)} bytes",
		$"Physical size: {(IsPhysicalSizeKnown ? $"{PhysicalSizeOnDisk.ToString("N0", CultureInfo.InvariantCulture)} bytes" : "unknown")}",
		$"Scan: {(IsScanComplete ? "complete" : "incomplete; some content could not be read")}",
		FullPath);
	public string ChildCountLabel => IsDirectory ? $"{ChildCount:N0} items" : string.Empty;
	private string _mediaCompositionLabel = string.Empty;
	public string MediaCompositionLabel
	{
		get => _mediaCompositionLabel;
		private set
		{
			if (SetProperty(ref _mediaCompositionLabel, value))
			{
				OnPropertyChanged(nameof(HasMediaComposition));
			}
		}
	}
	public bool HasMediaComposition => !string.IsNullOrWhiteSpace(MediaCompositionLabel);
	public ImageSource? Thumbnail
	{
		get => _thumbnail;
		private set
		{
			if (SetProperty(ref _thumbnail, value))
			{
				OnPropertyChanged(nameof(HasThumbnail));
				OnPropertyChanged(nameof(ShowFallbackGlyph));
				OnPropertyChanged(nameof(ThumbnailOpacity));
			}
		}
	}
	public bool HasThumbnail => Thumbnail is not null;
	public bool ShowFallbackGlyph => !HasThumbnail;
	public double ThumbnailOpacity => HasThumbnail ? 1 : 0;

	private ImageSource? _thumbnail;
	private bool _usePhysicalSizeOnDisk = true;

	public async Task LoadThumbnailAsync(ShellThumbnailService thumbnailService, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(thumbnailService);
		cancellationToken.ThrowIfCancellationRequested();
		var thumbnail = await thumbnailService.GetThumbnailAsync(FullPath, cancellationToken);
		if (cancellationToken.IsCancellationRequested)
		{
			return;
		}

		if (thumbnail is not null)
		{
			await thumbnailService.RunOnUiThreadAsync(() =>
			{
				Thumbnail = thumbnail;
				Debug.WriteLine($"Applied Thumbnail/HasThumbnail notifications for '{FullPath}' on UI thread {Environment.CurrentManagedThreadId}.");
			}, cancellationToken);
		}
	}

	internal void UpdateNode(FileSystemNode node)
	{
		_node = node ?? throw new ArgumentNullException(nameof(node));
		OnPropertyChanged(nameof(Name));
		OnPropertyChanged(nameof(FullPath));
		OnPropertyChanged(nameof(IsDirectory));
		OnPropertyChanged(nameof(IsCloudPlaceholder));
		OnPropertyChanged(nameof(IsPhysicalSizeKnown));
		OnPropertyChanged(nameof(IsScanComplete));
		OnPropertyChanged(nameof(LogicalSize));
		OnPropertyChanged(nameof(TooltipText));
		OnPropertyChanged(nameof(PhysicalSizeOnDisk));
		OnPropertyChanged(nameof(ChildCount));
		OnPropertyChanged(nameof(Glyph));
		OnPropertyChanged(nameof(FormattedSize));
		OnPropertyChanged(nameof(ChildCountLabel));
	}

	internal ulong GetSize(bool usePhysicalSizeOnDisk) => usePhysicalSizeOnDisk ? PhysicalSizeOnDisk : LogicalSize;

	internal void UpdateMediaComposition(string? mediaComposition)
	{
		MediaCompositionLabel = mediaComposition ?? string.Empty;
	}

	internal void UpdateSizeMode(bool usePhysicalSizeOnDisk)
	{
		_usePhysicalSizeOnDisk = usePhysicalSizeOnDisk;
		OnPropertyChanged(nameof(FormattedSize));
	}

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
