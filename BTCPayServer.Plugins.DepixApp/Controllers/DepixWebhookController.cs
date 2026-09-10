#nullable enable
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.DepixApp.Data.Models;
using BTCPayServer.Plugins.DepixApp.Services;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.DepixApp.Controllers;

[ApiController]
[Route("depix/webhooks")]
public class DepixWebhookController(
    StoreRepository stores,
    PaymentMethodHandlerDictionary handlers,
    DepixService depixService,
    ISecretProtector secretProtector,
    ILogger<DepixWebhookController> logger)
    : ControllerBase
{
    // Store-scoped webhook: /depix/webhooks/deposit/{storeId}
    [HttpPost("deposit/{storeId}")]
    [AllowAnonymous]
    public async Task<IActionResult> DepositStore([FromRoute] string storeId)
    {
        var store = await stores.FindStore(storeId);
        if (store is null) return NotFound();

        var cfg = depixService.GetPixConfig(store, handlers);
        var effectiveConfig = await depixService.GetEffectiveConfigAsync(cfg);
        if (effectiveConfig.Source == DepixService.DepixConfigSource.None)
            return NotFound();

        var webhookSecret = secretProtector.Unprotect(effectiveConfig.EncryptedWebhookSecret);
        if (string.IsNullOrEmpty(webhookSecret))
            return Unauthorized();

        var rawBody = await ReadBodyAsync();
        var signatureHeader = Request.Headers["X-DePix-Signature"].ToString();

        if (!Utils.ValidateHmacSignature(rawBody, signatureHeader, webhookSecret))
        {
            // A webhook secret pasted wrong sends every real settlement here; without this
            // line the merchant sees nothing at all, in the logs or on the Pix transactions page.
            logger.LogWarning("DePix webhook: signature rejected for store {StoreId}", storeId);
            return Unauthorized();
        }

        var payload = JsonSerializer.Deserialize<DepixWebhookPayload>(rawBody);
        if (payload?.Data.Id is null)
            return BadRequest();

        // The status code is the only thing the API learns about this delivery, and a 2xx
        // ends its retries: answer only once the settlement is recorded.
        await depixService.ProcessWebhookAsync(storeId, payload, CancellationToken.None);
        return Ok();
    }

    // Server-scoped webhook: /depix/webhooks/deposit
    [HttpPost("deposit")]
    [AllowAnonymous]
    public async Task<IActionResult> DepositServer()
    {
        var server = await depixService.GetServerConfigAsync();
        var webhookSecret = secretProtector.Unprotect(server.EncryptedWebhookSecret);
        if (string.IsNullOrEmpty(webhookSecret))
            return Unauthorized();

        var rawBody = await ReadBodyAsync();
        var signatureHeader = Request.Headers["X-DePix-Signature"].ToString();

        if (!Utils.ValidateHmacSignature(rawBody, signatureHeader, webhookSecret))
        {
            logger.LogWarning("DePix webhook: signature rejected on the server-level endpoint");
            return Unauthorized();
        }

        var payload = JsonSerializer.Deserialize<DepixWebhookPayload>(rawBody);
        if (payload?.Data.Id is null)
            return BadRequest();

        await depixService.ProcessWebhookAsync(payload, CancellationToken.None);
        return Ok();
    }

    private async Task<string> ReadBodyAsync()
    {
        Request.EnableBuffering();
        Request.Body.Position = 0;
        using var reader = new StreamReader(Request.Body, Encoding.UTF8, leaveOpen: true);
        var body = await reader.ReadToEndAsync();
        Request.Body.Position = 0;
        return body;
    }
}
