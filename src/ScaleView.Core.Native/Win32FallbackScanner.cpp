#include "pch.h"
#include "NativeScannerInternal.h"

#include <wil/resource.h>

#include <algorithm>
#include <atomic>
#include <thread>
#include <vector>

namespace
{
	struct ScanEntry
	{
		std::wstring fullPath;
		std::wstring name;
		uint64_t logicalSize = 0;
		uint64_t physicalSizeOnDisk = 0;
		uint32_t flags = SV_FLAG_NONE;
		uint64_t childCount = 0;
	};

	std::wstring AddExtendedPathPrefix(const std::wstring& path)
	{
		if (path.rfind(L"\\\\?\\", 0) == 0)
		{
			return path;
		}

		if (path.rfind(L"\\\\", 0) == 0)
		{
			return L"\\\\?\\UNC\\" + path.substr(2);
		}

		return L"\\\\?\\" + path;
	}

	std::wstring JoinPath(const std::wstring& parent, const std::wstring& name)
	{
		if (!parent.empty() && (parent.back() == L'\\' || parent.back() == L'/'))
		{
			return parent + name;
		}

		return parent + L"\\" + name;
	}

	uint32_t GetEntryFlags(const WIN32_FIND_DATAW& findData)
	{
		uint32_t flags = SV_FLAG_NONE;
		const DWORD attributes = findData.dwFileAttributes;

		if ((attributes & FILE_ATTRIBUTE_DIRECTORY) != 0)
		{
			flags |= SV_FLAG_DIRECTORY;
		}
		if ((attributes & FILE_ATTRIBUTE_HIDDEN) != 0)
		{
			flags |= SV_FLAG_HIDDEN;
		}
		if ((attributes & FILE_ATTRIBUTE_SYSTEM) != 0)
		{
			flags |= SV_FLAG_SYSTEM;
		}
		if ((attributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
		{
			flags |= SV_FLAG_REPARSE_POINT;
		}
		if ((attributes & FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS) != 0 ||
			(attributes & FILE_ATTRIBUTE_RECALL_ON_OPEN) != 0)
		{
			flags |= SV_FLAG_CLOUD_PLACEHOLDER;
		}
		if ((flags & SV_FLAG_DIRECTORY) != 0 &&
			(flags & (SV_FLAG_REPARSE_POINT | SV_FLAG_CLOUD_PLACEHOLDER)) != 0)
		{
			flags |= SV_FLAG_PHYSICAL_SIZE_UNKNOWN;
		}
		else if ((flags & SV_FLAG_REPARSE_POINT) != 0 && (flags & SV_FLAG_CLOUD_PLACEHOLDER) == 0)
		{
			flags |= SV_FLAG_PHYSICAL_SIZE_UNKNOWN;
		}

		return flags;
	}

	uint64_t GetLogicalSize(const WIN32_FIND_DATAW& findData)
	{
		return (static_cast<uint64_t>(findData.nFileSizeHigh) << 32) | findData.nFileSizeLow;
	}

	SV_RESULT ErrorToResult(DWORD error)
	{
		if (error == ERROR_ACCESS_DENIED || error == ERROR_SHARING_VIOLATION)
		{
			return SV_E_ACCESS_DENIED;
		}

		return SV_E_FAIL;
	}

	SV_RESULT GetPhysicalSize(const std::wstring& path, uint32_t flags, uint64_t& physicalSize)
	{
		physicalSize = 0;
		if ((flags & (SV_FLAG_CLOUD_PLACEHOLDER | SV_FLAG_REPARSE_POINT | SV_FLAG_DIRECTORY)) != 0)
		{
			return SV_OK;
		}

		DWORD sizeHigh = 0;
		SetLastError(ERROR_SUCCESS);
		const DWORD sizeLow = GetCompressedFileSizeW(path.c_str(), &sizeHigh);
		if (sizeLow == INVALID_FILE_SIZE && GetLastError() != ERROR_SUCCESS)
		{
			return ErrorToResult(GetLastError());
		}

		physicalSize = (static_cast<uint64_t>(sizeHigh) << 32) | sizeLow;
		return SV_OK;
	}

	template <typename TVisitor>
	SV_RESULT EnumerateDirectory(const std::wstring& directoryPath, TVisitor&& visitor)
	{
		std::wstring searchPath = JoinPath(directoryPath, L"*");
		WIN32_FIND_DATAW findData{};
		HANDLE rawFind = FindFirstFileExW(
			searchPath.c_str(),
			FindExInfoBasic,
			&findData,
			FindExSearchNameMatch,
			nullptr,
			FIND_FIRST_EX_LARGE_FETCH);

		if (rawFind == INVALID_HANDLE_VALUE && GetLastError() == ERROR_INVALID_PARAMETER)
		{
			rawFind = FindFirstFileExW(
				searchPath.c_str(),
				FindExInfoBasic,
				&findData,
				FindExSearchNameMatch,
				nullptr,
				0);
		}

		if (rawFind == INVALID_HANDLE_VALUE)
		{
			const DWORD error = GetLastError();
			return error == ERROR_FILE_NOT_FOUND ? SV_OK : ErrorToResult(error);
		}

		wil::unique_hfind findHandle(rawFind);
		do
		{
			if (findData.cFileName[0] == L'.' &&
				(findData.cFileName[1] == L'\0' ||
				 (findData.cFileName[1] == L'.' && findData.cFileName[2] == L'\0')))
			{
				continue;
			}

			const SV_RESULT result = visitor(findData);
			if (result != SV_OK)
			{
				return result;
			}
		} while (FindNextFileW(findHandle.get(), &findData));

		const DWORD error = GetLastError();
		return error == ERROR_NO_MORE_FILES ? SV_OK : ErrorToResult(error);
	}

	SV_RESULT MakeEntry(const std::wstring& parentPath, const WIN32_FIND_DATAW& findData, ScanEntry& entry)
	{
		entry.name = findData.cFileName;
		entry.fullPath = JoinPath(parentPath, entry.name);
		entry.flags = GetEntryFlags(findData);
		if ((entry.flags & SV_FLAG_DIRECTORY) == 0)
		{
			entry.logicalSize = GetLogicalSize(findData);
			const SV_RESULT result = GetPhysicalSize(entry.fullPath, entry.flags, entry.physicalSizeOnDisk);
			if (result == SV_E_ACCESS_DENIED)
			{
				entry.flags |= SV_FLAG_PHYSICAL_SIZE_UNKNOWN | SV_FLAG_SCAN_INCOMPLETE;
				return SV_OK;
			}
			return result;
		}
		return SV_OK;
	}

	SV_RESULT EmitEntry(
		const ScanEntry& entry,
		SV_SESSION_T& session,
		SV_SCAN_CALLBACK callback,
		void* userData,
		std::mutex& callbackMutex)
	{
		if (session.cancelRequested.load(std::memory_order_relaxed))
		{
			return SV_E_CANCELLED;
		}

		SV_SCAN_ENTRY abiEntry{
			entry.fullPath.c_str(),
			entry.name.c_str(),
			entry.logicalSize,
			entry.physicalSizeOnDisk,
			entry.flags,
			entry.childCount
		};

		std::lock_guard<std::mutex> lock(callbackMutex);
		if (session.cancelRequested.load(std::memory_order_relaxed))
		{
			return SV_E_CANCELLED;
		}

		callback(&abiEntry, userData);
		return SV_OK;
	}

	SV_RESULT ScanSubtree(
		ScanEntry& rootEntry,
		SV_SESSION_T& session)
	{
		std::vector<std::wstring> pendingDirectories;
		pendingDirectories.push_back(rootEntry.fullPath);

		while (!pendingDirectories.empty())
		{
			if (session.cancelRequested.load(std::memory_order_relaxed))
			{
				return SV_E_CANCELLED;
			}

			std::wstring directoryPath = std::move(pendingDirectories.back());
			pendingDirectories.pop_back();
			const bool isRootChild = directoryPath == rootEntry.fullPath;

			const SV_RESULT result = EnumerateDirectory(directoryPath, [&](const WIN32_FIND_DATAW& findData)
			{
				if (session.cancelRequested.load(std::memory_order_relaxed))
				{
					return SV_E_CANCELLED;
				}

				ScanEntry child;
				const SV_RESULT entryResult = MakeEntry(directoryPath, findData, child);
				if (entryResult != SV_OK)
				{
					return entryResult;
				}
				if (isRootChild)
				{
					++rootEntry.childCount;
				}

				if ((child.flags & SV_FLAG_PHYSICAL_SIZE_UNKNOWN) != 0)
				{
					rootEntry.flags |= SV_FLAG_PHYSICAL_SIZE_UNKNOWN;
				}
				if ((child.flags & SV_FLAG_SCAN_INCOMPLETE) != 0)
				{
					rootEntry.flags |= SV_FLAG_SCAN_INCOMPLETE;
				}

				if ((child.flags & SV_FLAG_DIRECTORY) != 0)
				{
					if ((child.flags & (SV_FLAG_REPARSE_POINT | SV_FLAG_CLOUD_PLACEHOLDER)) == 0)
					{
						pendingDirectories.push_back(std::move(child.fullPath));
					}
				}
				else
				{
					rootEntry.logicalSize += child.logicalSize;
					rootEntry.physicalSizeOnDisk += child.physicalSizeOnDisk;
				}

				return SV_OK;
			});

			if (result != SV_OK)
			{
				if (result == SV_E_ACCESS_DENIED)
				{
					rootEntry.flags |= SV_FLAG_SCAN_INCOMPLETE | SV_FLAG_PHYSICAL_SIZE_UNKNOWN;
					continue;
				}

				return result;
			}
		}

		return SV_OK;
	}

	void RecordFailure(std::atomic<int32_t>& result, SV_RESULT failure)
	{
		if (failure == SV_OK)
		{
			return;
		}

		int32_t expected = SV_OK;
		result.compare_exchange_strong(expected, failure, std::memory_order_relaxed);
	}
}

SV_RESULT ScanDescendantFiles(
	const std::wstring& rootPath,
	SV_SESSION_T& session,
	SV_SCAN_CALLBACK callback,
	void* userData)
{
	std::vector<std::wstring> pending{ AddExtendedPathPrefix(rootPath) };
	std::mutex callbackMutex;
	while (!pending.empty())
	{
		if (session.cancelRequested.load(std::memory_order_relaxed))
		{
			return SV_E_CANCELLED;
		}

		std::wstring directory = std::move(pending.back());
		pending.pop_back();
		const SV_RESULT result = EnumerateDirectory(directory, [&](const WIN32_FIND_DATAW& findData)
		{
			if (session.cancelRequested.load(std::memory_order_relaxed))
			{
				return SV_E_CANCELLED;
			}
			const uint32_t flags = GetEntryFlags(findData);
			if ((flags & SV_FLAG_DIRECTORY) != 0)
			{
				if ((flags & (SV_FLAG_REPARSE_POINT | SV_FLAG_CLOUD_PLACEHOLDER)) == 0)
				{
					pending.push_back(JoinPath(directory, findData.cFileName));
				}
				return SV_OK;
			}

			ScanEntry entry;
			entry.fullPath = JoinPath(directory, findData.cFileName);
			entry.name = findData.cFileName;
			entry.flags = flags | SV_FLAG_PHYSICAL_SIZE_UNKNOWN;
			entry.logicalSize = GetLogicalSize(findData);
			return EmitEntry(entry, session, callback, userData, callbackMutex);
		});
		if (result != SV_OK)
		{
			return result;
		}
	}
	return SV_OK;
}

SV_RESULT ScanWithWin32Fallback(
	const std::wstring& rootPath,
	bool recursive,
	SV_SESSION_T& session,
	SV_SCAN_CALLBACK callback,
	void* userData)
{
	if (session.cancelRequested.load(std::memory_order_relaxed))
	{
		return SV_E_CANCELLED;
	}

	const std::wstring extendedRootPath = AddExtendedPathPrefix(rootPath);
	const DWORD rootAttributes = GetFileAttributesW(extendedRootPath.c_str());
	if (rootAttributes == INVALID_FILE_ATTRIBUTES)
	{
		return ErrorToResult(GetLastError());
	}
	if ((rootAttributes & FILE_ATTRIBUTE_DIRECTORY) == 0)
	{
		return SV_E_INVALID_ARG;
	}

	std::vector<ScanEntry> immediateEntries;
	const SV_RESULT enumerateResult = EnumerateDirectory(extendedRootPath, [&](const WIN32_FIND_DATAW& findData)
	{
		if (session.cancelRequested.load(std::memory_order_relaxed))
		{
			return SV_E_CANCELLED;
		}

		ScanEntry entry;
		const SV_RESULT entryResult = MakeEntry(extendedRootPath, findData, entry);
		if (entryResult == SV_OK)
		{
			immediateEntries.push_back(std::move(entry));
		}
		return entryResult;
	});
	if (enumerateResult != SV_OK)
	{
		return enumerateResult;
	}

	if (session.cancelRequested.load(std::memory_order_relaxed))
	{
		return SV_E_CANCELLED;
	}

	if (immediateEntries.empty())
	{
		return SV_OK;
	}

	std::mutex callbackMutex;
	std::atomic<size_t> nextEntry{ 0 };
	std::atomic<int32_t> scanResult{ SV_OK };
	const unsigned int availableWorkers = std::max(1u, std::thread::hardware_concurrency());
	const size_t workerCount = std::min<size_t>({ immediateEntries.size(), availableWorkers, 8u });
	std::vector<std::jthread> workers;
	workers.reserve(workerCount);

	for (size_t workerIndex = 0; workerIndex < workerCount; ++workerIndex)
	{
		workers.emplace_back([&](std::stop_token stopToken)
		{
			try
			{
				while (!stopToken.stop_requested() &&
					!session.cancelRequested.load(std::memory_order_relaxed))
				{
					const size_t index = nextEntry.fetch_add(1, std::memory_order_relaxed);
					if (index >= immediateEntries.size())
					{
						return;
					}

					ScanEntry& entry = immediateEntries[index];
					if (!recursive && (entry.flags & SV_FLAG_DIRECTORY) != 0)
					{
						entry.flags |= SV_FLAG_PHYSICAL_SIZE_UNKNOWN;
					}
					if (recursive &&
						(entry.flags & SV_FLAG_DIRECTORY) != 0 &&
						(entry.flags & (SV_FLAG_REPARSE_POINT | SV_FLAG_CLOUD_PLACEHOLDER)) == 0)
					{
						const SV_RESULT subtreeResult = ScanSubtree(entry, session);
						if (subtreeResult != SV_OK)
						{
							RecordFailure(scanResult, subtreeResult);
							if (subtreeResult == SV_E_CANCELLED)
							{
								return;
							}
							continue;
						}
					}

					const SV_RESULT callbackResult = EmitEntry(entry, session, callback, userData, callbackMutex);
					if (callbackResult != SV_OK)
					{
						RecordFailure(scanResult, callbackResult);
						return;
					}
				}
			}
			catch (...)
			{
				RecordFailure(scanResult, SV_E_FAIL);
			}
		});
	}

	for (auto& worker : workers)
	{
		worker.join();
	}

	if (session.cancelRequested.load(std::memory_order_relaxed))
	{
		return SV_E_CANCELLED;
	}

	return static_cast<SV_RESULT>(scanResult.load(std::memory_order_relaxed));
}
