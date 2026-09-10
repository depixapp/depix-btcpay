using System.Threading.Tasks;
using BTCPayServer.Tests;
using Xunit;
using Xunit.Abstractions;

namespace BTCPayServer.Plugins.DepixApp.Tests;

[Collection(SharedPluginTestCollection.CollectionName)]
public class PixTransactionsTests : PlaywrightBaseTest
{
    public PixTransactionsTests(SharedPluginTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }

    /// <summary>
    /// The address on each row is reserved per invoice and never receives the Pix: the money
    /// is credited to the Liquid address of the DePix App account that owns the API key. A
    /// merchant reconciling against a label that reads like a settlement destination would
    /// look for funds that never arrive there.
    /// </summary>
    [Fact(Timeout = TestUtils.TestTimeout)]
    [Trait("Category", "PlaywrightUITest")]
    public async Task TransactionsTableDoesNotCallTheReservedAddressADestination()
    {
        await InitializeStoreOwnerAsync();
        await SeedValidStorePixConfigAsync(isEnabled: true);
        await Tester.GoToUrl($"/stores/{Tester.StoreId}/pix/transactions");

        await Page.Locator("#DepixTransactions").WaitForAsync();

        var header = await Page.Locator("#DepixTransactions thead th").Last.InnerTextAsync();
        Assert.Equal("Reserved Liquid address", header.Trim());

        var searchPlaceholder = await Page.Locator("#Filter input[name='q']").GetAttributeAsync("placeholder");
        Assert.Equal("InvoiceId, Checkout ID, Reserved Liquid address...", searchPlaceholder);
    }
}
