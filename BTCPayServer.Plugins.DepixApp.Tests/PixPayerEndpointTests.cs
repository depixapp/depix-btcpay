#nullable enable
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using BTCPayServer.Tests;
using Dapper;
using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;
using Newtonsoft.Json.Linq;
using Xunit;
using Xunit.Abstractions;

namespace BTCPayServer.Plugins.DepixApp.Tests;

/// <summary>
/// The Pix QR is created only after the payer's CPF/CNPJ is known. These tests cover the
/// endpoint the checkout page posts that document to, the checkout page itself, and the
/// webhook lookup for a checkout that was replaced.
///
/// ConfigurePrompt needs a Liquid wallet that the CI environment does not have, so the
/// PIX prompt is written straight into the invoice blob, the same way
/// <see cref="PixSandboxE2ETests"/> does.
/// </summary>
[Collection(SharedPluginTestCollection.CollectionName)]
public class PixPayerEndpointTests : PlaywrightBaseTest
{
    public PixPayerEndpointTests(SharedPluginTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    [Trait("Category", "PlaywrightUITest")]
    public async Task PayerEndpoint_RejectsInvalidDocument_AndUnknownInvoice()
    {
        var invoiceId = await CreateInvoiceAwaitingPayerAsync();

        var (status, body) = await PostPayerAsync(invoiceId, "123");
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("CPF ou CNPJ inválido. Use 11 dígitos (CPF) ou 14 caracteres (CNPJ).", body["message"]?.ToString());
        Assert.False(body["ok"]?.GetValue<bool>());

        (status, body) = await PostPayerAsync(invoiceId, "529.982.247-26");
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("CPF inválido.", body["message"]?.ToString());

        (status, body) = await PostPayerAsync(invoiceId, "");
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("Informe o CPF ou CNPJ.", body["message"]?.ToString());

        (status, _) = await PostPayerAsync("doesnotexist", "52998224725");
        Assert.Equal(HttpStatusCode.NotFound, status);

        // Nothing above may have touched the prompt.
        var prompt = await GetPixPromptAsync(invoiceId);
        Assert.Null(prompt.Destination);
        Assert.Null(prompt.Details?["checkoutId"]?.ToString());
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    [Trait("Category", "PlaywrightUITest")]
    public async Task CheckoutPage_AsksForPayerDocument_WhenQrNotCreatedYet()
    {
        var invoiceId = await CreateInvoiceAwaitingPayerAsync();

        await Tester.GoToUrl($"/i/{invoiceId}/PIX");
        await Page.Locator("#pix-tax-number").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        Assert.False(await Page.Locator(".qr-container").IsVisibleAsync());

        await Page.Locator("#pix-tax-number").FillAsync("111.111.111-11");
        await Page.Locator("#pix-generate-qr").ClickAsync();

        var error = Page.Locator("#pix-tax-number-error");
        await error.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        Assert.Equal("CPF inválido.", (await error.TextContentAsync())?.Trim());
        // The form stays so the payer can correct the document.
        Assert.True(await Page.Locator("#pix-tax-number").IsEnabledAsync());
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    [Trait("Category", "PlaywrightUITest")]
    public async Task Webhook_FindsInvoiceByReplacedCheckoutId()
    {
        await InitializeStoreOwnerAsync();
        await Tester.AddDerivationScheme();
        var invoiceId = await Tester.CreateInvoice(10m, "USD");
        await SeedValidStorePixConfigAsync(isEnabled: true);

        var oldCheckoutId = $"test-old-{Guid.NewGuid():N}";
        var newCheckoutId = $"test-new-{Guid.NewGuid():N}";
        await InjectPixPromptAsync(invoiceId, new JsonObject
        {
            ["checkoutId"] = newCheckoutId,
            ["previousCheckoutIds"] = new JsonArray(oldCheckoutId),
            ["pixPayload"] = "000201new"
        }, destination: "000201new");

        var body = JsonSerializer.Serialize(new
        {
            @event = "checkout.completed",
            data = new { id = oldCheckoutId, status = "completed", amount = 1000 }
        });
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(Server.PayTester.ServerUri, $"depix/webhooks/deposit/{Tester.StoreId}"))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-DePix-Signature", BuildHmacSignature(body, "whsec_fixture_secret_value"));
        var response = await http.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        string? pixStatus = null;
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline && pixStatus != "completed")
        {
            await Task.Delay(500);
            pixStatus = (await GetPixPromptAsync(invoiceId)).Details?["status"]?.ToString();
        }
        Assert.Equal("completed", pixStatus);
    }

    /// <summary>
    /// Real checkout creation against the sandbox. Skipped when DEPIX_TEST_API_KEY and
    /// DEPIX_TEST_WEBHOOK_SECRET are not set.
    /// </summary>
    [Fact(Timeout = TestUtils.TestTimeout)]
    [Trait("Category", "PlaywrightUITest")]
    public async Task PayerEndpoint_CreatesCheckout_WithSandboxCredentials()
    {
        var apiKey = Environment.GetEnvironmentVariable("DEPIX_TEST_API_KEY");
        var webhookSecret = Environment.GetEnvironmentVariable("DEPIX_TEST_WEBHOOK_SECRET");
        if (string.IsNullOrEmpty(apiKey) || string.IsNullOrEmpty(webhookSecret))
            return; // sandbox credentials not configured — skip silently

        var invoiceId = await CreateInvoiceAwaitingPayerAsync(apiKey, webhookSecret);

        // A fresh document each run keeps the API's per-payer velocity limit out of the way.
        var cpf = RandomCpf();
        var (status, body) = await PostPayerAsync(invoiceId, cpf);
        Assert.True(status == HttpStatusCode.OK, $"HTTP {(int)status}: {body}\nInvoice logs:\n{await InvoiceLogsAsync(invoiceId)}");

        var prompt = await GetPixPromptAsync(invoiceId);
        var checkoutId = prompt.Details?["checkoutId"]?.ToString();
        Assert.StartsWith("chk_", checkoutId);
        Assert.False(string.IsNullOrEmpty(prompt.Destination));
        Assert.Equal(prompt.Destination, prompt.Details?["pixPayload"]?.ToString());
        Assert.False(string.IsNullOrEmpty(prompt.Details?["expiresAt"]?.ToString()));

        // Posting again while the QR is valid must not create a second checkout.
        (status, _) = await PostPayerAsync(invoiceId, cpf);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(checkoutId, (await GetPixPromptAsync(invoiceId)).Details?["checkoutId"]?.ToString());

        // The checkout page now shows the QR instead of the form.
        await Tester.GoToUrl($"/i/{invoiceId}/PIX");
        await Page.Locator(".qr-container").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        Assert.False(await Page.Locator("#pix-tax-number").IsVisibleAsync());
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    // Store with Pix enabled and an invoice whose PIX prompt has no checkout yet — the
    // state ConfigurePrompt leaves when the invoice metadata carries no payer document.
    private async Task<string> CreateInvoiceAwaitingPayerAsync(string? apiKey = null, string? webhookSecret = null)
    {
        await InitializeStoreOwnerAsync();
        await Tester.AddDerivationScheme();
        var invoiceId = await Tester.CreateInvoice(10m, "USD");
        if (apiKey is null || webhookSecret is null)
            await SeedValidStorePixConfigAsync(isEnabled: true);
        else
            await SeedStorePixConfigWithCredentialsAsync(apiKey, webhookSecret);
        await InjectPixPromptAsync(invoiceId, new JsonObject { ["isTestMode"] = true }, destination: null);
        return invoiceId;
    }

    private async Task<(HttpStatusCode Status, JsonNode Body)> PostPayerAsync(string invoiceId, string taxNumber)
    {
        using var http = new HttpClient();
        var response = await http.PostAsync(
            new Uri(Server.PayTester.ServerUri, $"depix/invoices/{invoiceId}/payer"),
            new StringContent(JsonSerializer.Serialize(new { taxNumber }), Encoding.UTF8, "application/json"));
        var text = await response.Content.ReadAsStringAsync();
        JsonNode body;
        try { body = JsonNode.Parse(text) ?? new JsonObject(); }
        catch (JsonException) { body = new JsonObject { ["raw"] = text }; }
        return (response.StatusCode, body);
    }

    // The payer endpoint only tells the customer a generic message; the API's answer is in the invoice logs.
    private async Task<string> InvoiceLogsAsync(string invoiceId)
    {
        var invoiceRepo = Server.PayTester.GetService<InvoiceRepository>();
        var logs = await invoiceRepo.GetInvoiceLogs(invoiceId);
        return string.Join("\n", logs.Select(l => $"{l.Timestamp:O} {l.Severity} {l.Message}"));
    }

    private async Task<PaymentPrompt> GetPixPromptAsync(string invoiceId)
    {
        var invoiceRepo = Server.PayTester.GetService<InvoiceRepository>();
        var invoice = await invoiceRepo.GetInvoice(invoiceId);
        return invoice?.GetPaymentPrompt(new PaymentMethodId("PIX"))
               ?? throw new InvalidOperationException($"Invoice {invoiceId} has no PIX prompt.");
    }

    // "USD" rather than "BRL": the invoice was created in USD and its rate book only has
    // BTC/USD, and every prompt currency is looked up there.
    private async Task InjectPixPromptAsync(string invoiceId, JsonObject details, string? destination)
    {
        var invoiceRepo = Server.PayTester.GetService<InvoiceRepository>();
        await using var db = invoiceRepo.DbContextFactory.CreateContext();
        var conn = db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open)
            await conn.OpenAsync();

        var prompt = new JsonObject
        {
            ["currency"] = "USD",
            ["divisibility"] = 2,
            ["paymentMethodFee"] = "0",
            ["details"] = details
        };
        if (destination is not null)
            prompt["destination"] = destination;

        await conn.ExecuteAsync(
            """
            UPDATE "Invoices"
            SET "Blob2" = jsonb_set(COALESCE("Blob2", '{}'::jsonb), '{prompts,PIX}', @promptJson::jsonb)
            WHERE "Id" = @invoiceId
            """,
            new { invoiceId, promptJson = prompt.ToJsonString() });
    }

    private async Task SeedStorePixConfigWithCredentialsAsync(string apiKey, string webhookSecret)
    {
        var storeId = Tester.StoreId ?? throw new InvalidOperationException("Create a store first.");
        var storeRepository = Server.PayTester.GetService<StoreRepository>();
        var store = await storeRepository.FindStore(storeId)
                    ?? throw new InvalidOperationException($"Store {storeId} not found.");

        store.SetPaymentMethodConfig(PixPaymentMethodId, new JObject
        {
            ["encryptedApiKey"] = ProtectSecret(apiKey),
            ["encryptedWebhookSecret"] = ProtectSecret(webhookSecret),
            ["isEnabled"] = true
        });
        var blob = store.GetStoreBlob();
        blob.SetExcluded(PixPaymentMethodId, false);
        store.SetStoreBlob(blob);
        await storeRepository.UpdateStore(store);
    }

    private static string BuildHmacSignature(string body, string secret)
    {
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var hmac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{ts}.{body}"));
        return $"t={ts},v1={Convert.ToHexString(hmac).ToLowerInvariant()}";
    }

    private static string RandomCpf()
    {
        var digits = Enumerable.Range(0, 9).Select(_ => RandomNumberGenerator.GetInt32(10)).ToList();
        digits.Add(CpfCheckDigit(digits, 10));
        digits.Add(CpfCheckDigit(digits, 11));
        return string.Concat(digits);
    }

    private static int CpfCheckDigit(System.Collections.Generic.List<int> digits, int startWeight)
    {
        var sum = digits.Select((d, i) => d * (startWeight - i)).Sum();
        var rem = sum % 11;
        return rem < 2 ? 0 : 11 - rem;
    }
}
