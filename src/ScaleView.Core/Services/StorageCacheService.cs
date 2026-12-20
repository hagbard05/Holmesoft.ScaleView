using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using ScaleView.Core.Interop;
using ScaleView.Core.Models;
using Windows.Storage;

namespace ScaleView.Core.Services;

public sealed class StorageCacheService
{
	private const int CurrentSchemaVersion = 2;
	private const uint UsnReasonFileDelete = 0x00000200;
	private const uint UsnReasonRenameOldName = 0x00001000;
	private const uint UsnRemovalReasons = UsnReasonFileDelete | UsnReasonRenameOldName;
	private readonly string _databasePath;
	private readonly string _databaseDirectory;
	private readonly HashSet<string> _selfCacheFileNames;
	private readonly SemaphoreSlim _initializationGate = new(1, 1);
	private readonly SemaphoreSlim _databaseGate = new(1, 1);
	private Task? _initializationTask;

	public StorageCacheService(string? databasePath = null)
	{
		_databasePath = databasePath ?? GetDefaultDatabasePath();
		var normalizedDatabasePath = NormalizePath(_databasePath);
		_databaseDirectory = NormalizePath(Path.GetDirectoryName(normalizedDatabasePath) ?? normalizedDatabasePath);
		var dbFileName = Path.GetFileName(normalizedDatabasePath);
		_selfCacheFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
		{
			dbFileName,
			dbFileName + "-wal",
			dbFileName + "-shm",
			dbFileName + "-journal"
		};
	}

	public string DatabasePath => _databasePath;

	public async Task InitializeAsync(CancellationToken cancellationToken = default)
	{
		await _initializationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
		Task initializationTask;
		try
		{
			if (_initializationTask is null || _initializationTask.IsFaulted || _initializationTask.IsCanceled)
			{
				_initializationTask = InitializeDatabaseAsync(CancellationToken.None);
			}
			initializationTask = _initializationTask;
		}
		finally
		{
			_initializationGate.Release();
		}

		await initializationTask.WaitAsync(cancellationToken).ConfigureAwait(false);
	}

	public async Task<IReadOnlyList<CachedFileSystemNode>> TryGetCachedChildrenAsync(
		string parentPath,
		CancellationToken cancellationToken = default)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(parentPath);
		await InitializeAsync(cancellationToken).ConfigureAwait(false);
		await _databaseGate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
			await using var command = connection.CreateCommand();
			command.CommandText = """
				SELECT FullPath, Name, LogicalSize, PhysicalSizeOnDisk, IsDirectory, IsCloudPlaceholder, ChildCount, MediaCategory
				FROM CachedNodes
				WHERE ParentPath = $parentPath COLLATE WINPATH
				ORDER BY Name COLLATE NOCASE;
				""";
			command.Parameters.AddWithValue("$parentPath", NormalizePath(parentPath));

			var cachedNodes = new List<CachedFileSystemNode>();
			await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
			while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			{
				var fullPath = reader.GetString(0);
				var isDirectory = reader.GetInt64(4) != 0;
				var node = new FileSystemNode(
					fullPath,
					reader.GetString(1),
					FromDatabaseInteger(reader.GetInt64(2)),
					FromDatabaseInteger(reader.GetInt64(3)),
					isDirectory,
					reader.GetInt64(5) != 0,
					FromDatabaseInteger(reader.GetInt64(6)));
				cachedNodes.Add(new CachedFileSystemNode(node, reader.GetString(7), null));
			}
			await reader.DisposeAsync().ConfigureAwait(false);

			for (var index = 0; index < cachedNodes.Count; index++)
			{
				cancellationToken.ThrowIfCancellationRequested();
				var item = cachedNodes[index];
				if (item.Node.IsDirectory)
				{
					var composition = await GetMediaCompositionAsync(connection, item.Node.FullPath, cancellationToken).ConfigureAwait(false);
					cachedNodes[index] = item with { MediaComposition = composition };
				}
			}

			return cachedNodes;
		}
		finally
		{
			_databaseGate.Release();
		}
	}

	public Task UpsertNodesAsync(IEnumerable<FileSystemNode> nodes, CancellationToken cancellationToken = default) =>
		UpsertNodesAsync(nodes, null, null, cancellationToken);

	public Task ReplaceScanAsync(string directoryPath, IEnumerable<FileSystemNode> nodes,
		IAsyncEnumerable<FileSystemNode> descendantFiles, CancellationToken cancellationToken = default)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
		ArgumentNullException.ThrowIfNull(descendantFiles);
		return UpsertNodesAsync(nodes, NormalizePath(directoryPath), descendantFiles, cancellationToken);
	}

	private async Task UpsertNodesAsync(IEnumerable<FileSystemNode> nodes, string? directoryPath,
		IAsyncEnumerable<FileSystemNode>? descendantFiles, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(nodes);
		var nodeSnapshot = nodes.ToArray();
		var mediaSnapshot = descendantFiles ?? EnumerateFilesAsync(nodeSnapshot, cancellationToken);
		if (directoryPath is null && nodeSnapshot.Length == 0)
		{
			return;
		}

		await InitializeAsync(cancellationToken).ConfigureAwait(false);
		await _databaseGate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
			await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
			if (directoryPath is not null)
			{
				var prefix = EnsureTrailingSeparator(directoryPath);
				await using var delete = connection.CreateCommand();
				delete.Transaction = (SqliteTransaction)transaction;
				delete.CommandText = "DELETE FROM MediaFiles WHERE FullPath >= $prefix COLLATE WINPATH AND FullPath < $upperBound COLLATE WINPATH;";
				delete.Parameters.AddWithValue("$prefix", prefix);
				delete.Parameters.AddWithValue("$upperBound", prefix[..^1] + (char)(prefix[^1] + 1));
				await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
			}
			foreach (var node in nodeSnapshot)
			{
				cancellationToken.ThrowIfCancellationRequested();
				var fullPath = NormalizePath(node.FullPath);
				var parentPath = NormalizePath(Path.GetDirectoryName(fullPath) ?? Path.GetPathRoot(fullPath) ?? string.Empty);
				await using var command = connection.CreateCommand();
				command.Transaction = (SqliteTransaction)transaction;
				command.CommandText = """
					INSERT INTO CachedNodes (
						FullPath, ParentPath, Name, LogicalSize, PhysicalSizeOnDisk, IsDirectory,
						IsCloudPlaceholder, ChildCount, MediaCategory, LastUpdatedUtc)
					VALUES (
						$fullPath, $parentPath, $name, $logicalSize, $physicalSizeOnDisk, $isDirectory,
						$isCloudPlaceholder, $childCount, $mediaCategory, $lastUpdatedUtc)
					ON CONFLICT(FullPath COLLATE WINPATH) DO UPDATE SET
						FullPath = excluded.FullPath,
						ParentPath = excluded.ParentPath,
						Name = excluded.Name,
						LogicalSize = excluded.LogicalSize,
						PhysicalSizeOnDisk = excluded.PhysicalSizeOnDisk,
						IsDirectory = excluded.IsDirectory,
						IsCloudPlaceholder = excluded.IsCloudPlaceholder,
						ChildCount = excluded.ChildCount,
						MediaCategory = excluded.MediaCategory,
						LastUpdatedUtc = excluded.LastUpdatedUtc;
					""";
				command.Parameters.AddWithValue("$fullPath", fullPath);
				command.Parameters.AddWithValue("$parentPath", parentPath);
				command.Parameters.AddWithValue("$name", node.Name);
				command.Parameters.AddWithValue("$logicalSize", ToDatabaseInteger(node.LogicalSize));
				command.Parameters.AddWithValue("$physicalSizeOnDisk", ToDatabaseInteger(node.PhysicalSizeOnDisk));
				command.Parameters.AddWithValue("$isDirectory", node.IsDirectory ? 1 : 0);
				command.Parameters.AddWithValue("$isCloudPlaceholder", node.IsCloudPlaceholder ? 1 : 0);
				command.Parameters.AddWithValue("$childCount", ToDatabaseInteger(node.ChildCount));
				command.Parameters.AddWithValue("$mediaCategory", ClassifyMediaCategory(node.Name, node.IsDirectory));
				command.Parameters.AddWithValue("$lastUpdatedUtc", DateTimeOffset.UtcNow.ToString("O"));
				await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
			}

			await using var mediaCommand = connection.CreateCommand();
			mediaCommand.Transaction = (SqliteTransaction)transaction;
			mediaCommand.CommandText = """
				INSERT INTO MediaFiles(FullPath, MediaCategory, LogicalSize) VALUES($path, $category, $size)
				ON CONFLICT(FullPath) DO UPDATE SET MediaCategory = excluded.MediaCategory, LogicalSize = excluded.LogicalSize;
				""";
			var pathParameter = mediaCommand.Parameters.Add("$path", SqliteType.Text);
			var categoryParameter = mediaCommand.Parameters.Add("$category", SqliteType.Text);
			var sizeParameter = mediaCommand.Parameters.Add("$size", SqliteType.Integer);
			await foreach (var file in mediaSnapshot.WithCancellation(cancellationToken).ConfigureAwait(false))
			{
				cancellationToken.ThrowIfCancellationRequested();
				if (file.IsDirectory || !file.IsScanComplete)
				{
					throw new ArgumentException("Media snapshots require complete file entries.", nameof(descendantFiles));
				}
				var filePath = NormalizePath(file.FullPath);
				if (directoryPath is not null && !filePath.StartsWith(EnsureTrailingSeparator(directoryPath), StringComparison.OrdinalIgnoreCase))
				{
					throw new ArgumentException("Media snapshot entries must be descendants of the scanned directory.", nameof(descendantFiles));
				}
				pathParameter.Value = filePath;
				categoryParameter.Value = ClassifyMediaCategory(file.Name);
				sizeParameter.Value = ToDatabaseInteger(file.LogicalSize);
				await mediaCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
			}
			cancellationToken.ThrowIfCancellationRequested();
			await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			_databaseGate.Release();
		}
	}

	private static async IAsyncEnumerable<FileSystemNode> EnumerateFilesAsync(
		IEnumerable<FileSystemNode> nodes, [EnumeratorCancellation] CancellationToken cancellationToken)
	{
		await Task.CompletedTask.ConfigureAwait(false);
		foreach (var node in nodes)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (!node.IsDirectory)
			{
				yield return node;
			}
		}
	}

	public async Task<string?> GetMediaCompositionAsync(string directoryPath, CancellationToken cancellationToken = default)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
		await InitializeAsync(cancellationToken).ConfigureAwait(false);
		await _databaseGate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
			return await GetMediaCompositionAsync(connection, NormalizePath(directoryPath), cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			_databaseGate.Release();
		}
	}

	public Task<bool> SyncVolumeDeltasAsync(char driveLetter, CancellationToken cancellationToken = default) =>
		SyncVolumeDeltasAsync(driveLetter, targetDirectoryPath: null, cancellationToken);

	public async Task<bool> SyncVolumeDeltasAsync(
		char driveLetter,
		string? targetDirectoryPath,
		CancellationToken cancellationToken = default)
	{
		driveLetter = char.ToUpperInvariant(driveLetter);
		if (driveLetter is < 'A' or > 'Z')
		{
			throw new ArgumentOutOfRangeException(nameof(driveLetter), "A drive letter from A to Z is required.");
		}

		await InitializeAsync(cancellationToken).ConfigureAwait(false);
		var checkpoint = await ReadCheckpointAsync(driveLetter, cancellationToken).ConfigureAwait(false);
		var status = await Task.Run(() =>
		{
			var result = NativeBridge.sv_query_usn_checkpoint(driveLetter, out var current);
			return (Result: result, Checkpoint: current);
		}, cancellationToken).ConfigureAwait(false);
		if (status.Result != NativeResult.Success)
		{
			if (status.Result is NativeResult.AccessDenied or NativeResult.NotSupported)
			{
				return false;
			}
			throw new InvalidOperationException($"Could not query the {driveLetter}: USN journal (status {status.Result}).");
		}

		if (checkpoint is null)
		{
			await InvalidateDriveAsync(driveLetter, cancellationToken).ConfigureAwait(false);
			return false;
		}

		var currentCheckpoint = status.Checkpoint;
		if (checkpoint.Value.JournalId != currentCheckpoint.JournalId ||
			checkpoint.Value.NextUsn < currentCheckpoint.LowestValidUsn ||
			checkpoint.Value.NextUsn > currentCheckpoint.NextUsn)
		{
			await InvalidateDriveAsync(driveLetter, cancellationToken).ConfigureAwait(false);
			return false;
		}

		var cachedParentPaths = await GetCachedParentPathsAsync(driveLetter, cancellationToken).ConfigureAwait(false);
		if (cachedParentPaths.Count == 0)
		{
			await SaveCheckpointAsync(driveLetter, currentCheckpoint.JournalId, currentCheckpoint.NextUsn, cancellationToken).ConfigureAwait(false);
			return true;
		}

		var callbackState = new UsnCallbackState(_selfCacheFileNames);
		var callbackHandle = GCHandle.Alloc(callbackState);
		(NativeResult Result, long NewNextUsn) readOutcome;
		try
		{
			var callbackData = GCHandle.ToIntPtr(callbackHandle);
			readOutcome = await Task.Run(
				() => ReadUsnChanges(driveLetter, checkpoint.Value.JournalId, checkpoint.Value.NextUsn, callbackData),
				cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			callbackHandle.Free();
		}
		var readResult = readOutcome.Result;
		var newNextUsn = readOutcome.NewNextUsn;

		if (readResult == NativeResult.JournalInvalid)
		{
			await InvalidateDriveAsync(driveLetter, cancellationToken).ConfigureAwait(false);
			return false;
		}
		if (readResult is NativeResult.AccessDenied or NativeResult.NotSupported)
		{
			return false;
		}
		if (readResult != NativeResult.Success)
		{
			throw new InvalidOperationException($"Could not read the {driveLetter}: USN journal (status {readResult}).");
		}
		if (callbackState.Error is not null)
		{
			throw new InvalidOperationException("The USN journal callback failed.", callbackState.Error);
		}
		if (newNextUsn < checkpoint.Value.NextUsn)
		{
			await InvalidateDriveAsync(driveLetter, cancellationToken).ConfigureAwait(false);
			return false;
		}

		if (callbackState.ParentChanges.Count == 0)
		{
			await SaveCheckpointAsync(driveLetter, currentCheckpoint.JournalId, newNextUsn, cancellationToken).ConfigureAwait(false);
			return true;
		}

		var uniqueParentIds = callbackState.ParentChanges.Keys.ToArray();
		var resolveState = new ResolvePathCallbackState();
		var resolveHandle = GCHandle.Alloc(resolveState);
		NativeResult resolveResult;
		try
		{
			var resolveData = GCHandle.ToIntPtr(resolveHandle);
			resolveResult = await Task.Run(
				() => ResolveFileIds(driveLetter, uniqueParentIds, resolveData),
				cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			resolveHandle.Free();
		}
		if (resolveResult is NativeResult.AccessDenied or NativeResult.NotSupported)
		{
			return false;
		}
		if (resolveResult != NativeResult.Success)
		{
			throw new InvalidOperationException($"Could not resolve changed paths on {driveLetter}: (status {resolveResult}).");
		}
		if (resolveState.Error is not null)
		{
			throw new InvalidOperationException("The path resolution callback failed.", resolveState.Error);
		}

		var pathChanges = new List<UsnPathChange>(resolveState.ResolvedPaths.Count + callbackState.RemovedEntries.Count);
		foreach (var (parentFrn, rawParentPath) in resolveState.ResolvedPaths)
		{
			var hasNonSelfCacheChange = callbackState.ParentChanges[parentFrn];
			pathChanges.Add(new UsnPathChange(rawParentPath, FileName: null, IsRemoval: false, OnlySelfCacheFiles: !hasNonSelfCacheChange));
		}
		foreach (var (parentFrn, fileName) in callbackState.RemovedEntries)
		{
			if (resolveState.ResolvedPaths.TryGetValue(parentFrn, out var rawParentPath))
			{
				pathChanges.Add(new UsnPathChange(rawParentPath, fileName, IsRemoval: true, OnlySelfCacheFiles: false));
			}
		}

		return await ApplyUsnChangesAsync(
			driveLetter,
			currentCheckpoint.JournalId,
			newNextUsn,
			cachedParentPaths,
			pathChanges,
			targetDirectoryPath,
			cancellationToken).ConfigureAwait(false);
	}

	internal async Task<bool> ApplyUsnChangesAsync(
		char driveLetter,
		ulong journalId,
		long newNextUsn,
		IReadOnlyCollection<UsnPathChange> changes,
		string? targetDirectoryPath = null,
		CancellationToken cancellationToken = default)
	{
		driveLetter = char.ToUpperInvariant(driveLetter);
		await InitializeAsync(cancellationToken).ConfigureAwait(false);
		var cachedParentPaths = await GetCachedParentPathsAsync(driveLetter, cancellationToken).ConfigureAwait(false);
		return await ApplyUsnChangesAsync(
			driveLetter,
			journalId,
			newNextUsn,
			cachedParentPaths,
			changes,
			targetDirectoryPath,
			cancellationToken).ConfigureAwait(false);
	}

	public async Task<VolumeCheckpoint?> QueryVolumeCheckpointAsync(char driveLetter, CancellationToken cancellationToken = default)
	{
		driveLetter = char.ToUpperInvariant(driveLetter);
		var result = await Task.Run(() =>
		{
			var nativeResult = NativeBridge.sv_query_usn_checkpoint(driveLetter, out var checkpoint);
			return (Result: nativeResult, Checkpoint: checkpoint);
		}, cancellationToken).ConfigureAwait(false);
		if (result.Result == NativeResult.NotSupported || result.Result == NativeResult.AccessDenied)
		{
			return null;
		}
		if (result.Result != NativeResult.Success)
		{
			throw new InvalidOperationException($"Could not query the {driveLetter}: USN checkpoint (status {result.Result}).");
		}

		return new VolumeCheckpoint(
			driveLetter,
			result.Checkpoint.JournalId,
			result.Checkpoint.NextUsn,
			result.Checkpoint.LowestValidUsn);
	}

	public Task SaveVolumeCheckpointAsync(VolumeCheckpoint checkpoint, CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(checkpoint);
		if (checkpoint.DriveLetter is < 'A' or > 'Z' || checkpoint.JournalId == 0 || checkpoint.NextUsn < 0)
		{
			throw new ArgumentOutOfRangeException(nameof(checkpoint), "The USN checkpoint is invalid.");
		}

		return SaveCheckpointAsync(checkpoint.DriveLetter, checkpoint.JournalId, checkpoint.NextUsn, cancellationToken);
	}

	public async Task<string> GetJournalModeAsync(CancellationToken cancellationToken = default)
	{
		await InitializeAsync(cancellationToken).ConfigureAwait(false);
		await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
		await using var command = connection.CreateCommand();
		command.CommandText = "PRAGMA journal_mode;";
		return Convert.ToString(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) ?? string.Empty;
	}

	public static string ClassifyMediaCategory(string name, bool isDirectory = false)
	{
		if (isDirectory)
		{
			return "Other";
		}

		var extension = Path.GetExtension(name);
		if (VideoExtensions.Contains(extension)) return "Video";
		if (AudioExtensions.Contains(extension)) return "Audio";
		if (ImageExtensions.Contains(extension)) return "Image";
		if (ArchiveExtensions.Contains(extension)) return "Archive";
		if (DocumentExtensions.Contains(extension)) return "Document";
		return "Other";
	}

	private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
	{
		".3gp", ".avi", ".m4v", ".mkv", ".mov", ".mp4", ".mpeg", ".mpg", ".ts", ".webm", ".wmv"
	};
	private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
	{
		".aac", ".aiff", ".alac", ".flac", ".m4a", ".mp3", ".ogg", ".wav", ".wma"
	};
	private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
	{
		".avif", ".bmp", ".gif", ".heic", ".jpeg", ".jpg", ".png", ".raw", ".svg", ".tif", ".tiff", ".webp"
	};
	private static readonly HashSet<string> ArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
	{
		".7z", ".bz2", ".cab", ".gz", ".rar", ".tar", ".zip"
	};
	private static readonly HashSet<string> DocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
	{
		".csv", ".doc", ".docx", ".md", ".odp", ".ods", ".odt", ".pdf", ".ppt", ".pptx", ".rtf", ".txt", ".xls", ".xlsx"
	};

	private async Task InitializeDatabaseAsync(CancellationToken cancellationToken)
	{
		await _databaseGate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			Directory.CreateDirectory(Path.GetDirectoryName(_databasePath)!);
			await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
			await using var command = connection.CreateCommand();
			command.CommandText = """
				PRAGMA journal_mode=WAL;
				PRAGMA synchronous=NORMAL;
				CREATE TABLE IF NOT EXISTS VolumeCheckpoints (
					DriveLetter TEXT PRIMARY KEY,
					JournalId INTEGER NOT NULL,
					NextUsn INTEGER NOT NULL,
					UpdatedUtc TEXT NOT NULL
				);
				CREATE TABLE IF NOT EXISTS CachedNodes (
					FullPath TEXT PRIMARY KEY,
					ParentPath TEXT NOT NULL,
					Name TEXT NOT NULL,
					LogicalSize INTEGER NOT NULL,
					PhysicalSizeOnDisk INTEGER NOT NULL,
					IsDirectory INTEGER NOT NULL,
					IsCloudPlaceholder INTEGER NOT NULL,
					ChildCount INTEGER NOT NULL,
					MediaCategory TEXT NOT NULL,
					LastUpdatedUtc TEXT NOT NULL
				);
				CREATE INDEX IF NOT EXISTS IX_CachedNodes_ParentPath ON CachedNodes(ParentPath);
				""";
			await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

			await using var versionCommand = connection.CreateCommand();
			versionCommand.CommandText = "PRAGMA user_version;";
			var schemaVersion = Convert.ToInt32(await versionCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
			if (schemaVersion > CurrentSchemaVersion)
			{
				throw new InvalidOperationException($"Cache schema version {schemaVersion} is newer than supported version {CurrentSchemaVersion}.");
			}
			if (schemaVersion < CurrentSchemaVersion)
			{
				await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
				await using var migration = connection.CreateCommand();
				migration.Transaction = (SqliteTransaction)transaction;
				migration.CommandText = $"""
					DELETE FROM CachedNodes WHERE rowid IN (
						SELECT rowid FROM (
							SELECT rowid, ROW_NUMBER() OVER (
								PARTITION BY FullPath COLLATE WINPATH ORDER BY LastUpdatedUtc DESC, rowid DESC) AS position
							FROM CachedNodes
						) WHERE position > 1
					);
					CREATE UNIQUE INDEX IF NOT EXISTS IX_CachedNodes_FullPath_WinPath ON CachedNodes(FullPath COLLATE WINPATH);
					CREATE INDEX IF NOT EXISTS IX_CachedNodes_ParentPath_WinPath ON CachedNodes(ParentPath COLLATE WINPATH);
					CREATE TABLE IF NOT EXISTS MediaFiles (
						FullPath TEXT PRIMARY KEY COLLATE WINPATH,
						MediaCategory TEXT NOT NULL,
						LogicalSize INTEGER NOT NULL
					);
					PRAGMA user_version={CurrentSchemaVersion};
					""";
				await migration.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
				await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
			}
		}
		finally
		{
			_databaseGate.Release();
		}
	}

	private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
	{
		var connection = new SqliteConnection(new SqliteConnectionStringBuilder
		{
			DataSource = _databasePath,
			Mode = SqliteOpenMode.ReadWriteCreate,
			Cache = SqliteCacheMode.Shared
		}.ToString());
		try
		{
			await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
			connection.CreateCollation("WINPATH", (left, right) => StringComparer.OrdinalIgnoreCase.Compare(left, right));
			await using var command = connection.CreateCommand();
			command.CommandText = "PRAGMA synchronous=NORMAL;";
			await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
			return connection;
		}
		catch
		{
			await connection.DisposeAsync().ConfigureAwait(false);
			throw;
		}
	}

	private async Task<string?> GetMediaCompositionAsync(SqliteConnection connection, string directoryPath, CancellationToken cancellationToken)
	{
		var prefix = EnsureTrailingSeparator(directoryPath);
		var upperBound = prefix[..^1] + (char)(prefix[^1] + 1);
		await using var command = connection.CreateCommand();
		command.CommandText = """
			SELECT MediaCategory, SUM(LogicalSize), COUNT(*)
			FROM MediaFiles
			WHERE FullPath >= $prefix COLLATE WINPATH AND FullPath < $upperBound COLLATE WINPATH
			GROUP BY MediaCategory;
			""";
		command.Parameters.AddWithValue("$prefix", prefix);
		command.Parameters.AddWithValue("$upperBound", upperBound);
		var totals = new Dictionary<string, (long Bytes, long Count)>(StringComparer.OrdinalIgnoreCase);
		await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
		{
			totals[reader.GetString(0)] = (reader.GetInt64(1), reader.GetInt64(2));
		}
		if (totals.Count == 0)
		{
			return null;
		}

		var totalBytes = totals.Values.Sum(value => Math.Max(0, value.Bytes));
		var totalItems = totals.Values.Sum(value => value.Count);
		var dominant = totals
			.OrderByDescending(entry => totalBytes > 0 ? Math.Max(0, entry.Value.Bytes) : entry.Value.Count)
			.ThenBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase)
			.First();
		var dominantValue = totalBytes > 0 ? Math.Max(0, dominant.Value.Bytes) : dominant.Value.Count;
		var denominator = totalBytes > 0 ? totalBytes : totalItems;
		var percentage = denominator == 0 ? 0 : (int)Math.Round(dominantValue * 100.0 / denominator, MidpointRounding.AwayFromZero);
		return $"{percentage}% {dominant.Key}";
	}

	private async Task<(ulong JournalId, long NextUsn)?> ReadCheckpointAsync(char driveLetter, CancellationToken cancellationToken)
	{
		await _databaseGate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
			await using var command = connection.CreateCommand();
			command.CommandText = "SELECT JournalId, NextUsn FROM VolumeCheckpoints WHERE DriveLetter = $driveLetter;";
			command.Parameters.AddWithValue("$driveLetter", driveLetter.ToString());
			await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
			return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
				? (unchecked((ulong)reader.GetInt64(0)), reader.GetInt64(1))
				: null;
		}
		finally
		{
			_databaseGate.Release();
		}
	}

	private async Task SaveCheckpointAsync(char driveLetter, ulong journalId, long nextUsn, CancellationToken cancellationToken)
	{
		await InitializeAsync(cancellationToken).ConfigureAwait(false);
		await _databaseGate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
			await using var command = connection.CreateCommand();
			command.CommandText = """
				INSERT INTO VolumeCheckpoints(DriveLetter, JournalId, NextUsn, UpdatedUtc)
				VALUES($driveLetter, $journalId, $nextUsn, $updatedUtc)
				ON CONFLICT(DriveLetter) DO UPDATE SET
					JournalId = excluded.JournalId,
					NextUsn = excluded.NextUsn,
					UpdatedUtc = excluded.UpdatedUtc;
				""";
			command.Parameters.AddWithValue("$driveLetter", char.ToUpperInvariant(driveLetter).ToString());
			command.Parameters.AddWithValue("$journalId", unchecked((long)journalId));
			command.Parameters.AddWithValue("$nextUsn", nextUsn);
			command.Parameters.AddWithValue("$updatedUtc", DateTimeOffset.UtcNow.ToString("O"));
			await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			_databaseGate.Release();
		}
	}

	private async Task<List<string>> GetCachedParentPathsAsync(char driveLetter, CancellationToken cancellationToken)
	{
		var prefix = $"{char.ToUpperInvariant(driveLetter)}:{Path.DirectorySeparatorChar}";
		await _databaseGate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
			await using var command = connection.CreateCommand();
			command.CommandText = """
				SELECT DISTINCT ParentPath
				FROM CachedNodes
				WHERE substr(ParentPath, 1, length($prefix)) = $prefix COLLATE WINPATH;
				""";
			command.Parameters.AddWithValue("$prefix", prefix);
			var parentPaths = new List<string>();
			await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
			while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			{
				parentPaths.Add(reader.GetString(0));
			}
			return parentPaths;
		}
		finally
		{
			_databaseGate.Release();
		}
	}

	private async Task<bool> ApplyUsnChangesAsync(
		char driveLetter,
		ulong journalId,
		long newNextUsn,
		IReadOnlyCollection<string> cachedParentPaths,
		IReadOnlyCollection<UsnPathChange> changes,
		string? targetDirectoryPath,
		CancellationToken cancellationToken)
	{
		var changedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var removedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		foreach (var change in changes)
		{
			var parentPath = NormalizePath(change.ParentDirectoryPath);
			var isInDatabaseDirectory = IsSamePath(parentPath, _databaseDirectory);

			if (change.IsRemoval)
			{
				if (isInDatabaseDirectory &&
					change.FileName is not null &&
					_selfCacheFileNames.Contains(change.FileName))
				{
					continue;
				}

				if (!string.IsNullOrEmpty(change.FileName))
				{
					removedPaths.Add(NormalizePath(Path.Combine(parentPath, change.FileName)));
				}
				changedDirectories.Add(parentPath);
				continue;
			}

			if (change.OnlySelfCacheFiles && isInDatabaseDirectory)
			{
				continue;
			}

			changedDirectories.Add(parentPath);
		}

		var staleParentPaths = new List<string>();
		if (changedDirectories.Count > 0 || removedPaths.Count > 0)
		{
			foreach (var cachedParent in cachedParentPaths)
			{
				var normalizedCachedParent = NormalizePath(cachedParent);
				if (IsInvalidatedPath(normalizedCachedParent, changedDirectories, removedPaths))
				{
					staleParentPaths.Add(cachedParent);
				}
			}
		}

		var targetInvalidated = targetDirectoryPath is not null &&
			(changedDirectories.Count > 0 || removedPaths.Count > 0) &&
			IsInvalidatedPath(NormalizePath(targetDirectoryPath), changedDirectories, removedPaths);

		await _databaseGate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
			await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
			if (staleParentPaths.Count > 0)
			{
				await using var deleteCommand = connection.CreateCommand();
				deleteCommand.Transaction = (SqliteTransaction)transaction;
				deleteCommand.CommandText = "DELETE FROM CachedNodes WHERE ParentPath = $parentPath COLLATE WINPATH;";
				var parentParameter = deleteCommand.Parameters.Add("$parentPath", SqliteType.Text);
				foreach (var staleParent in staleParentPaths)
				{
					cancellationToken.ThrowIfCancellationRequested();
					parentParameter.Value = staleParent;
					await deleteCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
				}
			}

			if (changedDirectories.Count > 0 || removedPaths.Count > 0)
			{
				await using var clearMedia = connection.CreateCommand();
				clearMedia.Transaction = (SqliteTransaction)transaction;
				clearMedia.CommandText = "DELETE FROM MediaFiles WHERE substr(FullPath, 1, length($prefix)) = $prefix COLLATE WINPATH;";
				clearMedia.Parameters.AddWithValue("$prefix", $"{char.ToUpperInvariant(driveLetter)}:{Path.DirectorySeparatorChar}");
				await clearMedia.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
			}

			await using var checkpointCommand = connection.CreateCommand();
			checkpointCommand.Transaction = (SqliteTransaction)transaction;
			checkpointCommand.CommandText = """
				INSERT INTO VolumeCheckpoints(DriveLetter, JournalId, NextUsn, UpdatedUtc)
				VALUES($driveLetter, $journalId, $nextUsn, $updatedUtc)
				ON CONFLICT(DriveLetter) DO UPDATE SET
					JournalId = excluded.JournalId,
					NextUsn = excluded.NextUsn,
					UpdatedUtc = excluded.UpdatedUtc;
				""";
			checkpointCommand.Parameters.AddWithValue("$driveLetter", char.ToUpperInvariant(driveLetter).ToString());
			checkpointCommand.Parameters.AddWithValue("$journalId", unchecked((long)journalId));
			checkpointCommand.Parameters.AddWithValue("$nextUsn", newNextUsn);
			checkpointCommand.Parameters.AddWithValue("$updatedUtc", DateTimeOffset.UtcNow.ToString("O"));
			await checkpointCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
			await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			_databaseGate.Release();
		}

		return !targetInvalidated;
	}

	private static bool IsInvalidatedPath(
		string normalizedPath,
		HashSet<string> changedDirectories,
		HashSet<string> removedPaths)
	{
		foreach (var changedDirectory in changedDirectories)
		{
			if (IsSameOrAncestor(normalizedPath, changedDirectory))
			{
				return true;
			}
		}

		foreach (var removedPath in removedPaths)
		{
			if (IsSameOrDescendant(normalizedPath, removedPath))
			{
				return true;
			}
		}

		return false;
	}

	private static bool IsSamePath(string left, string right) =>
		string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

	private static bool IsSameOrAncestor(string ancestor, string path)
	{
		if (IsSamePath(ancestor, path))
		{
			return true;
		}

		var prefix = EnsureTrailingSeparator(ancestor);
		return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
	}

	private static bool IsSameOrDescendant(string path, string ancestor) =>
		IsSameOrAncestor(ancestor, path);

	internal async Task InvalidateDriveAsync(char driveLetter, CancellationToken cancellationToken)
	{
		await _databaseGate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
			await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
			var prefix = $"{char.ToUpperInvariant(driveLetter)}:{Path.DirectorySeparatorChar}";
			await using var deleteNodes = connection.CreateCommand();
			deleteNodes.Transaction = (SqliteTransaction)transaction;
			deleteNodes.CommandText = "DELETE FROM CachedNodes WHERE substr(FullPath, 1, length($prefix)) = $prefix COLLATE WINPATH;";
			deleteNodes.Parameters.AddWithValue("$prefix", prefix);
			await deleteNodes.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
			await using var deleteMedia = connection.CreateCommand();
			deleteMedia.Transaction = (SqliteTransaction)transaction;
			deleteMedia.CommandText = "DELETE FROM MediaFiles WHERE substr(FullPath, 1, length($prefix)) = $prefix COLLATE WINPATH;";
			deleteMedia.Parameters.AddWithValue("$prefix", prefix);
			await deleteMedia.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
			await using var deleteCheckpoint = connection.CreateCommand();
			deleteCheckpoint.Transaction = (SqliteTransaction)transaction;
			deleteCheckpoint.CommandText = "DELETE FROM VolumeCheckpoints WHERE DriveLetter = $driveLetter;";
			deleteCheckpoint.Parameters.AddWithValue("$driveLetter", char.ToUpperInvariant(driveLetter).ToString());
			await deleteCheckpoint.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
			await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			_databaseGate.Release();
		}
	}

	private static unsafe (NativeResult Result, long NewNextUsn) ReadUsnChanges(
		char driveLetter,
		ulong journalId,
		long startUsn,
		IntPtr userData)
	{
		var result = NativeBridge.sv_read_usn_changes(
			driveLetter,
			journalId,
			startUsn,
			&RecordUsnChange,
			userData,
			out var newNextUsn);
		return (result, newNextUsn);
	}

	private static unsafe NativeResult ResolveFileIds(
		char driveLetter,
		ulong[] fileReferenceNumbers,
		IntPtr userData)
	{
		fixed (ulong* pointer = fileReferenceNumbers)
		{
			return NativeBridge.sv_resolve_file_ids(
				driveLetter,
				pointer,
				(uint)fileReferenceNumbers.Length,
				&RecordResolvedPath,
				userData);
		}
	}

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
	private static unsafe void RecordUsnChange(NativeUsnChangeEntry* entry, IntPtr userData)
	{
		if (entry == null || userData == IntPtr.Zero)
		{
			return;
		}

		UsnCallbackState? state = null;
		try
		{
			state = (UsnCallbackState?)GCHandle.FromIntPtr(userData).Target;
			if (state is null)
			{
				return;
			}

			var fileNameSpan = entry->FileName != null
				? MemoryMarshal.CreateReadOnlySpanFromNullTerminated(entry->FileName)
				: ReadOnlySpan<char>.Empty;
			var isSelfCacheFileName = !fileNameSpan.IsEmpty && state.SelfCacheFileNameLookup.Contains(fileNameSpan);
			if (state.ParentChanges.TryGetValue(entry->ParentFileReferenceNumber, out var hasNonSelfCacheChange))
			{
				if (!hasNonSelfCacheChange && !isSelfCacheFileName)
				{
					state.ParentChanges[entry->ParentFileReferenceNumber] = true;
				}
			}
			else
			{
				state.ParentChanges[entry->ParentFileReferenceNumber] = !isSelfCacheFileName;
			}

			if ((entry->Reason & UsnRemovalReasons) != 0 && !fileNameSpan.IsEmpty)
			{
				state.RemovedEntries.Add((entry->ParentFileReferenceNumber, new string(fileNameSpan)));
			}
		}
		catch (Exception exception)
		{
			if (state is not null)
			{
				Interlocked.CompareExchange(ref state.Error, exception, null);
			}
		}
	}

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
	private static unsafe void RecordResolvedPath(ulong fileReferenceNumber, char* path, IntPtr userData)
	{
		if (path == null || userData == IntPtr.Zero)
		{
			return;
		}

		ResolvePathCallbackState? state = null;
		try
		{
			state = (ResolvePathCallbackState?)GCHandle.FromIntPtr(userData).Target;
			if (state is null)
			{
				return;
			}

			var resolvedPath = Marshal.PtrToStringUni((IntPtr)path);
			if (!string.IsNullOrEmpty(resolvedPath))
			{
				state.ResolvedPaths[fileReferenceNumber] = resolvedPath;
			}
		}
		catch (Exception exception)
		{
			if (state is not null)
			{
				Interlocked.CompareExchange(ref state.Error, exception, null);
			}
		}
	}

	private static string GetDefaultDatabasePath()
	{
		try
		{
			var localFolder = ApplicationData.Current.LocalFolder.Path;
			var directory = Path.Combine(localFolder, "ScaleView");
			Directory.CreateDirectory(directory);
			return Path.Combine(directory, "cache.db");
		}
		catch (Exception exception)
		{
			Debug.WriteLine($"Packaged LocalFolder unavailable; using LocalAppData cache: {exception.Message}");
			var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
			var directory = Path.Combine(localAppData, "Holmesoft", "ScaleView");
			Directory.CreateDirectory(directory);
			return Path.Combine(directory, "cache.db");
		}
	}

	private static string NormalizePath(string path)
	{
		const string uncPrefix = "\\\\?\\UNC\\";
		const string extendedPrefix = "\\\\?\\";
		if (path.StartsWith(uncPrefix, StringComparison.OrdinalIgnoreCase))
		{
			path = "\\\\" + path[uncPrefix.Length..];
		}
		else if (path.StartsWith(extendedPrefix, StringComparison.OrdinalIgnoreCase))
		{
			path = path[extendedPrefix.Length..];
		}

		var fullPath = Path.GetFullPath(path);
		var root = Path.GetPathRoot(fullPath);
		return string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase)
			? fullPath
			: fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
	}

	private static string EnsureTrailingSeparator(string path) =>
		path.EndsWith(Path.DirectorySeparatorChar) || path.EndsWith(Path.AltDirectorySeparatorChar)
			? path
			: path + Path.DirectorySeparatorChar;

	private static long ToDatabaseInteger(ulong value) => value > long.MaxValue ? long.MaxValue : (long)value;
	private static ulong FromDatabaseInteger(long value) => value < 0 ? 0UL : (ulong)value;

	internal readonly record struct UsnPathChange(
		string ParentDirectoryPath,
		string? FileName,
		bool IsRemoval,
		bool OnlySelfCacheFiles);

	private sealed class UsnCallbackState(HashSet<string> selfCacheFileNames)
	{
		internal Dictionary<ulong, bool> ParentChanges { get; } = [];
		internal HashSet<(ulong ParentFrn, string FileName)> RemovedEntries { get; } = [];
		internal HashSet<string>.AlternateLookup<ReadOnlySpan<char>> SelfCacheFileNameLookup { get; } =
			selfCacheFileNames.GetAlternateLookup<ReadOnlySpan<char>>();
		internal Exception? Error;
	}

	private sealed class ResolvePathCallbackState
	{
		internal Dictionary<ulong, string> ResolvedPaths { get; } = [];
		internal Exception? Error;
	}
}
