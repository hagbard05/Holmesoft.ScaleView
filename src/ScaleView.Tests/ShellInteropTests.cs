using ScaleView.Core.Interop;

namespace ScaleView.Tests;

public sealed class ShellInteropTests
{
	[Fact]
	public void ThumbnailExtractionDoesNotHideNativeFailure()
	{
		var missingPath = Path.Combine(Path.GetTempPath(), $"ScaleView-missing-{Guid.NewGuid():N}.txt");

		var exception = Assert.Throws<InvalidOperationException>(() => NativeShellInterop.ExtractThumbnail(missingPath, 256));

		Assert.Contains("status", exception.Message, StringComparison.OrdinalIgnoreCase);
	}

	[Fact]
	public void ShellThumbnailCanBeExtractedReadAndReleased()
	{
		var path = Path.Combine(Path.GetTempPath(), $"ScaleView-{Guid.NewGuid():N}.txt");
		File.WriteAllText(path, "Shell thumbnail smoke test");
		var bitmap = IntPtr.Zero;

		try
		{
			var result = NativeBridge.sv_extract_thumbnail(path, 256, out bitmap);
			Assert.Equal(NativeResult.Success, result);
			Assert.NotEqual(IntPtr.Zero, bitmap);

			var pixels = NativeShellInterop.ReadBitmapPixels(bitmap, out var width, out var height);

			Assert.True(width > 0);
			Assert.True(height > 0);
			Assert.Equal(checked(width * height * 4), pixels.Length);
			Assert.Contains(pixels, pixel => pixel != 0);
			Assert.Contains(pixels.Where((_, index) => index % 4 == 3), alpha => alpha != 0);
		}
		finally
		{
			NativeShellInterop.FreeBitmap(bitmap);
			File.Delete(path);
		}
	}

	[Fact]
	public void ShellFolderThumbnailAcceptsExtendedLengthPath()
	{
		var folder = Path.Combine(Path.GetTempPath(), $"ScaleView-folder-{Guid.NewGuid():N}");
		Directory.CreateDirectory(folder);
		File.WriteAllText(Path.Combine(folder, "child.txt"), "Folder shell icon test");
		var extendedPath = $"\\\\?\\{folder}";
		var bitmap = IntPtr.Zero;

		try
		{
			var result = NativeBridge.sv_extract_thumbnail(extendedPath, 256, out bitmap);

			Assert.Equal(NativeResult.Success, result);
			Assert.NotEqual(IntPtr.Zero, bitmap);
		}
		finally
		{
			NativeShellInterop.FreeBitmap(bitmap);
			Directory.Delete(folder, recursive: true);
		}
	}
}
