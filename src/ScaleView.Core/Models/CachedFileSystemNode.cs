namespace ScaleView.Core.Models;

public sealed record CachedFileSystemNode(
	FileSystemNode Node,
	string MediaCategory,
	string? MediaComposition);
