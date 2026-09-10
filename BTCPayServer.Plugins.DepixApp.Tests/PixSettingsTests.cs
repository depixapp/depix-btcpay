using System.Linq;
using System.Threading.Tasks;
using BTCPayServer.Client;
using BTCPayServer.Client.Models;
using BTCPayServer.Tests;
using Microsoft.Playwright;
using Newtonsoft.Json.Linq;
using Xunit;
using Xunit.Abstractions;

namespace BTCPayServer.Plugins.DepixApp.Tests;

[Collection(SharedPluginTestCollection.CollectionName)]
public class PixSettingsTests : PlaywrightBaseTest
{
    public PixSettingsTests(SharedPluginTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    [Trait("Category", "PlaywrightUITest")]
    public async Task CanOpenPixSettingsWhenPluginLoaded()
    {
        await InitializeStoreOwnerAsync();
        await GoToPixSettingsAsync();

        await Page.GetByRole(AriaRole.Heading, new() { Name = "Pix Settings" }).WaitForAsync();
        await Page.Locator("#ApiKey").WaitForAsync();
        await Page.GetByText("DePix is not configured.", new() { Exact = false }).WaitForAsync();

        Assert.Contains($"/stores/{Tester.StoreId}/pix/settings", Page.Url);
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    [Trait("Category", "PlaywrightUITest")]
    public async Task CanSaveAndPersistPixStoreSettings()
    {
        await InitializeStoreOwnerAsync();
        await SeedValidStorePixConfigAsync();
        await GoToPixSettingsAsync();

        await Page.Locator("#IsEnabled").SetCheckedAsync(true);
        await Page.GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();

        await Tester.FindAlertMessage(partialText: "Pix configuration applied");

        Assert.True(await Page.Locator("#IsEnabled").IsCheckedAsync());

        // The secret fields render empty, so an untouched save must read as "unchanged".
        var storeConfig = await GetStorePixConfigAsync();
        Assert.NotNull(storeConfig!.EncryptedApiKey);
        Assert.NotNull(storeConfig.EncryptedWebhookSecret);
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    [Trait("Category", "PlaywrightUITest")]
    public async Task CanEnablePixUsingServerLevelConfiguration()
    {
        await InitializeStoreOwnerAsync();
        await SeedValidServerPixConfigAsync();
        await GoToPixSettingsAsync();

        await Page.GetByText("server-level DePix configuration", new() { Exact = false }).WaitForAsync();
        // Whose account the money lands in is the part a tenant cannot guess from "will be used".
        await Page.GetByText("credited to the DePix App account that owns the server-level API key",
            new() { Exact = false }).WaitForAsync();

        await Page.Locator("#IsEnabled").SetCheckedAsync(true);
        await Page.GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();

        await Tester.FindAlertMessage(partialText: "Pix configuration applied");
        Assert.True(await Page.Locator("#IsEnabled").IsCheckedAsync());

        var storeConfig = await GetStorePixConfigAsync();
        Assert.NotNull(storeConfig);
        Assert.True(storeConfig!.IsEnabled);
        Assert.Null(storeConfig.EncryptedApiKey);
        Assert.Null(storeConfig.EncryptedWebhookSecret);
    }

    /// <summary>
    /// A named text input is kept in the browser's form-autofill history and offered back on
    /// later focus, so the plaintext key and secret survive logout and rotation on any shared
    /// machine - values BTCPay itself never shows again. The masked value belongs in the help
    /// text, not in a field a password manager would offer to save.
    /// </summary>
    [Fact(Timeout = TestUtils.TestTimeout)]
    [Trait("Category", "PlaywrightUITest")]
    public async Task SecretFieldsAreNotRememberedByTheBrowser()
    {
        await InitializeStoreOwnerAsync();
        await SeedValidStorePixConfigAsync();
        await GoToPixSettingsAsync();

        foreach (var field in new[] { "#ApiKey", "#WebhookSecret" })
        {
            var input = Page.Locator(field);
            Assert.Equal("password", await input.GetAttributeAsync("type"));
            Assert.Equal("new-password", await input.GetAttributeAsync("autocomplete"));
            Assert.Empty(await input.InputValueAsync());
        }

        await Page.GetByText("Current: ", new() { Exact = false }).First.WaitForAsync();
    }

    /// <summary>
    /// One protector purpose serves the whole server, so a store's ciphertext decrypts in any
    /// other store on it. The Greenfield write path must refuse to install it, or a manager
    /// keeps issuing Pix against that key from a store of their own after losing access.
    /// </summary>
    [Fact(Timeout = TestUtils.TestTimeout)]
    [Trait("Category", "PlaywrightUITest")]
    public async Task CannotCopyAnotherStoresSecretsOverTheApi()
    {
        await InitializeStoreOwnerAsync();
        await SeedValidStorePixConfigAsync();

        var client = await Tester.AsTestAccount().CreateClient();
        var sourceConfig = (await client.GetStorePaymentMethods(Tester.StoreId!, includeConfig: true))
            .Single(method => method.PaymentMethodId == PixPaymentMethodId.ToString())
            .Config;
        Assert.NotNull(sourceConfig["encryptedApiKey"]);

        var targetStore = await client.CreateStore(new CreateStoreRequest { Name = "clone target" });

        await Assert.ThrowsAsync<GreenfieldValidationException>(() => client.UpdateStorePaymentMethod(
            targetStore.Id, PixPaymentMethodId.ToString(), new UpdatePaymentMethodRequest { Config = sourceConfig }));

        var targetConfig = await GetStorePixConfigAsync(targetStore.Id);
        Assert.Null(targetConfig?.EncryptedApiKey);
        Assert.Null(targetConfig?.EncryptedWebhookSecret);
    }

    /// <summary>
    /// The same write path stays open for what it is for: a store reading its own Pix
    /// configuration, flipping a flag and writing it back with its secrets untouched.
    /// </summary>
    [Fact(Timeout = TestUtils.TestTimeout)]
    [Trait("Category", "PlaywrightUITest")]
    public async Task CanStillEnablePixOverTheApi()
    {
        await InitializeStoreOwnerAsync();
        await SeedValidStorePixConfigAsync();

        var client = await Tester.AsTestAccount().CreateClient();
        var config = (JObject)(await client.GetStorePaymentMethod(
            Tester.StoreId!, PixPaymentMethodId.ToString(), includeConfig: true)).Config;
        config["isEnabled"] = true;

        await client.UpdateStorePaymentMethod(
            Tester.StoreId!, PixPaymentMethodId.ToString(), new UpdatePaymentMethodRequest { Config = config, Enabled = true });

        var storeConfig = await GetStorePixConfigAsync();
        Assert.True(storeConfig!.IsEnabled);
        Assert.NotNull(storeConfig.EncryptedApiKey);
        Assert.NotNull(storeConfig.EncryptedWebhookSecret);
    }
}
