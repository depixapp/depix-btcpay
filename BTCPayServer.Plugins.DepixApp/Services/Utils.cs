#nullable enable
using System;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace BTCPayServer.Plugins.DepixApp.Services;

public static class Utils
{
    /// <summary>
    /// Origin of <paramref name="req"/> including BTCPay's path base, without a trailing
    /// slash: what the settings pages pin as the webhook base URL.
    /// </summary>
    public static string PublicBaseUrl(HttpRequest req)
        => $"{req.Scheme}://{req.Host}{req.PathBase}".TrimEnd('/');

    /// <summary>
    /// Reports whether <paramref name="baseUrl"/> is one the DePix API could call back:
    /// https, and a host that is neither loopback, private, link-local, single-label nor a
    /// Tor/mDNS name. An admin browsing BTCPay through a tunnel or the onion service must not
    /// pin that address for webhooks.
    /// </summary>
    public static bool IsPublicBaseUrl(string? baseUrl)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return false;
        var host = uri.Host.TrimEnd('.').ToLowerInvariant();
        if (host.Length == 0 || host == "localhost")
            return false;
        if (System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var ip))
            return !IsPrivateOrLocal(ip);
        if (!host.Contains('.'))
            return false;
        foreach (var suffix in new[] { ".localhost", ".onion", ".local", ".internal", ".lan", ".home", ".home.arpa", ".test" })
            if (host.EndsWith(suffix, StringComparison.Ordinal))
                return false;
        return true;
    }

    private static bool IsPrivateOrLocal(System.Net.IPAddress ip)
    {
        if (System.Net.IPAddress.IsLoopback(ip) || ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal || ip.IsIPv6SiteLocal
            || ip.IsIPv6Multicast || ip.Equals(System.Net.IPAddress.IPv6Any))
            return true;
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();
        if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            return false;
        var b = ip.GetAddressBytes();
        return b[0] == 0
            || b[0] == 10
            || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)   // carrier-grade NAT, also Tailscale
            || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 169 && b[1] == 254)
            || b[0] >= 224;                                  // multicast and reserved
    }

    public static string BuildWebhookUrl(HttpRequest req, string? storeId = null)
        => BuildWebhookUrl(PublicBaseUrl(req), storeId);

    public static string BuildWebhookUrl(string baseUrl, string? storeId = null)
    {
        var root = baseUrl.TrimEnd('/');
        return storeId is null
            ? $"{root}/depix/webhooks/deposit"
            : $"{root}/depix/webhooks/deposit/{storeId}";
    }

    public static string ComputeSecretHash(string secretPlain)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(secretPlain ?? ""));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    /// <summary>
    /// Validates the X-DePix-Signature header against the raw request body.
    /// Signature format: t={timestamp},v1={hmac}
    /// The signed payload is "{timestamp}.{body}".
    /// </summary>
    public static bool ValidateHmacSignature(string body, string? signatureHeader, string webhookSecret)
    {
        if (string.IsNullOrEmpty(signatureHeader) || string.IsNullOrEmpty(webhookSecret))
            return false;

        string? timestamp = null;
        string? signature = null;

        foreach (var part in signatureHeader.Split(','))
        {
            var trimmed = part.Trim();
            if (trimmed.StartsWith("t=", StringComparison.Ordinal))
                timestamp = trimmed[2..];
            else if (trimmed.StartsWith("v1=", StringComparison.Ordinal))
                signature = trimmed[3..];
        }

        if (string.IsNullOrEmpty(timestamp) || string.IsNullOrEmpty(signature))
            return false;

        // Replay protection: reject webhooks older/newer than 5 minutes
        if (!long.TryParse(timestamp, out var tsUnix) ||
            Math.Abs((DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(tsUnix)).TotalSeconds) > 300)
            return false;

        var signedPayload = $"{timestamp}.{body}";
        var secretBytes = Encoding.UTF8.GetBytes(webhookSecret);
        var payloadBytes = Encoding.UTF8.GetBytes(signedPayload);
        var expectedBytes = HMACSHA256.HashData(secretBytes, payloadBytes);
        var expectedHex = Convert.ToHexString(expectedBytes).ToLowerInvariant();

        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(expectedHex),
            Encoding.UTF8.GetBytes(signature.ToLowerInvariant()));
    }

    public static bool FixedEqualsHex(string hexA, string hexB)
    {
        if (hexA.Length != hexB.Length) return false;
        try
        {
            var a = Convert.FromHexString(hexA);
            var b = Convert.FromHexString(hexB);
            return CryptographicOperations.FixedTimeEquals(a, b);
        }
        catch { return false; }
    }
}
