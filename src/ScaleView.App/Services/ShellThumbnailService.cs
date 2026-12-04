using System.Collections.Generic;
using System.Diagnostics;
using Microsoft.UI.Dispatching;
using ScaleView.Core.Interop;
using Windows.Graphics.Imaging;
using Windows.Security.Cryptography;
using Microsoft.UI.Xaml.Media.Imaging;

namespace ScaleView.App.Services;

public sealed partial class ShellThumbnailService : IDisposable
{
	private const int CacheCapacity = 400;
	private readonly DispatcherQueue _dispatcherQueue;
	private readonly SemaphoreSlim _concurrency = new(4, 4);
	private readonly object _cacheLock = new();
	private readonly Dictionary<string, LinkedListNode<CacheEntry>> _cache = new(StringComparer.OrdinalIgnoreCase);
	private readonly LinkedList<CacheEntry> _leastRecentlyUsed = [];
	private bool _disposed;

	public ShellThumbnailService(DispatcherQueue dispatcherQueue)
	{
		_dispatcherQueue = dispatcherQueue ?? throw new ArgumentNullException(nameof(dispatcherQueue));
	}

	public async Task<SoftwareBitmapSource?> GetThumbnailAsync(string path, CancellationToken cancellationToken = default)
	{
		ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
		ArgumentException.ThrowIfNullOrWhiteSpace(path);
		cancellationToken.ThrowIfCancellationRequested();
		var normalizedPath = NormalizePath(path);
		if (TryGetCached(normalizedPath, out var cached))
		{
			return cached;
		}

		await _concurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			if (TryGetCached(normalizedPath, out cached))
			{
				return cached;
			}

			var pixelData = await Task.Run(() => ExtractPixels(normalizedPath, cancellationToken), cancellationToken).ConfigureAwait(false);
			if (pixelData is null)
			{
				Debug.WriteLine($"Shell thumbnail extraction returned no image for '{normalizedPath}'.");
				return null;
			}

			cancellationToken.ThrowIfCancellationRequested();
			var bitmap = await CreateBitmapOnUiThreadAsync(pixelData, cancellationToken).ConfigureAwait(false);
			cancellationToken.ThrowIfCancellationRequested();
			AddToCache(normalizedPath, bitmap);
			Debug.WriteLine($"Thumbnail bitmap created and cached for '{normalizedPath}' ({pixelData.Width}x{pixelData.Height}).");
			return bitmap;
		}
		finally
		{
			_concurrency.Release();
		}
	}

	public void Dispose()
	{
		if (Interlocked.Exchange(ref _disposed, true))
		{
			return;
		}
		lock (_cacheLock)
		{
			_cache.Clear();
			_leastRecentlyUsed.Clear();
		}
	}

	private static PixelData? ExtractPixels(string path, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		var bitmap = IntPtr.Zero;

		try
		{
			var extraction = NativeShellInterop.ExtractThumbnailWithResult(path, 256);
			bitmap = extraction.Bitmap;
			Debug.WriteLine($"sv_extract_thumbnail('{path}') returned SV_RESULT={extraction.Result}, HBITMAP=0x{bitmap.ToInt64():X}.");
			if (extraction.Result != 0)
			{
				Debug.WriteLine($"Shell image extraction failed for '{path}'; the item will use its fallback glyph.");
				return null;
			}
			if (bitmap == IntPtr.Zero)
			{
				throw new InvalidOperationException($"sv_extract_thumbnail returned SV_OK without an HBITMAP for '{path}'.");
			}

			if (cancellationToken.IsCancellationRequested)
			{
				return null;
			}

			var pixels = NativeShellInterop.ReadBitmapPixels(bitmap, out var width, out var height);
			Debug.WriteLine($"Read shell thumbnail pixels for '{path}': {width}x{height}, {pixels.Length} bytes.");
			if (width <= 0 || height <= 0 || pixels.Length != checked(width * height * 4))
			{
				throw new InvalidOperationException($"The shell returned invalid BGRA pixel data for '{path}'.");
			}

			var anyAlpha = false;
			for (var index = 3; index < pixels.Length; index += 4)
			{
				anyAlpha |= pixels[index] != 0;
			}

			if (!anyAlpha)
			{
				for (var index = 3; index < pixels.Length; index += 4)
				{
					pixels[index] = byte.MaxValue;
				}
			}

			if (cancellationToken.IsCancellationRequested)
			{
				return null;
			}

			return new PixelData(width, height, pixels);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			return null;
		}
		catch (Exception exception)
		{
			Debug.WriteLine($"Shell thumbnail extraction failed for '{path}': {exception}");
			throw;
		}
		finally
		{
			NativeShellInterop.FreeBitmap(bitmap);
		}
	}

	internal async Task RunOnUiThreadAsync(Action action, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(action);
		cancellationToken.ThrowIfCancellationRequested();
		if (_dispatcherQueue.HasThreadAccess)
		{
			action();
			return;
		}

		var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		using var registration = cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));
		if (!_dispatcherQueue.TryEnqueue(() =>
		{
			if (cancellationToken.IsCancellationRequested)
			{
				completion.TrySetCanceled(cancellationToken);
				return;
			}

			try
			{
				action();
				completion.TrySetResult();
			}
			catch (Exception exception)
			{
				completion.TrySetException(exception);
			}
		}))
		{
			throw new InvalidOperationException("The UI dispatcher is shutting down; the thumbnail cannot be applied.");
		}

		await completion.Task.ConfigureAwait(false);
	}

	private async Task<SoftwareBitmapSource> CreateBitmapOnUiThreadAsync(PixelData pixelData, CancellationToken cancellationToken)
	{
		if (_dispatcherQueue.HasThreadAccess)
		{
			cancellationToken.ThrowIfCancellationRequested();
			return await CreateBitmapAsync(pixelData);
		}

		var completion = new TaskCompletionSource<SoftwareBitmapSource>(TaskCreationOptions.RunContinuationsAsynchronously);
		using var registration = cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));
		if (!_dispatcherQueue.TryEnqueue(() =>
		{
			if (cancellationToken.IsCancellationRequested)
			{
				completion.TrySetCanceled(cancellationToken);
				return;
			}

			_ = CompleteBitmapCreationAsync();

			async Task CompleteBitmapCreationAsync()
			{
				try
				{
					completion.TrySetResult(await CreateBitmapAsync(pixelData));
				}
				catch (Exception exception)
				{
					completion.TrySetException(exception);
				}
			}
		}))
		{
			throw new InvalidOperationException("The UI dispatcher is shutting down; the thumbnail cannot be displayed.");
		}

		return await completion.Task.ConfigureAwait(false);
	}

	private static async Task<SoftwareBitmapSource> CreateBitmapAsync(PixelData pixelData)
	{
		if (pixelData.Width <= 0 || pixelData.Height <= 0 || pixelData.Pixels.Length != checked(pixelData.Width * pixelData.Height * 4))
		{
			throw new InvalidOperationException("Cannot create a SoftwareBitmap from invalid BGRA pixel data.");
		}

		var buffer = CryptographicBuffer.CreateFromByteArray(pixelData.Pixels);
		var bitmap = SoftwareBitmap.CreateCopyFromBuffer(
			buffer,
			BitmapPixelFormat.Bgra8,
			pixelData.Width,
			pixelData.Height,
			BitmapAlphaMode.Premultiplied);
		var source = new SoftwareBitmapSource();
		// WinUI can lock the bitmap later on its render worker, after this method returns.
		await source.SetBitmapAsync(bitmap);
		return source;
	}

	private bool TryGetCached(string path, out SoftwareBitmapSource bitmap)
	{
		lock (_cacheLock)
		{
			if (_cache.TryGetValue(path, out var node))
			{
				_leastRecentlyUsed.Remove(node);
				_leastRecentlyUsed.AddFirst(node);
				bitmap = node.Value.Bitmap;
				return true;
			}
		}

		bitmap = null!;
		return false;
	}

	private void AddToCache(string path, SoftwareBitmapSource bitmap)
	{
		lock (_cacheLock)
		{
			if (Volatile.Read(ref _disposed))
			{
				return;
			}

			if (_cache.TryGetValue(path, out var existing))
			{
				existing.Value = new CacheEntry(path, bitmap);
				_leastRecentlyUsed.Remove(existing);
				_leastRecentlyUsed.AddFirst(existing);
				return;
			}

			var node = _leastRecentlyUsed.AddFirst(new CacheEntry(path, bitmap));
			_cache.Add(path, node);
			if (_cache.Count > CacheCapacity)
			{
				var leastRecent = _leastRecentlyUsed.Last!;
				_leastRecentlyUsed.RemoveLast();
				_cache.Remove(leastRecent.Value.Path);
			}
		}
	}

	private static string NormalizePath(string path)
	{
		var fullPath = Path.GetFullPath(path);
		var root = Path.GetPathRoot(fullPath);
		return string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase)
			? fullPath
			: fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
	}

	private sealed record PixelData(int Width, int Height, byte[] Pixels);
	private sealed record CacheEntry(string Path, SoftwareBitmapSource Bitmap);
}
