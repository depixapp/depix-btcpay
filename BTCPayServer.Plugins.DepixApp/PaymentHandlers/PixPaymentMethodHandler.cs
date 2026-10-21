#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Payments.Bitcoin;
using BTCPayServer.Plugins.Altcoins;
using BTCPayServer.Plugins.DepixApp.Data.Models;
using BTCPayServer.Plugins.DepixApp.Errors;
using BTCPayServer.Plugins.DepixApp.Services;
using BTCPayServer.Services.Invoices;
using Microsoft.AspNetCore.Http;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using JsonSerializer = Newtonsoft.Json.JsonSerializer;

namespace BTCPayServer.Plugins.DepixApp.PaymentHandlers;

/// <summary>
/// Handler for Pix payment method
/// </summary>
public class PixPaymentMethodHandler(
    BTCPayNetworkProvider networkProvider,
    DepixService depixService,
    ISecretProtector secretProtector,
    IHttpContextAccessor httpContextAccessor)
    : IPaymentMethodHandler, IHasNetwork
{
    /// <summary>
    /// Invoice metadata keys an integrator can use to pass the payer's CPF/CNPJ up front.
    /// The first is BTCPay's naming (next to buyerName, buyerEmail…); the second is the
    /// DePix API field name.
    /// </summary>
    public static readonly string[] MetadataTaxNumberKeys = ["buyerTaxNumber", "payer_tax_number"];

    /// <summary>
    /// The payment method ID for Pix
    /// </summary>
    public PaymentMethodId PaymentMethodId => DePixPlugin.PixPmid;

    /// <summary>
    /// The network associated with this handler
    /// </summary>
    public BTCPayNetwork Network { get; } = networkProvider.GetNetwork<ElementsBTCPayNetwork>("DePix");

    /// <summary>
    /// Called before fetching rates to configure the prompt
    /// </summary>
    /// <param name="context">The payment method context</param>
    public Task BeforeFetchingRates(PaymentMethodContext context)
    {
        context.Prompt.Currency = "BRL";
        context.Prompt.Divisibility = 2;
        context.Prompt.PaymentMethodFee = 0.00m;
        return Task.CompletedTask;
    }

    /// <summary>
    /// Configures the payment prompt with Pix details. The Pix QR itself is issued in the
    /// payer's name, so it is only created here when the invoice metadata already carries
    /// the payer's CPF/CNPJ; otherwise the checkout page asks the customer for it and
    /// <see cref="PixActivationService"/> creates the QR at that moment.
    /// </summary>
    /// <param name="context">The payment method context</param>
    /// <exception cref="PaymentMethodUnavailableException">Thrown if configuration is missing or invalid</exception>
    public async Task ConfigurePrompt(PaymentMethodContext context)
    {
        var store = context.Store;
        if (ParsePaymentMethodConfig(store.GetPaymentMethodConfigs()[PaymentMethodId]) is not PixPaymentMethodConfig pixCfg)
            throw new PaymentMethodUnavailableException("DePix payment method not configured");

        var effectiveConfig = await depixService.GetEffectiveConfigAsync(pixCfg);
        if (effectiveConfig.Source == DepixService.DepixConfigSource.None)
            throw new PaymentMethodUnavailableException("DePix API key/webhook secret not configured (store or server)");

        var apiKey = secretProtector.Unprotect(effectiveConfig.EncryptedApiKey);
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new PaymentMethodUnavailableException("DePix API key not configured");

        var amountInBrl = context.Prompt.Calculate().Due;
        var amountInCents = (int)Math.Round(amountInBrl * 100m, MidpointRounding.AwayFromZero);

        if (amountInCents < DepixService.MinAmountCents)
            throw new PaymentMethodUnavailableException(
                $"Amount R$ {amountInBrl:F2} is below the Pix minimum of R$ {DepixService.MinAmountBrl:F2}");
        if (amountInCents > DepixService.MaxAmountCents)
            throw new PaymentMethodUnavailableException(
                $"Amount R$ {amountInBrl:F2} exceeds the Pix maximum of R$ {DepixService.MaxAmountBrl:F2}");

        // A Pix QR lives at least 5 minutes, so an invoice that expires sooner cannot be paid
        // by Pix without the money arriving on an expired invoice.
        if (context.InvoiceEntity.ExpirationTime - DateTimeOffset.UtcNow < TimeSpan.FromSeconds(PixActivationService.MinExpiresInSeconds))
            throw new PaymentMethodUnavailableException(
                $"Invoice expiry is shorter than the Pix minimum of {PixActivationService.MinExpiresInSeconds / 60} minutes");

        // The address is only recorded (funds settle to the merchant's DePix App account), but
        // reserving it here keeps a missing Liquid wallet surfacing at invoice creation as
        // "method unavailable" rather than as a failure in front of the payer.
        string address;
        try
        {
            address = await depixService.GenerateFreshDePixAddress(store.Id);
        }
        catch (Exception ex) when (ex is PixPluginException or PixPaymentException)
        {
            throw new PaymentMethodUnavailableException($"DePix Liquid wallet not configured: {ex.Message}");
        }

        // The settlement webhook must go where the merchant registered it, so the URL comes
        // from the base pinned in the Pix settings. Only settings saved by an older version
        // lack it; then the request creating the invoice is the best available source.
        var callbackUrl = DepixService.ResolveCallbackUrl(effectiveConfig, store.Id);
        if (callbackUrl is null)
        {
            callbackUrl = BuildCallbackUrl(store.Id);
            context.Logs.Write(
                "Webhook URL taken from the request creating this invoice; open the Pix settings once so the plugin pins your public URL.",
                InvoiceEventData.EventSeverity.Warning);
        }

        var details = new DePixPaymentMethodDetails
        {
            DepixAddress = address,
            IsTestMode = apiKey.StartsWith("sk_test_", StringComparison.Ordinal),
            CallbackUrl = callbackUrl
        };

        var taxNumber = PayerTaxNumberFromMetadata(context.InvoiceEntity.Metadata, out var metadataError);
        if (metadataError is not null)
            context.Logs.Write(
                $"Ignoring the payer tax number in the invoice metadata ({metadataError}); the payer will be asked for it at checkout.",
                InvoiceEventData.EventSeverity.Warning);

        if (taxNumber is not null)
        {
            var request = new DepixCheckoutRequest(
                amountInCents,
                $"BTCPay Invoice {context.InvoiceEntity.Id}",
                callbackUrl,
                taxNumber,
                PixActivationService.ClampExpiresIn(context.InvoiceEntity.ExpirationTime - DateTimeOffset.UtcNow));
            try
            {
                using var client = depixService.CreateDepixClient(apiKey);
                var checkout = await depixService.RequestCheckoutAsync(client, request, CancellationToken.None);
                DepixService.ApplyCheckout(details, checkout);
                details.PayerTaxNumberHash = TaxNumber.Fingerprint(taxNumber);
                details.PayerTaxNumberMasked = TaxNumber.Mask(taxNumber);
                details.CheckoutAttempts = 1;
                context.Prompt.Destination = checkout.PixPayload;
            }
            catch (Exception ex) when (ex is DepixApiException or HttpRequestException or TaskCanceledException)
            {
                // Not fatal for the invoice: the checkout page retries with the payer's own input.
                var reason = ex is DepixApiException api ? $"HTTP {api.StatusCode}: {PixActivationService.Truncate(api.Body, 300)}" : ex.Message;
                context.Logs.Write(
                    $"Could not create the Pix checkout with the payer tax number from the invoice metadata ({reason}); the payer will be asked for it at checkout.",
                    InvoiceEventData.EventSeverity.Warning);
            }
        }

        context.Prompt.Details = JToken.FromObject(details, Serializer);
    }

    /// <summary>
    /// Reads the payer's CPF/CNPJ from the invoice metadata, normalized for the API, or null
    /// when absent. <paramref name="error"/> explains a value that was present but invalid.
    /// </summary>
    public static string? PayerTaxNumberFromMetadata(InvoiceMetadata? metadata, out string? error)
    {
        error = null;
        foreach (var key in MetadataTaxNumberKeys)
        {
            var raw = metadata?.GetAdditionalData<string>(key);
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            var result = TaxNumber.Validate(raw);
            if (result.Valid)
                return result.Normalized;
            error = $"{key}: {result.Error}";
            return null;
        }
        return null;
    }

    private string BuildCallbackUrl(string storeId)
    {
        var httpContext = httpContextAccessor.HttpContext;
        if (httpContext is not null)
            return Utils.BuildWebhookUrl(httpContext.Request, storeId);

        throw new PaymentMethodUnavailableException(
            "Cannot build absolute webhook callback URL: no HTTP context available. " +
            "Ensure a canonical BTCPay Server URL is configured.");
    }

    /// <summary>
    /// JSON serializer for the handler
    /// </summary>
    public JsonSerializer Serializer { get; } = BlobSerializer.CreateSerializer().Serializer;

    /// <summary>
    /// Parses payment prompt details from JSON
    /// </summary>
    /// <param name="details">The JSON details</param>
    /// <returns>The parsed DePixPaymentMethodDetails</returns>
    public object ParsePaymentPromptDetails(JToken details)
    {
        return details.ToObject<DePixPaymentMethodDetails>(Serializer);
    }

    /// <summary>
    /// Parses payment method configuration from JSON
    /// </summary>
    /// <param name="config">The JSON configuration</param>
    /// <returns>The parsed PixPaymentMethodConfig</returns>
    public object ParsePaymentMethodConfig(JToken config)
    {
        return config.ToObject<PixPaymentMethodConfig>(Serializer) ??
               throw new FormatException($"Invalid {nameof(PixPaymentMethodHandler)}");
    }

    private const string SecretsAreSettingsPageOnly =
        "The DePix API key and webhook secret can only be set on the store's Pix settings page (Wallets > Pix > Settings).";

    /// <summary>
    /// Guards the Greenfield write path, which stores the configuration the caller sends
    /// verbatim. A protected secret carries no store in its purpose, so a ciphertext read from
    /// one store decrypts in every other store of the same server: only the settings page may
    /// set the credentials, and the pinned callback host gets the same reachability check that
    /// page applies.
    /// </summary>
    public Task ValidatePaymentMethodConfig(PaymentMethodConfigValidationContext validationContext)
    {
        var config = (PixPaymentMethodConfig)ParsePaymentMethodConfig(validationContext.Config);
        var previous = validationContext.PreviousConfig is null
            ? null
            : (PixPaymentMethodConfig)ParsePaymentMethodConfig(validationContext.PreviousConfig);

        if (!string.IsNullOrEmpty(config.EncryptedApiKey) && config.EncryptedApiKey != previous?.EncryptedApiKey)
            validationContext.ModelState.AddModelError(nameof(config.EncryptedApiKey), SecretsAreSettingsPageOnly);

        if (!string.IsNullOrEmpty(config.EncryptedWebhookSecret) && config.EncryptedWebhookSecret != previous?.EncryptedWebhookSecret)
            validationContext.ModelState.AddModelError(nameof(config.EncryptedWebhookSecret), SecretsAreSettingsPageOnly);

        if (!string.IsNullOrEmpty(config.WebhookBaseUrl) && !Utils.IsPublicBaseUrl(config.WebhookBaseUrl))
            validationContext.ModelState.AddModelError(nameof(config.WebhookBaseUrl),
                "The webhook base URL must be a public https address the DePix API can call back.");

        return Task.CompletedTask;
    }

    /// <summary>
    /// Parses payment details from JSON
    /// </summary>
    /// <param name="details">The JSON details</param>
    /// <returns>The parsed DePixPaymentData</returns>
    public object ParsePaymentDetails(JToken details)
    {
        return details.ToObject<DePixPaymentData>(Serializer) ??
               throw new FormatException($"Invalid {nameof(PixPaymentMethodHandler)}");
    }
}

/// <summary>
/// Data model for DePix payment data (stored on completed payments)
/// </summary>
public class DePixPaymentData
{
    public string? CheckoutId { get; set; }
    public string? BlockchainTxId { get; set; }
    public string? Status { get; set; }
    public decimal? Amount { get; set; }
}

/// <summary>
/// Details for DePix payment method (stored on payment prompt)
/// </summary>
public class DePixPaymentMethodDetails
{
    public string? CheckoutId { get; set; }
    /// <summary>Checkouts this invoice had before the current one (expired, or issued for another document).</summary>
    public List<string>? PreviousCheckoutIds { get; set; }
    /// <summary>Where the DePix API must send this invoice's webhooks; fixed at invoice creation.</summary>
    public string? CallbackUrl { get; set; }
    /// <summary>Fingerprint of the document the current QR was issued for (see TaxNumber.Fingerprint).</summary>
    public string? PayerTaxNumberHash { get; set; }
    /// <summary>The same document masked for display next to the QR.</summary>
    public string? PayerTaxNumberMasked { get; set; }
    /// <summary>How many checkouts were created for this invoice, capped by PixActivationService.</summary>
    public int CheckoutAttempts { get; set; }
    public string? PaymentUrl { get; set; }
    public string? PixPayload { get; set; }
    [JsonConverter(typeof(UtcInstantJsonConverter))]
    public DateTimeOffset? ExpiresAt { get; set; }
    public string? DepixAddress { get; set; }
    public string? Status { get; set; }
    public decimal? Amount { get; set; }
    public string? BlockchainTxId { get; set; }
    public bool IsTestMode { get; set; }
}

/// <summary>
/// Stores an instant as ISO-8601 UTC ("2026-09-07T12:10:00.000Z") and reads it back in
/// whichever shape BTCPay's invoice blob returns it: the string, the date its reader parses
/// that string into (in the server's local time when the string carries a numeric offset), or
/// the Unix seconds its writer turns that date into when the invoice is saved again. A string
/// without a zone designator is UTC, the DePix API's convention for naive timestamps.
/// </summary>
public sealed class UtcInstantJsonConverter : JsonConverter<DateTimeOffset?>
{
    public static string Format(DateTimeOffset instant)
        => instant.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    public static DateTimeOffset? Parse(string? text)
        => DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var instant)
            ? instant
            : null;

    public static DateTimeOffset? Read(JToken? token) => token switch
    {
        JValue { Value: DateTimeOffset instant } => instant,
        JValue { Value: DateTime { Kind: DateTimeKind.Unspecified } naive } => new DateTimeOffset(naive, TimeSpan.Zero),
        JValue { Value: DateTime date } => new DateTimeOffset(date.ToUniversalTime()),
        JValue { Type: JTokenType.Integer } unixSeconds => DateTimeOffset.FromUnixTimeSeconds(unixSeconds.Value<long>()),
        JValue { Value: string text } => Parse(text),
        _ => null
    };

    public override void WriteJson(JsonWriter writer, DateTimeOffset? value, JsonSerializer serializer)
    {
        if (value is { } instant)
            writer.WriteValue(Format(instant));
        else
            writer.WriteNull();
    }

    public override DateTimeOffset? ReadJson(JsonReader reader, Type objectType, DateTimeOffset? existingValue,
        bool hasExistingValue, JsonSerializer serializer)
        => Read(JToken.Load(reader));
}
