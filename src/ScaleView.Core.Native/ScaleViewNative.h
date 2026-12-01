#pragma once

#include <cstdint>

#ifdef SCALEVIEWCORENATIVE_EXPORTS
#define SCALEVIEW_API __declspec(dllexport)
#else
#define SCALEVIEW_API __declspec(dllimport)
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef enum SV_RESULT : int32_t
{
	SV_OK = 0,
	SV_E_INVALID_ARG = 1,
	SV_E_ACCESS_DENIED = 2,
	SV_E_NOT_SUPPORTED = 3,
	SV_E_CANCELLED = 4,
	SV_E_FAIL = 5
} SV_RESULT;

typedef struct SV_SESSION_T* SV_SESSION;

typedef enum SV_ITEM_FLAGS : uint32_t
{
	SV_FLAG_NONE = 0,
	SV_FLAG_DIRECTORY = 1u << 0,
	SV_FLAG_HIDDEN = 1u << 1,
	SV_FLAG_SYSTEM = 1u << 2,
	SV_FLAG_CLOUD_PLACEHOLDER = 1u << 3,
	SV_FLAG_REPARSE_POINT = 1u << 4,
	SV_FLAG_PHYSICAL_SIZE_UNKNOWN = 1u << 5
} SV_ITEM_FLAGS;

typedef struct SV_SCAN_ENTRY
{
	const wchar_t* fullPath;
	const wchar_t* name;
	uint64_t logicalSize;
	uint64_t physicalSizeOnDisk;
	uint32_t flags;
	uint64_t childCount;
} SV_SCAN_ENTRY;

// Entry strings and the structure are owned by the scanner and valid only during the callback.
typedef void(__stdcall* SV_SCAN_CALLBACK)(const SV_SCAN_ENTRY* entry, void* userData);

SCALEVIEW_API SV_RESULT __stdcall sv_create_session(SV_SESSION* outSession);
SCALEVIEW_API SV_RESULT __stdcall sv_destroy_session(SV_SESSION session);
SCALEVIEW_API SV_RESULT __stdcall sv_get_engine_version(uint32_t* outMajor, uint32_t* outMinor, uint32_t* outPatch);
SCALEVIEW_API SV_RESULT __stdcall sv_scan_directory(SV_SESSION session, const wchar_t* rootPath, bool recursive, SV_SCAN_CALLBACK callback, void* userData);
SCALEVIEW_API SV_RESULT __stdcall sv_cancel_scan(SV_SESSION session);
SCALEVIEW_API SV_RESULT __stdcall sv_extract_thumbnail(const wchar_t* itemPath, int32_t sizePx, void** outHBitmap);
SCALEVIEW_API void __stdcall sv_free_bitmap(void* hBitmap);
SCALEVIEW_API SV_RESULT __stdcall sv_show_context_menu(void* ownerHwnd, const wchar_t* itemPath, int32_t screenX, int32_t screenY);

#ifdef __cplusplus
}
#endif
