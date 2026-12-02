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
		=> Calculate(size, minimumSize, maximumSize, IconScalingCurve.Standard);

	public static double Calculate(ulong size, ulong minimumSize, ulong maximumSize, IconScalingCurve curve)
	{
		if (!Enum.IsDefined(curve))
		{
			throw new ArgumentOutOfRangeException(nameof(curve));
		}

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
		normalizedScale = curve switch
		{
			IconScalingCurve.Aggressive => Math.Pow(normalizedScale, 0.65),
			IconScalingCurve.Subtle => Math.Pow(normalizedScale, 1.5),
			_ => normalizedScale
		};
		return MinimumIconSize + (normalizedScale * (MaximumIconSize - MinimumIconSize));
	}
}
