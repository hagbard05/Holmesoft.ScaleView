#include "pch.h"
#include "ScaleViewNative.h"
#include "NativeScannerInternal.h"

#include <memory>
#include <mutex>
#include <string>

extern "C" SV_RESULT __stdcall sv_create_session(SV_SESSION* outSession)
{
	try
	{
		if (outSession == nullptr)
		{
			return SV_E_INVALID_ARG;
		}

		*outSession = nullptr;
		auto session = std::make_unique<SV_SESSION_T>();
		*outSession = session.release();
		return SV_OK;
	}
	catch (...)
	{
		return SV_E_FAIL;
	}
}

extern "C" SV_RESULT __stdcall sv_destroy_session(SV_SESSION session)
{
	try
	{
		if (session == nullptr)
		{
			return SV_E_INVALID_ARG;
		}

		std::unique_ptr<SV_SESSION_T> ownedSession(session);
		return SV_OK;
	}
	catch (...)
	{
		return SV_E_FAIL;
	}
}

extern "C" SV_RESULT __stdcall sv_get_engine_version(uint32_t* outMajor, uint32_t* outMinor, uint32_t* outPatch)
{
	try
	{
		if (outMajor == nullptr || outMinor == nullptr || outPatch == nullptr)
		{
			return SV_E_INVALID_ARG;
		}

		*outMajor = 1;
		*outMinor = 0;
		*outPatch = 0;
		return SV_OK;
	}
	catch (...)
	{
		return SV_E_FAIL;
	}
}

extern "C" SV_RESULT __stdcall sv_scan_directory(
	SV_SESSION session,
	const wchar_t* rootPath,
	bool recursive,
	SV_SCAN_CALLBACK callback,
	void* userData)
{
	try
	{
		if (session == nullptr || rootPath == nullptr || rootPath[0] == L'\0' || callback == nullptr)
		{
			return SV_E_INVALID_ARG;
		}

		std::unique_lock<std::mutex> scanLock(session->scanMutex, std::try_to_lock);
		if (!scanLock.owns_lock())
		{
			return SV_E_FAIL;
		}
		if (session->cancelRequested.load(std::memory_order_relaxed))
		{
			return SV_E_CANCELLED;
		}

		const std::wstring path(rootPath);
		bool handledByMft = false;
		const SV_RESULT mftResult = TryScanNtfsMft(path, recursive, *session, callback, userData, handledByMft);
		if (handledByMft)
		{
			return mftResult;
		}

		return ScanWithWin32Fallback(path, recursive, *session, callback, userData);
	}
	catch (...)
	{
		return SV_E_FAIL;
	}
}

extern "C" SV_RESULT __stdcall sv_cancel_scan(SV_SESSION session)
{
	try
	{
		if (session == nullptr)
		{
			return SV_E_INVALID_ARG;
		}

		session->cancelRequested.store(true, std::memory_order_relaxed);
		return SV_OK;
	}
	catch (...)
	{
		return SV_E_FAIL;
	}
}

extern "C" SV_RESULT __stdcall sv_extract_thumbnail(const wchar_t* itemPath, int32_t sizePx, void** outHBitmap)
{
	try
	{
		if (itemPath == nullptr || sizePx <= 0 || outHBitmap == nullptr)
		{
			return SV_E_INVALID_ARG;
		}

		*outHBitmap = nullptr;
		return SV_E_NOT_SUPPORTED;
	}
	catch (...)
	{
		return SV_E_FAIL;
	}
}

extern "C" void __stdcall sv_free_bitmap(void* hBitmap)
{
	try
	{
		static_cast<void>(hBitmap);
	}
	catch (...)
	{
		OutputDebugStringW(L"sv_free_bitmap failed while releasing a bitmap.\n");
	}
}

extern "C" SV_RESULT __stdcall sv_show_context_menu(
	void* ownerHwnd,
	const wchar_t* itemPath,
	int32_t screenX,
	int32_t screenY)
{
	try
	{
		static_cast<void>(screenX);
		static_cast<void>(screenY);

		if (ownerHwnd == nullptr || itemPath == nullptr)
		{
			return SV_E_INVALID_ARG;
		}

		return SV_E_NOT_SUPPORTED;
	}
	catch (...)
	{
		return SV_E_FAIL;
	}
}
