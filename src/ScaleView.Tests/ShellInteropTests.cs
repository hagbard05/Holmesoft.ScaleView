using ScaleView.Core.Interop;

namespace ScaleView.Tests;

public sealed class ShellInteropTests
{
	[Fact]
	public void ShellThumbnailCanBeExtractedReadAndReleased()
	{
		var path = Path.Combine(Path.GetTempPath(), $"ScaleView-{Guid.NewGuid():N}.txt");
		File.WriteAllText(path, "Shell thumbnail smoke test");
		var bitmap = IntPtr.Zero;

		try
		{
			bitmap = NativeShellInterop.ExtractThumbnail(path, 256);
			Assert.NotEqual(IntPtr.Zero, bitmap);

			var pixels = NativeShellInterop.ReadBitmapPixels(bitmap, out var width, out var height);

			Assert.True(width > 0);
			Assert.True(height > 0);
			Assert.Equal(checked(width * height * 4), pixels.Length);
		}
		finally
		{
			NativeShellInterop.FreeBitmap(bitmap);
			File.Delete(path);
		}
	}
}
