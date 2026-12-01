using ScaleView.Core.Models;

namespace ScaleView.Core.Services;

public static class IconScaleCalculator
{
	public const double MinimumIconSize = 48.0;
	public const double MaximumIconSize = 256.0;

	public static double Calculate(FileSystemNode node, IReadOnlyCollection<FileSystemNode> directoryNodes)
	{
		ArgumentNullException.ThrowIfNull(node);
		ArgumentNullException.ThrowIfNull(directoryNodes);

		if (directoryNodes.Count == 0)
		{
			return MinimumIconSize;
		}

		var minimumSize = directoryNodes.Min(item => item.PhysicalSizeOnDisk);
		var maximumSize = directoryNodes.Max(item => item.PhysicalSizeOnDisk);
		return Calculate(node.PhysicalSizeOnDisk, minimumSize, maximumSize);
	}

	public static double Calculate(ulong size, ulong minimumSize, ulong maximumSize)
	{
		if (maximumSize <= minimumSize)
		{
			return maximumSize == 0 ? MinimumIconSize : MaximumIconSize;
		}

		if (size <= minimumSize)
		{
			return MinimumIconSize;
		}

		if (size >= maximumSize)
		{
			return MaximumIconSize;
		}

		var minimumLog = Math.Log(1.0 + minimumSize);
		var maximumLog = Math.Log(1.0 + maximumSize);
		var sizeLog = Math.Log(1.0 + size);
		var normalizedScale = (sizeLog - minimumLog) / (maximumLog - minimumLog);
		return MinimumIconSize + (normalizedScale * (MaximumIconSize - MinimumIconSize));
	}
}
