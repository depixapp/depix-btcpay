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
/// invoice. Anonymous because the payer is: whoever holds the invoice link can call it, so
/// nothing from this request is trusted beyond the document itself — the webhook URL comes
/// from the merchant's invoice-creation request, and QRs per invoice are capped.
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
        var outcome = await activation.ActivateAsync(invoiceId, body?.TaxNumber, cancellationToken);
        return StatusCode(outcome.StatusCode, new { ok = outcome.StatusCode == 200, message = outcome.Message });
    }
}
