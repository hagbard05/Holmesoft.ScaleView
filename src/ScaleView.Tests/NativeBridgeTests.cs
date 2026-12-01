using ScaleView.Core.Interop;

namespace ScaleView.Tests;

public sealed class NativeBridgeTests
{
	[Fact]
	public void GetEngineVersionReturnsVersionOneZeroZero()
	{
		var result = NativeBridge.sv_get_engine_version(out var major, out var minor, out var patch);

		Assert.Equal(NativeResult.Success, result);
		Assert.Equal(1u, major);
		Assert.Equal(0u, minor);
		Assert.Equal(0u, patch);
	}

	[Fact]
	public void NativeSessionHandleCanBeCreatedAndDisposedRepeatedly()
	{
		for (var index = 0; index < 100; index++)
		{
			var session = NativeBridge.CreateSession();
			Assert.False(session.IsInvalid);
			Assert.False(session.IsClosed);

			session.Dispose();

			Assert.True(session.IsClosed);
		}
	}
}
