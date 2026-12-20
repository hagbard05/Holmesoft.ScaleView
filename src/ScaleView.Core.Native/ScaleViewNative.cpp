#include "pch.h"
#include "ScaleViewNative.h"
#include "NativeScannerInternal.h"
#include "ShellInterop.h"

#include <memory>
#include <mutex>
#include <string>
#include <cstring>
#include <vector>
#include <wil/resource.h>
#include <winioctl.h>

namespace
{
	SV_RESULT MapUsnWin32Error(DWORD error) noexcept
	{
		if (error == ERROR_ACCESS_DENIED || error == ERROR_PRIVILEGE_NOT_HELD)
		{
			return SV_E_ACCESS_DENIED;
		}
		if (error == ERROR_INVALID_FUNCTION || error == ERROR_NOT_SUPPORTED || error == ERROR_INVALID_PARAMETER)
		{
			return SV_E_NOT_SUPPORTED;
		}
		return SV_E_FAIL;
	}

	constexpr DWORD kRelevantUsnReasonMask =
		USN_REASON_DATA_OVERWRITE |
		USN_REASON_DATA_EXTEND |
		USN_REASON_DATA_TRUNCATION |
		USN_REASON_NAMED_DATA_OVERWRITE |
		USN_REASON_NAMED_DATA_EXTEND |
		USN_REASON_NAMED_DATA_TRUNCATION |
		USN_REASON_FILE_CREATE |
		USN_REASON_FILE_DELETE |
		USN_REASON_RENAME_OLD_NAME |
		USN_REASON_RENAME_NEW_NAME |
		USN_REASON_BASIC_INFO_CHANGE |
		USN_REASON_HARD_LINK_CHANGE |
		USN_REASON_COMPRESSION_CHANGE |
		USN_REASON_REPARSE_POINT_CHANGE;

	SV_RESULT OpenNtfsVolumeHandle(wchar_t driveLetter, wil::unique_handle& volume) noexcept
	{
		if (!((driveLetter >= L'A' && driveLetter <= L'Z') || (driveLetter >= L'a' && driveLetter <= L'z')))
		{
			return SV_E_INVALID_ARG;
		}

		wchar_t rootPath[] = { driveLetter, L':', L'\\', L'\0' };
		wchar_t fileSystemName[MAX_PATH + 1]{};
		if (!GetVolumeInformationW(rootPath, nullptr, 0, nullptr, nullptr, nullptr, fileSystemName,
			static_cast<DWORD>(std::size(fileSystemName))))
		{
			return MapUsnWin32Error(GetLastError());
		}
		if (_wcsicmp(fileSystemName, L"NTFS") != 0)
		{
			return SV_E_NOT_SUPPORTED;
		}

		wchar_t devicePath[] = { L'\\', L'\\', L'.', L'\\', driveLetter, L':', L'\0' };
		volume.reset(CreateFileW(devicePath, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
			nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr));
		if (!volume)
		{
			return MapUsnWin32Error(GetLastError());
		}
		return SV_OK;
	}

	SV_RESULT OpenUsnVolume(wchar_t driveLetter, wil::unique_handle& volume, USN_JOURNAL_DATA_V0& journal) noexcept
	{
		const SV_RESULT openResult = OpenNtfsVolumeHandle(driveLetter, volume);
		if (openResult != SV_OK)
		{
			return openResult;
		}

		DWORD bytesReturned = 0;
		if (!DeviceIoControl(volume.get(), FSCTL_QUERY_USN_JOURNAL, nullptr, 0, &journal, sizeof(journal),
			&bytesReturned, nullptr))
		{
			return MapUsnWin32Error(GetLastError());
		}
		if (bytesReturned < sizeof(journal))
		{
			return SV_E_FAIL;
		}
		return SV_OK;
	}

	uint64_t LowFileReferenceNumber(const FILE_ID_128& fileId) noexcept
	{
		uint64_t value = 0;
		std::memcpy(&value, fileId.Identifier, sizeof(value));
		return value;
	}
}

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

extern "C" SV_RESULT __stdcall sv_query_usn_checkpoint(wchar_t driveLetter, SV_USN_CHECKPOINT* outCheckpoint)
{
	try
	{
		if (outCheckpoint == nullptr)
		{
			return SV_E_INVALID_ARG;
		}
		*outCheckpoint = {};

		wil::unique_handle volume;
		USN_JOURNAL_DATA_V0 journal{};
		const SV_RESULT result = OpenUsnVolume(driveLetter, volume, journal);
		if (result != SV_OK)
		{
			return result;
		}

		outCheckpoint->journalId = journal.UsnJournalID;
		outCheckpoint->nextUsn = journal.NextUsn;
		outCheckpoint->lowestValidUsn = journal.LowestValidUsn;
		return SV_OK;
	}
	catch (...)
	{
		return SV_E_FAIL;
	}
}

extern "C" SV_RESULT __stdcall sv_read_usn_changes(
	wchar_t driveLetter,
	uint64_t expectedJournalId,
	int64_t startUsn,
	SV_USN_CHANGE_CALLBACK callback,
	void* userData,
	int64_t* outNewNextUsn)
{
	try
	{
		if (callback == nullptr || outNewNextUsn == nullptr || expectedJournalId == 0 || startUsn < 0)
		{
			return SV_E_INVALID_ARG;
		}
		*outNewNextUsn = startUsn;

		wil::unique_handle volume;
		USN_JOURNAL_DATA_V0 journal{};
		const SV_RESULT openResult = OpenUsnVolume(driveLetter, volume, journal);
		if (openResult != SV_OK)
		{
			return openResult;
		}
		if (journal.UsnJournalID != expectedJournalId || startUsn < journal.LowestValidUsn)
		{
			return SV_E_JOURNAL_INVALID;
		}

		std::vector<std::byte> buffer(1024 * 1024);
		READ_USN_JOURNAL_DATA_V0 request{};
		request.StartUsn = startUsn;
		request.ReasonMask = kRelevantUsnReasonMask;
		request.ReturnOnlyOnClose = FALSE;
		request.Timeout = 0;
		request.BytesToWaitFor = 0;
		request.UsnJournalID = journal.UsnJournalID;
		USN nextUsn = static_cast<USN>(startUsn);

		while (nextUsn < journal.NextUsn)
		{
			request.StartUsn = nextUsn;
			DWORD bytesReturned = 0;
			if (!DeviceIoControl(volume.get(), FSCTL_READ_USN_JOURNAL, &request, sizeof(request), buffer.data(),
				static_cast<DWORD>(buffer.size()), &bytesReturned, nullptr))
			{
				const DWORD error = GetLastError();
				if (error == ERROR_JOURNAL_ENTRY_DELETED || error == ERROR_JOURNAL_NOT_ACTIVE || error == ERROR_JOURNAL_DELETE_IN_PROGRESS)
				{
					return SV_E_JOURNAL_INVALID;
				}
				return MapUsnWin32Error(error);
			}
			if (bytesReturned < sizeof(USN))
			{
				return SV_E_FAIL;
			}

			USN returnedNextUsn = 0;
			std::memcpy(&returnedNextUsn, buffer.data(), sizeof(returnedNextUsn));
			const size_t dataSize = bytesReturned - sizeof(USN);
			size_t offset = sizeof(USN);
			while (offset + sizeof(USN_RECORD_COMMON_HEADER) <= bytesReturned)
			{
				const auto* header = reinterpret_cast<const USN_RECORD_COMMON_HEADER*>(buffer.data() + offset);
				if (header->RecordLength < sizeof(USN_RECORD_COMMON_HEADER) || header->RecordLength > bytesReturned - offset)
				{
					return SV_E_FAIL;
				}

				SV_USN_CHANGE_ENTRY entry{};
				std::wstring fileName;
				if (header->MajorVersion == 2 && header->RecordLength >= sizeof(USN_RECORD_V2))
				{
					const auto* record = reinterpret_cast<const USN_RECORD_V2*>(header);
					if (record->FileNameLength % sizeof(wchar_t) != 0 || record->FileNameOffset > header->RecordLength ||
						record->FileNameLength > header->RecordLength - record->FileNameOffset)
					{
						return SV_E_FAIL;
					}
					entry.fileReferenceNumber = record->FileReferenceNumber;
					entry.parentFileReferenceNumber = record->ParentFileReferenceNumber;
					entry.reason = record->Reason;
					fileName.assign(reinterpret_cast<const wchar_t*>(reinterpret_cast<const std::byte*>(record) + record->FileNameOffset),
						record->FileNameLength / sizeof(wchar_t));
				}
				else if (header->MajorVersion == 3 && header->RecordLength >= sizeof(USN_RECORD_V3))
				{
					const auto* record = reinterpret_cast<const USN_RECORD_V3*>(header);
					if (record->FileNameLength % sizeof(wchar_t) != 0 || record->FileNameOffset > header->RecordLength ||
						record->FileNameLength > header->RecordLength - record->FileNameOffset)
					{
						return SV_E_FAIL;
					}
					entry.fileReferenceNumber = LowFileReferenceNumber(record->FileReferenceNumber);
					entry.parentFileReferenceNumber = LowFileReferenceNumber(record->ParentFileReferenceNumber);
					entry.reason = record->Reason;
					fileName.assign(reinterpret_cast<const wchar_t*>(reinterpret_cast<const std::byte*>(record) + record->FileNameOffset),
						record->FileNameLength / sizeof(wchar_t));
				}

				if (!fileName.empty())
				{
					entry.fileName = fileName.c_str();
					callback(&entry, userData);
				}
				offset += header->RecordLength;
			}

			if (returnedNextUsn <= nextUsn || dataSize == 0)
			{
				nextUsn = returnedNextUsn;
				break;
			}
			nextUsn = returnedNextUsn;
		}

		*outNewNextUsn = nextUsn;
		return SV_OK;
	}
	catch (...)
	{
		return SV_E_FAIL;
	}
}

extern "C" SV_RESULT __stdcall sv_resolve_file_ids(
	wchar_t driveLetter,
	const uint64_t* fileReferenceNumbers,
	uint32_t count,
	SV_RESOLVED_PATH_CALLBACK callback,
	void* userData)
{
	try
	{
		if (callback == nullptr || (fileReferenceNumbers == nullptr && count > 0))
		{
			return SV_E_INVALID_ARG;
		}
		if (count == 0)
		{
			return SV_OK;
		}

		wil::unique_handle volume;
		const SV_RESULT openResult = OpenNtfsVolumeHandle(driveLetter, volume);
		if (openResult != SV_OK)
		{
			return openResult;
		}

		std::wstring pathBuffer(MAX_PATH, L'\0');
		for (uint32_t index = 0; index < count; ++index)
		{
			FILE_ID_DESCRIPTOR descriptor{};
			descriptor.dwSize = sizeof(descriptor);
			descriptor.Type = FileIdType;
			descriptor.FileId.QuadPart = static_cast<LONGLONG>(fileReferenceNumbers[index]);
			wil::unique_handle fileHandle(OpenFileById(
				volume.get(),
				&descriptor,
				FILE_READ_ATTRIBUTES,
				FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
				nullptr,
				FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT));
			if (!fileHandle)
			{
				continue;
			}

			DWORD length = GetFinalPathNameByHandleW(
				fileHandle.get(),
				pathBuffer.data(),
				static_cast<DWORD>(pathBuffer.size()),
				FILE_NAME_NORMALIZED | VOLUME_NAME_DOS);
			if (length >= pathBuffer.size())
			{
				pathBuffer.resize(static_cast<size_t>(length) + 1);
				length = GetFinalPathNameByHandleW(
					fileHandle.get(),
					pathBuffer.data(),
					static_cast<DWORD>(pathBuffer.size()),
					FILE_NAME_NORMALIZED | VOLUME_NAME_DOS);
			}
			if (length > 0 && length < pathBuffer.size())
			{
				pathBuffer[length] = L'\0';
				callback(fileReferenceNumbers[index], pathBuffer.c_str(), userData);
			}
		}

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

extern "C" SV_RESULT __stdcall sv_scan_descendant_files(
	SV_SESSION session, const wchar_t* rootPath, SV_SCAN_CALLBACK callback, void* userData)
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
		return ScanDescendantFiles(rootPath, *session, callback, userData);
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
		return ExtractShellThumbnail(itemPath, sizePx, outHBitmap);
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
		FreeShellBitmap(hBitmap);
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
		return ShowShellContextMenu(ownerHwnd, itemPath, screenX, screenY);
	}
	catch (...)
	{
		return SV_E_FAIL;
	}
}
