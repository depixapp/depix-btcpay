#nullable enable
namespace BTCPayServer.Plugins.DepixApp.Data.Models.ViewModels;

public class PixStoreViewModel
{
    public bool IsEnabled { get; set; }
    public string? ApiKey { get; set; }
    public string? WebhookSecret { get; set; }
    /// <summary>The callback URL checkouts will carry: from the pinned base, else from this request.</summary>
    public string? WebhookUrl { get; set; }
    /// <summary>Set when this visit's address would give a different URL than the pinned one.</summary>
    public string? WebhookUrlFromRequest { get; set; }
    /// <summary>Nothing pinned yet and this visit's address is not a public https one, so it was not recorded.</summary>
    public bool PublicUrlMissing { get; set; }
    public string? RequestBaseUrl { get; set; }
    public bool RequestIsPublic { get; set; }
    /// <summary>Last four characters of the stored API key; the input itself is never pre-filled.</summary>
    public string? ApiKeyDisplay { get; set; }
    public string? WebhookSecretDisplay { get; set; }
    public bool IsStoreCfgValid { get; set; }
    public bool IsServerCfgValid { get; set; }
    public bool EffectiveUsesServerConfig { get; set; }
}
