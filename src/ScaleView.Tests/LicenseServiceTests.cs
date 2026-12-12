using ScaleView.Core.Services;
using Windows.Services.Store;

namespace ScaleView.Tests;

public sealed class LicenseServiceTests
{
	private const string ProStoreId = "9N19MPFV8WKQ";

	[Theory]
	[InlineData("9N19MPFV8WKQ/000N", true)]
	[InlineData("9n19mpfv8wkq/000n", true)]
	[InlineData("9N19MPFV8WKQ", false)]
	[InlineData("9N19MPFV8WKQ/", false)]
	[InlineData("9N19MPFV8WKQ/000N/EXTRA", false)]
	[InlineData("9N19MPFV8WKQX/000N", false)]
	[InlineData("9N19MPFV8WKR/000N", false)]
	public async Task InitializeMatchesOnlyTheProProductSku(string skuId, bool expectedPro)
	{
		var store = new FakeProStoreClient();
		store.ActiveSkuIds.Add(skuId);
		var license = new LicenseService(ProStoreId, store);

		await license.InitializeAsync();

		Assert.Equal(expectedPro, license.IsProUnlocked);
		Assert.Null(license.LastError);
	}

	[Theory]
	[InlineData(StorePurchaseStatus.Succeeded)]
	[InlineData(StorePurchaseStatus.AlreadyPurchased)]
	public async Task PurchaseAndRestoreRefreshTheProLicense(StorePurchaseStatus status)
	{
		var store = new FakeProStoreClient { PurchaseStatus = status };
		var license = new LicenseService(ProStoreId, store);
		var licenseChanges = 0;
		license.LicenseChanged += (_, _) => licenseChanges++;
		await license.InitializeAsync();
		store.ActiveSkuIds.Add($"{ProStoreId}/000N");

		var result = await license.PurchaseProAsync();

		Assert.True(result);
		Assert.True(license.IsProUnlocked);
		Assert.Null(license.LastError);
		Assert.Equal(ProStoreId, store.RequestedProductId);
		Assert.Equal(2, store.LicenseQueries);
		Assert.Equal(1, licenseChanges);
	}

	[Theory]
	[InlineData(StorePurchaseStatus.Succeeded)]
	[InlineData(StorePurchaseStatus.AlreadyPurchased)]
	public async Task PurchaseDoesNotUnlockWithoutAnActiveProLicense(StorePurchaseStatus status)
	{
		var store = new FakeProStoreClient { PurchaseStatus = status };
		var license = new LicenseService(ProStoreId, store);
		await license.InitializeAsync();

		Assert.False(await license.PurchaseProAsync());
		Assert.False(license.IsProUnlocked);
		Assert.Contains("not yet reported an active Pro", license.LastError);
	}

	[Fact]
	public async Task UnsuccessfulPurchaseDoesNotUnlockOrRefreshTheLicense()
	{
		var store = new FakeProStoreClient { PurchaseStatus = StorePurchaseStatus.NotPurchased };
		var license = new LicenseService(ProStoreId, store);
		await license.InitializeAsync();
		store.ActiveSkuIds.Add($"{ProStoreId}/000N");

		Assert.False(await license.PurchaseProAsync());
		Assert.False(license.IsProUnlocked);
		Assert.Contains("NotPurchased", license.LastError);
		Assert.Equal(1, store.LicenseQueries);
	}

	[Fact]
	public async Task LicenseRefreshFailureAfterPurchaseDoesNotClaimPurchaseFailed()
	{
		var store = new FakeProStoreClient { PurchaseStatus = StorePurchaseStatus.Succeeded };
		var license = new LicenseService(ProStoreId, store);
		await license.InitializeAsync();
		store.LicenseError = new InvalidOperationException("Store unavailable");

		Assert.False(await license.PurchaseProAsync());
		Assert.False(license.IsProUnlocked);
		Assert.Contains("Pro was purchased", license.LastError);
		Assert.Contains("license could not be verified", license.LastError);
	}

#if DEBUG
	[Fact]
	public async Task DebugOverrideDoesNotMakeAnUnverifiedPurchaseSucceed()
	{
		var store = new FakeProStoreClient { PurchaseStatus = StorePurchaseStatus.Succeeded };
		var license = new LicenseService(ProStoreId, store);
		await license.InitializeAsync();
		license.DebugForcePro = true;

		Assert.False(await license.PurchaseProAsync());
		Assert.Contains("not yet reported an active Pro", license.LastError);
	}
#endif

	private sealed class FakeProStoreClient : IProStoreClient
	{
		public List<string> ActiveSkuIds { get; } = [];
		public StorePurchaseStatus PurchaseStatus { get; init; }
		public Exception? LicenseError { get; set; }
		public string? RequestedProductId { get; private set; }
		public int LicenseQueries { get; private set; }

		public Task<IReadOnlyList<string>> GetActiveAddOnSkuIdsAsync(CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();
			LicenseQueries++;
			if (LicenseError is not null)
			{
				throw LicenseError;
			}
			return Task.FromResult<IReadOnlyList<string>>(ActiveSkuIds.ToArray());
		}

		public Task<StorePurchaseStatus> PurchaseAsync(string productStoreId, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();
			RequestedProductId = productStoreId;
			return Task.FromResult(PurchaseStatus);
		}
	}
}