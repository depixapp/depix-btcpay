using System.Globalization;
using BTCPayServer.Data;
using BTCPayServer.Logging;
using BTCPayServer.Models.InvoicingModels;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.DepixApp.Data.Models;
using BTCPayServer.Plugins.DepixApp.PaymentHandlers;
using BTCPayServer.Plugins.DepixApp.Services;
using BTCPayServer.Services.Invoices;
using NBitcoin;
using NBXplorer;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BTCPayServer.Plugins.DepixApp.Tests;

/// <summary>
/// Moves the process's local time zone, which every test running alongside would see.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class LocalTimeZoneCollection
{
    public const string Name = "Process-wide local time zone";
}

/// <summary>
/// The QR expiry lives in the invoice blob, and BTCPay's blob serializer does not hand a
/// timestamp back as it was written: its reader turns an ISO-8601 string into a date, moved
/// to the server's local time when the string carries a numeric offset, and saving the
/// invoice again writes that date as Unix seconds. Whatever the stored shape, the payer endpoint and the
/// checkout page must see the instant the DePix API gave. The server here runs in Tokyo,
/// where a local wall-clock time read back as UTC lands nine hours late.
/// </summary>
[Collection(LocalTimeZoneCollection.Name)]
public sealed class PixExpiryRoundTripTests : IDisposable
{
    private static readonly PaymentMethodId Pix = new("PIX");

    // Ahead of the real clock, which the checkout page reads to decide whether to show the QR.
    private static readonly DateTimeOffset Expiry = new(2099, 9, 7, 12, 10, 0, TimeSpan.Zero);
    private const string ExpiryIso = "2099-09-07T12:10:00.000Z";

    private readonly PixPaymentMethodHandler _handler = new(
        new BTCPayNetworkProvider([], new NBXplorerNetworkProvider(ChainName.Regtest), new Logs()),
        null!, null!, null!);

    private readonly string? _previousTimeZone = Environment.GetEnvironmentVariable("TZ");
    private readonly CultureInfo _previousCulture = CultureInfo.CurrentCulture;

    public PixExpiryRoundTripTests()
    {
        Environment.SetEnvironmentVariable("TZ", "Asia/Tokyo");
        TimeZoneInfo.ClearCachedData();
        // BTCPay serves every request in the invariant culture.
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        if (TimeZoneInfo.Local.GetUtcOffset(Expiry) != TimeSpan.FromHours(9))
        {
            Dispose();
            throw new PlatformNotSupportedException("TZ did not move the local time zone; .NET honours it on Linux and macOS only.");
        }
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TZ", _previousTimeZone);
        TimeZoneInfo.ClearCachedData();
        CultureInfo.CurrentCulture = _previousCulture;
    }

    [Theory]
    [InlineData("2099-09-07T12:10:00.000Z")]      // what the API sends
    [InlineData("2099-09-07T09:10:00.000-03:00")] // the same instant with an offset
    [InlineData("2099-09-07 12:10:00.000")]       // naive UTC, sent before API 0.40.0
    public void A_webhook_rewriting_the_prompt_keeps_the_expiry(string apiExpiresAt)
    {
        var invoice = InvoiceWithCheckout(apiExpiresAt);

        ProcessWebhook(invoice, "pending");

        AssertExpiresAt(invoice);
        Assert.Equal(ExpiryIso, StoredExpiresAt(invoice));
    }

    [Fact]
    public void BTCPay_saving_the_invoice_again_keeps_the_expiry()
    {
        var invoice = InvoiceWithCheckout(ExpiryIso);

        // Another payment method's prompt, a metadata edit...: BTCPay rewrites the whole blob.
        invoice.SetBlob(invoice.GetBlob());

        AssertExpiresAt(invoice);
    }

    [Theory]
    [InlineData("09/07/2099 12:10:00")]     // flattened by an earlier version's webhook handling
    [InlineData("2099-09-07 12:10:00.000")] // stored as the API sent it before 0.40.0
    public void An_expiry_stored_without_a_zone_is_utc(string stored)
    {
        var invoice = InvoiceWithPixDetails(new JObject
        {
            ["checkoutId"] = "chk_1",
            ["pixPayload"] = "000201qr",
            ["expiresAt"] = stored
        });

        AssertExpiresAt(invoice);
    }

    private void AssertExpiresAt(InvoiceData invoice)
    {
        var prompt = invoice.GetBlob().GetPaymentPrompt(Pix)!;
        var details = (DePixPaymentMethodDetails)_handler.ParsePaymentPromptDetails(prompt.Details);
        var justBefore = Expiry.AddMinutes(-1);
        var justAfter = Expiry.AddMinutes(1);

        Assert.True(PixActivationService.HasLiveCheckout(details, justBefore), "payer endpoint: the QR expired early");
        Assert.False(PixActivationService.HasLiveCheckout(details, justAfter), "payer endpoint: the QR outlived its expiry");
        Assert.True(PixCheckoutModelExtension.PayloadToShow(prompt.Details, justBefore) is not null, "checkout page: the QR expired early");
        Assert.True(PixCheckoutModelExtension.PayloadToShow(prompt.Details, justAfter) is null, "checkout page: the QR outlived its expiry");
        Assert.Equal(ExpiryIso, ExpiresAtSentToTheBrowser(invoice));
    }

    // What ConfigurePrompt and the payer endpoint store once the API answers.
    private InvoiceData InvoiceWithCheckout(string apiExpiresAt)
    {
        var details = new DePixPaymentMethodDetails();
        DepixService.ApplyCheckout(details, new DepixCheckoutResponse("chk_1", "https://pay.depixapp.com/chk_1", "000201qr", apiExpiresAt));
        return InvoiceWithPixDetails(JToken.FromObject(details, _handler.Serializer));
    }

    private static InvoiceData InvoiceWithPixDetails(JToken details)
    {
        var entity = new InvoiceEntity
        {
            Currency = "BRL",
            Price = 10m,
            InvoiceTime = Expiry.AddMinutes(-20),
            ExpirationTime = Expiry.AddMinutes(40)
        };
        entity.SetPaymentPrompt(Pix, new PaymentPrompt { Currency = "BRL", Divisibility = 2, Details = details });
        var invoice = new InvoiceData { Id = "inv_1", Status = "New", Payments = [] };
        invoice.SetBlob(entity);
        return invoice;
    }

    // DepixService on a webhook: parse the details, set the status, write them back the way
    // InvoiceRepository.UpdatePaymentDetails does.
    private void ProcessWebhook(InvoiceData invoice, string status)
    {
        var entity = invoice.GetBlob();
        var prompt = entity.GetPaymentPrompt(Pix)!;
        var details = (DePixPaymentMethodDetails)_handler.ParsePaymentPromptDetails(prompt.Details);
        details.Status = status;
        prompt.Details = JToken.FromObject(details, _handler.Serializer);
        entity.SetPaymentPrompt(Pix, prompt);
        invoice.SetBlob(entity);
    }

    // The value as the database holds it, before BTCPay's reader turns ISO strings into dates.
    private static string? StoredExpiresAt(InvoiceData invoice)
        => JsonConvert.DeserializeObject<JObject>(invoice.Blob2, new JsonSerializerSettings { DateParseHandling = DateParseHandling.None })
            ?["prompts"]?["PIX"]?["details"]?["expiresAt"]?.ToString();

    private string? ExpiresAtSentToTheBrowser(InvoiceData invoice)
    {
        var entity = invoice.GetBlob();
        var context = new CheckoutModelContext(new CheckoutModel(), null!, null!, entity, null!, entity.GetPaymentPrompt(Pix)!, _handler);
        new PixCheckoutModelExtension().ModifyCheckoutModel(context);
        return context.Model.AdditionalData.TryGetValue("pixExpiresAt", out var value) ? value.ToString() : null;
    }
}
