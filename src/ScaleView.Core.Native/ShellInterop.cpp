#include "pch.h"
#include "ShellInterop.h"

#include <shellapi.h>
#include <shlobj.h>
#include <shobjidl.h>
#include <commctrl.h>
#include <memory>
#include <type_traits>
#include <wrl/client.h>

#pragma comment(lib, "Comctl32.lib")
#pragma comment(lib, "Shell32.lib")
#pragma comment(lib, "Ole32.lib")
#pragma comment(lib, "Gdi32.lib")

namespace
{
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
		ComApartment apartment(COINIT_MULTITHREADED);
		if (!apartment.IsUsable())
		{
			return MapShellError(apartment.Result());
		}

		Microsoft::WRL::ComPtr<IShellItemImageFactory> factory;
		HRESULT result = SHCreateItemFromParsingName(itemPath, nullptr, IID_PPV_ARGS(&factory));
		if (FAILED(result))
		{
			return MapShellError(result);
		}

		HBITMAP bitmap = nullptr;
		const SIZE requestedSize{ sizePx, sizePx };
		result = factory->GetImage(requestedSize, SIIGBF_BIGGERSIZEOK | SIIGBF_THUMBNAILONLY, &bitmap);
		if (FAILED(result))
		{
			if (bitmap != nullptr)
			{
				DeleteObject(bitmap);
				bitmap = nullptr;
			}
			result = factory->GetImage(requestedSize, SIIGBF_BIGGERSIZEOK, &bitmap);
		}
		if (FAILED(result))
		{
			return MapShellError(result);
		}
		if (bitmap == nullptr)
		{
			return SV_E_FAIL;
		}

		*outHBitmap = bitmap;
		return SV_OK;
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

		ComApartment apartment(COINIT_APARTMENTTHREADED);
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

		const auto window = static_cast<HWND>(ownerHwnd);
		ContextMenuWindowState windowState{ contextMenu2.Get(), contextMenu3.Get() };
		const auto subclassId = reinterpret_cast<UINT_PTR>(&windowState);
		if (SetWindowSubclass(window, ContextMenuWindowProc, subclassId, reinterpret_cast<DWORD_PTR>(&windowState)) == FALSE)
		{
			return SV_E_FAIL;
		}
		WindowSubclassCleanup subclassCleanup{ window, subclassId };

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

		const UINT commandId = TrackPopupMenuEx(
			menu.get(),
			TPM_RETURNCMD | TPM_RIGHTBUTTON,
			screenX,
			screenY,
			static_cast<HWND>(ownerHwnd),
			nullptr);
		if (commandId < 1)
		{
			return SV_OK;
		}

		CMINVOKECOMMANDINFOEX invokeInfo{};
		invokeInfo.cbSize = sizeof(invokeInfo);
		invokeInfo.fMask = CMIC_MASK_UNICODE | CMIC_MASK_PTINVOKE;
		invokeInfo.hwnd = static_cast<HWND>(ownerHwnd);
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
