#pragma once

#include "ScaleViewNative.h"

SV_RESULT ExtractShellThumbnail(const wchar_t* itemPath, int32_t sizePx, void** outHBitmap) noexcept;
SV_RESULT ShowShellContextMenu(void* ownerHwnd, const wchar_t* itemPath, int32_t screenX, int32_t screenY) noexcept;
void FreeShellBitmap(void* hBitmap) noexcept;
