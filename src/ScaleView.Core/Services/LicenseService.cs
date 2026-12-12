using System.Diagnostics;
using Windows.Services.Store;

namespace ScaleView.Core.Services;

public interface ILicenseService
{
	bool IsProUnlocked { get; }
	bool DebugForcePro { get; set; }
	string? LastError { get; }
	event EventHandler? LicenseChanged;
	Task InitializeAsync(IntPtr windowHandle = default, CancellationToken cancellationToken = default);
	Task<bool> PurchaseProAsync(CancellationToken cancellationToken = default);
}

public sealed class LicenseService : ILicenseService
{
	private readonly string _proProductStoreId;
	private IProStoreClient? _storeClient;
	private bool _storeProUnlocked;
	private bool _debugForcePro;
	private string? _lastError;

	public LicenseService(string? proProductStoreId = null)
	{
		_proProductStoreId = proProductStoreId ?? Environment.GetEnvironmentVariable("SCALEVIEW_PRO_STORE_ID") ?? string.Empty;
	}

	internal LicenseService(string proProductStoreId, IProStoreClient storeClient) : this(proProductStoreId)
	{
		_storeClient = storeClient ?? throw new ArgumentNullException(nameof(storeClient));
	}

	public event EventHandler? LicenseChanged;

	public bool IsProUnlocked => _debugForcePro || _storeProUnlocked;

	public bool DebugForcePro
	{
		get => _debugForcePro;
		set
		{
#if !DEBUG
			if (value)
			{
				throw new InvalidOperationException("The Pro override is available only in debug builds.");
			}
#endif
			if (_debugForcePro == value)
			{
				return;
			}

			var wasProUnlocked = IsProUnlocked;
			_debugForcePro = value;
			if (wasProUnlocked != IsProUnlocked)
			{
				LicenseChanged?.Invoke(this, EventArgs.Empty);
			}
		}
	}

	public string? LastError
	{
		get => _lastError;
		private set => _lastError = value;
	}

	public async Task InitializeAsync(IntPtr windowHandle = default, CancellationToken cancellationToken = default)
	{
		cancellationToken.ThrowIfCancellationRequested();
		try
		{
			_storeClient ??= new WindowsProStoreClient(windowHandle);
			await RefreshLicenseAsync(cancellationToken).ConfigureAwait(false);
			LastError = null;
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (Exception exception)
		{
			LastError = $"Store licensing is unavailable; using Free mode: {exception.Message}";
			Debug.WriteLine(LastError);
			SetStoreLicense(false);
		}
	}

	public async Task<bool> PurchaseProAsync(CancellationToken cancellationToken = default)
	{
		cancellationToken.ThrowIfCancellationRequested();
		if (_storeClient is null)
		{
			LastError = "Initialize the Store license service with the app window before purchasing.";
			return false;
		}
		if (string.IsNullOrWhiteSpace(_proProductStoreId))
		{
			LastError = "Pro purchases are not configured. Set the ScaleViewProStoreId build property to the durable Pro add-on Store ID, or set SCALEVIEW_PRO_STORE_ID for local development.";
			return false;
		}

		StorePurchaseStatus status;
		try
		{
			status = await _storeClient.PurchaseAsync(_proProductStoreId, cancellationToken).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (Exception exception)
		{
			LastError = $"Could not complete the Pro purchase: {exception.Message}";
			Debug.WriteLine(LastError);
			return false;
		}

		if (status is not StorePurchaseStatus.Succeeded and not StorePurchaseStatus.AlreadyPurchased)
		{
			LastError = $"The Store purchase did not complete (status: {status}).";
			return false;
		}

		try
		{
			await RefreshLicenseAsync(cancellationToken).ConfigureAwait(false);
			LastError = _storeProUnlocked ? null : "The Store has not yet reported an active Pro add-on license. Please try again later.";
			return _storeProUnlocked;
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (Exception exception)
		{
			LastError = "The Store reported that Pro was purchased, but the license could not be verified. Please try the upgrade again later.";
			Debug.WriteLine($"Could not refresh the Pro license after purchase: {exception}");
			return false;
		}
	}

	private async Task RefreshLicenseAsync(CancellationToken cancellationToken)
	{
		if (_storeClient is null)
		{
			SetStoreLicense(false);
			return;
		}

		var skuIds = await _storeClient.GetActiveAddOnSkuIdsAsync(cancellationToken).ConfigureAwait(false);
		var hasPro = !string.IsNullOrWhiteSpace(_proProductStoreId) && skuIds.Any(skuId =>
			skuId.Length == _proProductStoreId.Length + 5 &&
			skuId.StartsWith(_proProductStoreId + "/", StringComparison.OrdinalIgnoreCase));
		SetStoreLicense(hasPro);
	}

	private void SetStoreLicense(bool isProUnlocked)
	{
		if (_storeProUnlocked == isProUnlocked)
		{
			return;
		}

		var wasProUnlocked = IsProUnlocked;
		_storeProUnlocked = isProUnlocked;
		if (wasProUnlocked != IsProUnlocked)
		{
			LicenseChanged?.Invoke(this, EventArgs.Empty);
		}
	}
}

internal interface IProStoreClient
{
	Task<IReadOnlyList<string>> GetActiveAddOnSkuIdsAsync(CancellationToken cancellationToken);
	Task<StorePurchaseStatus> PurchaseAsync(string productStoreId, CancellationToken cancellationToken);
}

internal sealed class WindowsProStoreClient : IProStoreClient
{
	private readonly StoreContext _context;

	internal WindowsProStoreClient(IntPtr windowHandle)
	{
		_context = StoreContext.GetDefault();
		if (windowHandle != IntPtr.Zero)
		{
			WinRT.Interop.InitializeWithWindow.Initialize(_context, windowHandle);
		}
	}

	public async Task<IReadOnlyList<string>> GetActiveAddOnSkuIdsAsync(CancellationToken cancellationToken)
	{
		var license = await _context.GetAppLicenseAsync().AsTask(cancellationToken).ConfigureAwait(false);
		return license.AddOnLicenses.Where(entry => entry.Value.IsActive).Select(entry => entry.Key).ToArray();
	}

	public async Task<StorePurchaseStatus> PurchaseAsync(string productStoreId, CancellationToken cancellationToken)
	{
		var products = await _context.GetStoreProductsAsync(
			new[] { "Durable" }, new[] { productStoreId }).AsTask(cancellationToken).ConfigureAwait(false);
		if (products.ExtendedError is not null)
		{
			throw products.ExtendedError;
		}
		if (!products.Products.TryGetValue(productStoreId, out var product))
		{
			throw new InvalidOperationException($"The Store did not return the configured Pro add-on '{productStoreId}'.");
		}

		var purchase = await product.RequestPurchaseAsync().AsTask(cancellationToken).ConfigureAwait(false);
		if (purchase.ExtendedError is not null &&
			purchase.Status is not StorePurchaseStatus.Succeeded and not StorePurchaseStatus.AlreadyPurchased)
		{
			throw purchase.ExtendedError;
		}
		return purchase.Status;
	}
}
