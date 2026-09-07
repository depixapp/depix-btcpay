#nullable enable
namespace BTCPayServer.Plugins.DepixApp.Data.Models;

public class PixServerConfig
{
    public string? EncryptedApiKey { get; set; }
    public string? EncryptedWebhookSecret { get; set; }

    /// <summary>
    /// Public origin of this BTCPay server (https://btcpay.example[/path]) as seen by the
    /// admin who saved these settings; webhook callback URLs are built from it.
    /// </summary>
    public string? WebhookBaseUrl { get; set; }
}
