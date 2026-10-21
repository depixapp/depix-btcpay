using System;
using System.Collections.Generic;
using BTCPayServer.Plugins.DepixApp.Data.Models;
using BTCPayServer.Plugins.DepixApp.Errors;
using BTCPayServer.Plugins.DepixApp.PaymentHandlers;
using BTCPayServer.Plugins.DepixApp.Services;
using BTCPayServer.Services.Invoices;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BTCPayServer.Plugins.DepixApp.Tests;

/// <summary>
/// Pure pieces of the deferred Pix checkout creation: the QR is only requested from
/// the DePix API once the payer's CPF/CNPJ is known, either from invoice metadata at
/// creation or from the customer on the checkout page.
/// </summary>
public class PixActivationTests
{
    // ── expires_in: the QR should not outlive the invoice, within API bounds ────

    [Theory]
    [InlineData(60, 300)]      // below the API floor → floor
    [InlineData(300, 300)]
    [InlineData(600, 600)]
    [InlineData(1200, 1200)]
    [InlineData(3600, 1200)]   // above the API ceiling → ceiling
    public void ExpiresIn_follows_the_invoice_within_api_bounds(int remainingSeconds, int expected)
    {
        Assert.Equal(expected, PixActivationService.ClampExpiresIn(TimeSpan.FromSeconds(remainingSeconds)));
    }

    // ── request payload sent to POST /api/checkouts ─────────────────────────────

    [Fact]
    public void Checkout_payload_carries_payer_tax_number_and_expires_in()
    {
        var request = new DepixCheckoutRequest(
            AmountInCents: 1500,
            Description: "BTCPay Invoice abc",
            CallbackUrl: "https://btcpay.example/depix/webhooks/deposit/store1",
            PayerTaxNumber: "52998224725",
            ExpiresInSeconds: 900);

        var payload = DepixService.BuildCheckoutPayload(request);

        Assert.Equal(1500, payload["amount"]);
        Assert.Equal("BTCPay Invoice abc", payload["description"]);
        Assert.Equal("https://btcpay.example/depix/webhooks/deposit/store1", payload["callback_url"]);
        Assert.Equal("52998224725", payload["payer_tax_number"]);
        Assert.Equal(900, payload["expires_in"]);
    }

    // ── what the customer sees when the API refuses the checkout ────────────────

    [Fact]
    public void Api_field_error_on_the_document_is_shown_verbatim()
    {
        const string body = """
            {"response":{"errorMessage":"Dados inválidos.","errors":[{"field":"payer_tax_number","message":"CPF inválido."}]},
             "error":{"code":"validation_error","message":"Invalid request.","details":{"field":"payer_tax_number"}}}
            """;

        var message = PixActivationService.PayerFacingMessage(new DepixApiException(400, body));

        Assert.Equal("CPF inválido.", message);
    }

    [Fact]
    public void Api_velocity_limit_message_is_shown_verbatim()
    {
        const string body = """
            {"response":{"errorMessage":"Muitos QR Codes para este CPF. Tente novamente em 10 minutos."},
             "error":{"code":"payer_velocity_limit","message":"Too many checkouts for this payer.","retry_after":600}}
            """;

        var message = PixActivationService.PayerFacingMessage(new DepixApiException(429, body));

        Assert.Equal("Muitos QR Codes para este CPF. Tente novamente em 10 minutos.", message);
    }

    [Theory]
    // A merchant-facing refusal must not leak to the payer.
    [InlineData(403, """{"response":{"errorMessage":"Sua conta está bloqueada."},"error":{"code":"account_blocked","message":"Account blocked."}}""")]
    // Validation error on another field is the plugin's bug, not the payer's.
    [InlineData(400, """{"response":{"errorMessage":"Dados inválidos.","errors":[{"field":"amount","message":"Mínimo R$ 5,00."}]},"error":{"code":"validation_error","message":"Invalid request."}}""")]
    [InlineData(500, "Internal Server Error")]
    [InlineData(502, "")]
    public void Other_api_errors_get_the_generic_message(int status, string body)
    {
        var message = PixActivationService.PayerFacingMessage(new DepixApiException(status, body));

        Assert.Equal(PixActivationService.GenericPayerError, message);
    }

    [Theory]
    [InlineData(502, "null")]
    [InlineData(502, "[]")]
    [InlineData(502, "\"Bad Gateway\"")]
    [InlineData(502, "42")]
    [InlineData(400, "{\"error\":\"validation_error\",\"response\":\"oops\"}")]
    [InlineData(400, "{\"error\":{\"code\":\"validation_error\"},\"response\":{\"errors\":[\"payer_tax_number\"]}}")]
    public void Non_object_json_bodies_get_the_generic_message_instead_of_throwing(int status, string body)
    {
        var message = PixActivationService.PayerFacingMessage(new DepixApiException(status, body));

        Assert.Equal(PixActivationService.GenericPayerError, message);
    }

    // ── tax number supplied by the integrator through invoice metadata ──────────

    [Theory]
    [InlineData("buyerTaxNumber", "529.982.247-25", "52998224725")]
    [InlineData("payer_tax_number", "52998224725", "52998224725")]
    public void Metadata_tax_number_is_used_when_valid(string key, string value, string expected)
    {
        var metadata = InvoiceMetadata.FromJObject(new JObject { [key] = value });

        var taxNumber = PixPaymentMethodHandler.PayerTaxNumberFromMetadata(metadata, out var error);

        Assert.Equal(expected, taxNumber);
        Assert.Null(error);
    }

    [Fact]
    public void Invalid_metadata_tax_number_is_ignored_with_a_reason()
    {
        var metadata = InvoiceMetadata.FromJObject(new JObject { ["buyerTaxNumber"] = "123" });

        var taxNumber = PixPaymentMethodHandler.PayerTaxNumberFromMetadata(metadata, out var error);

        Assert.Null(taxNumber);
        Assert.NotNull(error);
    }

    [Fact]
    public void Missing_metadata_tax_number_is_not_an_error()
    {
        var metadata = InvoiceMetadata.FromJObject(new JObject { ["buyerEmail"] = "a@b.c" });

        var taxNumber = PixPaymentMethodHandler.PayerTaxNumberFromMetadata(metadata, out var error);

        Assert.Null(taxNumber);
        Assert.Null(error);
    }

    // ── idempotency: a live QR is reused, an expired one is replaced ────────────

    [Fact]
    public void Live_checkout_is_kept()
    {
        var details = new DePixPaymentMethodDetails
        {
            CheckoutId = "chk_1",
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10)
        };

        Assert.True(PixActivationService.HasLiveCheckout(details, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void Expired_checkout_is_replaced()
    {
        var details = new DePixPaymentMethodDetails
        {
            CheckoutId = "chk_1",
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1)
        };

        Assert.False(PixActivationService.HasLiveCheckout(details, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void Checkout_without_a_parsable_expiry_is_treated_as_live()
    {
        var details = new DePixPaymentMethodDetails { CheckoutId = "chk_1", ExpiresAt = null };

        Assert.True(PixActivationService.HasLiveCheckout(details, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void No_checkout_yet_is_not_live()
    {
        Assert.False(PixActivationService.HasLiveCheckout(new DePixPaymentMethodDetails(), DateTimeOffset.UtcNow));
    }

    [Theory]
    [InlineData("processing", true)]
    [InlineData("approved", true)]
    [InlineData("completed", true)]
    [InlineData("pending", false)]
    [InlineData("expired", false)]
    [InlineData(null, false)]
    [InlineData("weird", false)]
    public void IsPaid_recognises_only_post_payment_statuses(string? status, bool expected)
    {
        Assert.Equal(expected, PixActivationService.IsPaid(status));
    }

    [Fact]
    public void Replaced_checkout_id_is_remembered_for_webhook_matching()
    {
        var details = new DePixPaymentMethodDetails { CheckoutId = "chk_old", PixPayload = "old", ExpiresAt = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero) };
        var checkout = new DepixCheckoutResponse("chk_new", "https://pay/chk_new", "000201new", "2030-01-01T00:00:00.000Z");

        DepixService.ApplyCheckout(details, checkout);

        Assert.Equal("chk_new", details.CheckoutId);
        Assert.Equal("000201new", details.PixPayload);
        Assert.Equal(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero), details.ExpiresAt);
        Assert.Equal(new List<string> { "chk_old" }, details.PreviousCheckoutIds);
    }
}

/// <summary>
/// An expired QR must not stay on screen: the page goes back to the document form and the
/// payer endpoint issues a new checkout. A QR that was already paid is kept whatever its
/// expiry, so a delayed webhook never makes the page ask for a second payment.
/// </summary>
public class PixCheckoutPageStateTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 7, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Live_qr_is_shown()
    {
        var details = new JObject { ["pixPayload"] = "000201live", ["expiresAt"] = "2026-09-07T12:10:00.000Z" };

        Assert.Equal("000201live", PixCheckoutModelExtension.PayloadToShow(details, Now));
    }

    [Fact]
    public void Expired_unpaid_qr_gives_way_to_the_form()
    {
        var details = new JObject { ["pixPayload"] = "000201old", ["expiresAt"] = "2026-09-07T11:59:00.000Z" };

        Assert.Null(PixCheckoutModelExtension.PayloadToShow(details, Now));
    }

    [Theory]
    [InlineData("processing")]
    [InlineData("approved")]
    [InlineData("completed")]
    public void Expired_but_paid_qr_is_kept(string status)
    {
        var details = new JObject { ["pixPayload"] = "000201paid", ["expiresAt"] = "2026-09-07T11:59:00.000Z", ["status"] = status };

        Assert.Equal("000201paid", PixCheckoutModelExtension.PayloadToShow(details, Now));
    }

    [Fact]
    public void Legacy_copy_paste_payload_without_expiry_is_shown()
    {
        var details = new JObject { ["copyPaste"] = "000201legacy", ["qrId"] = "old" };

        Assert.Equal("000201legacy", PixCheckoutModelExtension.PayloadToShow(details, Now));
    }

    [Fact]
    public void No_payload_means_the_form()
    {
        Assert.Null(PixCheckoutModelExtension.PayloadToShow(new JObject { ["isTestMode"] = true }, Now));
        Assert.Null(PixCheckoutModelExtension.PayloadToShow(null, Now));
    }

    [Fact]
    public void Paid_checkout_is_live_for_activation_even_after_expiry()
    {
        var details = new DePixPaymentMethodDetails
        {
            CheckoutId = "chk_1",
            Status = "processing",
            ExpiresAt = Now.AddMinutes(-1)
        };

        Assert.True(PixActivationService.HasLiveCheckout(details, Now));
    }
}
