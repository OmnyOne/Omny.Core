# Payments

Core collects and tracks one-time payments. The application says what is for sale, at what price, and what a payment
buys. PayPal is the only provider so far; another one implements `IPaymentProvider`.

| Project | Use |
| --- | --- |
| `Omny.Core.Payments` | Money, payment views and the browser `PaymentClient` |
| `Omny.Core.Payments.Server` | Checkouts, webhooks, stored accounts, the PayPal provider, routes and migration |
| `Omny.Core.Payments.Blazor` | `OmnyPaymentAccountForm`, `OmnyPaymentReturn` and `OmnyPaymentList` |
| `Omny.Core.Payments.Testing` | `PayPalEmulator` for tests and local development |
| `tools/paypal-emulator` | The emulator as a loopback web server |

## Who gets the money

- `PaymentMerchant.Platform` is the application's own account, for charging its tenants.
- `PaymentMerchant.Tenant` is an account the tenant saved, for charging the tenant's users.

There is no fallback between them. Which tenants may save an account, and whether they may use live money, is a
`PaymentPolicy` resolved by tenant scope, so it can differ by tenant type, subtype or single tenant.

## Integrate

1. Apply `src/Omny.Core.Payments.Server/migrations` after your own migrations.
2. Register `TenantResolver<PaymentPolicy>`, an `IPaymentProvider`, `PlatformPaymentAccount`, `PaymentAccounts`,
   `PaymentService`, `PaymentEndpoints`, one `IPaymentHandler` for each thing you sell, and an `IPaymentAccess`
   that says who pays, who sees every payment and who changes the account.
3. Call `PaymentEndpoints.Map`. It serves `/api/payments`.
4. Start a checkout from your own route with `PaymentService.StartAsync`. Take the price from your data, never from
   the request, and send the browser to the returned approval URL.
5. On the return path, show `OmnyPaymentReturn` with the `payment` and `cancelled` query parameters.

A `CheckoutRequest` names a `Purpose` (which handler) and a `Reference` (what is bought, such as a term and a
member). Only one payment per tenant, purpose and reference can take money until it is refunded. The handler's
`CheckAsync` runs before money is taken. `CompletedAsync` and `RefundedAsync` run once, in the transaction that
records the result.

## Payment states

`pending`, `capturing`, `completed`, `failed`, `cancelled`, `refunded`, `reversed`. A payment stays `capturing` when
the provider's answer was lost: the money may have moved, and the next complete call or webhook settles it. A payment
with an `Issue` needs a person, for example to refund a second payment.

Core does not start refunds. Refund at the provider; the webhook records it. A partial refund is recorded but does not
withdraw what was bought.

## Configuration

| Variable | Use |
| --- | --- |
| `OMNY_PAYMENTS_ENCRYPTION_KEY` | Base64 of 32 random bytes; encrypts tenant secrets. Without it tenants cannot save accounts |
| `OMNY_PAYMENTS_PREVIOUS_ENCRYPTION_KEY` | The old key while rotating; save each account again before removing it |
| `OMNY_PAYPAL_CLIENT_ID`, `OMNY_PAYPAL_CLIENT_SECRET` | The platform account |
| `OMNY_PAYPAL_WEBHOOK_ID` | The platform account's webhook |
| `OMNY_PAYPAL_ENVIRONMENT` | `sandbox` (default) or `live` |

Supply secrets through the host's secret store, never source control. Tenant secrets are AES-256-GCM encrypted, bound
to their tenant, and never returned by a route.

## Webhooks

Completion works without webhooks when the payer comes back. Webhooks cover a payer who does not, slow captures, and
refunds. Add them in the PayPal developer dashboard, at the tenant's own host:

- Tenant account: `https://<tenant host>/api/payments/webhooks/paypal`
- Platform account: `https://<a tenant host>/api/payments/webhooks/paypal/platform`

Events: `CHECKOUT.ORDER.APPROVED`, `PAYMENT.CAPTURE.COMPLETED`, `PAYMENT.CAPTURE.DENIED`,
`PAYMENT.CAPTURE.DECLINED`, `PAYMENT.CAPTURE.REFUNDED`, `PAYMENT.CAPTURE.REVERSED`. Each notification is verified
with PayPal before it is used.

## Test

The emulator follows the parts of PayPal's REST API that the provider uses, so the real provider code runs. Any client
ID starting with `emulator-` works with the secret `emulator-secret`. It can decline a card, lose a response and sign
notifications. It is not PayPal.

```sh
OMNY_TEST_DATABASE="Host=127.0.0.1;Port=5432;Username=postgres;Password=postgres;Database=postgres" \
  dotnet run --project tests/Omny.Core.Payments.Tests
```

To run the same provider contract against the PayPal sandbox, set `PAYPAL_SANDBOX_CLIENT_ID`,
`PAYPAL_SANDBOX_CLIENT_SECRET` and optionally `PAYPAL_SANDBOX_WEBHOOK_ID` from a sandbox REST app. The host needs
`api-m.sandbox.paypal.com`; approving a checkout in a browser also needs `www.sandbox.paypal.com`.
