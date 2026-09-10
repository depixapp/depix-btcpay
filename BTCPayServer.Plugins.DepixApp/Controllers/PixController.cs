#nullable enable
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Client;
using BTCPayServer.Data;
using BTCPayServer.Plugins.DepixApp.Data.Models;
using BTCPayServer.Plugins.DepixApp.Data.Models.ViewModels;
using BTCPayServer.Plugins.DepixApp.PaymentHandlers;
using BTCPayServer.Plugins.DepixApp.Services;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using StoreData = BTCPayServer.Data.StoreData;

namespace BTCPayServer.Plugins.DepixApp.Controllers;

[Route("stores/{storeId}/pix")]
[Authorize(Policy = Policies.CanModifyStoreSettings, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
public class PixController(
    StoreRepository storeRepository,
    PaymentMethodHandlerDictionary handlers,
    ISecretProtector protector,
    DepixService depixService)
    : Controller
{
    private StoreData StoreData => HttpContext.GetStoreData();

    [HttpGet("settings")]
    public async Task<IActionResult> PixSettings([FromQuery] string? walletId)
    {
        var pmid = DePixPlugin.PixPmid;
        var cfg = StoreData.GetPaymentMethodConfig<PixPaymentMethodConfig>(pmid, handlers);
        var requestBaseUrl = Utils.PublicBaseUrl(Request);
        var requestIsPublic = Utils.IsPublicBaseUrl(requestBaseUrl);

        // Settings saved by an older version carry no base URL; pin it on this authenticated
        // visit so callbacks stop depending on whichever request creates the invoice — but
        // only an address the DePix API can reach, never a tunnel, LAN name or onion service.
        if (cfg is not null && string.IsNullOrEmpty(cfg.WebhookBaseUrl) && requestIsPublic)
        {
            // Re-read before writing: another tab may have pinned or removed the config meanwhile.
            var store = await storeRepository.FindStore(StoreData.Id);
            var fresh = store?.GetPaymentMethodConfig<PixPaymentMethodConfig>(pmid, handlers);
            if (store is not null && fresh is not null && string.IsNullOrEmpty(fresh.WebhookBaseUrl))
            {
                fresh.WebhookBaseUrl = requestBaseUrl;
                store.SetPaymentMethodConfig(handlers[pmid], fresh);
                await storeRepository.UpdateStore(store);
                cfg.WebhookBaseUrl = requestBaseUrl;
            }
        }

        var serverCfg = await depixService.GetServerConfigAsync();
        var isServerCfgValid = DepixService.IsConfigValid(serverCfg.EncryptedApiKey, serverCfg.EncryptedWebhookSecret);
        var isStoreCfgValid = DepixService.IsConfigValid(cfg?.EncryptedApiKey, cfg?.EncryptedWebhookSecret);
        var effectiveCfg = await depixService.GetEffectiveConfigAsync(cfg);
        var effectiveUsesServer = effectiveCfg.Source == DepixService.DepixConfigSource.Server;

        var pinnedWebhookUrl = DepixService.ResolveCallbackUrl(effectiveCfg, StoreData.Id);
        var requestWebhookUrl = Utils.BuildWebhookUrl(Request, StoreData.Id);
        var webhookUrl = pinnedWebhookUrl ?? requestWebhookUrl;

        var maskedApiKey = "";
        if (!string.IsNullOrEmpty(cfg?.EncryptedApiKey))
        {
            var plain = protector.Unprotect(cfg.EncryptedApiKey);
            if (!string.IsNullOrEmpty(plain))
                maskedApiKey = "••••••••" + plain[^4..];
        }

        var maskedWebhookSecret = "";
        if (!string.IsNullOrEmpty(cfg?.EncryptedWebhookSecret))
        {
            var plain = protector.Unprotect(cfg.EncryptedWebhookSecret);
            if (!string.IsNullOrEmpty(plain))
                maskedWebhookSecret = "••••••••" + plain[^4..];
        }

        string webhookSecretDisplay;
        if (isStoreCfgValid)
            webhookSecretDisplay = maskedWebhookSecret;
        else if (effectiveUsesServer)
            webhookSecretDisplay = "<using server configuration>";
        else
            webhookSecretDisplay = "<not configured>";

        var model = new PixStoreViewModel
        {
            IsEnabled = cfg is { IsEnabled: true },
            ApiKey = "",
            ApiKeyDisplay = maskedApiKey,
            WebhookSecret = "",
            WebhookUrl = webhookUrl,
            WebhookUrlFromRequest = pinnedWebhookUrl is not null && pinnedWebhookUrl != requestWebhookUrl ? requestWebhookUrl : null,
            PublicUrlMissing = pinnedWebhookUrl is null && !requestIsPublic,
            RequestBaseUrl = requestBaseUrl,
            RequestIsPublic = requestIsPublic,
            WebhookSecretDisplay = webhookSecretDisplay,
            IsStoreCfgValid = isStoreCfgValid,
            IsServerCfgValid = isServerCfgValid,
            EffectiveUsesServerConfig = effectiveUsesServer
        };
        return View(model);
    }

    [HttpPost("settings")]
    public async Task<IActionResult> PixSettings(PixStoreViewModel viewModel, [FromQuery] string? walletId)
    {
        var pmid  = DePixPlugin.PixPmid;
        var store = StoreData;
        var blob  = store.GetStoreBlob();

        var cfg = store.GetPaymentMethodConfig<PixPaymentMethodConfig>(pmid, handlers)
                  ?? new PixPaymentMethodConfig();

        var newApiKey = !string.IsNullOrWhiteSpace(viewModel.ApiKey) && !viewModel.ApiKey.Contains('•');
        if (newApiKey)
        {
            var candidate = viewModel.ApiKey!.Trim();

            var validationResult = await depixService.ValidateApiKeyAsync(candidate, HttpContext.RequestAborted);
            if (!validationResult.IsValid)
            {
                TempData[WellKnownTempData.ErrorMessage] = validationResult.Message;
                return RedirectToAction(nameof(PixSettings), new { walletId });
            }
            cfg.EncryptedApiKey = protector.Protect(candidate);
        }

        var newWebhookSecret = !string.IsNullOrWhiteSpace(viewModel.WebhookSecret) && !viewModel.WebhookSecret.Contains('•');
        if (newWebhookSecret)
        {
            cfg.EncryptedWebhookSecret = protector.Protect(viewModel.WebhookSecret!.Trim());
        }

        var effective = await depixService.GetEffectiveConfigAsync(cfg);
        var effectiveConfigured = effective.Source != DepixService.DepixConfigSource.None;
        var requestedEnable = newApiKey || viewModel.IsEnabled;
        var willEnable = requestedEnable && effectiveConfigured;

        if (requestedEnable && !effectiveConfigured)
            TempData[WellKnownTempData.ErrorMessage] =
                "Cannot enable DePix: neither store nor server configuration is complete (API key + webhook secret).";

        cfg.IsEnabled = willEnable;
        var requestBaseUrl = Utils.PublicBaseUrl(Request);
        if (Utils.IsPublicBaseUrl(requestBaseUrl))
            cfg.WebhookBaseUrl = requestBaseUrl;
        store.SetPaymentMethodConfig(handlers[pmid], cfg);
        blob.SetExcluded(pmid, !willEnable);
        store.SetStoreBlob(blob);

        await storeRepository.UpdateStore(store);

        TempData[WellKnownTempData.SuccessMessage] = "Pix configuration applied";
        return RedirectToAction(nameof(PixSettings), new { storeId = StoreData.Id, walletId });
    }

    [HttpGet("transactions")]
    public async Task<IActionResult> PixTransactions([FromRoute] string storeId, [FromQuery] PixTxQueryRequest query, CancellationToken ct)
    {
        query.StoreId = storeId;
        var depixWalletId = new WalletId(query.StoreId, DePixPlugin.DePixCryptoCode);

        var model = new PixTransactionsViewModel
        {
            StoreId = query.StoreId,
            WalletId = depixWalletId.ToString(),
            Transactions = await depixService.LoadPixTransactionsAsync(query, ct),
            ConfigStatus = await depixService.GetPixConfigStatus(query.StoreId)
        };

        ViewData["StatusFilter"] = query.Status;
        ViewData["Query"]        = query.SearchTerm;
        ViewData["From"]         = query.From?.ToString("yyyy-MM-dd");
        ViewData["To"]           = query.To?.ToString("yyyy-MM-dd");

        return View("PixTransactions", model);
    }
}
