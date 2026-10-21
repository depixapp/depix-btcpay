using System;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.DepixApp.Services;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.DepixApp.PaymentHandlers;
public class PixCheckoutModelExtension : ICheckoutModelExtension
{
    private const string CheckoutBodyComponentName = "PixCheckout";
    private const string DepixApiBase = "https://depix-backend.vercel.app/api";
    public PaymentMethodId PaymentMethodId => DePixPlugin.PixPmid;
    public string Image => "Resources/img/depix.svg";
    public string Badge => "🇧🇷";

    public void ModifyCheckoutModel(CheckoutModelContext context)
    {
        if (context is not { Handler: PixPaymentMethodHandler })
            return;

        var details = context.Prompt.Details;
        var pixPayload = PayloadToShow(details, DateTimeOffset.UtcNow);

        context.Model.CheckoutBodyComponentName = CheckoutBodyComponentName;
        context.Model.Activated = true;
        context.Model.InvoiceBitcoinUrl = pixPayload;
        context.Model.InvoiceBitcoinUrlQR = pixPayload;
        context.Model.ShowPayInWalletButton = false;
        context.Model.CelebratePayment = true;
        context.Model.AdditionalData["pixPayerUrl"] =
            JToken.FromObject($"{context.Model.RootPath}depix/invoices/{context.InvoiceEntity.Id}/payer");
        if (pixPayload is not null)
        {
            // Lets the payer see which document the QR was issued for, and lets the page
            // refresh itself the moment the QR expires.
            context.Model.AdditionalData["pixPayerMasked"] = JToken.FromObject(details?["payerTaxNumberMasked"]?.ToString() ?? "");
            if (!PixActivationService.IsPaid(details?["status"]?.ToString()))
                context.Model.AdditionalData["pixExpiresAt"] = JToken.FromObject(
                    UtcInstantJsonConverter.Read(details?["expiresAt"]) is { } expiresAt ? UtcInstantJsonConverter.Format(expiresAt) : "");
        }

        var isTestMode = details?["isTestMode"]?.Value<bool>() == true;
        var checkoutId = details?["checkoutId"]?.ToString();
        if (isTestMode && !string.IsNullOrEmpty(checkoutId))
            context.Model.AdditionalData["simulateUrl"] = JToken.FromObject($"{DepixApiBase}/pay/{checkoutId}/simulate");
    }

    /// <summary>
    /// The Pix payload the page should render, or null when the page must ask for the
    /// payer's CPF/CNPJ instead: no checkout yet, or a QR that expired unpaid (the payer
    /// endpoint then issues a new one). Invoices from before the checkout migration keep
    /// their payload under "copyPaste".
    /// </summary>
    public static string? PayloadToShow(JToken? details, DateTimeOffset now)
    {
        var payload = details?["pixPayload"]?.ToString() ?? details?["copyPaste"]?.ToString();
        if (string.IsNullOrEmpty(payload))
            return null;
        var expiresAt = UtcInstantJsonConverter.Read(details?["expiresAt"]);
        var status = details?["status"]?.ToString();
        return PixActivationService.IsLive(status, expiresAt, now) ? payload : null;
    }
}
