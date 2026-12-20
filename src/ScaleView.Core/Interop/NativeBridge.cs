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
	Failure = 5,
	JournalInvalid = 7
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeUsnCheckpoint
{
	internal ulong JournalId;
	internal long NextUsn;
	internal long LowestValidUsn;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeUsnChangeEntry
{
	internal ulong FileReferenceNumber;
	internal ulong ParentFileReferenceNumber;
	internal uint Reason;
	internal char* FileName;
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
	PhysicalSizeUnknown = 1u << 5,
	ScanIncomplete = 1u << 6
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

	[LibraryImport("gdi32.dll", EntryPoint = "GetObjectW", SetLastError = true)]
	private static partial int GetBitmapObject(IntPtr handle, int size, out NativeBitmap bitmap);

	[LibraryImport("gdi32.dll", EntryPoint = "GetObjectW", SetLastError = true)]
	private static partial int GetDibSection(IntPtr handle, int size, out NativeDibSection dibSection);

	[LibraryImport("user32.dll", EntryPoint = "GetDC", SetLastError = true)]
	private static partial IntPtr GetDeviceContext(IntPtr window);

	[LibraryImport("user32.dll", EntryPoint = "ReleaseDC", SetLastError = true)]
	private static partial int ReleaseDeviceContext(IntPtr window, IntPtr deviceContext);

	[LibraryImport("gdi32.dll", EntryPoint = "GetDIBits", SetLastError = true)]
	private static partial int GetBitmapBits(IntPtr deviceContext, IntPtr bitmap, uint startScan, uint scanLines, IntPtr bits, ref NativeBitmapInfo info, uint usage);

	[LibraryImport("user32.dll", EntryPoint = "ClientToScreen", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static partial bool ConvertClientToScreen(IntPtr window, ref NativePoint point);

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

	[LibraryImport(LibraryName, EntryPoint = "sv_scan_descendant_files", StringMarshalling = StringMarshalling.Utf16)]
	[UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
	internal static unsafe partial NativeResult sv_scan_descendant_files(
		NativeSessionHandle session,
		string rootPath,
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

	[LibraryImport(LibraryName, EntryPoint = "sv_query_usn_checkpoint")]
	[UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
	internal static partial NativeResult sv_query_usn_checkpoint([MarshalAs(UnmanagedType.U2)] char driveLetter, out NativeUsnCheckpoint checkpoint);

	[LibraryImport(LibraryName, EntryPoint = "sv_read_usn_changes")]
	[UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
	internal static unsafe partial NativeResult sv_read_usn_changes(
		[MarshalAs(UnmanagedType.U2)] char driveLetter,
		ulong expectedJournalId,
		long startUsn,
		delegate* unmanaged[Stdcall]<NativeUsnChangeEntry*, IntPtr, void> callback,
		IntPtr userData,
		out long newNextUsn);

	[LibraryImport(LibraryName, EntryPoint = "sv_resolve_file_ids")]
	[UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
	internal static unsafe partial NativeResult sv_resolve_file_ids(
		[MarshalAs(UnmanagedType.U2)] char driveLetter,
		ulong* fileReferenceNumbers,
		uint count,
		delegate* unmanaged[Stdcall]<ulong, char*, IntPtr, void> callback,
		IntPtr userData);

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

	internal static byte[] ReadBitmapPixels(IntPtr bitmap, out int width, out int height)
	{
		if (bitmap == IntPtr.Zero || GetBitmapObject(bitmap, Marshal.SizeOf<NativeBitmap>(), out var nativeBitmap) == 0 || nativeBitmap.Width <= 0 || nativeBitmap.Height == 0)
		{
			throw new InvalidOperationException("Could not read the native shell thumbnail dimensions.");
		}

		width = nativeBitmap.Width;
		height = Math.Abs(nativeBitmap.Height);
		var byteCount = checked(width * height * 4);
		var pixels = new byte[byteCount];
		if (GetDibSection(bitmap, Marshal.SizeOf<NativeDibSection>(), out var dib) == Marshal.SizeOf<NativeDibSection>() &&
			dib.Bitmap.Bits != IntPtr.Zero && dib.Bitmap.WidthBytes == checked(width * 4) &&
			dib.Header.Width == width && dib.Header.Height == -height && dib.Header.Planes == 1 &&
			dib.Header.BitCount == 32 && dib.Header.Compression == 0)
		{
			Marshal.Copy(dib.Bitmap.Bits, pixels, 0, byteCount);
			return pixels;
		}

		var bits = Marshal.AllocHGlobal(byteCount);
		var deviceContext = GetDeviceContext(IntPtr.Zero);
		if (deviceContext == IntPtr.Zero)
		{
			Marshal.FreeHGlobal(bits);
			throw new InvalidOperationException("Could not acquire a GDI device context for the shell thumbnail.");
		}

		try
		{
			var info = new NativeBitmapInfo
			{
				Header = new NativeBitmapInfoHeader
				{
					Size = (uint)Marshal.SizeOf<NativeBitmapInfoHeader>(),
					Width = width,
					Height = -height,
					Planes = 1,
					BitCount = 32,
					Compression = 0,
					SizeImage = (uint)byteCount
				}
			};
			if (GetBitmapBits(deviceContext, bitmap, 0, (uint)height, bits, ref info, 0) != height)
			{
				throw new InvalidOperationException("Could not read all pixel rows for the shell thumbnail.");
			}

			Marshal.Copy(bits, pixels, 0, pixels.Length);
		}
		finally
		{
			ReleaseDeviceContext(IntPtr.Zero, deviceContext);
			Marshal.FreeHGlobal(bits);
		}

		return pixels;
	}

	internal static (int X, int Y) ClientToScreen(IntPtr window, int x, int y)
	{
		var point = new NativePoint { X = x, Y = y };
		if (!ConvertClientToScreen(window, ref point))
		{
			throw new InvalidOperationException("Could not convert client coordinates to screen coordinates.", Marshal.GetExceptionForHR(Marshal.GetHRForLastWin32Error()));
		}

		return (point.X, point.Y);
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct NativeBitmap
	{
		internal int Type;
		internal int Width;
		internal int Height;
		internal int WidthBytes;
		internal ushort Planes;
		internal ushort BitsPixel;
		internal IntPtr Bits;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct NativeBitmapInfoHeader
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
	private struct NativeBitmapInfo
	{
		internal NativeBitmapInfoHeader Header;
		internal uint Color;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct NativeDibSection
	{
		internal NativeBitmap Bitmap;
		internal NativeBitmapInfoHeader Header;
		internal uint RedMask;
		internal uint GreenMask;
		internal uint BlueMask;
		internal IntPtr Section;
		internal uint Offset;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct NativePoint
	{
		internal int X;
		internal int Y;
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
