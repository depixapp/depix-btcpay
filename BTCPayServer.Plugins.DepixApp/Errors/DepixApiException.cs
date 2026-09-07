#nullable enable
using System;

namespace BTCPayServer.Plugins.DepixApp.Errors;

/// <summary>
/// A non-success answer from the DePix API. Keeps the status and raw body so callers can
/// pick a payer-facing message and log the merchant-facing detail.
/// </summary>
public class DepixApiException(int statusCode, string body)
    : Exception($"DePix API returned HTTP {statusCode}")
{
    public int StatusCode { get; } = statusCode;
    public string Body { get; } = body;
}
