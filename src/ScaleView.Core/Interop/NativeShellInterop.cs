namespace ScaleView.Core.Interop;

public static class NativeShellInterop
{
	public static IntPtr ExtractThumbnail(string itemPath, int sizePx)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(itemPath);
		var (result, bitmap) = ExtractThumbnailWithResult(itemPath, sizePx);
		EnsureSuccess((NativeResult)result, $"Native shell thumbnail extraction for '{itemPath}'");
		if (bitmap == IntPtr.Zero)
		{
			throw new InvalidOperationException("Native shell thumbnail extraction succeeded without returning a bitmap.");
		}

		return bitmap;
	}

	public static (int Result, IntPtr Bitmap) ExtractThumbnailWithResult(string itemPath, int sizePx)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(itemPath);
		var result = NativeBridge.sv_extract_thumbnail(itemPath, sizePx, out var bitmap);
		return ((int)result, bitmap);
	}

	public static void FreeBitmap(IntPtr bitmap)
	{
		if (bitmap != IntPtr.Zero)
		{
			NativeBridge.sv_free_bitmap(bitmap);
		}
	}

	public static void ShowContextMenu(IntPtr ownerHwnd, string itemPath, int screenX, int screenY)
	{
		ArgumentNullException.ThrowIfNull(itemPath);
		EnsureSuccess(NativeBridge.sv_show_context_menu(ownerHwnd, itemPath, screenX, screenY), "Native shell context menu");
	}

	public static int ShowContextMenuWithResult(IntPtr ownerHwnd, string itemPath, int screenX, int screenY)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(itemPath);
		return (int)NativeBridge.sv_show_context_menu(ownerHwnd, itemPath, screenX, screenY);
	}

	public static byte[] ReadBitmapPixels(IntPtr bitmap, out int width, out int height) =>
		NativeBridge.ReadBitmapPixels(bitmap, out width, out height);

	public static (int X, int Y) ClientToScreen(IntPtr ownerHwnd, int x, int y) =>
		NativeBridge.ClientToScreen(ownerHwnd, x, y);

	private static void EnsureSuccess(NativeResult result, string operation)
	{
		if (result != NativeResult.Success)
		{
			throw new InvalidOperationException($"{operation} failed with native status {result}.");
		}
	}
}
