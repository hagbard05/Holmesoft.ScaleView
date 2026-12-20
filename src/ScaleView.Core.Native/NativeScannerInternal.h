#pragma once

#include "ScaleViewNative.h"

#include <atomic>
#include <mutex>
#include <string>

struct SV_SESSION_T
{
	std::atomic<bool> cancelRequested{ false };
	std::mutex scanMutex;
};

SV_RESULT TryScanNtfsMft(
	const std::wstring& rootPath,
	bool recursive,
	SV_SESSION_T& session,
	SV_SCAN_CALLBACK callback,
	void* userData,
	bool& handled);

SV_RESULT ScanWithWin32Fallback(
	const std::wstring& rootPath,
	bool recursive,
	SV_SESSION_T& session,
	SV_SCAN_CALLBACK callback,
	void* userData);

SV_RESULT ScanDescendantFiles(
	const std::wstring& rootPath,
	SV_SESSION_T& session,
	SV_SCAN_CALLBACK callback,
	void* userData);
