namespace ScaleView.Core.Models;

public sealed record FileSystemNode(
	string Path,
	string Name,
	ulong LogicalSize,
	ulong PhysicalSizeOnDisk,
	bool IsDirectory,
	bool IsCloudPlaceholder,
	ulong ChildCount)
{
	public string FullPath => Path;
	public bool IsPhysicalSizeKnown { get; init; } = true;
	public bool IsScanComplete { get; init; } = true;
}
