#nullable enable
using System;
using System.Globalization;
using System.Linq;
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
    ILogger<PixActivationService> logger)
{
    /// <summary>Bounds the DePix API accepts for <c>expires_in</c> on the Pix rail.</summary>
    public const int MinExpiresInSeconds = 300;
    public const int MaxExpiresInSeconds = 1200;

    public const string GenericPayerError = "Não foi possível gerar o QR Code Pix agora. Tente novamente em instantes.";

    public sealed record Outcome(int StatusCode, string? Message)
    {
        public static Outcome Ok() => new(200, null);
    }

    // A double click must not produce two QRs for the same invoice. Striped so unrelated
    // invoices never wait on each other.
    private static readonly SemaphoreSlim[] InvoiceLocks =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    /// <summary>
    /// The QR should not outlive the invoice, within what the API accepts.
    /// </summary>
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
        if (DepixStatusExtensions.TryParse(status, out var parsed)
            && parsed is DepixStatus.Processing or DepixStatus.Approved or DepixStatus.Completed)
            return true;
        if (!DateTimeOffset.TryParse(expiresAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var expiry))
            return true;
        return expiry > now;
    }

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
            var code = root.TryGetProperty("error", out var error) && error.TryGetProperty("code", out var c)
                ? c.GetString()
                : null;
            root.TryGetProperty("response", out var response);
            var hasResponse = response.ValueKind == JsonValueKind.Object;

            if (code == "validation_error" && hasResponse
                && response.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array)
            {
                foreach (var fieldError in errors.EnumerateArray())
                {
                    if (fieldError.TryGetProperty("field", out var field) && field.GetString() == "payer_tax_number"
                        && fieldError.TryGetProperty("message", out var message) && message.GetString() is { Length: > 0 } text)
                        return text;
                }
            }

            if (code == "payer_velocity_limit" && hasResponse
                && response.TryGetProperty("errorMessage", out var errorMessage)
                && errorMessage.GetString() is { Length: > 0 } velocityText)
                return velocityText;
        }
        catch (JsonException)
        {
        }
        return GenericPayerError;
    }

    /// <summary>
    /// Creates the checkout for <paramref name="invoiceId"/> with the payer's document and
    /// stores the QR on the Pix prompt. Idempotent while the current QR is still valid.
    /// </summary>
    /// <param name="callbackUrlForStore">Builds the absolute webhook URL for a store id.</param>
    public async Task<Outcome> ActivateAsync(string invoiceId, string? rawTaxNumber, Func<string, string> callbackUrlForStore, CancellationToken ct)
    {
        var taxNumber = TaxNumber.Validate(rawTaxNumber);
        if (!taxNumber.Valid)
            return new Outcome(400, taxNumber.Error);

        var invoiceLock = InvoiceLocks[(uint)invoiceId.GetHashCode() % (uint)InvoiceLocks.Length];
        await invoiceLock.WaitAsync(ct);
        try
        {
            return await ActivateLockedAsync(invoiceId, taxNumber.Normalized, callbackUrlForStore, ct);
        }
        finally
        {
            invoiceLock.Release();
        }
    }

    private async Task<Outcome> ActivateLockedAsync(string invoiceId, string taxNumber, Func<string, string> callbackUrlForStore, CancellationToken ct)
    {
        var invoice = await invoiceRepository.GetInvoice(invoiceId);
        var prompt = invoice?.GetPaymentPrompt(DePixPlugin.PixPmid);
        if (invoice is null || prompt is null)
            return new Outcome(404, "Pagamento por Pix não está disponível para esta fatura.");
        if (invoice.GetInvoiceState().Status != InvoiceStatus.New)
            return new Outcome(409, "Esta fatura não aceita mais pagamentos.");
        var remaining = invoice.ExpirationTime - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
            return new Outcome(409, "Esta fatura expirou.");

        using var scope = scopeFactory.CreateScope();
        var handlers = scope.ServiceProvider.GetRequiredService<PaymentMethodHandlerDictionary>();
        if (!handlers.TryGetValue(DePixPlugin.PixPmid, out var handler))
            return new Outcome(503, GenericPayerError);

        var details = prompt.Details is null
            ? new DePixPaymentMethodDetails()
            : handler.ParsePaymentPromptDetails(prompt.Details) as DePixPaymentMethodDetails ?? new DePixPaymentMethodDetails();

        if (HasLiveCheckout(details, DateTimeOffset.UtcNow))
            return Outcome.Ok();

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
            callbackUrlForStore(store.Id),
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

        DepixService.ApplyCheckout(details, checkout);
        prompt.Destination = checkout.PixPayload;
        prompt.Details = JToken.FromObject(details, handler.Serializer);
        await invoiceRepository.UpdatePrompt(invoice.Id, prompt);

        logs.Write($"PIX: checkout {checkout.Id} created with the payer document informed at checkout", InvoiceEventData.EventSeverity.Info);
        await invoiceRepository.AddInvoiceLogs(invoice.Id, logs);

        // The checkout page listens for this on its websocket and reloads the QR.
        events.Publish(new InvoiceNewPaymentDetailsEvent(invoice.Id, details, DePixPlugin.PixPmid));
        events.Publish(new InvoiceNeedUpdateEvent(invoice.Id));
        return Outcome.Ok();
    }

    private static string Truncate(string value, int max)
        => value.Length <= max ? value : value[..max];
}
