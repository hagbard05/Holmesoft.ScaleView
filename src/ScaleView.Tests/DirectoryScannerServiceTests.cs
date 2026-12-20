using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ScaleView.Core.Interop;
using ScaleView.Core.Services;

namespace ScaleView.Tests;

public sealed class DirectoryScannerServiceTests
{
	[Fact]
	public async Task ScanDirectoryAsyncReportsNestedLogicalPhysicalSizesAndChildCounts()
	{
		using var temporaryDirectory = new TemporaryDirectory("ScaleViewScan_");
		var root = temporaryDirectory.Path;
		var folderA = Directory.CreateDirectory(Path.Combine(root, "FolderA"));
		var folderB = Directory.CreateDirectory(Path.Combine(folderA.FullName, "FolderB"));
		WriteSizedFile(Path.Combine(root, "root.bin"), 4096);
		WriteSizedFile(Path.Combine(folderA.FullName, "first.bin"), 4096);
		WriteSizedFile(Path.Combine(folderA.FullName, "second.bin"), 8192);
		WriteSizedFile(Path.Combine(folderB.FullName, "nested.bin"), 4096);

		var scanner = new DirectoryScannerService();
		var nodes = new List<ScaleView.Core.Models.FileSystemNode>();
		await foreach (var node in scanner.ScanDirectoryAsync(root))
		{
			nodes.Add(node);
		}

		var rootFile = Assert.Single(nodes, node => node.Name == "root.bin");
		var folderNode = Assert.Single(nodes, node => node.Name == "FolderA");
		Assert.Equal(4096UL, rootFile.LogicalSize);
		Assert.Equal(4096UL, rootFile.PhysicalSizeOnDisk);
		Assert.Equal(0UL, rootFile.ChildCount);

		Assert.True(folderNode.IsDirectory);
		Assert.Equal(16384UL, folderNode.LogicalSize);
		Assert.Equal(16384UL, folderNode.PhysicalSizeOnDisk);
		Assert.Equal(3UL, folderNode.ChildCount);

		var nestedNodes = new List<ScaleView.Core.Models.FileSystemNode>();
		await foreach (var node in scanner.ScanDirectoryAsync(folderA.FullName))
		{
			nestedNodes.Add(node);
		}

		var nestedFolder = Assert.Single(nestedNodes, node => node.Name == "FolderB");
		Assert.Equal(4096UL, nestedFolder.LogicalSize);
		Assert.Equal(4096UL, nestedFolder.PhysicalSizeOnDisk);
		Assert.Equal(1UL, nestedFolder.ChildCount);
	}

	[Fact]
	public async Task DescendantFileScanFindsNestedFilesWithoutEmittingDirectories()
	{
		using var temporaryDirectory = new TemporaryDirectory("ScaleViewMedia_");
		var nested = Directory.CreateDirectory(Path.Combine(temporaryDirectory.Path, "folder", "nested"));
		WriteSizedFile(Path.Combine(temporaryDirectory.Path, "root.jpg"), 10);
		WriteSizedFile(Path.Combine(nested.FullName, "movie.mp4"), 80);

		var files = new List<ScaleView.Core.Models.FileSystemNode>();
		await foreach (var file in new DirectoryScannerService().ScanDescendantFilesAsync(temporaryDirectory.Path))
		{
			files.Add(file);
		}

		Assert.Equal(2, files.Count);
		Assert.Contains(files, file => file.Name == "root.jpg" && file.LogicalSize == 10);
		Assert.Contains(files, file => file.Name == "movie.mp4" && file.LogicalSize == 80);
		Assert.All(files, file =>
		{
			Assert.False(file.IsDirectory);
			Assert.False(file.IsPhysicalSizeKnown);
		});
	}

	[Fact]
	public async Task FirstScanCachesMediaForUnvisitedSubfoldersAndRemovesDeletedFiles()
	{
		using var temporaryDirectory = new TemporaryDirectory("ScaleViewMediaCache_");
		using var databaseDirectory = new TemporaryDirectory("ScaleViewMediaDb_");
		var folder = Directory.CreateDirectory(Path.Combine(temporaryDirectory.Path, "folder"));
		var nested = Directory.CreateDirectory(Path.Combine(folder.FullName, "nested"));
		var movie = Path.Combine(nested.FullName, "movie.mp4");
		WriteSizedFile(movie, 80);
		WriteSizedFile(Path.Combine(folder.FullName, "photo.jpg"), 20);
		var scanner = new DirectoryScannerService();
		var cache = new StorageCacheService(Path.Combine(databaseDirectory.Path, "cache.db"));
		var nodes = new List<ScaleView.Core.Models.FileSystemNode>();
		await foreach (var node in scanner.ScanDirectoryAsync(temporaryDirectory.Path))
		{
			nodes.Add(node);
		}
		try
		{
			await cache.ReplaceScanAsync(temporaryDirectory.Path, nodes, scanner.ScanDescendantFilesAsync(temporaryDirectory.Path));
			Assert.Equal("80% Video", Assert.Single(await cache.TryGetCachedChildrenAsync(temporaryDirectory.Path)).MediaComposition);
			Assert.Empty(await cache.TryGetCachedChildrenAsync(folder.FullName));
			File.Delete(movie);
			await cache.ReplaceScanAsync(temporaryDirectory.Path, nodes, scanner.ScanDescendantFilesAsync(temporaryDirectory.Path));
			Assert.Equal("100% Image", await cache.GetMediaCompositionAsync(folder.FullName));
		}
		finally
		{
			Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
		}
	}

	[Fact]
	public async Task NonRecursiveScanMarksDirectoryPhysicalSizeAsUnknown()
	{
		using var temporaryDirectory = new TemporaryDirectory("ScaleViewNonRecursive_");
		var childDirectory = Directory.CreateDirectory(Path.Combine(temporaryDirectory.Path, "Child"));
		WriteSizedFile(Path.Combine(childDirectory.FullName, "item.bin"), 4096);

		var scanner = new DirectoryScannerService();
		var nodes = new List<ScaleView.Core.Models.FileSystemNode>();
		await foreach (var node in scanner.ScanDirectoryAsync(temporaryDirectory.Path, recursive: false))
		{
			nodes.Add(node);
		}

		var childNode = Assert.Single(nodes);
		Assert.Equal("Child", childNode.Name);
		Assert.Equal(0UL, childNode.PhysicalSizeOnDisk);
		Assert.False(childNode.IsPhysicalSizeKnown);
	}

	[Fact]
	public void NativeScanReturnsCancelledWhenCallbackCancelsTheSession()
	{
		using var temporaryDirectory = new TemporaryDirectory("ScaleViewNativeCancel_");
		WriteSizedFile(Path.Combine(temporaryDirectory.Path, "item.bin"), 4096);
		using var session = NativeBridge.CreateSession();
		var callbackState = new CancellationCallbackState(session);
		var callbackHandle = GCHandle.Alloc(callbackState);

		try
		{
			NativeResult result;
			unsafe
			{
				result = NativeBridge.sv_scan_directory(
					session,
					temporaryDirectory.Path,
					recursive: true,
					&CancelScanFromCallback,
					GCHandle.ToIntPtr(callbackHandle));
			}

			Assert.Equal(NativeResult.Cancelled, result);
			Assert.Null(callbackState.Error);
		}
		finally
		{
			callbackHandle.Free();
		}
	}

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
	private static unsafe void CancelScanFromCallback(NativeScanEntry* entry, IntPtr userData)
	{
		if (entry is null || userData == IntPtr.Zero)
		{
			return;
		}

		var state = (CancellationCallbackState?)GCHandle.FromIntPtr(userData).Target;
		if (state is null)
		{
			return;
		}

		try
		{
			var result = NativeBridge.sv_cancel_scan(state.Session);
			if (result != NativeResult.Success)
			{
				state.Error = new InvalidOperationException($"Scan cancellation failed with status {result}.");
			}
		}
		catch (Exception exception)
		{
			state.Error = exception;
		}
	}

	[Fact]
	public async Task ScanDirectoryAsyncStopsWhenCancellationTokenIsCancelled()
	{
		using var temporaryDirectory = new TemporaryDirectory("ScaleViewCancel_");
		for (var index = 0; index < 256; index++)
		{
			WriteSizedFile(Path.Combine(temporaryDirectory.Path, $"item-{index:D4}.bin"), 4096);
		}

		using var cancellationSource = new CancellationTokenSource();
		var scanner = new DirectoryScannerService();
		var receivedEntry = false;

		await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
		{
			await foreach (var _ in scanner.ScanDirectoryAsync(
				temporaryDirectory.Path,
				recursive: true,
				cancellationSource.Token))
			{
				receivedEntry = true;
				cancellationSource.Cancel();
			}
		});

		Assert.True(receivedEntry);
	}

	private static void WriteSizedFile(string path, int length) =>
		File.WriteAllBytes(path, new byte[length]);

	private sealed class CancellationCallbackState(NativeSessionHandle session)
	{
		internal NativeSessionHandle Session { get; } = session;
		internal Exception? Error;
	}

	private sealed class TemporaryDirectory(string prefix) : IDisposable
	{
		private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory(prefix);

		internal string Path => directory.FullName;

		public void Dispose() => directory.Delete(recursive: true);
	}
}
