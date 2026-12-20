using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using ScaleView.Core.Interop;
using ScaleView.Core.Models;

namespace ScaleView.Core.Services;

public sealed class DirectoryScannerService
{
	private const int ChannelCapacity = 128;

	public IAsyncEnumerable<FileSystemNode> ScanDirectoryAsync(
		string path,
		bool recursive = true,
		CancellationToken ct = default)
		=> ScanAsync(path, recursive, descendantFiles: false, ct);

	public IAsyncEnumerable<FileSystemNode> ScanDescendantFilesAsync(string path, CancellationToken ct = default) =>
		ScanAsync(path, recursive: true, descendantFiles: true, ct);

	private async IAsyncEnumerable<FileSystemNode> ScanAsync(
		string path, bool recursive, bool descendantFiles, [EnumeratorCancellation] CancellationToken ct)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(path);
		ct.ThrowIfCancellationRequested();

		var fullPath = Path.GetFullPath(path);
		using var session = NativeBridge.CreateSession();
		var channel = Channel.CreateBounded<FileSystemNode>(new BoundedChannelOptions(ChannelCapacity)
		{
			FullMode = BoundedChannelFullMode.Wait,
			SingleReader = true,
			SingleWriter = false
		});
		var callbackState = new CallbackState(channel.Writer, session, ct);
		using var cancellationRegistration = ct.Register(
			static state => CancelSession((CallbackState)state!),
			callbackState);

		var scanTask = Task.Run(
			() => RunNativeScan(session, fullPath, recursive, descendantFiles, callbackState),
			CancellationToken.None);

		try
		{
			await foreach (var node in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
			{
				yield return node;
			}

			await scanTask.ConfigureAwait(false);
		}
		finally
		{
			channel.Writer.TryComplete();
			if (!scanTask.IsCompleted)
			{
				CancelSession(callbackState);
			}

			await scanTask.ConfigureAwait(false);
		}
	}

	private static NativeResult RunNativeScan(
		NativeSessionHandle session,
		string fullPath,
		bool recursive,
		bool descendantFiles,
		CallbackState callbackState)
	{
		NativeResult result;
		var callbackHandle = GCHandle.Alloc(callbackState);
		try
		{
			unsafe
			{
				result = descendantFiles
					? NativeBridge.sv_scan_descendant_files(session, fullPath, &OnNativeScanEntry, GCHandle.ToIntPtr(callbackHandle))
					: NativeBridge.sv_scan_directory(session, fullPath, recursive, &OnNativeScanEntry, GCHandle.ToIntPtr(callbackHandle));
			}
		}
		catch (Exception exception)
		{
			callbackState.Writer.TryComplete(exception);
			return NativeResult.Failure;
		}
		finally
		{
			callbackHandle.Free();
		}

		if (Volatile.Read(ref callbackState.CallbackException) is { } callbackException)
		{
			callbackState.Writer.TryComplete(callbackException);
		}
		else if (result == NativeResult.Success)
		{
			callbackState.Writer.TryComplete();
		}
		else if (result == NativeResult.Cancelled)
		{
			callbackState.Writer.TryComplete(new OperationCanceledException(callbackState.CancellationToken));
		}
		else
		{
			callbackState.Writer.TryComplete(new InvalidOperationException(
				$"Native directory scan failed with status {result}."));
		}

		return result;
	}

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
	private static unsafe void OnNativeScanEntry(NativeScanEntry* entry, IntPtr userData)
	{
		CallbackState? state = null;
		try
		{
			if (userData == IntPtr.Zero || entry is null)
			{
				return;
			}

			state = (CallbackState?)GCHandle.FromIntPtr(userData).Target;
			if (state is null)
			{
				return;
			}

			var path = Marshal.PtrToStringUni((IntPtr)entry->FullPath);
			var name = Marshal.PtrToStringUni((IntPtr)entry->Name);
			if (path is null || name is null)
			{
				throw new InvalidOperationException("The native scanner returned a null path or name.");
			}

			var flags = (NativeItemFlags)entry->Flags;
			var node = new FileSystemNode(
				path,
				name,
				entry->LogicalSize,
				entry->PhysicalSizeOnDisk,
				(flags & NativeItemFlags.Directory) != 0,
				(flags & NativeItemFlags.CloudPlaceholder) != 0,
				entry->ChildCount)
			{
				IsPhysicalSizeKnown = (flags & NativeItemFlags.PhysicalSizeUnknown) == 0,
				IsScanComplete = (flags & NativeItemFlags.ScanIncomplete) == 0
			};

			var write = state.Writer.WriteAsync(node, state.CancellationToken);
			if (!write.IsCompletedSuccessfully)
			{
				write.AsTask().GetAwaiter().GetResult();
			}
		}
		catch (Exception exception)
		{
			if (state is not null)
			{
				Interlocked.CompareExchange(ref state.CallbackException, exception, null);
				CancelSession(state);
			}
		}
	}

	private static void CancelSession(CallbackState state)
	{
		try
		{
			var result = NativeBridge.sv_cancel_scan(state.Session);
			if (result != NativeResult.Success)
			{
				Interlocked.CompareExchange(
					ref state.CallbackException,
					new InvalidOperationException($"Native scan cancellation failed with status {result}."),
					null);
			}
		}
		catch (Exception exception)
		{
			Interlocked.CompareExchange(ref state.CallbackException, exception, null);
		}
	}

	private sealed class CallbackState(
		ChannelWriter<FileSystemNode> writer,
		NativeSessionHandle session,
		CancellationToken cancellationToken)
	{
		internal ChannelWriter<FileSystemNode> Writer { get; } = writer;
		internal NativeSessionHandle Session { get; } = session;
		internal CancellationToken CancellationToken { get; } = cancellationToken;
		internal Exception? CallbackException;
	}
}
