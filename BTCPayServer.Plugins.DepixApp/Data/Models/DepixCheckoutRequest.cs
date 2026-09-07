namespace BTCPayServer.Plugins.DepixApp.Data.Models;

/// <summary>Input of POST /api/checkouts on the Pix rail.</summary>
public sealed record DepixCheckoutRequest(
    int AmountInCents,
    string Description,
    string CallbackUrl,
    string PayerTaxNumber,
    int ExpiresInSeconds);
