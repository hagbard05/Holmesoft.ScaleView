using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ScaleView.Core.Interop;

internal enum NativeResult : int
{
	Success = 0,
	InvalidArgument = 1,
	AccessDenied = 2,
	NotSupported = 3,
	Cancelled = 4,
	Failure = 5
}

[Flags]
internal enum NativeItemFlags : uint
{
	None = 0,
	Directory = 1u << 0,
	Hidden = 1u << 1,
	System = 1u << 2,
	CloudPlaceholder = 1u << 3,
	ReparsePoint = 1u << 4,
	PhysicalSizeUnknown = 1u << 5
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeScanEntry
{
	internal char* FullPath;
	internal char* Name;
	internal ulong LogicalSize;
	internal ulong PhysicalSizeOnDisk;
	internal uint Flags;
	internal ulong ChildCount;
}

internal static partial class NativeBridge
{
	private const string LibraryName = "ScaleView.Core.Native.dll";

	[LibraryImport(LibraryName, EntryPoint = "sv_create_session")]
	[UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
	private static partial NativeResult CreateSessionNative(out IntPtr session);

	[LibraryImport(LibraryName, EntryPoint = "sv_destroy_session")]
	[UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
	internal static partial NativeResult sv_destroy_session(IntPtr session);

	[LibraryImport(LibraryName, EntryPoint = "sv_get_engine_version")]
	[UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
	internal static partial NativeResult sv_get_engine_version(out uint major, out uint minor, out uint patch);

	[LibraryImport(LibraryName, EntryPoint = "sv_scan_directory", StringMarshalling = StringMarshalling.Utf16)]
	[UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
	internal static unsafe partial NativeResult sv_scan_directory(
		NativeSessionHandle session,
		string rootPath,
		[MarshalAs(UnmanagedType.I1)] bool recursive,
		delegate* unmanaged[Stdcall]<NativeScanEntry*, IntPtr, void> callback,
		IntPtr userData);

	[LibraryImport(LibraryName, EntryPoint = "sv_cancel_scan")]
	[UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
	internal static partial NativeResult sv_cancel_scan(NativeSessionHandle session);

	[LibraryImport(LibraryName, EntryPoint = "sv_extract_thumbnail", StringMarshalling = StringMarshalling.Utf16)]
	[UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
	internal static partial NativeResult sv_extract_thumbnail(string itemPath, int sizePx, out IntPtr hBitmap);

	[LibraryImport(LibraryName, EntryPoint = "sv_free_bitmap")]
	[UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
	internal static partial void sv_free_bitmap(IntPtr hBitmap);

	[LibraryImport(LibraryName, EntryPoint = "sv_show_context_menu", StringMarshalling = StringMarshalling.Utf16)]
	[UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
	internal static partial NativeResult sv_show_context_menu(IntPtr ownerHwnd, string itemPath, int screenX, int screenY);

	internal static NativeSessionHandle CreateSession()
	{
		var result = CreateSessionNative(out var session);
		if (result != NativeResult.Success)
		{
			throw new InvalidOperationException($"Native session creation failed with status {result}.");
		}

		if (session == IntPtr.Zero)
		{
			throw new InvalidOperationException("Native session creation succeeded without returning a session handle.");
		}

		return new NativeSessionHandle(session);
	}
}

internal sealed class NativeSessionHandle : SafeHandleZeroOrMinusOneIsInvalid
{
	internal NativeSessionHandle(IntPtr handle)
		: base(ownsHandle: true)
	{
		SetHandle(handle);
	}

	protected override bool ReleaseHandle() => NativeBridge.sv_destroy_session(handle) == NativeResult.Success;
}
