#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.Logging;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.DepixApp.Data.Enums;
using BTCPayServer.Plugins.DepixApp.Data.Models;
using BTCPayServer.Plugins.DepixApp.Errors;
using BTCPayServer.Plugins.DepixApp.PaymentHandlers;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.DepixApp.Services;

/// <summary>
/// Creates the Pix checkout of an invoice once the payer's CPF/CNPJ is known. Called from
/// the public checkout page, so every outcome carries a status code and a message safe to
/// show the payer; the merchant-facing detail goes to the invoice logs.
/// </summary>
public class PixActivationService(
    InvoiceRepository invoiceRepository,
    StoreRepository storeRepository,
    IServiceScopeFactory scopeFactory,
    DepixService depixService,
    ISecretProtector secretProtector,
    EventAggregator events,
    KeyedLock invoiceLocks,
    ILogger<PixActivationService> logger)
{
    /// <summary>Bounds the DePix API accepts for <c>expires_in</c> on the Pix rail.</summary>
    public const int MinExpiresInSeconds = 300;
    public const int MaxExpiresInSeconds = 1200;

    /// <summary>
    /// How many QRs one invoice may get issued upstream. A payer correcting a mistyped
    /// document needs two or three. Only issued QRs count: calls the API refuses cost it
    /// nothing and are bounded by the endpoint's rate limit instead.
    /// </summary>
    public const int MaxCheckoutsPerInvoice = 5;

    public const string GenericPayerError = "Não foi possível gerar o QR Code Pix agora. Tente novamente em instantes.";

    public sealed record Outcome(int StatusCode, string? Message)
    {
        public static Outcome Ok() => new(200, null);
    }

    public static int ClampExpiresIn(TimeSpan remaining)
        => Math.Clamp((int)remaining.TotalSeconds, MinExpiresInSeconds, MaxExpiresInSeconds);

    /// <summary>
    /// Reports whether the prompt already holds a checkout the payer can still pay, or one
    /// that was already paid and is settling. A checkout whose expiry cannot be read is kept
    /// rather than replaced.
    /// </summary>
    public static bool HasLiveCheckout(DePixPaymentMethodDetails details, DateTimeOffset now)
        => !string.IsNullOrEmpty(details.CheckoutId) && IsLive(details.Status, details.ExpiresAt, now);

    /// <summary>
    /// The rule behind <see cref="HasLiveCheckout"/> on the raw prompt fields, shared with
    /// the checkout page so an expired QR gives way to the document form again.
    /// </summary>
    public static bool IsLive(string? status, string? expiresAt, DateTimeOffset now)
    {
        if (IsPaid(status))
            return true;
        if (!DateTimeOffset.TryParse(expiresAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var expiry))
            return true;
        return expiry > now;
    }

    /// <summary>Reports whether the webhook already told us the payer paid this checkout.</summary>
    public static bool IsPaid(string? status)
        => DepixStatusExtensions.TryParse(status, out var parsed)
           && parsed is DepixStatus.Processing or DepixStatus.Approved or DepixStatus.Completed;

    /// <summary>
    /// What the payer sees when the API refuses the checkout. Only errors about the payer's
    /// own input are shown verbatim; anything else is about the merchant's account and gets
    /// the generic message.
    /// </summary>
    public static string PayerFacingMessage(DepixApiException ex)
    {
        try
        {
            using var doc = JsonDocument.Parse(ex.Body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return GenericPayerError;

            var code = root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
                       && error.TryGetProperty("code", out var c)
                ? c.GetString()
                : null;
            var hasResponse = root.TryGetProperty("response", out var response) && response.ValueKind == JsonValueKind.Object;

            if (code == "validation_error" && hasResponse
                && response.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array)
            {
                foreach (var fieldError in errors.EnumerateArray())
                {
                    if (fieldError.ValueKind == JsonValueKind.Object
                        && fieldError.TryGetProperty("field", out var field) && field.GetString() == "payer_tax_number"
                        && fieldError.TryGetProperty("message", out var message) && message.GetString() is { Length: > 0 } text)
                        return text;
                }
            }

            if (code == "payer_velocity_limit" && hasResponse
                && response.TryGetProperty("errorMessage", out var errorMessage)
                && errorMessage.GetString() is { Length: > 0 } velocityText)
                return velocityText;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
        }
        return GenericPayerError;
    }

    /// <summary>
    /// Creates the checkout for <paramref name="invoiceId"/> with the payer's document and
    /// stores the QR on the Pix prompt. Submitting the same document again while the QR is
    /// valid changes nothing; a different document replaces the QR, up to
    /// <see cref="MaxCheckoutsPerInvoice"/> per invoice.
    /// </summary>
    public async Task<Outcome> ActivateAsync(string invoiceId, string? rawTaxNumber, CancellationToken ct)
    {
        var taxNumber = TaxNumber.Validate(rawTaxNumber);
        if (!taxNumber.Valid)
            return new Outcome(400, taxNumber.Error);

        // A double click, or two tabs, must not produce two QRs for the same invoice; the
        // webhook processor takes the same lock so neither overwrites the other's prompt.
        using var _ = await invoiceLocks.LockAsync(invoiceId, ct);
        return await ActivateLockedAsync(invoiceId, taxNumber.Normalized, ct);
    }

    private async Task<Outcome> ActivateLockedAsync(string invoiceId, string taxNumber, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var handlers = scope.ServiceProvider.GetRequiredService<PaymentMethodHandlerDictionary>();
        if (!handlers.TryGetValue(DePixPlugin.PixPmid, out var handler))
            return new Outcome(503, GenericPayerError);

        var (invoice, prompt, details) = await LoadAsync(invoiceId, handler);
        if (invoice is null || prompt is null || details is null)
            return new Outcome(404, "Pagamento por Pix não está disponível para esta fatura.");
        if (invoice.GetInvoiceState().Status != InvoiceStatus.New)
            return new Outcome(409, "Esta fatura não aceita mais pagamentos.");

        // A QR cannot be shorter than the API minimum, so past this point it would outlive
        // the invoice and any payment would arrive on an expired invoice.
        var remaining = invoice.ExpirationTime - DateTimeOffset.UtcNow;
        if (remaining < TimeSpan.FromSeconds(MinExpiresInSeconds))
            return new Outcome(409, "Esta fatura está perto de expirar e não aceita mais pagamento por Pix. Peça uma nova cobrança ao vendedor.");

        var fingerprint = TaxNumber.Fingerprint(taxNumber);
        if (HasLiveCheckout(details, DateTimeOffset.UtcNow))
        {
            // No fingerprint means a QR from before documents were recorded: keep it.
            if (IsPaid(details.Status) || details.PayerTaxNumberHash is null || details.PayerTaxNumberHash == fingerprint)
                return Outcome.Ok();
            // Different document: the current QR is unpayable for this payer, replace it below.
        }

        if (details.CheckoutAttempts >= MaxCheckoutsPerInvoice)
            return new Outcome(409, "Esta fatura já gerou o máximo de QR Codes Pix. Peça uma nova cobrança ao vendedor.");

        var store = await storeRepository.FindStore(invoice.StoreId);
        if (store is null)
            return new Outcome(404, "Pagamento por Pix não está disponível para esta fatura.");

        var effectiveConfig = await depixService.GetEffectiveConfigAsync(depixService.GetPixConfig(store, handlers));
        var apiKey = secretProtector.Unprotect(effectiveConfig.EncryptedApiKey);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            logger.LogWarning("DePix: Pix requested for invoice {InvoiceId} but store {StoreId} has no API key configured", invoiceId, store.Id);
            return new Outcome(503, GenericPayerError);
        }

        // Never from the anonymous request reaching this service: the base URL the merchant
        // pinned in the settings, else the one recorded when the invoice was created.
        var callbackUrl = DepixService.ResolveCallbackUrl(effectiveConfig, store.Id) ?? details.CallbackUrl;
        if (string.IsNullOrEmpty(callbackUrl))
        {
            logger.LogWarning("DePix: invoice {InvoiceId} has no webhook URL (open the Pix settings once to pin it); cannot create a checkout", invoiceId);
            return new Outcome(503, GenericPayerError);
        }

        var amountInCents = (int)Math.Round(prompt.Calculate().Due * 100m, MidpointRounding.AwayFromZero);
        if (amountInCents < DepixService.MinAmountCents || amountInCents > DepixService.MaxAmountCents)
        {
            var ptBr = CultureInfo.GetCultureInfo("pt-BR");
            return new Outcome(409,
                $"Pagamento por Pix só está disponível para valores entre R$ {DepixService.MinAmountBrl.ToString("N2", ptBr)} e R$ {DepixService.MaxAmountBrl.ToString("N2", ptBr)}.");
        }

        var request = new DepixCheckoutRequest(
            amountInCents,
            $"BTCPay Invoice {invoice.Id}",
            callbackUrl,
            taxNumber,
            ClampExpiresIn(remaining));

        var logs = new InvoiceLogs();
        DepixCheckoutResponse checkout;
        try
        {
            using var client = depixService.CreateDepixClient(apiKey);
            checkout = await depixService.RequestCheckoutAsync(client, request, ct);
        }
        catch (DepixApiException ex)
        {
            var detail = $"DePix API refused the checkout (HTTP {ex.StatusCode}: {Truncate(ex.Body, 300)})";
            logger.LogWarning("DePix: invoice {InvoiceId}: {Detail}", invoice.Id, detail);
            logs.Write($"PIX: {detail}", InvoiceEventData.EventSeverity.Error);
            await invoiceRepository.AddInvoiceLogs(invoice.Id, logs);
            return new Outcome(ex.StatusCode is 400 or 429 ? ex.StatusCode : 502, PayerFacingMessage(ex));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "DePix: invoice {InvoiceId}: DePix API unreachable", invoice.Id);
            logs.Write($"PIX: DePix API unreachable ({ex.Message})", InvoiceEventData.EventSeverity.Error);
            await invoiceRepository.AddInvoiceLogs(invoice.Id, logs);
            return new Outcome(503, GenericPayerError);
        }

        // The API call took time; a webhook may have updated the prompt meanwhile, so the
        // new checkout is applied onto what is stored now, not onto the copy read above.
        var (freshInvoice, freshPrompt, freshDetails) = await LoadAsync(invoiceId, handler);
        if (freshInvoice is null || freshPrompt is null || freshDetails is null)
            return new Outcome(404, "Pagamento por Pix não está disponível para esta fatura.");
        if (IsPaid(freshDetails.Status))
        {
            // Not shown, but still remembered: a payment on it would find the invoice.
            freshDetails.PreviousCheckoutIds ??= new List<string>();
            freshDetails.PreviousCheckoutIds.Add(checkout.Id);
            freshPrompt.Details = JToken.FromObject(freshDetails, handler.Serializer);
            await invoiceRepository.UpdatePrompt(invoice.Id, freshPrompt);
            logs.Write($"PIX: checkout {checkout.Id} set aside, the invoice was paid while it was being created", InvoiceEventData.EventSeverity.Warning);
            await invoiceRepository.AddInvoiceLogs(invoice.Id, logs);
            return Outcome.Ok();
        }

        DepixService.ApplyCheckout(freshDetails, checkout);
        freshDetails.PayerTaxNumberHash = fingerprint;
        freshDetails.PayerTaxNumberMasked = TaxNumber.Mask(taxNumber);
        freshDetails.CheckoutAttempts++;
        freshPrompt.Destination = checkout.PixPayload;
        freshPrompt.Details = JToken.FromObject(freshDetails, handler.Serializer);
        await invoiceRepository.UpdatePrompt(invoice.Id, freshPrompt);

        logs.Write($"PIX: checkout {checkout.Id} created for payer {freshDetails.PayerTaxNumberMasked} (informed at checkout)", InvoiceEventData.EventSeverity.Info);
        await invoiceRepository.AddInvoiceLogs(invoice.Id, logs);

        // The checkout page listens for this on its websocket and reloads the QR.
        events.Publish(new InvoiceNewPaymentDetailsEvent(invoice.Id, freshDetails, DePixPlugin.PixPmid));
        events.Publish(new InvoiceNeedUpdateEvent(invoice.Id));
        return Outcome.Ok();
    }

    private async Task<(InvoiceEntity? Invoice, PaymentPrompt? Prompt, DePixPaymentMethodDetails? Details)> LoadAsync(string invoiceId, IPaymentMethodHandler handler)
    {
        var invoice = await invoiceRepository.GetInvoice(invoiceId);
        var prompt = invoice?.GetPaymentPrompt(DePixPlugin.PixPmid);
        if (invoice is null || prompt is null)
            return (null, null, null);
        var details = prompt.Details is null
            ? new DePixPaymentMethodDetails()
            : handler.ParsePaymentPromptDetails(prompt.Details) as DePixPaymentMethodDetails ?? new DePixPaymentMethodDetails();
        return (invoice, prompt, details);
    }

    internal static string Truncate(string value, int max)
        => value.Length <= max ? value : value[..max];
}
