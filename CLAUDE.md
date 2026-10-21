# CLAUDE.md — DePix BTCPay Plugin

## Project Overview

BTCPay Server plugin that adds **Pix** (Brazilian instant payments) as a payment method. Customers pay via Pix, and merchants receive funds in **DePix** — a Liquid Network BRL stablecoin (1 DEPIX = 1 BRL).

**This is the BTCPay plugin repo.** It calls the DePix API to create Pix checkouts and receives webhook callbacks when payments complete.

### Related repos

| Repo | Description |
|------|-------------|
| `dadafros/depix-backend` | DePix API (Vercel serverless) — the upstream API this plugin calls |
| `dadafros/depix-frontend` | DePix App PWA (vanilla JS, Vercel) |
| `dadafros/depix-dev` | Local dev environment (Docker) for frontend + backend |

## Code Language

All new code must be written in English — variable names, function names, comments, error messages.

## Architecture

- **Runtime**: C# / .NET 10.0, ASP.NET Core
- **Framework**: BTCPay Server plugin system (`BaseBTCPayServerPlugin`)
- **Blockchain**: Liquid Network (Elements sidechain) for DePix asset settlement
- **External API**: DePix API at `https://depix-backend.vercel.app/api/` (override with the `DEPIX_API_BASE_URL` environment variable — staging, or the stub the Playwright tests start)
- **Tests**: Playwright UI tests (xUnit + Microsoft.Playwright)
- **CI**: GitHub Actions on push/PR to master — `playwright.yml` runs the Playwright tests, `unit-tests.yml` every other test
- **BTCPay dependency**: >= 2.3.7

### DePix API integration

- `POST /api/checkouts` — create a Pix checkout (amount, description, callback_url, payer_tax_number, expires_in). The payer's CPF/CNPJ is mandatory on the Pix rail: the QR is issued in the payer's name.
- `GET /api/me` — validate API key (returns merchant info)
- Webhooks: HMAC-SHA256 signed via `X-DePix-Signature: t={timestamp},v1={hmac}`

### Configuration hierarchy

1. **Store-level config** (API key + webhook secret) takes precedence
2. **Server-level config** is used as fallback for stores without their own config
3. Both API key and webhook secret are stored encrypted via `ISecretProtector` (Data Protection API)

## File Structure

```
BTCPayServer.Plugins.DepixApp/
├── DePixPlugin.cs                          # Plugin entry point, DI registration, Liquid asset setup
├── Controllers/
│   ├── PixController.cs                    # Store settings + transactions UI
│   ├── PixServerSettingsController.cs      # Server-level settings UI
│   ├── PixPayerController.cs               # Anonymous POST /depix/invoices/{id}/payer — checkout page sends the payer's CPF/CNPJ
│   └── DepixWebhookController.cs           # Webhook endpoints (HMAC validation, payload dispatch)
├── PaymentHandlers/
│   ├── PixPaymentMethodHandler.cs          # IPaymentMethodHandler — creates checkouts, records payments
│   ├── PixPaymentMethodConfig.cs           # Store config model (EncryptedApiKey, EncryptedWebhookSecret, IsEnabled)
│   ├── PixCheckoutModelExtension.cs        # Checkout page customization (QR code, copy-paste)
│   └── PixTransactionLinkProvider.cs       # Transaction link formatting
├── Services/
│   ├── DepixService.cs                     # Core service — API calls, webhook processing, config resolution
│   ├── PixActivationService.cs             # Creates the Pix checkout once the payer's CPF/CNPJ is known (idempotent per invoice)
│   ├── TaxNumber.cs                        # CPF/CNPJ validation (same rules as the API, incl. alphanumeric CNPJ)
│   ├── Utils.cs                            # HMAC-SHA256 validation, webhook URL builder
│   ├── ISecretProtector.cs                 # Interface for encrypt/decrypt secrets
│   └── SecretProtector.cs                  # Data Protection API implementation
├── Data/
│   ├── Enums/DePixPaymentStatus.cs         # Checkout statuses: Pending, Processing, Completed, Expired, Cancelled
│   ├── Models/
│   │   ├── DepositWebhookBody.cs           # DepixWebhookPayload, DepixWebhookData, DepixWebhookMetadata
│   │   ├── DepixDepositResponse.cs         # DepixCheckoutResponse (Id, PaymentUrl, PixPayload, ExpiresAt)
│   │   ├── PixServerConfig.cs              # Server-level config model
│   │   └── ViewModels/                     # Razor view models
│   └── DepixDbContext.cs                   # EF Core context (currently minimal)
├── Views/
│   ├── Pix/PixSettings.cshtml              # Store settings page
│   ├── Pix/PixTransactions.cshtml          # Transaction list page
│   ├── PixServerSettings/PixServerSettings.cshtml  # Server settings page
│   └── Shared/PixCheckout.cshtml           # Checkout component (QR code + Pix copy-paste)
├── Resources/img/                          # DePix icon assets
└── Errors/                                 # Custom exception types

BTCPayServer.Plugins.DepixApp.Tests/
├── PlaywrightBaseTest.cs                   # Base class — server setup, config seeding, navigation helpers
├── PixSettingsTests.cs                     # Store settings UI tests
├── PixPayerEndpointTests.cs                # Payer endpoint against a stub DePix API (happy path, idempotency, document change, cap, forged X-Forwarded-Host) + checkout form + webhook-by-previous-id; prompt injected via SQL
├── TaxNumberTests.cs / PixActivationTests.cs  # Pure unit tests (no BTCPay host)
├── PixServerSettingsTests.cs               # Server settings UI tests
├── DepixPlaywrightTester.cs                # Playwright browser context wrapper
└── SharedPluginTestFixture.cs              # Shared test fixture (single server instance)

submodules/btcpayserver/                    # BTCPay Server (git submodule, pinned version)
```

## Key Patterns

### Payment flow

1. Invoice is created in BTCPay
2. `PixPaymentMethodHandler.ConfigurePrompt` reserves the Liquid address, refuses invoices expiring in under 5 minutes, and stores an empty Pix prompt (no QR yet) with the webhook `callbackUrl` built from the public base URL pinned in the Pix settings (`WebhookBaseUrl`, written when the merchant/admin opens or saves the settings page through a public https address — `Utils.IsPublicBaseUrl` rejects localhost, LAN, tunnel and onion hosts, and the page shows a warning instead; invoices can be created by anonymous POS/pay-button requests or lazily activated by the payer, so their request is never trusted for this). Resolution order: store pin → server pin → the request creating the invoice (with a warning in the invoice logs). The settings pages display the pinned callback URL and flag when the current visit's address differs. If the invoice metadata carries `buyerTaxNumber` (or `payer_tax_number`) and it is a valid CPF/CNPJ, it calls `POST /api/checkouts` right away; a failure there only logs and falls back to step 3.
3. Checkout page (`PixCheckout.cshtml`) shows a CPF/CNPJ form while the prompt has no live `pixPayload`. The form posts to `POST /depix/invoices/{invoiceId}/payer`; `PixActivationService` validates the document, calls `POST /api/checkouts` with `payer_tax_number` and `expires_in` = the invoice's remaining time clamped into 300–1200 s (activation is refused with less than 300 s left, so a QR never outlives the invoice), re-reads the prompt after the call (a webhook may have landed meanwhile), stores the QR plus the document's fingerprint/mask on the prompt (`UpdatePrompt`) and publishes `InvoiceNewPaymentDetailsEvent` so the page reloads. Same document again while the QR is live → no-op; a different document, or an expired unpaid QR → a new checkout, the old id kept in `previousCheckoutIds` so its webhooks still match; at most `MaxCheckoutsPerInvoice` (5) per invoice. The page shows the masked document next to the QR with a "usar outro CPF/CNPJ" link, and refreshes itself when `expiresAt` passes.
4. Checkout page shows QR code (generated client-side from `pixPayload`) and copy-paste field
5. Customer pays via Pix from an account under the informed CPF/CNPJ
6. DePix API sends webhook to `/depix/webhooks/deposit/{storeId}`
7. `DepixWebhookController` validates HMAC-SHA256 signature, dispatches to `DepixService.ProcessWebhookAsync` (invoice looked up by `checkoutId` or `previousCheckoutIds`; under the same per-invoice `KeyedLock` as activation). A webhook about a replaced checkout only counts if it is a payment status — its `expired`/`cancelled` must not kill an invoice whose current QR is live — and once a paid status is recorded, an `expired` for the current checkout is ignored too (`DepixService.WebhookApplies`); a late `pending`/`expired` never overwrites a recorded payment on the prompt (`DepixService.NextStatus`). An `expired` for the current checkout is recorded on the prompt but leaves an invoice that still has time alone, so the payer can get a new QR: the QR is capped at 20 min while the invoice lasts as long as the merchant configured, and BTCPay never reopens an expired invoice (`DepixService.AppliesToInvoiceState`). The endpoint answers only once the work is done — 200 when it is recorded and for a checkout no invoice claims, 500 otherwise, so the API retries instead of counting a lost settlement as delivered.
8. On `Completed` status: records payment on the invoice, settles to DePix wallet

Payer-facing messages from the activation endpoint are in Portuguese; only errors about the payer's own document (`validation_error` on `payer_tax_number`, `payer_velocity_limit`) are relayed from the API, everything else gets a generic message and the detail goes to the invoice logs.

### Webhook HMAC validation (`Utils.ValidateHmacSignature`)

Header format: `X-DePix-Signature: t={timestamp},v1={hmac}`
Signed payload: `"{timestamp}.{body}"` with HMAC-SHA256 using the webhook secret.
Comparison uses `CryptographicOperations.FixedTimeEquals` (timing-safe).

### Secret storage

API keys and webhook secrets are encrypted (not hashed) via `ISecretProtector` (ASP.NET Data Protection API). This is necessary because HMAC-SHA256 requires the raw secret for signing — unlike the old Basic auth approach which could compare hashes.

### Tests (Playwright UI)

Tests use reflection to access the plugin assembly loaded at runtime by BTCPay Server (the plugin loads in a separate assembly context). See `PlaywrightBaseTest.GetPluginRuntimeAssembly()` and `ProtectSecret()`.

## Commands

```bash
dotnet build                                                    # Build everything
dotnet build BTCPayServer.Plugins.DepixApp/                       # Build plugin only
dotnet test BTCPayServer.Plugins.DepixApp.Tests/ --filter "Category=PlaywrightUITest"  # Run Playwright tests
dotnet test BTCPayServer.Plugins.DepixApp.Tests/ --filter "Category!=PlaywrightUITest"  # Run unit tests (as CI does; no Docker)
```

Note: `dotnet` is installed user-local at `~/.dotnet` (via the official `dotnet-install.sh`, no sudo) — export `PATH=$HOME/.dotnet:$PATH`. The Playwright tests need `docker compose -f submodules/btcpayserver/BTCPayServer.Tests/docker-compose.yml up -d postgres nbxplorer` (the full `dev` service also pulls lightning nodes, tor and sshd, which these tests do not use).

## Releasing a new version

1. **Bump the version** in `BTCPayServer.Plugins.DepixApp/BTCPayServer.Plugins.DepixApp.csproj`:
   ```xml
   <Version>1.0.7</Version>
   ```

2. **Commit and push to master**:
   ```bash
   git add BTCPayServer.Plugins.DepixApp/BTCPayServer.Plugins.DepixApp.csproj
   git commit -m "chore: bump version to 1.0.7"
   git push git@github-personal:depixapp/depix-btcpay.git HEAD:master
   ```

3. **Tag the release** (must be on the correct commit after push):
   ```bash
   git tag v1.0.7
   git push git@github-personal:depixapp/depix-btcpay.git v1.0.7
   ```

4. **CI does the rest**: `.github/workflows/release.yml` triggers on `v*` tags, builds the plugin with `dotnet publish`, packages it as `BTCPayServer.Plugins.DepixApp.btcpay`, and creates a GitHub Release at `github.com/depixapp/depix-btcpay/releases/tag/v1.0.7` with the `.btcpay` file attached.

If the tag needs to be moved after a fix (e.g. CI failed and you pushed another commit):
```bash
git tag -d v1.0.7
git push git@github-personal:depixapp/depix-btcpay.git :refs/tags/v1.0.7
git tag v1.0.7
git push git@github-personal:depixapp/depix-btcpay.git v1.0.7
```

## BTCPay Server compatibility

The plugin depends on the BTCPay Server codebase via the `submodules/btcpayserver/` submodule, pinned to a specific commit. BTCPay internal APIs (payment handlers, store repository, etc.) can change between versions and silently break the plugin.

### On every commit

Check the minimum version requirement in `BTCPayServer.Plugins.DepixApp/BTCPayServer.Plugins.DepixApp.csproj`:
```xml
<BTCPayMinVersion>2.3.7</BTCPayMinVersion>
```
If the code relies on an API that only exists in a newer BTCPay version, bump this value so users on older versions get a clear error instead of silent breakage.

### When BTCPay releases a new version

1. Check the release notes at `github.com/btcpayserver/btcpayserver/releases` for breaking changes to plugin APIs.
2. Update the submodule to the new release tag:
   ```bash
   cd submodules/btcpayserver
   git fetch --tags
   git checkout v2.x.y   # target tag
   cd ../..
   git add submodules/btcpayserver
   git commit -m "chore: update btcpayserver submodule to v2.x.y"
   ```
3. Push to master — CI builds against the updated submodule. Fix any compilation errors before tagging a release.
4. If the new BTCPay version raises the effective minimum, update `<BTCPayMinVersion>` accordingly.

### APIs most likely to break

- `IPaymentMethodHandler` and `ConfigurePrompt` signature
- `PaymentMethodHandlerDictionary`
- `StoreRepository` / `StoreData` extension methods
- Razor view base classes and tag helpers
- `ISecretProtector` / Data Protection wiring in DI

### Official plugin store (future)

Plugins submitted to `github.com/btcpayserver/btcpayserver-plugins` are distributed via the BTCPay built-in plugin store. That repo has its own review process and CI requirements. Until we submit there, users install manually from GitHub Releases — that flow is documented in README.md.

## Git

- Remote: `git@github-personal:depixapp/depix-btcpay.git`
- SSH key alias `github-personal` maps to `~/.ssh/id_ed25519_outlook`
- Commit as: `dadafros <45266697+dadafros@users.noreply.github.com>` — set via `git config user.name "dadafros"` and `git config user.email "45266697+dadafros@users.noreply.github.com"`
- **IMPORTANT**: The machine's global git config uses a different identity (`davifros`). Always verify the local repo config is set correctly before committing.
- Push command: `git push git@github-personal:depixapp/depix-btcpay.git <branch>:<target>`
- Main branch: `master`
- Branch naming: `feat/*` for features
- CI: GitHub Actions runs the Playwright UI tests and the unit tests on push to `master` and on PRs to `master`
- **This is a fork of `thgO-O/btcpayserver-plugin-depix`. NEVER open PRs or push to the upstream repo. All work stays on `depixapp/depix-btcpay` only.**

### Push examples

```bash
# Push current branch to master
git push git@github-personal:depixapp/depix-btcpay.git HEAD:master

# Push a feature branch
git push git@github-personal:depixapp/depix-btcpay.git feat/my-feature

# HTTPS origin will NOT work (permission denied) — always use SSH with github-personal
```

## Workflow Rules

- **Always start from latest master**: Before starting any task, pull the latest `master` from remote.
- **Default for simple or urgent fixes**: Small fixes and hotfixes should be committed and pushed directly to `master`.
- **Use PRs for large or complex work**: Large refactors or high-risk changes should go on a separate branch and be opened as a PR for review.
- **User instruction wins**: If the user explicitly asks for a different flow, follow the user's instruction.
- **Sync before branching**: If the work should go through a PR, always sync with `master` first before creating or updating the branch.

## Git Worktrees

Ciclo de vida completo em `~/.claude/CLAUDE.md`. Específico deste repo:

- **Localização**: `.claude/worktrees/<branch-slug>/`
- **Branch default**: `master` (não `main` — fork de BTCPay que usa `master`)
- **Naming convention**: `feat/*` (features), `fix/*` (bugfixes)
- **Fluxo padrão** (default): worktree com branch → commit → `git push origin HEAD:master` → cleanup imediato (remove worktree + delete branch + `git fetch --prune`)
- **Fluxo PR** (trabalho grande/complexo, ver "Workflow Rules"): worktree → `git push -u origin <branch>` → `gh pr create` → após merge, mesmo cleanup
- **Antes de criar**: `git worktree list` + `git branch -a` pra não duplicar trabalho existente
- **Importante**: push sempre pro `depixapp/depix-btcpay` (NUNCA para upstream `thgO-O/btcpayserver-plugin-depix`). Use SSH com alias `github-personal`.
