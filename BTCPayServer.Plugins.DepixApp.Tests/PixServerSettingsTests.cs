using System.Threading.Tasks;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Tests;
using Microsoft.Playwright;
using Xunit;
using Xunit.Abstractions;

namespace BTCPayServer.Plugins.DepixApp.Tests;

[Collection(SharedPluginTestCollection.CollectionName)]
public class PixServerSettingsTests : PlaywrightBaseTest
{
    public PixServerSettingsTests(SharedPluginTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    [Trait("Category", "PlaywrightUITest")]
    public async Task CannotSaveServerSettingsWithoutApiKey()
    {
        await InitializeAdminAsync();
        await GoToPixServerSettingsAsync();

        await Page.GetByRole(AriaRole.Heading, new() { Name = "Pix Server Settings" }).WaitForAsync();
        await Page.GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();

        await Tester.FindAlertMessage(StatusMessageModel.StatusSeverity.Error, "Set the DePix API key first.");
        Assert.Contains("/server/depix/settings", Page.Url);
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    [Trait("Category", "PlaywrightUITest")]
    public async Task CanSaveServerSettings()
    {
        await InitializeAdminAsync();
        await SeedValidServerPixConfigAsync();
        await GoToPixServerSettingsAsync();

        await Page.GetByRole(AriaRole.Heading, new() { Name = "Pix Server Settings" }).WaitForAsync();

        // Webhook URL should be visible
        await Page.Locator("#WebhookUrl").WaitForAsync();

        // Save without changes should succeed
        await Page.GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();
        await Tester.FindAlertMessage(partialText: "DePix server configuration applied");
    }

    /// <summary>
    /// Same reason as the store page: a named text input keeps the admin's plaintext key and
    /// secret in the browser's form-autofill history, on a machine other admins use.
    /// </summary>
    [Fact(Timeout = TestUtils.TestTimeout)]
    [Trait("Category", "PlaywrightUITest")]
    public async Task SecretFieldsAreNotRememberedByTheBrowser()
    {
        await InitializeAdminAsync();
        await SeedValidServerPixConfigAsync();
        await GoToPixServerSettingsAsync();

        foreach (var field in new[] { "#ApiKey", "#WebhookSecret" })
        {
            var input = Page.Locator(field);
            Assert.Equal("password", await input.GetAttributeAsync("type"));
            Assert.Equal("new-password", await input.GetAttributeAsync("autocomplete"));
            Assert.Empty(await input.InputValueAsync());
        }

        await Page.GetByText("Current: ", new() { Exact = false }).First.WaitForAsync();
    }
}
