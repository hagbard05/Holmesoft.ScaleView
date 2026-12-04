#include "pch.h"
#include "ShellInterop.h"

#include <shellapi.h>
#include <shlobj.h>
#include <shobjidl.h>
#include <commctrl.h>
#include <memory>
#include <string>
#include <thread>
#include <type_traits>
#include <wrl/client.h>
#include <cwchar>

#pragma comment(lib, "Comctl32.lib")
#pragma comment(lib, "Shell32.lib")
#pragma comment(lib, "Ole32.lib")
#pragma comment(lib, "Gdi32.lib")

namespace
{
	void LogShellFailure(const wchar_t* stage, HRESULT result) noexcept
	{
		wchar_t message[256]{};
		swprintf_s(message, L"ScaleView shell failure at %s: HRESULT=0x%08X.\n", stage, static_cast<unsigned int>(result));
		OutputDebugStringW(message);
	}

	void LogWin32Failure(const wchar_t* stage, DWORD error) noexcept
	{
		wchar_t message[256]{};
		swprintf_s(message, L"ScaleView Win32 failure at %s: GetLastError=%lu.\n", stage, error);
		OutputDebugStringW(message);
	}

	std::wstring NormalizeShellPath(const wchar_t* itemPath)
	{
		constexpr wchar_t extendedPrefix[] = L"\\\\?\\";
		constexpr wchar_t extendedUncPrefix[] = L"\\\\?\\UNC\\";
		if (_wcsnicmp(itemPath, extendedUncPrefix, std::size(extendedUncPrefix) - 1) == 0)
		{
			return std::wstring(L"\\\\") + (itemPath + std::size(extendedUncPrefix) - 1);
		}
		if (_wcsnicmp(itemPath, extendedPrefix, std::size(extendedPrefix) - 1) == 0)
		{
			return std::wstring(itemPath + std::size(extendedPrefix) - 1);
		}
		return itemPath;
	}

	class ComApartment final
	{
	public:
		explicit ComApartment(DWORD model) noexcept
			: _result(CoInitializeEx(nullptr, model)),
			  _ownsInitialization(SUCCEEDED(_result))
		{
		}

		~ComApartment() noexcept
		{
			if (_ownsInitialization)
			{
				CoUninitialize();
			}
		}

		ComApartment(const ComApartment&) = delete;
		ComApartment& operator=(const ComApartment&) = delete;

		[[nodiscard]] HRESULT Result() const noexcept
		{
			return _result;
		}

		[[nodiscard]] bool IsUsable() const noexcept
		{
			return SUCCEEDED(_result) || _result == RPC_E_CHANGED_MODE;
		}

	private:
		HRESULT _result;
		bool _ownsInitialization;
	};

	SV_RESULT MapShellError(HRESULT result) noexcept
	{
		if (result == E_ACCESSDENIED || result == HRESULT_FROM_WIN32(ERROR_ACCESS_DENIED))
		{
			return SV_E_ACCESS_DENIED;
		}
		if (result == E_NOTIMPL || result == E_NOINTERFACE || result == HRESULT_FROM_WIN32(ERROR_NOT_SUPPORTED))
		{
			return SV_E_NOT_SUPPORTED;
		}
		return SV_E_FAIL;
	}

	struct MenuDestroyer
	{
		void operator()(HMENU menu) const noexcept
		{
			if (menu != nullptr)
			{
				DestroyMenu(menu);
			}
		}
	};

	struct ContextMenuWindowState
	{
		IContextMenu2* contextMenu2;
		IContextMenu3* contextMenu3;
	};

	LRESULT CALLBACK ContextMenuWindowProc(HWND window, UINT message, WPARAM wParam, LPARAM lParam, UINT_PTR subclassId, DWORD_PTR data) noexcept
	{
		auto* state = reinterpret_cast<ContextMenuWindowState*>(data);
		if (state != nullptr)
		{
			const bool isMenuMessage = message == WM_INITMENUPOPUP || message == WM_DRAWITEM ||
				message == WM_MEASUREITEM || message == WM_MENUCHAR || message == WM_MENUSELECT ||
				message == WM_UNINITMENUPOPUP;
			if (isMenuMessage && state->contextMenu3 != nullptr)
			{
				LRESULT result = 0;
				if (SUCCEEDED(state->contextMenu3->HandleMenuMsg2(message, wParam, lParam, &result)))
				{
					return result;
				}
			}
			if ((message == WM_INITMENUPOPUP || message == WM_DRAWITEM || message == WM_MEASUREITEM) &&
				state->contextMenu2 != nullptr && SUCCEEDED(state->contextMenu2->HandleMenuMsg(message, wParam, lParam)))
			{
				return 0;
			}
		}

		return DefSubclassProc(window, message, wParam, lParam);
	}

	struct WindowSubclassCleanup
	{
		HWND window;
		UINT_PTR id;

		~WindowSubclassCleanup() noexcept
		{
			if (window != nullptr)
			{
				RemoveWindowSubclass(window, ContextMenuWindowProc, id);
			}
		}
	};

	class OleApartment final
	{
	public:
		OleApartment() noexcept
			: _result(OleInitialize(nullptr)),
			  _ownsInitialization(SUCCEEDED(_result))
		{
		}

		~OleApartment() noexcept
		{
			if (_ownsInitialization)
			{
				OleUninitialize();
			}
		}

		[[nodiscard]] HRESULT Result() const noexcept { return _result; }
		[[nodiscard]] bool IsUsable() const noexcept { return SUCCEEDED(_result); }

	private:
		HRESULT _result;
		bool _ownsInitialization;
	};

	struct BitmapDestroyer
	{
		void operator()(HBITMAP bitmap) const noexcept
		{
			if (bitmap != nullptr)
			{
				DeleteObject(bitmap);
			}
		}
	};

	class ScreenDeviceContext final
	{
	public:
		ScreenDeviceContext() noexcept : _handle(GetDC(nullptr)) {}
		~ScreenDeviceContext() noexcept
		{
			if (_handle != nullptr)
			{
				ReleaseDC(nullptr, _handle);
			}
		}
		[[nodiscard]] HDC Get() const noexcept { return _handle; }

	private:
		HDC _handle;
	};

	HBITMAP CreateTopDownBgraBitmap(HBITMAP source) noexcept
	{
		BITMAP sourceInfo{};
		const int objectSize = GetObjectW(source, sizeof(sourceInfo), &sourceInfo);
		if (objectSize != sizeof(sourceInfo) || sourceInfo.bmWidth <= 0 || sourceInfo.bmHeight <= 0)
		{
			LogWin32Failure(L"GetObjectW(shell HBITMAP)", GetLastError());
			return nullptr;
		}

		BITMAPINFO bitmapInfo{};
		bitmapInfo.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
		bitmapInfo.bmiHeader.biWidth = sourceInfo.bmWidth;
		bitmapInfo.bmiHeader.biHeight = -sourceInfo.bmHeight;
		bitmapInfo.bmiHeader.biPlanes = 1;
		bitmapInfo.bmiHeader.biBitCount = 32;
		bitmapInfo.bmiHeader.biCompression = BI_RGB;

		void* pixelData = nullptr;
		HBITMAP dib = CreateDIBSection(nullptr, &bitmapInfo, DIB_RGB_COLORS, &pixelData, nullptr, 0);
		if (dib == nullptr || pixelData == nullptr)
		{
			LogWin32Failure(L"CreateDIBSection", GetLastError());
			if (dib != nullptr)
			{
				DeleteObject(dib);
			}
			return nullptr;
		}

		std::unique_ptr<std::remove_pointer_t<HBITMAP>, BitmapDestroyer> dibOwner(dib);
		ScreenDeviceContext deviceContext;
		if (deviceContext.Get() == nullptr)
		{
			LogWin32Failure(L"GetDC", GetLastError());
			return nullptr;
		}
		const int copiedRows = GetDIBits(deviceContext.Get(), source, 0,
			static_cast<UINT>(sourceInfo.bmHeight), pixelData, &bitmapInfo, DIB_RGB_COLORS);
		if (copiedRows != sourceInfo.bmHeight)
		{
			LogWin32Failure(L"GetDIBits(shell HBITMAP)", GetLastError());
			return nullptr;
		}

		const auto pixelCount = static_cast<size_t>(sourceInfo.bmWidth) * static_cast<size_t>(sourceInfo.bmHeight);
		auto* pixels = static_cast<uint32_t*>(pixelData);
		bool hasAlpha = false;
		for (size_t index = 0; index < pixelCount; ++index)
		{
			hasAlpha |= (pixels[index] & 0xFF000000u) != 0;
		}
		if (!hasAlpha)
		{
			for (size_t index = 0; index < pixelCount; ++index)
			{
				pixels[index] |= 0xFF000000u;
			}
		}
		else
		{
			bool requiresPremultiplication = false;
			for (size_t index = 0; index < pixelCount; ++index)
			{
				const uint32_t alpha = pixels[index] >> 24;
				const uint32_t color = pixels[index] & 0x00FFFFFFu;
				const uint32_t blue = color & 0xFFu;
				const uint32_t green = (color >> 8) & 0xFFu;
				const uint32_t red = (color >> 16) & 0xFFu;
				requiresPremultiplication |= blue > alpha || green > alpha || red > alpha;
			}

			if (requiresPremultiplication)
			{
				for (size_t index = 0; index < pixelCount; ++index)
				{
					const uint32_t alpha = pixels[index] >> 24;
					const uint32_t blue = ((pixels[index] & 0xFFu) * alpha + 127u) / 255u;
					const uint32_t green = (((pixels[index] >> 8) & 0xFFu) * alpha + 127u) / 255u;
					const uint32_t red = (((pixels[index] >> 16) & 0xFFu) * alpha + 127u) / 255u;
					pixels[index] = (alpha << 24) | (red << 16) | (green << 8) | blue;
				}
			}
		}

		return dibOwner.release();
	}

	SV_RESULT ShowShellContextMenuOnSta(HWND applicationOwner, const wchar_t* itemPath, int32_t screenX, int32_t screenY) noexcept
	{
		try
		{
			OleApartment apartment;
			if (!apartment.IsUsable())
			{
				return MapShellError(apartment.Result());
			}

			Microsoft::WRL::ComPtr<IShellItem> shellItem;
			HRESULT result = SHCreateItemFromParsingName(itemPath, nullptr, IID_PPV_ARGS(&shellItem));
			if (FAILED(result))
			{
				return MapShellError(result);
			}

			Microsoft::WRL::ComPtr<IContextMenu> contextMenu;
			result = shellItem->BindToHandler(nullptr, BHID_SFUIObject, IID_PPV_ARGS(&contextMenu));
			if (FAILED(result))
			{
				return MapShellError(result);
			}

			Microsoft::WRL::ComPtr<IContextMenu2> contextMenu2;
			Microsoft::WRL::ComPtr<IContextMenu3> contextMenu3;
			static_cast<void>(contextMenu.As(&contextMenu2));
			static_cast<void>(contextMenu.As(&contextMenu3));

			HWND menuWindow = CreateWindowExW(0, L"STATIC", L"", 0, 0, 0, 0, 0, HWND_MESSAGE,
				nullptr, GetModuleHandleW(nullptr), nullptr);
			if (menuWindow == nullptr)
			{
				return SV_E_FAIL;
			}
			struct MenuWindowDestroyer
			{
				void operator()(std::remove_pointer_t<HWND>* window) const noexcept
				{
					if (window != nullptr)
					{
						DestroyWindow(window);
					}
				}
			};
			std::unique_ptr<std::remove_pointer_t<HWND>, MenuWindowDestroyer> menuWindowOwner(menuWindow);

			ContextMenuWindowState windowState{ contextMenu2.Get(), contextMenu3.Get() };
			const auto subclassId = reinterpret_cast<UINT_PTR>(&windowState);
			if (SetWindowSubclass(menuWindow, ContextMenuWindowProc, subclassId, reinterpret_cast<DWORD_PTR>(&windowState)) == FALSE)
			{
				return SV_E_FAIL;
			}
			WindowSubclassCleanup subclassCleanup{ menuWindow, subclassId };

			std::unique_ptr<std::remove_pointer_t<HMENU>, MenuDestroyer> menu(CreatePopupMenu());
			if (!menu)
			{
				return SV_E_FAIL;
			}
			result = contextMenu->QueryContextMenu(menu.get(), 0, 1, 0x7FFF, CMF_NORMAL | CMF_EXPLORE);
			if (FAILED(result))
			{
				return MapShellError(result);
			}

			const UINT commandId = TrackPopupMenuEx(menu.get(), TPM_RETURNCMD | TPM_RIGHTBUTTON,
				screenX, screenY, menuWindow, nullptr);
			if (commandId < 1)
			{
				return SV_OK;
			}

			CMINVOKECOMMANDINFOEX invokeInfo{};
			invokeInfo.cbSize = sizeof(invokeInfo);
			invokeInfo.fMask = CMIC_MASK_UNICODE | CMIC_MASK_PTINVOKE;
			invokeInfo.hwnd = applicationOwner;
			invokeInfo.lpVerb = MAKEINTRESOURCEA(commandId - 1);
			invokeInfo.lpVerbW = MAKEINTRESOURCEW(commandId - 1);
			invokeInfo.nShow = SW_SHOWNORMAL;
			invokeInfo.ptInvoke = POINT{ screenX, screenY };
			result = contextMenu->InvokeCommand(reinterpret_cast<LPCMINVOKECOMMANDINFO>(&invokeInfo));
			return SUCCEEDED(result) ? SV_OK : MapShellError(result);
		}
		catch (...)
		{
			return SV_E_FAIL;
		}
	}
}

SV_RESULT ExtractShellThumbnailOnSta(const wchar_t* itemPath, int32_t sizePx, void** outHBitmap) noexcept
{
	try
	{
		OleApartment apartment;
		if (!apartment.IsUsable())
		{
			return MapShellError(apartment.Result());
		}

		Microsoft::WRL::ComPtr<IShellItem> shellItem;
		HRESULT result = SHCreateItemFromParsingName(itemPath, nullptr, IID_PPV_ARGS(&shellItem));
		if (FAILED(result))
		{
			LogShellFailure(L"SHCreateItemFromParsingName(thumbnail)", result);
			return MapShellError(result);
		}

		DWORD attributes = 0;
		result = shellItem->GetAttributes(SFGAO_FOLDER, &attributes);
		if (FAILED(result))
		{
			LogShellFailure(L"IShellItem::GetAttributes(thumbnail)", result);
			return MapShellError(result);
		}

		Microsoft::WRL::ComPtr<IShellItemImageFactory> factory;
		result = shellItem.As(&factory);
		if (FAILED(result))
		{
			LogShellFailure(L"IShellItem::QueryInterface(IShellItemImageFactory)", result);
			return MapShellError(result);
		}

		HBITMAP bitmap = nullptr;
		const SIZE requestedSize{ sizePx, sizePx };
		const bool isFolder = (attributes & SFGAO_FOLDER) != 0;
		if (isFolder)
		{
			result = factory->GetImage(requestedSize, SIIGBF_BIGGERSIZEOK | SIIGBF_ICONONLY, &bitmap);
			if (FAILED(result) || bitmap == nullptr)
			{
				LogShellFailure(L"IShellItemImageFactory::GetImage(folder ICONONLY)", FAILED(result) ? result : E_FAIL);
				if (bitmap != nullptr)
				{
					DeleteObject(bitmap);
					bitmap = nullptr;
				}
				result = factory->GetImage(requestedSize, SIIGBF_BIGGERSIZEOK, &bitmap);
			}
		}
		else
		{
			result = factory->GetImage(requestedSize, SIIGBF_BIGGERSIZEOK | SIIGBF_THUMBNAILONLY, &bitmap);
			if (FAILED(result) || bitmap == nullptr)
			{
				LogShellFailure(L"IShellItemImageFactory::GetImage(THUMBNAILONLY)", FAILED(result) ? result : E_FAIL);
				if (bitmap != nullptr)
				{
					DeleteObject(bitmap);
					bitmap = nullptr;
				}
				result = factory->GetImage(requestedSize, SIIGBF_BIGGERSIZEOK, &bitmap);
			}
			if (FAILED(result) || bitmap == nullptr)
			{
				LogShellFailure(L"IShellItemImageFactory::GetImage(default)", FAILED(result) ? result : E_FAIL);
				if (bitmap != nullptr)
				{
					DeleteObject(bitmap);
					bitmap = nullptr;
				}
				result = factory->GetImage(requestedSize, SIIGBF_BIGGERSIZEOK | SIIGBF_ICONONLY, &bitmap);
			}
		}
		if (FAILED(result))
		{
			LogShellFailure(isFolder
				? L"IShellItemImageFactory::GetImage(folder fallback)"
				: L"IShellItemImageFactory::GetImage(ICONONLY)", result);
			if (bitmap != nullptr)
			{
				DeleteObject(bitmap);
			}
			return MapShellError(result);
		}
		if (bitmap == nullptr)
		{
			LogShellFailure(isFolder
				? L"IShellItemImageFactory::GetImage(folder fallback returned no image)"
				: L"IShellItemImageFactory::GetImage(ICONONLY returned no image)", E_FAIL);
			return SV_E_FAIL;
		}

		std::unique_ptr<std::remove_pointer_t<HBITMAP>, BitmapDestroyer> shellBitmap(bitmap);
		std::unique_ptr<std::remove_pointer_t<HBITMAP>, BitmapDestroyer> bgraBitmap(CreateTopDownBgraBitmap(bitmap));
		if (!bgraBitmap)
		{
			OutputDebugStringW(L"ScaleView could not convert the shell HBITMAP to a top-down BGRA DIB.\n");
			return SV_E_FAIL;
		}

		*outHBitmap = bgraBitmap.release();
		return SV_OK;
	}
	catch (...)
	{
		return SV_E_FAIL;
	}
}

SV_RESULT ExtractShellThumbnail(const wchar_t* itemPath, int32_t sizePx, void** outHBitmap) noexcept
{
	try
	{
		if (itemPath == nullptr || itemPath[0] == L'\0' || sizePx <= 0 || outHBitmap == nullptr)
		{
			return SV_E_INVALID_ARG;
		}

		*outHBitmap = nullptr;
		const std::wstring path = NormalizeShellPath(itemPath);
		if (path != itemPath)
		{
			OutputDebugStringW((std::wstring(L"ScaleView normalized extended shell path: '") + itemPath + L"' -> '" + path + L"'.\n").c_str());
		}
		SV_RESULT result = SV_E_FAIL;
		std::jthread thumbnailThread([&result, &bitmap = *outHBitmap, path, sizePx]() noexcept
		{
			result = ExtractShellThumbnailOnSta(path.c_str(), sizePx, &bitmap);
		});
		thumbnailThread.join();
		return result;
	}
	catch (...)
	{
		return SV_E_FAIL;
	}
}

void FreeShellBitmap(void* hBitmap) noexcept
{
	try
	{
		if (hBitmap != nullptr && DeleteObject(static_cast<HBITMAP>(hBitmap)) == FALSE)
		{
			OutputDebugStringW(L"ScaleView could not release a shell thumbnail bitmap.\n");
		}
	}
	catch (...)
	{
		OutputDebugStringW(L"ScaleView hit an exception while releasing a shell thumbnail bitmap.\n");
	}
}

SV_RESULT ShowShellContextMenu(void* ownerHwnd, const wchar_t* itemPath, int32_t screenX, int32_t screenY) noexcept
{
	try
	{
		if (ownerHwnd == nullptr || itemPath == nullptr || itemPath[0] == L'\0')
		{
			return SV_E_INVALID_ARG;
		}

		const std::wstring path = NormalizeShellPath(itemPath);
		if (path != itemPath)
		{
			OutputDebugStringW((std::wstring(L"ScaleView normalized extended shell path: '") + itemPath + L"' -> '" + path + L"'.\n").c_str());
		}
		SV_RESULT result = SV_E_FAIL;
		std::jthread menuThread([&result, owner = static_cast<HWND>(ownerHwnd), path, screenX, screenY]() noexcept
		{
			result = ShowShellContextMenuOnSta(owner, path.c_str(), screenX, screenY);
		});
		menuThread.join();
		return result;
	}
	catch (...)
	{
		return SV_E_FAIL;
	}
}
