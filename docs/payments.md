# Subscription payments

`Omny.Core.Payments` sells one subscription price through a payment provider's own pages. `IPaymentProvider` is the
whole contract: start a checkout, open the buyer's portal, and read a signed webhook as a `SubscriptionEvent`. ASP.NET
Core hosts have it registered. The application maps the routes, decides who may buy, and stores the state.

A browser returning from checkout proves nothing. Change state only from `ReadNotification`, refuse a notification that
is not authentic, and ignore an event older than the one already applied.

| Variable | Purpose |
| --- | --- |
| `OMNY_PAYMENTS_PROVIDER` | `stripe` (default, and the only one so far) |
| `OMNY_PAYMENTS_TAX_PERCENT` | One tax rate for new subscriptions. Empty or `0` means none |
| `OMNY_PAYMENTS_TAX_INCLUSIVE` | `true` (default) when the price contains the tax, `false` to add it |
| `OMNY_PAYMENTS_TAX_NAME` | Shown on invoices. `tax` by default |
| `OMNY_STRIPE_SECRET_KEY` | A secret or restricted key |
| `OMNY_STRIPE_WEBHOOK_SECRET` | The webhook's signing secret |
| `OMNY_STRIPE_PRICE_ID` | A recurring price |
| `OMNY_STRIPE_API_URL` | Only for a stand-in during tests |

The tax rate is the same for every buyer. It is not worked out from where they are, and a changed rate applies to
subscriptions created afterwards. With Stripe, the matching tax rate is found or created, so a restricted key needs to
read and write tax rates.

Adding a provider means another `IPaymentProvider` and a case in `PaymentProviders`.
