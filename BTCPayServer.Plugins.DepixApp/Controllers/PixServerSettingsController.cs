#nullable enable
using System.Threading.Tasks;
using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Client;
using BTCPayServer.Plugins.DepixApp.Data.Models;
using BTCPayServer.Plugins.DepixApp.Data.Models.ViewModels;
using BTCPayServer.Plugins.DepixApp.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BTCPayServer.Plugins.DepixApp.Controllers;

[Route("server/depix")]
[Authorize(Policy = Policies.CanModifyServerSettings, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
public class PixServerSettingsController(
    ISettingsRepository settingsRepository,
    ISecretProtector protector,
    DepixService depixService)
    : Controller
{
    [HttpGet("settings")]
    public async Task<IActionResult> PixServerSettings()
    {
        var cfg = await settingsRepository.GetSettingAsync<PixServerConfig>() ?? new PixServerConfig();

        var requestBaseUrl = Utils.PublicBaseUrl(Request);
        var requestIsPublic = Utils.IsPublicBaseUrl(requestBaseUrl);

        // Settings saved by an older version carry no base URL; pin it on this admin visit,
        // but only an address the DePix API can reach.
        if (!string.IsNullOrEmpty(cfg.EncryptedApiKey) && string.IsNullOrEmpty(cfg.WebhookBaseUrl) && requestIsPublic)
        {
            cfg.WebhookBaseUrl = requestBaseUrl;
            await settingsRepository.UpdateSetting(cfg);
        }

        var pinnedWebhookUrl = string.IsNullOrWhiteSpace(cfg.WebhookBaseUrl) ? null : Utils.BuildWebhookUrl(cfg.WebhookBaseUrl);
        var requestWebhookUrl = Utils.BuildWebhookUrl(Request);
        var webhookUrl = pinnedWebhookUrl ?? requestWebhookUrl;

        var maskedApiKey = "";
        if (!string.IsNullOrEmpty(cfg.EncryptedApiKey))
        {
            var plain = protector.Unprotect(cfg.EncryptedApiKey);
            if (!string.IsNullOrEmpty(plain))
                maskedApiKey = "••••••••" + plain[^4..];
        }

        var maskedWebhookSecret = "";
        if (!string.IsNullOrEmpty(cfg.EncryptedWebhookSecret))
        {
            var plain = protector.Unprotect(cfg.EncryptedWebhookSecret);
            if (!string.IsNullOrEmpty(plain))
                maskedWebhookSecret = "••••••••" + plain[^4..];
        }

        var apiKeyConfigured = !string.IsNullOrEmpty(cfg.EncryptedApiKey);
        var isServerCfgValid = DepixService.IsConfigValid(cfg.EncryptedApiKey, cfg.EncryptedWebhookSecret);

        string webhookSecretDisplay;
        if (isServerCfgValid)
            webhookSecretDisplay = maskedWebhookSecret;
        else
            webhookSecretDisplay = "<not configured>";

        var model = new PixServerSettingsViewModel
        {
            ApiKey = "",
            ApiKeyDisplay = maskedApiKey,
            WebhookSecret = "",
            WebhookUrl = webhookUrl,
            WebhookUrlFromRequest = pinnedWebhookUrl is not null && pinnedWebhookUrl != requestWebhookUrl ? requestWebhookUrl : null,
            PublicUrlMissing = pinnedWebhookUrl is null && !requestIsPublic,
            RequestBaseUrl = requestBaseUrl,
            RequestIsPublic = requestIsPublic,
            WebhookSecretDisplay = webhookSecretDisplay,
            ApiKeyConfigured = apiKeyConfigured,
            IsServerCfgValid = isServerCfgValid,
        };

        return View(model);
    }

    [HttpPost("settings")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> PixServerSettings(PixServerSettingsViewModel viewModel)
    {
        var cfg = await settingsRepository.GetSettingAsync<PixServerConfig>() ?? new PixServerConfig();

        var newApiKey = !string.IsNullOrWhiteSpace(viewModel.ApiKey) && !viewModel.ApiKey.Contains('•');
        if (newApiKey)
        {
            var candidate = viewModel.ApiKey!.Trim();

            var validationResult = await depixService.ValidateApiKeyAsync(candidate, HttpContext.RequestAborted);
            if (!validationResult.IsValid)
            {
                TempData[WellKnownTempData.ErrorMessage] = validationResult.Message;
                return RedirectToAction(nameof(PixServerSettings));
            }

            cfg.EncryptedApiKey = protector.Protect(candidate);
        }

        if (!string.IsNullOrEmpty(cfg.EncryptedApiKey))
        {
            var newWebhookSecret = !string.IsNullOrWhiteSpace(viewModel.WebhookSecret) && !viewModel.WebhookSecret.Contains('•');
            if (newWebhookSecret)
            {
                cfg.EncryptedWebhookSecret = protector.Protect(viewModel.WebhookSecret!.Trim());
            }
        }
        else
        {
            TempData[WellKnownTempData.ErrorMessage] = "Set the DePix API key first.";
            return RedirectToAction(nameof(PixServerSettings));
        }

        var requestBaseUrl = Utils.PublicBaseUrl(Request);
        if (Utils.IsPublicBaseUrl(requestBaseUrl))
            cfg.WebhookBaseUrl = requestBaseUrl;
        await settingsRepository.UpdateSetting(cfg);

        TempData[WellKnownTempData.SuccessMessage] = "DePix server configuration applied";
        return RedirectToAction(nameof(PixServerSettings));
    }
}
