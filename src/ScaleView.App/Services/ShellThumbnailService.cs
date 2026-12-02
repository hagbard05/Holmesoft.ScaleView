using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media.Imaging;
using ScaleView.Core.Interop;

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

	public async Task<WriteableBitmap?> GetThumbnailAsync(string path, CancellationToken cancellationToken = default)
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
				return null;
			}

			cancellationToken.ThrowIfCancellationRequested();
			var bitmap = await CreateBitmapOnUiThreadAsync(pixelData, cancellationToken).ConfigureAwait(false);
			cancellationToken.ThrowIfCancellationRequested();
			AddToCache(normalizedPath, bitmap);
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

		// Directories don't have thumbnails; skip them gracefully
		if (Directory.Exists(path))
		{
			return null;
		}

		var bitmap = NativeShellInterop.ExtractThumbnail(path, 256);
		if (bitmap == IntPtr.Zero)
		{
			return null;
		}

		try
		{
			cancellationToken.ThrowIfCancellationRequested();
			var pixels = NativeShellInterop.ReadBitmapPixels(bitmap, out var width, out var height);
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

			cancellationToken.ThrowIfCancellationRequested();
			return new PixelData(width, height, pixels);
		}
		finally
		{
			NativeShellInterop.FreeBitmap(bitmap);
		}
	}

	private async Task<WriteableBitmap> CreateBitmapOnUiThreadAsync(PixelData pixelData, CancellationToken cancellationToken)
	{
		if (_dispatcherQueue.HasThreadAccess)
		{
			cancellationToken.ThrowIfCancellationRequested();
			return CreateBitmap(pixelData);
		}

		var completion = new TaskCompletionSource<WriteableBitmap>(TaskCreationOptions.RunContinuationsAsynchronously);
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
				completion.TrySetResult(CreateBitmap(pixelData));
			}
			catch (Exception exception)
			{
				completion.TrySetException(exception);
			}
		}))
		{
			throw new InvalidOperationException("The UI dispatcher is shutting down; the thumbnail cannot be displayed.");
		}

		return await completion.Task.ConfigureAwait(false);
	}

	private static WriteableBitmap CreateBitmap(PixelData pixelData)
	{
		if (pixelData.Width <= 0 || pixelData.Height <= 0 || pixelData.Pixels.Length != checked(pixelData.Width * pixelData.Height * 4))
		{
			throw new InvalidOperationException("Cannot create a WriteableBitmap from invalid BGRA pixel data.");
		}

		var bitmap = new WriteableBitmap(pixelData.Width, pixelData.Height);
		var buffer = (IBufferByteAccess)bitmap.PixelBuffer;
		buffer.GetBuffer(out var destination);
		Marshal.Copy(pixelData.Pixels, 0, destination, pixelData.Pixels.Length);
		bitmap.Invalidate();
		return bitmap;
	}

	private bool TryGetCached(string path, out WriteableBitmap bitmap)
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

	private void AddToCache(string path, WriteableBitmap bitmap)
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

	[ComImport]
	[Guid("905A0FEF-BC53-11DF-8C49-001E4FC686DA")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	private interface IBufferByteAccess
	{
		void GetBuffer(out IntPtr buffer);
	}

	private sealed record PixelData(int Width, int Height, byte[] Pixels);
	private sealed record CacheEntry(string Path, WriteableBitmap Bitmap);
}
