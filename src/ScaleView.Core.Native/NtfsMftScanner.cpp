#include "pch.h"
#include "NativeScannerInternal.h"

#include <wil/resource.h>
#include <winioctl.h>

#include <algorithm>
#include <cstring>
#include <limits>
#include <string>
#include <unordered_map>
#include <vector>

namespace
{
	struct MftNode
	{
		uint64_t fileReferenceNumber = 0;
		uint64_t parentFileReferenceNumber = 0;
		std::wstring name;
		uint32_t flags = SV_FLAG_NONE;
		uint64_t logicalSize = 0;
		uint64_t physicalSizeOnDisk = 0;
		uint64_t childCount = 0;
		std::vector<size_t> children;
	};

	uint64_t LowFileReferenceNumber(const FILE_ID_128& fileId)
	{
		uint64_t result = 0;
		std::memcpy(&result, fileId.Identifier, sizeof(result));
		return result;
	}

	uint32_t ConvertFileAttributes(DWORD attributes)
	{
		uint32_t flags = SV_FLAG_NONE;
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

	bool TryOpenVolume(const std::wstring& rootPath, wil::unique_handle& volumeHandle, uint64_t& rootReferenceNumber)
	{
		std::wstring extendedRoot = AddExtendedPathPrefix(rootPath);
		wil::unique_handle rootHandle(CreateFileW(
			extendedRoot.c_str(),
			FILE_READ_ATTRIBUTES,
			FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
			nullptr,
			OPEN_EXISTING,
			FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
			nullptr));
		if (!rootHandle)
		{
			return false;
		}

		FILE_ID_INFO rootId{};
		if (!GetFileInformationByHandleEx(rootHandle.get(), FileIdInfo, &rootId, sizeof(rootId)))
		{
			return false;
		}
		rootReferenceNumber = LowFileReferenceNumber(rootId.FileId);

		wchar_t volumePath[MAX_PATH + 1]{};
		if (!GetVolumePathNameW(extendedRoot.c_str(), volumePath, static_cast<DWORD>(std::size(volumePath))))
		{
			return false;
		}
		if (volumePath[0] == L'\0' || volumePath[1] != L':')
		{
			return false;
		}
		if (GetDriveTypeW(volumePath) == DRIVE_REMOTE)
		{
			return false;
		}

		wchar_t fileSystemName[MAX_PATH + 1]{};
		if (!GetVolumeInformationW(volumePath, nullptr, 0, nullptr, nullptr, nullptr, fileSystemName,
			static_cast<DWORD>(std::size(fileSystemName))) || _wcsicmp(fileSystemName, L"NTFS") != 0)
		{
			return false;
		}

		std::wstring volumeDevice = L"\\\\.\\";
		volumeDevice.push_back(volumePath[0]);
		volumeDevice.push_back(L':');
		volumeHandle.reset(CreateFileW(
			volumeDevice.c_str(),
			GENERIC_READ,
			FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
			nullptr,
			OPEN_EXISTING,
			FILE_ATTRIBUTE_NORMAL,
			nullptr));
		return static_cast<bool>(volumeHandle);
	}

	bool ReadMftRecords(HANDLE volumeHandle, SV_SESSION_T& session, std::vector<MftNode>& nodes)
	{
		NTFS_VOLUME_DATA_BUFFER volumeData{};
		DWORD volumeDataBytes = 0;
		if (!DeviceIoControl(
			volumeHandle,
			FSCTL_GET_NTFS_VOLUME_DATA,
			nullptr,
			0,
			&volumeData,
			sizeof(volumeData),
			&volumeDataBytes,
			nullptr) || volumeDataBytes < sizeof(volumeData))
		{
			return false;
		}

		std::vector<std::byte> buffer(1024 * 1024);
		MFT_ENUM_DATA_V0 request{};
		request.StartFileReferenceNumber = 0;
		request.LowUsn = 0;
		request.HighUsn = std::numeric_limits<USN>::max();

		for (;;)
		{
			if (session.cancelRequested.load(std::memory_order_relaxed))
			{
				return false;
			}

			DWORD bytesReturned = 0;
			const BOOL succeeded = DeviceIoControl(
				volumeHandle,
				FSCTL_ENUM_USN_DATA,
				&request,
				sizeof(request),
				buffer.data(),
				static_cast<DWORD>(buffer.size()),
				&bytesReturned,
				nullptr);
			if (!succeeded)
			{
				const DWORD error = GetLastError();
				if (error == ERROR_HANDLE_EOF)
				{
					return true;
				}
				return false;
			}

			if (bytesReturned <= sizeof(DWORDLONG))
			{
				return true;
			}

			DWORDLONG nextFileReferenceNumber = 0;
			std::memcpy(&nextFileReferenceNumber, buffer.data(), sizeof(nextFileReferenceNumber));
			size_t offset = sizeof(DWORDLONG);
			const size_t returnedBytes = bytesReturned;

			while (offset + sizeof(USN_RECORD_COMMON_HEADER) <= returnedBytes)
			{
				if (session.cancelRequested.load(std::memory_order_relaxed))
				{
					return false;
				}

				const auto* header = reinterpret_cast<const USN_RECORD_COMMON_HEADER*>(buffer.data() + offset);
				if (header->RecordLength < sizeof(USN_RECORD_COMMON_HEADER) ||
					offset + header->RecordLength > returnedBytes)
				{
					return false;
				}

				if (header->MajorVersion == 2 && header->RecordLength >= sizeof(USN_RECORD_V2))
				{
					const auto* record = reinterpret_cast<const USN_RECORD_V2*>(header);
					if (static_cast<uint32_t>(record->FileNameOffset) +
						static_cast<uint32_t>(record->FileNameLength) <= header->RecordLength &&
						(record->FileNameLength % sizeof(wchar_t)) == 0)
					{
						MftNode node;
						node.fileReferenceNumber = static_cast<uint64_t>(record->FileReferenceNumber);
						node.parentFileReferenceNumber = static_cast<uint64_t>(record->ParentFileReferenceNumber);
						node.flags = ConvertFileAttributes(record->FileAttributes);
						const auto* name = reinterpret_cast<const wchar_t*>(
							reinterpret_cast<const std::byte*>(record) + record->FileNameOffset);
						node.name.assign(name, record->FileNameLength / sizeof(wchar_t));
						nodes.push_back(std::move(node));
					}
				}

				offset += header->RecordLength;
			}

			if (nextFileReferenceNumber <= request.StartFileReferenceNumber)
			{
				return false;
			}
			request.StartFileReferenceNumber = nextFileReferenceNumber;
		}
	}

	bool IsVolumeOpenFileByIdUnsupported(DWORD error) noexcept
	{
		return error == ERROR_NOT_SUPPORTED || error == ERROR_INVALID_FUNCTION || error == ERROR_INVALID_PARAMETER;
	}

	bool TryReadNodeSize(HANDLE volumeHandle, MftNode& node)
	{
		if ((node.flags & SV_FLAG_DIRECTORY) != 0)
		{
			return true;
		}

		FILE_ID_DESCRIPTOR descriptor{};
		descriptor.dwSize = sizeof(descriptor);
		descriptor.Type = FileIdType;
		descriptor.FileId.QuadPart = static_cast<LONGLONG>(node.fileReferenceNumber);
		wil::unique_handle fileHandle(OpenFileById(
			volumeHandle,
			&descriptor,
			FILE_READ_ATTRIBUTES,
			FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
			nullptr,
			FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT));
		if (!fileHandle)
		{
			if (IsVolumeOpenFileByIdUnsupported(GetLastError()))
			{
				return false;
			}
			node.flags |= SV_FLAG_PHYSICAL_SIZE_UNKNOWN | SV_FLAG_SCAN_INCOMPLETE;
			return true;
		}

		FILE_STANDARD_INFO standardInfo{};
		if (!GetFileInformationByHandleEx(fileHandle.get(), FileStandardInfo, &standardInfo, sizeof(standardInfo)))
		{
			if (IsVolumeOpenFileByIdUnsupported(GetLastError()))
			{
				return false;
			}
			node.flags |= SV_FLAG_PHYSICAL_SIZE_UNKNOWN | SV_FLAG_SCAN_INCOMPLETE;
			return true;
		}

		node.logicalSize = standardInfo.EndOfFile.QuadPart > 0
			? static_cast<uint64_t>(standardInfo.EndOfFile.QuadPart)
			: 0;
		if ((node.flags & (SV_FLAG_CLOUD_PLACEHOLDER | SV_FLAG_PHYSICAL_SIZE_UNKNOWN)) != 0)
		{
			node.physicalSizeOnDisk = 0;
		}
		else if (standardInfo.AllocationSize.QuadPart < 0)
		{
			node.flags |= SV_FLAG_PHYSICAL_SIZE_UNKNOWN;
		}
		else
		{
			node.physicalSizeOnDisk = static_cast<uint64_t>(standardInfo.AllocationSize.QuadPart);
		}

		return true;
	}


}

SV_RESULT TryScanNtfsMft(
	const std::wstring& rootPath,
	bool recursive,
	SV_SESSION_T& session,
	SV_SCAN_CALLBACK callback,
	void* userData,
	bool& handled)
{
	handled = false;
	wil::unique_handle volumeHandle;
	uint64_t rootReferenceNumber = 0;
	if (!TryOpenVolume(rootPath, volumeHandle, rootReferenceNumber))
	{
		return SV_OK;
	}

	std::vector<MftNode> nodes;
	if (!ReadMftRecords(volumeHandle.get(), session, nodes))
	{
		if (session.cancelRequested.load(std::memory_order_relaxed))
		{
			handled = true;
			return SV_E_CANCELLED;
		}
		return SV_OK;
	}

	std::unordered_map<uint64_t, size_t> nodeIndices;
	nodeIndices.reserve(nodes.size());
	for (size_t index = 0; index < nodes.size(); ++index)
	{
		nodeIndices.try_emplace(nodes[index].fileReferenceNumber, index);
	}

	const auto rootIterator = nodeIndices.find(rootReferenceNumber);
	if (rootIterator == nodeIndices.end())
	{
		return SV_OK;
	}
	const size_t rootIndex = rootIterator->second;

	for (size_t index = 0; index < nodes.size(); ++index)
	{
		if (index == rootIndex)
		{
			continue;
		}
		const auto parentIterator = nodeIndices.find(nodes[index].parentFileReferenceNumber);
		if (parentIterator != nodeIndices.end())
		{
			nodes[parentIterator->second].children.push_back(index);
		}
	}

	std::vector<uint8_t> reachable(nodes.size(), 0);
	std::vector<size_t> pending{ rootIndex };
	std::vector<size_t> traversal;
	reachable[rootIndex] = 1;
	while (!pending.empty())
	{
		if (session.cancelRequested.load(std::memory_order_relaxed))
		{
			handled = true;
			return SV_E_CANCELLED;
		}

		const size_t current = pending.back();
		pending.pop_back();
		traversal.push_back(current);
		MftNode& node = nodes[current];
		if (current != rootIndex && (node.flags & SV_FLAG_DIRECTORY) == 0 && !TryReadNodeSize(volumeHandle.get(), node))
		{
			return SV_OK;
		}

		if ((node.flags & SV_FLAG_DIRECTORY) != 0 &&
			(node.flags & (SV_FLAG_REPARSE_POINT | SV_FLAG_CLOUD_PLACEHOLDER)) == 0)
		{
			for (const size_t child : node.children)
			{
				if (reachable[child] == 0)
				{
					reachable[child] = 1;
					pending.push_back(child);
				}
			}
		}
	}

	if (recursive)
	{
		for (auto iterator = traversal.rbegin(); iterator != traversal.rend(); ++iterator)
		{
			if (*iterator == rootIndex)
			{
				continue;
			}

			MftNode& node = nodes[*iterator];
			if ((node.flags & SV_FLAG_DIRECTORY) == 0 ||
				(node.flags & (SV_FLAG_REPARSE_POINT | SV_FLAG_CLOUD_PLACEHOLDER)) != 0)
			{
				continue;
			}

			node.logicalSize = 0;
			node.physicalSizeOnDisk = 0;
			node.childCount = 0;
			for (const size_t child : node.children)
			{
				if (reachable[child] != 0)
				{
					++node.childCount;
					node.logicalSize += nodes[child].logicalSize;
					node.physicalSizeOnDisk += nodes[child].physicalSizeOnDisk;
					if ((nodes[child].flags & SV_FLAG_PHYSICAL_SIZE_UNKNOWN) != 0)
					{
						node.flags |= SV_FLAG_PHYSICAL_SIZE_UNKNOWN;
					}
					if ((nodes[child].flags & SV_FLAG_SCAN_INCOMPLETE) != 0)
					{
						node.flags |= SV_FLAG_SCAN_INCOMPLETE;
					}
				}
			}
		}
	}

	const std::wstring extendedRoot = AddExtendedPathPrefix(rootPath);
	for (const size_t childIndex : nodes[rootIndex].children)
	{
		if (session.cancelRequested.load(std::memory_order_relaxed))
		{
			handled = true;
			return SV_E_CANCELLED;
		}
		if (reachable[childIndex] == 0)
		{
			continue;
		}

		MftNode& node = nodes[childIndex];
		if (!recursive && (node.flags & SV_FLAG_DIRECTORY) != 0)
		{
			node.flags |= SV_FLAG_PHYSICAL_SIZE_UNKNOWN;
		}
		const std::wstring fullPath = JoinPath(extendedRoot, node.name);
		SV_SCAN_ENTRY entry{
			fullPath.c_str(),
			node.name.c_str(),
			node.logicalSize,
			node.physicalSizeOnDisk,
			node.flags,
			node.childCount
		};
		callback(&entry, userData);
		if (session.cancelRequested.load(std::memory_order_relaxed))
		{
			handled = true;
			return SV_E_CANCELLED;
		}
	}

	handled = true;
	return SV_OK;
}
