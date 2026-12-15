# Mail Abuse, Deletion Invariants and Client Fixes — 2026-12-15

Follow-up plan for the full-repository review of `eCommerce` at `main` (clean
working tree). Before this pass `dotnet build -c Release` was clean and
`dotnet test` passed 224 tests. Each item lists the affected code, the scenario
that triggers it, the fix, and the tests that guard it.

## Low

### L-1 — The duplicate-registration notice has no per-address cooldown

- **Affected:** `eCommerce.Storefront.Controllers/Controllers/AccountRegisterController.cs`
  (`Register`, `TryNotifyExistingAccountAsync`).
- **Scenario:** every registration attempt for an address that already exists
  sends a full "somebody tried to create an account with this email address"
  message to that address. The only control is the `registration` rate-limit
  policy in `Program.cs`, which is 5 requests per 10 minutes **per source IP**.
  A single address (or a handful) can therefore deliver an unbounded stream of
  messages to a chosen victim, and the notice is indistinguishable from a
  legitimate one. The sibling `ResendConfirmation` flow already throttles per
  address via `IAccountActionThrottle`; this path did not.
- **Fix:** acquire the account-action throttle before sending the notice and stay
  silent when the cooldown is active. The key is namespaced
  (`existing-account-notice:<normalized address>`, 10-minute cooldown) so an
  attacker-triggered notice cannot consume the cooldown the address owner needs
  for their own resend confirmation. The HTTP response is unchanged (still the
  neutral "check your email" page), so nothing becomes observable to the caller.
- **Tests:** `AccountRegisterControllerTests` — the first duplicate
  registration sends exactly one notice; a second attempt inside the cooldown
  sends nothing; the throttle is acquired with the namespaced key and the
  10-minute cooldown.

### L-2 — Deleting a customer with orders leaves the order rows unsavable

- **Affected:** `eCommerce.Backoffice.Server/Controllers/AccountsController.cs`
  (`DeleteAccount`), `eCommerce.Backoffice.Server/AccountAnonymizer.cs`,
  `eCommerce.Storefront.Model/Orders/Order.cs` (`Validate`),
  `Mapping/OrderConfiguration.cs`.
- **Scenario:** on the order-preserving delete path the controller removes the
  customer's delivery addresses before anonymising the row. `Order.DeliveryAddress`
  is an optional relationship, so EF nulls `Orders.DeliveryAddressId` instead of
  failing, but `Order.Validate` still requires a delivery address. Every
  historical order of a deleted customer is therefore permanently invalid:
  today nothing re-saves such an order, so nothing throws, but the first code
  path that loads and saves one (an admin "mark shipped", an invoice or address
  report, a backoffice entity edit) raises `EntityBaseIsInvalidException` on
  data that cannot be repaired. The model invariant and the delete path
  disagreed and no test covered the combination.
- **Fix:** require the delivery address only while the order has not been
  persisted (`Id == 0`), which is exactly the window in which checkout creates
  it (`OrderService.CreateOrderAsync` validates the new order before it is
  stored). A stored order is financial history; its address may legitimately be
  removed for data-protection reasons, so it must remain loadable and savable.
- **Tests:** `OrderSpecs` — a new order without a delivery address is rejected;
  a persisted order without a delivery address validates. A DB-backed
  `AccountsController` test exercises the real `DeleteAccount` path (SQLite +
  mocked Identity) and asserts the order survives, the address row is gone, and
  the reloaded order still validates.

## Minor

### L-3 — Basket creation writes the caller's email back onto the customer

- **Affected:** `eCommerce.Storefront.Services/Implementations/BasketService.cs`
  (`CreateBasketAsync`, `customer.Email = basketRequest.CustomerEmail;`).
- **Scenario:** `CustomerRepository.FindByAsync` has just populated `Email` from
  the Identity user, which is the canonical value. The assignment replaces it
  with the raw request value. `CustomerConfiguration` ignores `Email`, so
  nothing is persisted today — but the value used for
  `customer.ThrowExceptionIfInvalid()` and returned by callers no longer matches
  the account, and the line silently becomes a data bug the day `Email` is
  mapped.
- **Fix:** drop the assignment and let the repository-provided email stand.
- **Tests:** `BasketServiceTests` — creating a basket with a differently-cased
  address leaves the customer's canonical email untouched.

### L-4 — The backoffice client invalidates the antiforgery token on every 400

- **Affected:** `eCommerce.Backoffice.Client/Services/Implementations/AntiforgeryTokenHandler.cs`,
  `AntiforgeryTokenProvider.cs`, `Program.cs`.
- **Scenario:** the handler calls `Invalidate()` for any `400`, including
  business rejections (deleting the last administrator, a wrong step-up
  password, a `DbUpdateException` mapped to `BadRequest`). A frame that returns
  a legitimate `400` therefore throws away a valid token and pays an extra token
  round trip before its next mutation, and a genuine token failure cannot be
  distinguished from a validation failure.
- **Fix:** only treat a *bodiless* `400` as an antiforgery rejection — MVC
  answers a failed antiforgery check with `AntiforgeryValidationFailedResult`,
  which carries no body, while the controllers' business `400`s all carry one.
  Introduce `IAntiforgeryTokenSource` so the handler depends on the token
  contract (and can be tested with a stub), and register the provider as its
  implementation.
- **Tests:** `AntiforgeryTokenHandlerTests` — bodiless 400 invalidates; 400 with
  a JSON body does not; 200/401 do not; GET carries no token; POST/PUT/DELETE
  carry the token.

### L-5 — A paid order can produce no confirmation email and no log entry

- **Affected:** `eCommerce.Storefront.Services/Implementations/OrderService.cs`
  (`SendOrderConfirmationEmailAsync`).
- **Scenario:** the method returns silently when the SMTP password is not
  configured. A deployment that pays orders but leaves
  `MailSettings:Smtp:Network:Password` empty (or misspells the legacy key) never
  sends a confirmation and never records why — every other failure in that
  method is logged.
- **Fix:** log a warning naming the order before returning.
- **Tests:** `OrderServiceTests` — a paid order without an SMTP password sends
  nothing and logs one warning; with a password configured the confirmation is
  sent and no warning is logged.

## Implementation status (2026-12-15)

All findings above are implemented and covered by the test suite.
`dotnet build -c Release` is clean and `dotnet test` passes (240 tests).

- **L-1:** `ExistingAccountNoticeCooldown` (10 minutes) and
  `IAccountActionThrottle` keyed on `existing-account-notice:<address>`; covered
  by `AccountRegisterControllerTests`.
- **L-2:** `Order.Validate` requires a delivery address only for unpersisted
  orders; covered by `OrderSpecs` and `AccountsControllerDeletionTests`.
- **L-3:** the redundant assignment is gone; covered by `BasketServiceTests`.
- **L-4:** `IAntiforgeryTokenSource` + bodiless-`400` detection; covered by
  `AntiforgeryTokenHandlerTests`.
- **L-5:** the skipped confirmation is logged; covered by `OrderServiceTests`.
