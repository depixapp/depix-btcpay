#nullable enable
using System.Security.Claims;
using System.Threading.Tasks;
using BTCPayServer.Logging;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.DepixApp.PaymentHandlers;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using NBitcoin;
using NBXplorer;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BTCPayServer.Plugins.DepixApp.Tests;

/// <summary>
/// The Greenfield API stores the Pix configuration straight from the request body. One
/// protector purpose serves the whole server, so an encrypted key is readable by every store
/// on it: only the settings page may set the secrets, and the pinned callback host must stay
/// one the DePix API can reach.
/// </summary>
public class PixConfigValidationTests
{
    private const string StoreAApiKey = "CfDJ8-ciphertext-of-store-a-api-key";
    private const string StoreAWebhookSecret = "CfDJ8-ciphertext-of-store-a-webhook-secret";

    private static readonly IPaymentMethodHandler Handler = new PixPaymentMethodHandler(
        new BTCPayNetworkProvider([], new NBXplorerNetworkProvider(ChainName.Regtest), new Logs()),
        null!, null!, null!);

    private static async Task<ModelStateDictionary> Validate(JObject config, JObject? previousConfig = null)
    {
        var modelState = new ModelStateDictionary();
        await Handler.ValidatePaymentMethodConfig(
            new PaymentMethodConfigValidationContext(null!, modelState, config, new ClaimsPrincipal(), previousConfig));
        return modelState;
    }

    private static JObject StoreAConfig() => new()
    {
        ["encryptedApiKey"] = StoreAApiKey,
        ["encryptedWebhookSecret"] = StoreAWebhookSecret,
        ["isEnabled"] = true,
        ["webhookBaseUrl"] = "https://btcpay.example"
    };

    [Fact]
    public async Task Another_stores_secrets_cannot_be_installed_on_a_store_that_has_none()
    {
        var modelState = await Validate(StoreAConfig());

        Assert.False(modelState.IsValid);
        Assert.Contains(nameof(PixPaymentMethodConfig.EncryptedApiKey), modelState.Keys);
        Assert.Contains(nameof(PixPaymentMethodConfig.EncryptedWebhookSecret), modelState.Keys);
    }

    [Fact]
    public async Task Another_stores_secrets_cannot_replace_the_ones_already_stored()
    {
        var previous = new JObject
        {
            ["encryptedApiKey"] = "CfDJ8-ciphertext-of-store-b-api-key",
            ["encryptedWebhookSecret"] = "CfDJ8-ciphertext-of-store-b-webhook-secret"
        };

        var modelState = await Validate(StoreAConfig(), previous);

        Assert.False(modelState.IsValid);
        Assert.Contains(nameof(PixPaymentMethodConfig.EncryptedApiKey), modelState.Keys);
        Assert.Contains(nameof(PixPaymentMethodConfig.EncryptedWebhookSecret), modelState.Keys);
    }

    [Fact]
    public async Task Re_putting_the_stores_own_configuration_is_accepted()
    {
        var modelState = await Validate(StoreAConfig(), StoreAConfig());

        Assert.True(modelState.IsValid);
    }

    [Fact]
    public async Task Enabling_pix_without_touching_the_secrets_is_accepted()
    {
        var previous = new JObject
        {
            ["encryptedApiKey"] = StoreAApiKey,
            ["encryptedWebhookSecret"] = StoreAWebhookSecret,
            ["isEnabled"] = false
        };

        var modelState = await Validate(new JObject { ["isEnabled"] = true }, previous);

        Assert.True(modelState.IsValid);
    }

    [Theory]
    [InlineData("http://btcpay.example")]
    [InlineData("https://192.168.1.20")]
    [InlineData("https://btcpay.internal")]
    [InlineData("https://abcdefghijklmnop.onion")]
    public async Task A_callback_host_the_api_cannot_reach_is_rejected(string webhookBaseUrl)
    {
        var modelState = await Validate(new JObject { ["webhookBaseUrl"] = webhookBaseUrl });

        Assert.False(modelState.IsValid);
        Assert.Contains(nameof(PixPaymentMethodConfig.WebhookBaseUrl), modelState.Keys);
    }

    [Fact]
    public async Task A_public_callback_host_is_accepted()
    {
        var modelState = await Validate(new JObject { ["webhookBaseUrl"] = "https://btcpay.example/btcpay" });

        Assert.True(modelState.IsValid);
    }
}
