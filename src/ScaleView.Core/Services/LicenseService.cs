using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
	private StoreContext? _storeContext;
	private bool _storeProUnlocked;
	private bool _debugForcePro;
	private string? _lastError;

	public LicenseService(string? proProductStoreId = null)
	{
		_proProductStoreId = proProductStoreId ?? Environment.GetEnvironmentVariable("SCALEVIEW_PRO_STORE_ID") ?? string.Empty;
	}

	public event EventHandler? LicenseChanged;

	public bool IsProUnlocked => _debugForcePro || _storeProUnlocked;

	public bool DebugForcePro
	{
		get => _debugForcePro;
		set
		{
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
			_storeContext = StoreContext.GetDefault();
			if (windowHandle != IntPtr.Zero)
			{
				InitializeWithWindow(_storeContext, windowHandle);
			}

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
		if (_storeContext is null)
		{
			LastError = "Initialize the Store license service with the app window before purchasing.";
			return false;
		}
		if (string.IsNullOrWhiteSpace(_proProductStoreId))
		{
			LastError = "Set SCALEVIEW_PRO_STORE_ID to the durable Pro add-on Store ID before offering purchases.";
			return false;
		}

		try
		{
			var productQuery = await _storeContext.GetStoreProductsAsync(
				new[] { "Durable" },
				new[] { _proProductStoreId }).AsTask(cancellationToken).ConfigureAwait(false);
			if (productQuery.ExtendedError is not null)
			{
				throw productQuery.ExtendedError;
			}
			if (!productQuery.Products.TryGetValue(_proProductStoreId, out var product))
			{
				LastError = $"The Store did not return the configured Pro add-on '{_proProductStoreId}'.";
				return false;
			}

			var purchase = await product.RequestPurchaseAsync().AsTask(cancellationToken).ConfigureAwait(false);
			if (purchase.ExtendedError is not null)
			{
				throw purchase.ExtendedError;
			}
			if (purchase.Status != StorePurchaseStatus.Succeeded)
			{
				LastError = $"The Store purchase did not complete (status: {purchase.Status}).";
				return false;
			}

			await RefreshLicenseAsync(cancellationToken).ConfigureAwait(false);
			LastError = IsProUnlocked ? null : "The purchase succeeded, but the Store has not yet reported an active Pro add-on license.";
			return IsProUnlocked;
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
	}

	private async Task RefreshLicenseAsync(CancellationToken cancellationToken)
	{
		if (_storeContext is null)
		{
			SetStoreLicense(false);
			return;
		}

		var appLicense = await _storeContext.GetAppLicenseAsync().AsTask(cancellationToken).ConfigureAwait(false);
		var hasPro = !string.IsNullOrWhiteSpace(_proProductStoreId) &&
			appLicense.AddOnLicenses.TryGetValue(_proProductStoreId, out var addOnLicense) && addOnLicense.IsActive;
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

	private static unsafe void InitializeWithWindow(StoreContext storeContext, IntPtr windowHandle)
	{
		var unknown = Marshal.GetIUnknownForObject(storeContext);
		try
		{
			var interfaceId = new Guid("3E68D4BD-7135-4D10-8018-9FB6D9F33FA1");
			var queryResult = Marshal.QueryInterface(unknown, ref interfaceId, out var initializeWithWindow);
			Marshal.ThrowExceptionForHR(queryResult);
			try
			{
				var vtable = *(IntPtr**)initializeWithWindow;
				var initialize = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)vtable[3];
				Marshal.ThrowExceptionForHR(initialize(initializeWithWindow, windowHandle));
			}
			finally
			{
				Marshal.Release(initializeWithWindow);
			}
		}
		finally
		{
			Marshal.Release(unknown);
		}
	}
}
