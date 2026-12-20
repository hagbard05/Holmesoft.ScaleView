using ScaleView.Core.Models;
using ScaleView.Core.Services;
using Microsoft.Data.Sqlite;

namespace ScaleView.Tests;

public sealed class StorageCacheServiceTests
{
	[Fact]
	public async Task InitializeUsesWriteAheadLog()
	{
		var databasePath = CreateTemporaryDatabasePath();
		var cache = new StorageCacheService(databasePath);

		try
		{
			Assert.Equal("wal", await cache.GetJournalModeAsync());
			Assert.True(File.Exists(databasePath));
		}
		finally
		{
			DeleteDatabase(databasePath);
		}
	}

	[Fact]
	public async Task UpsertAndReadRoundTripsCachedChildren()
	{
		var databasePath = CreateTemporaryDatabasePath();
		var cache = new StorageCacheService(databasePath);
		var parentPath = Path.Combine(Path.GetTempPath(), $"ScaleView-parent-{Guid.NewGuid():N}");
		var childPath = Path.Combine(parentPath, "movie.mp4");
		var expected = new FileSystemNode(childPath, "movie.mp4", 1_234, 1_024, false, false, 0);

		try
		{
			await cache.UpsertNodesAsync([expected]);

			var children = await cache.TryGetCachedChildrenAsync(parentPath);

			var actual = Assert.Single(children);
			Assert.Equal(expected, actual.Node);
			Assert.Equal("Video", actual.MediaCategory);
		}
		finally
		{
			DeleteDatabase(databasePath);
		}
	}

	[Fact]
	public async Task MediaCompositionUsesDominantFileSizeCategory()
	{
		var databasePath = CreateTemporaryDatabasePath();
		var cache = new StorageCacheService(databasePath);
		var folderPath = Path.Combine(Path.GetTempPath(), $"ScaleView-media-{Guid.NewGuid():N}");
		var nodes = new[]
		{
			new FileSystemNode(Path.Combine(folderPath, "movie.mp4"), "movie.mp4", 82, 82, false, false, 0),
			new FileSystemNode(Path.Combine(folderPath, "photo.jpg"), "photo.jpg", 18, 18, false, false, 0),
			new FileSystemNode(Path.Combine($"{folderPath}-sibling", "movie.mp4"), "movie.mp4", 1_000, 1_000, false, false, 0)
		};

		try
		{
			await cache.UpsertNodesAsync(nodes);

			Assert.Equal("82% Video", await cache.GetMediaCompositionAsync(folderPath));
		}
		finally
		{
			DeleteDatabase(databasePath);
		}
	}

	[Fact]
	public async Task PathsMatchIgnoringUnicodeCaseAndUpsertsDoNotDuplicate()
	{
		var databasePath = CreateTemporaryDatabasePath();
		var cache = new StorageCacheService(databasePath);
		var folder = Path.Combine(Path.GetTempPath(), $"ScaleView-Ä-{Guid.NewGuid():N}");
		var file = Path.Combine(folder, "Movie.mp4");
		try
		{
			await cache.UpsertNodesAsync([new FileSystemNode(file, "Movie.mp4", 10, 10, false, false, 0)]);
			await cache.UpsertNodesAsync([new FileSystemNode(file.ToLowerInvariant(), "movie.mp4", 20, 20, false, false, 0)]);

			var child = Assert.Single(await cache.TryGetCachedChildrenAsync(folder.ToUpperInvariant()));
			Assert.Equal(20UL, child.Node.LogicalSize);
			Assert.Equal("100% Video", await cache.GetMediaCompositionAsync(folder.ToLowerInvariant()));
		}
		finally
		{
			DeleteDatabase(databasePath);
		}
	}

	[Fact]
	public async Task MigrationCollapsesCaseDuplicatePathsKeepingNewest()
	{
		var databasePath = CreateTemporaryDatabasePath();
		var folder = Path.Combine(Path.GetTempPath(), $"ScaleView-migrate-Ä-{Guid.NewGuid():N}");
		var path = Path.Combine(folder, "movie.mp4");
		try
		{
			await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
			{
				await connection.OpenAsync();
				await using var command = connection.CreateCommand();
				command.CommandText = """
					CREATE TABLE CachedNodes (FullPath TEXT PRIMARY KEY, ParentPath TEXT NOT NULL, Name TEXT NOT NULL,
						LogicalSize INTEGER NOT NULL, PhysicalSizeOnDisk INTEGER NOT NULL, IsDirectory INTEGER NOT NULL,
						IsCloudPlaceholder INTEGER NOT NULL, ChildCount INTEGER NOT NULL, MediaCategory TEXT NOT NULL, LastUpdatedUtc TEXT NOT NULL);
					INSERT INTO CachedNodes VALUES ($path1, $parent1, 'movie.mp4', 10, 10, 0, 0, 0, 'Video', '2020');
					INSERT INTO CachedNodes VALUES ($path2, $parent2, 'movie.mp4', 20, 20, 0, 0, 0, 'Video', '2021');
					PRAGMA user_version=1;
					""";
				command.Parameters.AddWithValue("$path1", path);
				command.Parameters.AddWithValue("$parent1", folder);
				command.Parameters.AddWithValue("$path2", path.ToLowerInvariant());
				command.Parameters.AddWithValue("$parent2", folder.ToLowerInvariant());
				await command.ExecuteNonQueryAsync();
			}

			var cache = new StorageCacheService(databasePath);
			var result = Assert.Single(await cache.TryGetCachedChildrenAsync(folder.ToUpperInvariant()));
			Assert.Equal(20UL, result.Node.LogicalSize);
			await cache.UpsertNodesAsync([new FileSystemNode(path, "movie.mp4", 30, 30, false, false, 0)]);
			Assert.Equal(30UL, Assert.Single(await cache.TryGetCachedChildrenAsync(folder)).Node.LogicalSize);
		}
		finally
		{
			DeleteDatabase(databasePath);
		}
	}

	[Fact]
	public async Task InitializeRetriesAfterFailure()
	{
		var databasePath = CreateTemporaryDatabasePath();
		var blocker = Path.Combine(Path.GetDirectoryName(databasePath)!, "blocker");
		await File.WriteAllTextAsync(blocker, "block");
		var cache = new StorageCacheService(Path.Combine(blocker, "cache.db"));
		try
		{
			await Assert.ThrowsAnyAsync<IOException>(() => cache.InitializeAsync());
			File.Delete(blocker);
			await Task.WhenAll(cache.InitializeAsync(), cache.InitializeAsync());
			Assert.Equal("wal", await cache.GetJournalModeAsync());
		}
		finally
		{
			DeleteDatabase(databasePath);
		}
	}

	[Fact]
	public async Task ReplaceScanUpdatesMediaWithoutAddingDescendantsToChildren()
	{
		var databasePath = CreateTemporaryDatabasePath();
		var cache = new StorageCacheService(databasePath);
		var root = Path.Combine(Path.GetTempPath(), $"ScaleView-snapshot-{Guid.NewGuid():N}");
		var folder = Path.Combine(root, "Folder");
		var sibling = Path.Combine(root + "-sibling", "keep.jpg");
		var directory = new FileSystemNode(folder, "Folder", 100, 100, true, false, 2);
		var movie = new FileSystemNode(Path.Combine(folder, "nested", "movie.mp4"), "movie.mp4", 80, 80, false, false, 0);
		var photo = new FileSystemNode(Path.Combine(folder, "photo.jpg"), "photo.jpg", 20, 20, false, false, 0);
		try
		{
			await cache.UpsertNodesAsync([new FileSystemNode(sibling, "keep.jpg", 1, 1, false, false, 0)]);
			await cache.ReplaceScanAsync(root, [directory], AsAsyncEnumerable(movie, photo));
			Assert.Equal("80% Video", (await cache.TryGetCachedChildrenAsync(root))[0].MediaComposition);
			Assert.Empty(await cache.TryGetCachedChildrenAsync(folder));
			await cache.ReplaceScanAsync(root.ToLowerInvariant(), [directory], AsAsyncEnumerable(photo));
			Assert.Equal("100% Image", await cache.GetMediaCompositionAsync(folder));
			Assert.Equal("100% Image", await cache.GetMediaCompositionAsync(root + "-sibling"));
			await Assert.ThrowsAsync<ArgumentException>(() => cache.ReplaceScanAsync(root, [directory], AsAsyncEnumerable(movie, new FileSystemNode(sibling, "keep.jpg", 1, 1, false, false, 0))));
			Assert.Equal("100% Image", await cache.GetMediaCompositionAsync(folder));
			await Assert.ThrowsAsync<IOException>(() => cache.ReplaceScanAsync(root, [directory], FailingFiles(movie)));
			Assert.Equal("100% Image", await cache.GetMediaCompositionAsync(folder));
			await cache.ReplaceScanAsync(root, [directory], AsAsyncEnumerable());
			Assert.Null(await cache.GetMediaCompositionAsync(folder));
		}
		finally
		{
			DeleteDatabase(databasePath);
		}
	}

	[Fact]
	public async Task InvalidateDriveRemovesLowercasePaths()
	{
		var databasePath = CreateTemporaryDatabasePath();
		var cache = new StorageCacheService(databasePath);
		var folder = Path.Combine(Path.GetTempPath(), $"ScaleView-drive-{Guid.NewGuid():N}").ToLowerInvariant();
		var otherDrive = char.ToUpperInvariant(folder[0]) == 'Z' ? 'Y' : 'Z';
		var otherFolder = $"{otherDrive}:\\unrelated";
		try
		{
			await cache.UpsertNodesAsync([
				new FileSystemNode(Path.Combine(folder, "video.mp4"), "video.mp4", 10, 10, false, false, 0),
				new FileSystemNode(Path.Combine(otherFolder, "keep.jpg"), "keep.jpg", 10, 10, false, false, 0)]);
			await cache.InvalidateDriveAsync(char.ToUpperInvariant(folder[0]), CancellationToken.None);
			Assert.Empty(await cache.TryGetCachedChildrenAsync(folder));
			Assert.Null(await cache.GetMediaCompositionAsync(folder));
			Assert.Single(await cache.TryGetCachedChildrenAsync(otherFolder));
			Assert.Equal("100% Image", await cache.GetMediaCompositionAsync(otherFolder));
		}
		finally
		{
			DeleteDatabase(databasePath);
		}
	}

	[Fact]
	public async Task ApplyUsnChangesInvalidatesOnlyAffectedFoldersAndAncestors()
	{
		var databasePath = CreateTemporaryDatabasePath();
		var cache = new StorageCacheService(databasePath);
		var root = Path.Combine(Path.GetTempPath(), $"ScaleView-usn-{Guid.NewGuid():N}");
		var driveLetter = char.ToUpperInvariant(Path.GetPathRoot(root)![0]);
		var pictures = Path.Combine(root, "Pictures");
		var vacation = Path.Combine(pictures, "Vacation");
		var documents = Path.Combine(root, "Documents");
		var nodes = new[]
		{
			new FileSystemNode(pictures, "Pictures", 100, 100, true, false, 1),
			new FileSystemNode(documents, "Documents", 200, 200, true, false, 1),
			new FileSystemNode(Path.Combine(pictures, "a.jpg"), "a.jpg", 100, 100, false, false, 0),
			new FileSystemNode(Path.Combine(vacation, "beach.jpg"), "beach.jpg", 50, 50, false, false, 0),
			new FileSystemNode(Path.Combine(documents, "notes.txt"), "notes.txt", 200, 200, false, false, 0)
		};

		try
		{
			await cache.UpsertNodesAsync(nodes);

			var targetCurrent = await cache.ApplyUsnChangesAsync(
				driveLetter,
				journalId: 42,
				newNextUsn: 120,
				[new StorageCacheService.UsnPathChange(Path.Combine(vacation, "Nested"), null, IsRemoval: false, OnlySelfCacheFiles: false)],
				targetDirectoryPath: documents);

			Assert.True(targetCurrent);
			Assert.Empty(await cache.TryGetCachedChildrenAsync(root));
			Assert.Empty(await cache.TryGetCachedChildrenAsync(pictures));
			Assert.Empty(await cache.TryGetCachedChildrenAsync(vacation));
			Assert.Single(await cache.TryGetCachedChildrenAsync(documents));
		}
		finally
		{
			DeleteDatabase(databasePath);
		}
	}

	[Fact]
	public async Task ApplyUsnChangesIgnoresSelfCacheWritesButInvalidatesOtherFilesInSameDirectory()
	{
		var databasePath = CreateTemporaryDatabasePath();
		var cache = new StorageCacheService(databasePath);
		var databaseDirectory = Path.GetDirectoryName(databasePath)!;
		var driveLetter = char.ToUpperInvariant(Path.GetPathRoot(databasePath)![0]);
		var otherFolder = Path.Combine(Path.GetTempPath(), $"ScaleView-other-{Guid.NewGuid():N}");
		var nodes = new[]
		{
			new FileSystemNode(Path.Combine(databaseDirectory, "marker.txt"), "marker.txt", 10, 10, false, false, 0),
			new FileSystemNode(Path.Combine(otherFolder, "keep.txt"), "keep.txt", 20, 20, false, false, 0)
		};

		try
		{
			await cache.UpsertNodesAsync(nodes);

			var selfWriteCurrent = await cache.ApplyUsnChangesAsync(
				driveLetter,
				journalId: 42,
				newNextUsn: 100,
				[
					new StorageCacheService.UsnPathChange(databaseDirectory, null, IsRemoval: false, OnlySelfCacheFiles: true),
					new StorageCacheService.UsnPathChange(databaseDirectory, "cache.db-wal", IsRemoval: true, OnlySelfCacheFiles: false)
				],
				targetDirectoryPath: databaseDirectory);

			Assert.True(selfWriteCurrent);
			Assert.Single(await cache.TryGetCachedChildrenAsync(databaseDirectory));
			Assert.Single(await cache.TryGetCachedChildrenAsync(otherFolder));

			var otherFileCurrent = await cache.ApplyUsnChangesAsync(
				driveLetter,
				journalId: 42,
				newNextUsn: 110,
				[new StorageCacheService.UsnPathChange(databaseDirectory, null, IsRemoval: false, OnlySelfCacheFiles: false)],
				targetDirectoryPath: databaseDirectory);

			Assert.False(otherFileCurrent);
			Assert.Empty(await cache.TryGetCachedChildrenAsync(databaseDirectory));
			Assert.Single(await cache.TryGetCachedChildrenAsync(otherFolder));
		}
		finally
		{
			DeleteDatabase(databasePath);
		}
	}

	[Fact]
	public async Task ApplyUsnChangesInvalidatesRemovedSubtreeAndMatchesCaseInsensitively()
	{
		var databasePath = CreateTemporaryDatabasePath();
		var cache = new StorageCacheService(databasePath);
		var root = Path.Combine(Path.GetTempPath(), $"ScaleView-remove-{Guid.NewGuid():N}");
		var driveLetter = char.ToUpperInvariant(Path.GetPathRoot(root)![0]);
		var oldFolder = Path.Combine(root, "OldFolder");
		var nestedFolder = Path.Combine(oldFolder, "Nested");
		var sibling = Path.Combine(root, "Sibling");
		var nodes = new[]
		{
			new FileSystemNode(Path.Combine(nestedFolder, "file.bin"), "file.bin", 64, 64, false, false, 0),
			new FileSystemNode(Path.Combine(sibling, "stay.bin"), "stay.bin", 32, 32, false, false, 0)
		};

		try
		{
			await cache.UpsertNodesAsync(nodes);

			var lowerRoot = root.ToLowerInvariant();
			var targetCurrent = await cache.ApplyUsnChangesAsync(
				driveLetter,
				journalId: 99,
				newNextUsn: 200,
				[new StorageCacheService.UsnPathChange(lowerRoot, "oldfolder", IsRemoval: true, OnlySelfCacheFiles: false)],
				targetDirectoryPath: nestedFolder);

			Assert.False(targetCurrent);
			Assert.Empty(await cache.TryGetCachedChildrenAsync(nestedFolder));
			Assert.Single(await cache.TryGetCachedChildrenAsync(sibling));
		}
		finally
		{
			DeleteDatabase(databasePath);
		}
	}

	[Fact]
	public async Task ApplyUsnChangesUnrelatedChangeKeepsTargetCurrentAndAdvancesCheckpoint()
	{
		var databasePath = CreateTemporaryDatabasePath();
		var cache = new StorageCacheService(databasePath);
		var root = Path.Combine(Path.GetTempPath(), $"ScaleView-unrelated-{Guid.NewGuid():N}");
		var driveLetter = char.ToUpperInvariant(Path.GetPathRoot(root)![0]);
		var target = Path.Combine(root, "Pictures");
		var unrelated = Path.Combine(root, "Temp");

		try
		{
			await cache.UpsertNodesAsync([new FileSystemNode(Path.Combine(target, "pic.png"), "pic.png", 128, 128, false, false, 0)]);

			var targetCurrent = await cache.ApplyUsnChangesAsync(
				driveLetter,
				journalId: 77,
				newNextUsn: 555,
				[new StorageCacheService.UsnPathChange(unrelated, null, IsRemoval: false, OnlySelfCacheFiles: false)],
				targetDirectoryPath: target);

			Assert.True(targetCurrent);
			Assert.Single(await cache.TryGetCachedChildrenAsync(target));
		}
		finally
		{
			DeleteDatabase(databasePath);
		}
	}

	[Fact]
	public void DebugForceProRaisesLicenseChangedOnlyWhenTierChanges()
	{
		var license = new LicenseService("test-store-product");
#if DEBUG
		var changeCount = 0;
		license.LicenseChanged += (_, _) => changeCount++;

		Assert.False(license.IsProUnlocked);
		license.DebugForcePro = true;
		Assert.True(license.IsProUnlocked);
		Assert.Equal(1, changeCount);

		license.DebugForcePro = true;
		Assert.Equal(1, changeCount);

		license.DebugForcePro = false;
		Assert.False(license.IsProUnlocked);
		Assert.Equal(2, changeCount);
#else
		Assert.Throws<InvalidOperationException>(() => license.DebugForcePro = true);
		Assert.False(license.IsProUnlocked);
#endif
	}

	private static async IAsyncEnumerable<FileSystemNode> AsAsyncEnumerable(params FileSystemNode[] nodes)
	{
		await Task.CompletedTask;
		foreach (var node in nodes)
		{
			yield return node;
		}
	}

	private static async IAsyncEnumerable<FileSystemNode> FailingFiles(FileSystemNode node)
	{
		await Task.CompletedTask;
		yield return node;
		throw new IOException("Simulated scan failure");
	}

	private static string CreateTemporaryDatabasePath()
	{
		var directory = Path.Combine(Path.GetTempPath(), $"ScaleView-cache-{Guid.NewGuid():N}");
		Directory.CreateDirectory(directory);
		return Path.Combine(directory, "cache.db");
	}

	private static void DeleteDatabase(string databasePath)
	{
		SqliteConnection.ClearAllPools();
		var directory = Path.GetDirectoryName(databasePath);
		if (directory is not null && Directory.Exists(directory))
		{
			Directory.Delete(directory, recursive: true);
		}
	}
}
