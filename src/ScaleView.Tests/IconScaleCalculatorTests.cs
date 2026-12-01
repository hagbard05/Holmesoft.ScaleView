using ScaleView.Core.Models;
using ScaleView.Core.Services;

namespace ScaleView.Tests;

public sealed class IconScaleCalculatorTests
{
	[Fact]
	public void EmptyDirectoryUsesMinimumSize()
	{
		var node = CreateNode(0);

		var result = IconScaleCalculator.Calculate(node, Array.Empty<FileSystemNode>());

		Assert.Equal(IconScaleCalculator.MinimumIconSize, result);
	}

	[Fact]
	public void ZeroByteItemsUseMinimumSize()
	{
		var nodes = new[] { CreateNode(0), CreateNode(0) };

		var result = IconScaleCalculator.Calculate(nodes[0], nodes);

		Assert.Equal(IconScaleCalculator.MinimumIconSize, result);
	}

	[Fact]
	public void SingleNonEmptyItemUsesMaximumSize()
	{
		var node = CreateNode(4096);

		var result = IconScaleCalculator.Calculate(node, new[] { node });

		Assert.Equal(IconScaleCalculator.MaximumIconSize, result);
	}

	[Fact]
	public void EqualNonzeroSizesUseMaximumSize()
	{
		var nodes = new[] { CreateNode(1024), CreateNode(1024) };

		var result = IconScaleCalculator.Calculate(nodes[0], nodes);

		Assert.Equal(IconScaleCalculator.MaximumIconSize, result);
	}

	[Fact]
	public void MultiGigabyteSpreadMapsMinimumAndMaximumToBounds()
	{
		const ulong minimumBytes = 0;
		const ulong middleBytes = 512UL * 1024 * 1024;
		const ulong maximumBytes = 8UL * 1024 * 1024 * 1024;

		var minimum = IconScaleCalculator.Calculate(minimumBytes, minimumBytes, maximumBytes);
		var middle = IconScaleCalculator.Calculate(middleBytes, minimumBytes, maximumBytes);
		var maximum = IconScaleCalculator.Calculate(maximumBytes, minimumBytes, maximumBytes);

		Assert.Equal(IconScaleCalculator.MinimumIconSize, minimum);
		Assert.InRange(middle, IconScaleCalculator.MinimumIconSize, IconScaleCalculator.MaximumIconSize);
		Assert.True(middle > minimum);
		Assert.True(middle < maximum);
		Assert.Equal(IconScaleCalculator.MaximumIconSize, maximum);
	}

	private static FileSystemNode CreateNode(ulong size) =>
		new("C:\\item", "item", size, size, false, false, 0);
}
