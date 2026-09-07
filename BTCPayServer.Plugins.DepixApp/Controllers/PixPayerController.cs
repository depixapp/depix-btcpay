#nullable enable
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.DepixApp.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NicolasDorier.RateLimits;

namespace BTCPayServer.Plugins.DepixApp.Controllers;

/// <summary>
/// Receives the payer's CPF/CNPJ from the checkout page and creates the Pix QR for the
/// invoice. Anonymous like the checkout page itself: knowing the invoice id is the access.
/// </summary>
[Route("depix/invoices/{invoiceId}")]
[AllowAnonymous]
public class PixPayerController(PixActivationService activation) : Controller
{
    public sealed class PayerRequest
    {
        public string? TaxNumber { get; set; }
    }

    [HttpPost("payer")]
    [IgnoreAntiforgeryToken]
    [RateLimitsFilter(ZoneLimits.PublicInvoices, Scope = RateLimitsScope.RemoteAddress)]
    public async Task<IActionResult> SetPayer(string invoiceId, [FromBody] PayerRequest? body, CancellationToken cancellationToken)
    {
        var outcome = await activation.ActivateAsync(
            invoiceId,
            body?.TaxNumber,
            storeId => Utils.BuildWebhookUrl(Request, storeId),
            cancellationToken);

        return StatusCode(outcome.StatusCode, new { ok = outcome.StatusCode == 200, message = outcome.Message });
    }
}
