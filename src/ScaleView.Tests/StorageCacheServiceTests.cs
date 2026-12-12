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
