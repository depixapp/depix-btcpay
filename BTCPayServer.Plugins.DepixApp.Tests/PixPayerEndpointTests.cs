#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.DepixApp.Services;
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
/// <see cref="PixSandboxE2ETests"/> does. Checkout creation runs against
/// <see cref="StubDepixApi"/>, a local HTTP server standing in for the DePix API.
/// </summary>
[Collection(SharedPluginTestCollection.CollectionName)]
public class PixPayerEndpointTests : PlaywrightBaseTest
{
    private readonly ITestOutputHelper _output;

    public PixPayerEndpointTests(SharedPluginTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
        _output = output;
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
    public async Task PayerEndpoint_CreatesCheckout_ReusesIt_ReplacesItForAnotherDocument_AndCaps()
    {
        await using var api = await StubDepixApi.StartAsync();
        var invoiceId = await CreateInvoiceAwaitingPayerAsync();
        var callbackUrl = ExpectedCallbackUrl();

        // First document: a checkout is created with everything the API needs.
        var (status, body) = await PostPayerAsync(invoiceId, "529.982.247-25");
        Assert.True(status == HttpStatusCode.OK, $"HTTP {(int)status}: {body}\nInvoice logs:\n{await InvoiceLogsAsync(invoiceId)}");
        var request = Assert.Single(api.Requests);
        Assert.Equal("52998224725", request["payer_tax_number"]?.ToString());
        Assert.Equal(callbackUrl, request["callback_url"]?.ToString());
        Assert.Equal(1000, request["amount"]?.GetValue<int>());
        Assert.Contains(invoiceId, request["description"]?.ToString());
        var expiresIn = request["expires_in"]?.GetValue<int>() ?? 0;
        Assert.InRange(expiresIn, PixActivationService.MinExpiresInSeconds, PixActivationService.MaxExpiresInSeconds);

        var prompt = await GetPixPromptAsync(invoiceId);
        Assert.Equal("chk_stub_1", prompt.Details?["checkoutId"]?.ToString());
        Assert.Equal("000201stub-1", prompt.Destination);
        Assert.Equal(prompt.Destination, prompt.Details?["pixPayload"]?.ToString());
        Assert.Equal("***.982.247-**", prompt.Details?["payerTaxNumberMasked"]?.ToString());
        Assert.False(string.IsNullOrEmpty(prompt.Details?["payerTaxNumberHash"]?.ToString()));
        Assert.DoesNotContain("52998224725", prompt.Details?.ToString());
        Assert.Equal(1, prompt.Details?["checkoutAttempts"]?.Value<int>());

        // Same document again: nothing new is created.
        (status, _) = await PostPayerAsync(invoiceId, "52998224725");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Single(api.Requests);
        Assert.Equal("chk_stub_1", (await GetPixPromptAsync(invoiceId)).Details?["checkoutId"]?.ToString());

        // Another document replaces the QR, and a forged host on the request must not
        // move the webhook: the callback URL was fixed at invoice creation.
        (status, _) = await PostPayerAsync(invoiceId, "11.222.333/0001-81", forwardedHost: "attacker.example");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(2, api.Requests.Count);
        Assert.Equal("11222333000181", api.Requests[1]["payer_tax_number"]?.ToString());
        Assert.Equal(callbackUrl, api.Requests[1]["callback_url"]?.ToString());
        prompt = await GetPixPromptAsync(invoiceId);
        Assert.Equal("chk_stub_2", prompt.Details?["checkoutId"]?.ToString());
        Assert.Equal("000201stub-2", prompt.Destination);
        Assert.Equal("**.222.333/0001-**", prompt.Details?["payerTaxNumberMasked"]?.ToString());
        Assert.Equal(new[] { "chk_stub_1" }, prompt.Details?["previousCheckoutIds"]?.Select(t => t.ToString()).ToArray());
        Assert.Equal(2, prompt.Details?["checkoutAttempts"]?.Value<int>());

        // Up to MaxCheckoutsPerInvoice QRs; the next document is refused without calling the API.
        var lastCpf = "";
        for (var attempt = 3; attempt <= PixActivationService.MaxCheckoutsPerInvoice; attempt++)
        {
            lastCpf = RandomCpf();
            (status, _) = await PostPayerAsync(invoiceId, lastCpf);
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal(attempt, api.Requests.Count);
        }
        (status, body) = await PostPayerAsync(invoiceId, RandomCpf());
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("máximo de QR Codes", body["message"]?.ToString());
        Assert.Equal(PixActivationService.MaxCheckoutsPerInvoice, api.Requests.Count);

        // The page shows the QR with the document it was issued for, and lets the payer change it.
        await Tester.GoToUrl($"/i/{invoiceId}/PIX");
        await Page.Locator(".qr-container").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        Assert.False(await Page.Locator("#pix-tax-number").IsVisibleAsync());
        Assert.Equal(TaxNumber.Mask(lastCpf), (await Page.Locator("#pix-payer-masked").TextContentAsync())?.Trim());
        await Page.Locator("#pix-change-payer").ClickAsync();
        await Page.Locator("#pix-tax-number").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        await Page.Locator("#pix-cancel-change").ClickAsync();
        await Page.Locator(".qr-container").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    [Trait("Category", "PlaywrightUITest")]
    public async Task PayerEndpoint_FallsBackToTheCallbackRecordedAtCreation_WhenSettingsPredateThePin()
    {
        await using var api = await StubDepixApi.StartAsync();
        var recorded = "https://older.example/depix/webhooks/deposit/legacy";
        var invoiceId = await CreateInvoiceAwaitingPayerAsync(pinBaseUrl: false, recordedCallbackUrl: recorded);

        var (status, body) = await PostPayerAsync(invoiceId, "52998224725", forwardedHost: "attacker.example");
        Assert.True(status == HttpStatusCode.OK, $"HTTP {(int)status}: {body}\nInvoice logs:\n{await InvoiceLogsAsync(invoiceId)}");
        Assert.Equal(recorded, Assert.Single(api.Requests)["callback_url"]?.ToString());
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    [Trait("Category", "PlaywrightUITest")]
    public async Task PayerEndpoint_RefusesToCreateACheckout_WithoutAnyKnownWebhookUrl()
    {
        await using var api = await StubDepixApi.StartAsync();
        var invoiceId = await CreateInvoiceAwaitingPayerAsync(pinBaseUrl: false, recordedCallbackUrl: null);

        var (status, body) = await PostPayerAsync(invoiceId, "52998224725");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal(PixActivationService.GenericPayerError, body["message"]?.ToString());
        Assert.Empty(api.Requests);
    }

    // The test server is reached over http://127.0.0.1, which the DePix API could never call
    // back, so the page must refuse to record it and say so.
    [Fact(Timeout = TestUtils.TestTimeout)]
    [Trait("Category", "PlaywrightUITest")]
    public async Task PixSettingsPage_DoesNotPinALocalAddress_AndSaysSo()
    {
        await InitializeStoreOwnerAsync();
        await SeedValidStorePixConfigAsync(isEnabled: true, webhookBaseUrl: null);

        await GoToPixSettingsAsync();
        await Page.Locator("#pix-public-url-warning").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });

        var storeRepository = Server.PayTester.GetService<StoreRepository>();
        var store = await storeRepository.FindStore(Tester.StoreId!);
        var config = store!.GetPaymentMethodConfigs()[PixPaymentMethodId];
        Assert.Null(config["webhookBaseUrl"]?.ToString());
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    [Trait("Category", "PlaywrightUITest")]
    public async Task PixSettingsPage_ShowsThePinnedWebhookUrl_AndFlagsADifferentVisitAddress()
    {
        await InitializeStoreOwnerAsync();
        await SeedValidStorePixConfigAsync(isEnabled: true, webhookBaseUrl: PinnedBaseUrl);

        await GoToPixSettingsAsync();
        await Page.Locator("#pix-webhook-url-mismatch").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        Assert.Equal(ExpectedCallbackUrl(), await Page.Locator("#WebhookUrl").InputValueAsync());
        Assert.False(await Page.Locator("#pix-public-url-warning").IsVisibleAsync());
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    [Trait("Category", "PlaywrightUITest")]
    public async Task PayerEndpoint_UsesTheServerPinnedBase_WhenTheStoreNeverPinnedOne()
    {
        await using var api = await StubDepixApi.StartAsync();
        var invoiceId = await CreateInvoiceAwaitingPayerAsync(pinBaseUrl: false);
        await SeedValidServerPixConfigAsync(webhookBaseUrl: "https://admin.example");

        var (status, body) = await PostPayerAsync(invoiceId, "52998224725", forwardedHost: "attacker.example");
        Assert.True(status == HttpStatusCode.OK, $"HTTP {(int)status}: {body}\nInvoice logs:\n{await InvoiceLogsAsync(invoiceId)}");
        Assert.Equal($"https://admin.example/depix/webhooks/deposit/{Tester.StoreId}", Assert.Single(api.Requests)["callback_url"]?.ToString());
    }

    // The admin configured DePix through a tunnel (nothing pinned server-side); the merchant,
    // on those server credentials, opened the store settings through the public address.
    [Fact(Timeout = TestUtils.TestTimeout)]
    [Trait("Category", "PlaywrightUITest")]
    public async Task PayerEndpoint_UsesTheStorePinnedBase_WhenCredentialsComeFromTheServer()
    {
        await using var api = await StubDepixApi.StartAsync();
        await InitializeStoreOwnerAsync();
        await Tester.AddDerivationScheme();
        var invoiceId = await Tester.CreateInvoice(10m, "USD");
        await SeedValidServerPixConfigAsync(webhookBaseUrl: null);
        await SeedStorePixConfigWithoutCredentialsAsync(webhookBaseUrl: "https://store.example");
        await InjectPixPromptAsync(invoiceId, new JsonObject { ["isTestMode"] = true }, destination: null);

        var (status, body) = await PostPayerAsync(invoiceId, "52998224725", forwardedHost: "attacker.example");
        Assert.True(status == HttpStatusCode.OK, $"HTTP {(int)status}: {body}\nInvoice logs:\n{await InvoiceLogsAsync(invoiceId)}");
        Assert.Equal($"https://store.example/depix/webhooks/deposit/{Tester.StoreId}", Assert.Single(api.Requests)["callback_url"]?.ToString());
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
    public async Task CheckoutPage_ShowsQr_AfterTheDocumentIsSubmitted()
    {
        await using var api = await StubDepixApi.StartAsync();
        var invoiceId = await CreateInvoiceAwaitingPayerAsync();

        await Tester.GoToUrl($"/i/{invoiceId}/PIX");
        await Page.Locator("#pix-tax-number").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        await Page.Locator("#pix-tax-number").FillAsync("529.982.247-25");
        await Page.Locator("#pix-generate-qr").ClickAsync();

        await Page.Locator(".qr-container").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        Assert.Equal("***.982.247-**", (await Page.Locator("#pix-payer-masked").TextContentAsync())?.Trim());
        Assert.Single(api.Requests);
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

        // The replaced checkout expiring must not touch an invoice whose current QR is live.
        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(new { id = oldCheckoutId, status = "expired", amount = 1000 }));
        await Task.Delay(1500);
        Assert.Null((await GetPixPromptAsync(invoiceId)).Details?["status"]?.ToString());
        var invoiceRepo = Server.PayTester.GetService<InvoiceRepository>();
        Assert.Equal(InvoiceStatus.New, (await invoiceRepo.GetInvoice(invoiceId))!.Status);

        // Its payment, however, is money for this invoice.
        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(new { id = oldCheckoutId, status = "completed", amount = 1000 }));
        string? pixStatus = null;
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline && pixStatus != "completed")
        {
            await Task.Delay(500);
            pixStatus = (await GetPixPromptAsync(invoiceId)).Details?["status"]?.ToString();
        }
        Assert.Equal("completed", pixStatus);
    }

    private async Task<HttpStatusCode> PostWebhookAsync(object data)
    {
        var body = JsonSerializer.Serialize(new { @event = "checkout.updated", data });
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(Server.PayTester.ServerUri, $"depix/webhooks/deposit/{Tester.StoreId}"))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-DePix-Signature", BuildHmacSignature(body, "whsec_fixture_secret_value"));
        var response = await http.SendAsync(request);
        return response.StatusCode;
    }

    // The prompt is written before the invoice state is, so give the invoice write a moment
    // to land too before asserting that it did not happen.
    private async Task<string?> WaitForPromptStatusAsync(string invoiceId, string expected)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        string? status;
        do
        {
            status = (await GetPixPromptAsync(invoiceId)).Details?["status"]?.ToString();
            if (status == expected)
                break;
            await Task.Delay(250);
        } while (DateTime.UtcNow < deadline);

        await Task.Delay(1500);
        return status;
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    [Trait("Category", "PlaywrightUITest")]
    public async Task Webhook_ThatFailsToProcess_AsksForARetry()
    {
        await InitializeStoreOwnerAsync();
        await Tester.AddDerivationScheme();
        var invoiceId = await Tester.CreateInvoice(10m, "USD");
        await SeedValidStorePixConfigAsync(isEnabled: true);

        // checkoutAttempts is a number on the prompt; a string there makes the details blob
        // unreadable, standing in for any failure between the lookup and the payment write.
        var checkoutId = $"test-unreadable-{Guid.NewGuid():N}";
        await InjectPixPromptAsync(invoiceId, new JsonObject
        {
            ["checkoutId"] = checkoutId,
            ["checkoutAttempts"] = "not-a-number"
        }, destination: null);

        // Answering 200 here would tell the API the settlement was recorded and end its retries.
        Assert.Equal(HttpStatusCode.InternalServerError,
            await PostWebhookAsync(new { id = checkoutId, status = "completed", amount = 1000 }));

        // A checkout this server never issued is not worth retrying for 17 hours.
        Assert.Equal(HttpStatusCode.OK,
            await PostWebhookAsync(new { id = $"test-unknown-{Guid.NewGuid():N}", status = "completed", amount = 1000 }));
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    [Trait("Category", "PlaywrightUITest")]
    public async Task Webhook_ExpiringTheCurrentQr_LeavesTheInvoiceOpenForANewOne()
    {
        await using var api = await StubDepixApi.StartAsync();
        var invoiceId = await CreateInvoiceAwaitingPayerAsync();

        var checkoutId = $"test-lapsed-{Guid.NewGuid():N}";
        await InjectPixPromptAsync(invoiceId, new JsonObject
        {
            ["checkoutId"] = checkoutId,
            ["pixPayload"] = "000201lapsed",
            ["expiresAt"] = DateTimeOffset.UtcNow.AddDays(-1).ToString("O"),
            ["checkoutAttempts"] = 1
        }, destination: "000201lapsed");

        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(new { id = checkoutId, status = "expired" }));

        Assert.Equal("expired", await WaitForPromptStatusAsync(invoiceId, "expired"));
        var invoiceRepo = Server.PayTester.GetService<InvoiceRepository>();
        Assert.Equal(InvoiceStatus.New, (await invoiceRepo.GetInvoice(invoiceId))!.Status);

        // The QR ran out of time, the invoice did not: the payer still gets a new QR.
        var (status, body) = await PostPayerAsync(invoiceId, "529.982.247-25");
        Assert.True(status == HttpStatusCode.OK, $"HTTP {(int)status}: {body}\nInvoice logs:\n{await InvoiceLogsAsync(invoiceId)}");
        var newPrompt = await GetPixPromptAsync(invoiceId);
        Assert.True(api.Requests.Count == 1,
            $"expected one new checkout, got {api.Requests.Count}\nPrompt: {newPrompt.Details}\nInvoice logs:\n{await InvoiceLogsAsync(invoiceId)}");
        Assert.Equal("chk_stub_1", newPrompt.Details?["checkoutId"]?.ToString());
    }

    /// <summary>
    /// Real checkout creation against the sandbox API. Skipped when DEPIX_TEST_API_KEY and
    /// DEPIX_TEST_WEBHOOK_SECRET are not set; the stub-backed tests above cover the plugin
    /// side without credentials.
    /// </summary>
    [Fact(Timeout = TestUtils.TestTimeout)]
    [Trait("Category", "PlaywrightUITest")]
    public async Task PayerEndpoint_CreatesCheckout_WithSandboxCredentials()
    {
        var apiKey = Environment.GetEnvironmentVariable("DEPIX_TEST_API_KEY");
        var webhookSecret = Environment.GetEnvironmentVariable("DEPIX_TEST_WEBHOOK_SECRET");
        if (string.IsNullOrEmpty(apiKey) || string.IsNullOrEmpty(webhookSecret))
        {
            _output.WriteLine("SKIPPED: DEPIX_TEST_API_KEY / DEPIX_TEST_WEBHOOK_SECRET not set — no call to the sandbox API was made.");
            return;
        }

        var invoiceId = await CreateInvoiceAwaitingPayerAsync(apiKey, webhookSecret);

        // A fresh document each run keeps the API's per-payer velocity limit out of the way.
        var cpf = RandomCpf();
        var (status, body) = await PostPayerAsync(invoiceId, cpf);
        Assert.True(status == HttpStatusCode.OK, $"HTTP {(int)status}: {body}\nInvoice logs:\n{await InvoiceLogsAsync(invoiceId)}");

        var prompt = await GetPixPromptAsync(invoiceId);
        Assert.StartsWith("chk_", prompt.Details?["checkoutId"]?.ToString());
        Assert.False(string.IsNullOrEmpty(prompt.Destination));
        Assert.Equal(prompt.Destination, prompt.Details?["pixPayload"]?.ToString());
        Assert.False(string.IsNullOrEmpty(prompt.Details?["expiresAt"]?.ToString()));
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private const string PinnedBaseUrl = "https://merchant.example";

    // Store with Pix enabled (public base URL pinned in its settings) and an invoice whose
    // PIX prompt has no checkout yet — the state ConfigurePrompt leaves when the invoice
    // metadata carries no payer document.
    private async Task<string> CreateInvoiceAwaitingPayerAsync(string? apiKey = null, string? webhookSecret = null, bool pinBaseUrl = true, string? recordedCallbackUrl = null)
    {
        await InitializeStoreOwnerAsync();
        await Tester.AddDerivationScheme();
        var invoiceId = await Tester.CreateInvoice(10m, "USD");
        if (apiKey is null || webhookSecret is null)
            await SeedValidStorePixConfigAsync(isEnabled: true, webhookBaseUrl: pinBaseUrl ? PinnedBaseUrl : null);
        else
            await SeedStorePixConfigWithCredentialsAsync(apiKey, webhookSecret);
        var details = new JsonObject { ["isTestMode"] = true };
        if (recordedCallbackUrl is not null)
            details["callbackUrl"] = recordedCallbackUrl;
        await InjectPixPromptAsync(invoiceId, details, destination: null);
        return invoiceId;
    }

    private string ExpectedCallbackUrl()
        => $"{PinnedBaseUrl}/depix/webhooks/deposit/{Tester.StoreId}";

    private async Task<(HttpStatusCode Status, JsonNode Body)> PostPayerAsync(string invoiceId, string taxNumber, string? forwardedHost = null)
    {
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(Server.PayTester.ServerUri, $"depix/invoices/{invoiceId}/payer"))
        {
            Content = new StringContent(JsonSerializer.Serialize(new { taxNumber }), Encoding.UTF8, "application/json")
        };
        if (forwardedHost is not null)
        {
            request.Headers.Add("X-Forwarded-Host", forwardedHost);
            request.Headers.Add("X-Forwarded-Proto", "https");
        }
        var response = await http.SendAsync(request);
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

    // A store that relies on the server-level credentials: enabled, no keys of its own.
    private async Task SeedStorePixConfigWithoutCredentialsAsync(string webhookBaseUrl)
    {
        var storeId = Tester.StoreId ?? throw new InvalidOperationException("Create a store first.");
        var storeRepository = Server.PayTester.GetService<StoreRepository>();
        var store = await storeRepository.FindStore(storeId)
                    ?? throw new InvalidOperationException($"Store {storeId} not found.");

        store.SetPaymentMethodConfig(PixPaymentMethodId, new JObject
        {
            ["isEnabled"] = true,
            ["webhookBaseUrl"] = webhookBaseUrl
        });
        var blob = store.GetStoreBlob();
        blob.SetExcluded(PixPaymentMethodId, false);
        store.SetStoreBlob(blob);
        await storeRepository.UpdateStore(store);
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
        if (digits.Distinct().Count() == 1)
            digits[0] = (digits[0] + 1) % 10;
        digits.Add(CpfCheckDigit(digits, 10));
        digits.Add(CpfCheckDigit(digits, 11));
        return string.Concat(digits);
    }

    private static int CpfCheckDigit(List<int> digits, int startWeight)
    {
        var sum = digits.Select((d, i) => d * (startWeight - i)).Sum();
        var rem = sum % 11;
        return rem < 2 ? 0 : 11 - rem;
    }
}

/// <summary>
/// Minimal stand-in for the DePix API: answers POST /api/checkouts with a fresh checkout and
/// records every request body. Points the plugin at itself through DEPIX_API_BASE_URL for
/// as long as it runs.
/// </summary>
public sealed class StubDepixApi : IAsyncDisposable
{
    private const string EnvVar = "DEPIX_API_BASE_URL";
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly string? _previousBaseUrl;
    private Task? _loop;
    private int _count;

    public List<JsonNode> Requests { get; } = new();

    private StubDepixApi(int port)
    {
        _previousBaseUrl = Environment.GetEnvironmentVariable(EnvVar);
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/api/");
        Environment.SetEnvironmentVariable(EnvVar, $"http://127.0.0.1:{port}/api/");
    }

    public static Task<StubDepixApi> StartAsync()
    {
        var stub = new StubDepixApi(FreePort());
        stub._listener.Start();
        stub._loop = stub.ServeAsync();
        return Task.FromResult(stub);
    }

    private async Task ServeAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch (Exception) when (_cts.IsCancellationRequested) { return; }
            catch (HttpListenerException) { return; }

            var path = ctx.Request.Url?.AbsolutePath ?? "";
            if (ctx.Request.HttpMethod == "POST" && path == "/api/checkouts")
            {
                using var reader = new System.IO.StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                var body = await reader.ReadToEndAsync();
                lock (Requests)
                    Requests.Add(JsonNode.Parse(body) ?? new JsonObject());
                var n = Interlocked.Increment(ref _count);
                var expiresIn = (JsonNode.Parse(body)?["expires_in"]?.GetValue<int>()) ?? 1200;
                await Respond(ctx, 200, JsonSerializer.Serialize(new
                {
                    id = $"chk_stub_{n}",
                    payment_url = $"https://pay.example/chk_stub_{n}",
                    pix = new { qr_code = $"000201stub-{n}" },
                    expires_at = DateTimeOffset.UtcNow.AddSeconds(expiresIn).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'")
                }));
            }
            else
            {
                await Respond(ctx, 404, """{"error":{"code":"not_found","message":"stub: unknown route"}}""");
            }
        }
    }

    private static async Task Respond(HttpListenerContext ctx, int status, string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json";
        ctx.Response.ContentLength64 = bytes.Length;
        await ctx.Response.OutputStream.WriteAsync(bytes);
        ctx.Response.Close();
    }

    private static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    public async ValueTask DisposeAsync()
    {
        Environment.SetEnvironmentVariable(EnvVar, _previousBaseUrl);
        _cts.Cancel();
        try { _listener.Stop(); } catch (ObjectDisposedException) { }
        if (_loop is not null)
        {
            try { await _loop; } catch (Exception) { }
        }
        _listener.Close();
    }
}
