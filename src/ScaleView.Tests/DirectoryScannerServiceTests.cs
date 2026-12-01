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
