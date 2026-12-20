using System.Runtime.InteropServices;
using ScaleView.Core.Interop;

namespace ScaleView.Tests;

public sealed partial class ShellInteropTests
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
			for (var index = 0; index < pixels.Length; index += 4)
			{
				Assert.True(pixels[index] <= pixels[index + 3]);
				Assert.True(pixels[index + 1] <= pixels[index + 3]);
				Assert.True(pixels[index + 2] <= pixels[index + 3]);
			}
		}
		finally
		{
			NativeShellInterop.FreeBitmap(bitmap);
			File.Delete(path);
		}
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void ReadBitmapPixelsReturnsTopDownBgraForEitherDibOrientation(bool topDown)
	{
		var info = new BitmapInfo
		{
			Header = new BitmapInfoHeader
			{
				Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
				Width = 2,
				Height = topDown ? -2 : 2,
				Planes = 1,
				BitCount = 32
			}
		};
		var bitmap = CreateDibSection(IntPtr.Zero, ref info, 0, out var bits, IntPtr.Zero, 0);
		Assert.NotEqual(IntPtr.Zero, bitmap);
		try
		{
			byte[] topRow = [1, 2, 3, 255, 4, 5, 6, 128];
			byte[] bottomRow = [7, 8, 9, 255, 10, 11, 12, 64];
			var expected = topRow.Concat(bottomRow).ToArray();
			var stored = topDown ? expected : bottomRow.Concat(topRow).ToArray();
			Marshal.Copy(stored, 0, bits, stored.Length);

			var actual = NativeShellInterop.ReadBitmapPixels(bitmap, out var width, out var height);

			Assert.Equal(2, width);
			Assert.Equal(2, height);
			Assert.Equal(expected, actual);
		}
		finally
		{
			Assert.True(DeleteObject(bitmap));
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

	[LibraryImport("gdi32.dll", EntryPoint = "CreateDIBSection")]
	private static partial IntPtr CreateDibSection(IntPtr dc, ref BitmapInfo info, uint usage, out IntPtr bits, IntPtr section, uint offset);

	[LibraryImport("gdi32.dll")]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static partial bool DeleteObject(IntPtr handle);

	[StructLayout(LayoutKind.Sequential)]
	private struct BitmapInfoHeader
	{
		internal uint Size;
		internal int Width;
		internal int Height;
		internal ushort Planes;
		internal ushort BitCount;
		internal uint Compression;
		internal uint SizeImage;
		internal int XPelsPerMeter;
		internal int YPelsPerMeter;
		internal uint ClrUsed;
		internal uint ClrImportant;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct BitmapInfo
	{
		internal BitmapInfoHeader Header;
		internal uint Color;
	}
}
