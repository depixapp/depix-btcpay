using System;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.DepixApp.PaymentHandlers;
using BTCPayServer.Plugins.DepixApp.Services;
using Xunit;

namespace BTCPayServer.Plugins.DepixApp.Tests;

/// <summary>
/// A replaced checkout (expired, or issued for another document) may still be paid, so its
/// payment webhooks count; its expiry or cancellation must not kill an invoice whose current
/// QR is live.
/// </summary>
public class SupersededCheckoutWebhookTests
{
    private static readonly DePixPaymentMethodDetails Current = new() { CheckoutId = "chk_new" };

    [Theory]
    [InlineData("expired")]
    [InlineData("cancelled")]
    [InlineData("pending")]
    [InlineData(null)]
    public void Non_payment_status_of_a_replaced_checkout_is_ignored(string? status)
    {
        Assert.False(DepixService.WebhookApplies(Current, "chk_old", status));
    }

    [Theory]
    [InlineData("processing")]
    [InlineData("approved")]
    [InlineData("completed")]
    public void Payment_status_of_a_replaced_checkout_still_applies(string status)
    {
        Assert.True(DepixService.WebhookApplies(Current, "chk_old", status));
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("completed")]
    public void Any_status_of_the_current_checkout_applies(string status)
    {
        Assert.True(DepixService.WebhookApplies(Current, "chk_new", status));
    }

    [Fact]
    public void Legacy_prompt_without_checkout_id_accepts_everything()
    {
        Assert.True(DepixService.WebhookApplies(new DePixPaymentMethodDetails(), "qr_legacy", "expired"));
    }
}

public class CallbackUrlTests
{
    [Fact]
    public void Pinned_base_url_wins_and_is_store_scoped()
    {
        var config = new DepixService.EffectivePixConfig(DepixService.DepixConfigSource.Store, "k", "s", "https://btcpay.example/");

        Assert.Equal("https://btcpay.example/depix/webhooks/deposit/store1", DepixService.ResolveCallbackUrl(config, "store1"));
    }

    [Fact]
    public void Base_url_with_path_base_is_kept()
    {
        var config = new DepixService.EffectivePixConfig(DepixService.DepixConfigSource.Server, "k", "s", "https://host.example/btcpay");

        Assert.Equal("https://host.example/btcpay/depix/webhooks/deposit/store1", DepixService.ResolveCallbackUrl(config, "store1"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Settings_without_a_pinned_base_resolve_to_nothing(string? baseUrl)
    {
        var config = new DepixService.EffectivePixConfig(DepixService.DepixConfigSource.Store, "k", "s", baseUrl);

        Assert.Null(DepixService.ResolveCallbackUrl(config, "store1"));
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("ftp://x/")]
    [InlineData("/relative")]
    public void Invalid_api_base_url_override_falls_back_to_production(string value)
    {
        var previous = Environment.GetEnvironmentVariable("DEPIX_API_BASE_URL");
        try
        {
            Environment.SetEnvironmentVariable("DEPIX_API_BASE_URL", value);
            Assert.Equal(DepixService.DefaultApiBaseUrl, DepixService.ApiBaseUrl());
        }
        finally
        {
            Environment.SetEnvironmentVariable("DEPIX_API_BASE_URL", previous);
        }
    }

    [Fact]
    public void Valid_api_base_url_override_gets_a_trailing_slash()
    {
        var previous = Environment.GetEnvironmentVariable("DEPIX_API_BASE_URL");
        try
        {
            Environment.SetEnvironmentVariable("DEPIX_API_BASE_URL", "http://127.0.0.1:9/api");
            Assert.Equal("http://127.0.0.1:9/api/", DepixService.ApiBaseUrl());
        }
        finally
        {
            Environment.SetEnvironmentVariable("DEPIX_API_BASE_URL", previous);
        }
    }
}

public class KeyedLockTests
{
    [Fact]
    public async Task Same_key_serializes_and_different_keys_do_not()
    {
        var locks = new KeyedLock();
        var first = await locks.LockAsync("a", CancellationToken.None);

        var second = locks.LockAsync("a", CancellationToken.None);
        var other = locks.LockAsync("b", CancellationToken.None);
        Assert.True(other.Wait(1000), "a different key must not wait");
        Assert.False(second.Wait(200), "the same key must wait for the holder");

        first.Dispose();
        Assert.True(second.Wait(1000), "the waiter must run once the holder leaves");
        (await second).Dispose();
        (await other).Dispose();
    }

    [Fact]
    public async Task Cancelled_wait_leaves_the_lock_usable()
    {
        var locks = new KeyedLock();
        var holder = await locks.LockAsync("a", CancellationToken.None);

        using var cts = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => locks.LockAsync("a", cts.Token));

        holder.Dispose();
        var again = await locks.LockAsync("a", new CancellationTokenSource(1000).Token);
        again.Dispose();
    }

    [Fact]
    public async Task Double_dispose_releases_once()
    {
        var locks = new KeyedLock();
        var holder = await locks.LockAsync("a", CancellationToken.None);
        holder.Dispose();
        holder.Dispose();

        var next = await locks.LockAsync("a", CancellationToken.None);
        var contender = locks.LockAsync("a", CancellationToken.None);
        Assert.False(contender.Wait(200), "a double release must not let two holders in");
        next.Dispose();
        (await contender).Dispose();
    }
}
