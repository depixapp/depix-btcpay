using System;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.DepixApp.Data.Enums;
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

    // The payer paid QR1, corrected the document meanwhile and got QR2: QR2 running out of
    // time must not turn a paying invoice into an expired one.
    [Theory]
    [InlineData("processing")]
    [InlineData("approved")]
    [InlineData("completed")]
    public void Current_checkout_expiry_never_overrides_a_paid_status(string paidStatus)
    {
        var paid = new DePixPaymentMethodDetails { CheckoutId = "chk_new", Status = paidStatus };

        Assert.False(DepixService.WebhookApplies(paid, "chk_new", "expired"));
        Assert.True(DepixService.WebhookApplies(paid, "chk_new", "completed"));
        Assert.True(DepixService.WebhookApplies(paid, "chk_new", "cancelled"));
    }
}

public class WebhookStatusOrderingTests
{
    [Theory]
    [InlineData("processing", "pending", "processing")]
    [InlineData("processing", "expired", "processing")]
    [InlineData("approved", "pending", "approved")]
    [InlineData("completed", "expired", "completed")]
    [InlineData("processing", "completed", "completed")]
    [InlineData("processing", "cancelled", "cancelled")]
    [InlineData("pending", "expired", "expired")]
    [InlineData(null, "processing", "processing")]
    [InlineData("processing", null, "processing")]
    public void Late_pending_or_expired_never_erase_a_recorded_payment(string? current, string? incoming, string? expected)
    {
        Assert.Equal(expected, DepixService.NextStatus(current, incoming));
    }
}

/// <summary>
/// The Pix QR is capped at 20 minutes; the invoice lasts as long as the merchant configured.
/// A QR that runs out first must not expire the invoice, which BTCPay could never reopen.
/// </summary>
public class ExpiredQrVersusInvoiceLifetimeTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-01-01T12:00:00Z");

    [Fact]
    public void Expiry_of_a_qr_on_a_live_invoice_stays_on_the_prompt()
    {
        Assert.False(DepixService.AppliesToInvoiceState(DepixStatus.Expired, Now.AddMinutes(40), Now));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Expiry_reaches_the_invoice_once_the_invoice_is_out_of_time(int minutesLeft)
    {
        Assert.True(DepixService.AppliesToInvoiceState(DepixStatus.Expired, Now.AddMinutes(minutesLeft), Now));
    }

    [Theory]
    [InlineData(DepixStatus.Cancelled)]
    [InlineData(DepixStatus.Processing)]
    [InlineData(DepixStatus.Approved)]
    [InlineData(DepixStatus.Pending)]
    public void Every_other_status_reaches_the_invoice_as_before(DepixStatus status)
    {
        Assert.True(DepixService.AppliesToInvoiceState(status, Now.AddMinutes(40), Now));
    }
}

public class PublicBaseUrlTests
{
    [Theory]
    [InlineData("https://btcpay.example")]
    [InlineData("https://btcpay.example/")]
    [InlineData("https://shop.btcpay.example.com/btcpay")]
    [InlineData("https://203.0.113.10")]
    [InlineData("https://BTCPAY.EXAMPLE:8443/")]
    [InlineData("https://[2001:db8::10]")]
    [InlineData("https://loja.exemplo.com.br.")]
    public void Public_https_addresses_can_be_pinned(string baseUrl)
    {
        Assert.True(Utils.IsPublicBaseUrl(baseUrl));
    }

    [Theory]
    [InlineData("http://btcpay.example")]
    [InlineData("https://localhost:23000")]
    [InlineData("https://127.0.0.1:23000")]
    [InlineData("https://[::1]")]
    [InlineData("https://10.0.0.5")]
    [InlineData("https://192.168.1.20")]
    [InlineData("https://172.20.0.3")]
    [InlineData("https://btcpay")]
    [InlineData("https://btcpay.local")]
    [InlineData("https://btcpay.lan")]
    [InlineData("https://abcdefghijklmnop.onion")]
    [InlineData("https://btcpay.home.arpa")]
    [InlineData("https://100.64.1.5")]
    [InlineData("https://100.100.100.100")]
    [InlineData("https://224.0.0.1")]
    [InlineData("https://255.255.255.255")]
    [InlineData("https://0.0.0.0")]
    [InlineData("https://[::]")]
    [InlineData("https://[::ffff:10.0.0.5]")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("not a url")]
    public void Tunnels_lan_names_and_onion_services_are_not_pinned(string? baseUrl)
    {
        Assert.False(Utils.IsPublicBaseUrl(baseUrl));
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

}

/// <summary>
/// These mutate the process-wide DEPIX_API_BASE_URL the plugin reads on every client, so they
/// run in the same non-parallel collection as the Playwright tests that point it at a stub.
/// </summary>
[Collection(SharedPluginTestCollection.CollectionName)]
public class ApiBaseUrlEnvTests
{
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
