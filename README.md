# DePix App Plugin for BTCPay Server

Accept **Pix** payments in your BTCPay Server store and receive funds in **DePix** -- a BRL stablecoin on the Liquid Network (1 DEPIX = 1 BRL). Customers pay with any Brazilian bank app; you receive DePix in your Liquid wallet with no chargebacks.

Pix payment amounts range from **R$ 5.00 to R$ 6,000.00** per transaction.

## How it works

1. An invoice is created (checkout, Point of Sale, API).
2. On the checkout page the customer picks Pix and informs their **CPF or CNPJ**.
3. The plugin calls the DePix API to generate a Pix QR code issued in the payer's name.
4. Customer scans the QR code and pays via Pix using any Brazilian bank app, from an account under that CPF/CNPJ. The page shows which document the QR code was issued for; a mistyped one can be replaced with **Usar outro CPF/CNPJ**.
5. DePix sends a webhook to BTCPay confirming payment.
6. Funds settle to the Liquid address configured on the **DePix App account that owns the API key** -- your own store key, or the server-level one if your store has none.

### Why the payer's CPF/CNPJ is needed

Pix QR codes generated through DePix are bound to the payer's document, so the QR code can only be created once the payer is known. That is why the plugin asks for it on the checkout page rather than at invoice creation.

If your store already collects the customer's CPF/CNPJ (an e-commerce checkout, for example), pass it when creating the invoice as the metadata field `buyerTaxNumber` (the API field name `payer_tax_number` is also accepted) and the QR code is generated right away, with no extra step for the customer:

```json
POST /api/v1/stores/{storeId}/invoices
{
  "amount": "50.00",
  "currency": "BRL",
  "metadata": { "buyerTaxNumber": "529.982.247-25" }
}
```

An invalid document in the metadata is ignored (the reason is written to the invoice logs) and the customer is asked on the checkout page instead.

### Upgrading from 1.3.x

Open **Wallets > Pix > Settings** once **through your public HTTPS address** (or **Server Settings > Pix** if you use the server-level configuration). The plugin records that address and builds webhook callbacks from it from then on, instead of the address of whichever request created the invoice. A visit through `localhost`, a LAN name, an SSH tunnel or the Tor hidden service is not recorded, and the page says so.

## Requirements

- BTCPay Server >= 2.3.7
- A **DePix App API key** -- get one at [depixapp.com/btcpay](https://depixapp.com/btcpay)

## Installation

1. Go to [**GitHub Releases**](https://github.com/depixapp/depix-btcpay/releases) and download the latest `.btcpay` file together with the `SHA256SUMS` file published in the same release.
2. Check the download before installing it -- a plugin runs inside your BTCPay Server, with the same access to it that the server itself has:

   ```bash
   sha256sum -c SHA256SUMS       # macOS: shasum -a 256 -c SHA256SUMS
   ```

   If it does not print `OK`, do not install the file.
3. In BTCPay Server: go to **Server Settings > Plugins > Upload Plugin**.
4. Select the downloaded `.btcpay` file and confirm.
5. Restart BTCPay Server when prompted.

After installation the DePix (Liquid) asset is automatically registered for your store.

## Configuration

### Store-level settings (recommended)

1. Go to **Wallets > Pix > Settings**.
2. Paste your **DePix API key** and click **Save**.
3. The plugin validates the key against the DePix API. On success you will see the **Webhook URL** and a one-time **webhook secret**.
4. Copy the webhook secret and register it with DePix (see Webhook setup below).
5. Optionally enable **Pass fee to customer** and **Whitelist mode**.
6. Check **Enable Pix** and click **Save** again.

### Server-level settings (optional, for server admins)

Server admins can set a default configuration at **Server Settings > Pix** so that all stores inherit it. Stores that have their own API key and webhook secret take precedence over the server config.

### Webhook setup

After saving a valid API key (at either store or server level), the settings page shows:

- **Webhook URL** -- the endpoint DePix will call when a payment completes.
- **One-time secret** -- displayed only once. Copy it immediately.

Register the webhook URL and secret in the DePix App Merchant Area (API e Webhooks section). If you lose the secret, click **Regenerate secret** and save again.

## Wallet setup

Choose one:

**Option A -- Aqua wallet (recommended)**

1. Install the **SamRock** plugin in BTCPay and pair it with the [Aqua](https://aquawallet.io) app.
2. Copy the LBTC xpub from **Wallets > Liquid Bitcoin > Settings > Derivation Scheme**.
3. Paste it in **Wallets > DePix > Connect an existing wallet > Enter extended public key**.

Deposits go directly to your Aqua wallet.

**Option B -- BTCPay hot wallet**

1. Go to **Wallets > DePix > Create new wallet > Hot wallet**.
2. To spend later, use the **Liquid+** plugin with `elements-cli` to import keys and send transactions.

Liquid transaction fees are paid in **L-BTC**. Keep a small L-BTC balance to cover fees.

## Usage

- **Invoices**: create an invoice as usual -- Pix appears as a payment option.
- **Point of Sale**: Pix is available on POS charges.
- **Transactions**: go to **Wallets > Pix** to monitor deposits and statuses.
- **DePix Balance**: go to **Wallets > DePix** to see received DePix tokens.

## Support

Open an [issue](https://github.com/depixapp/depix-btcpay/issues) or join the [WhatsApp group](https://chat.whatsapp.com/KWuysHsJhXwCQOpYHJZUP5?mode=gi_t).

## License

All rights reserved.
