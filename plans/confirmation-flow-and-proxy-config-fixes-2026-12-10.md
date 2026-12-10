# Confirmation Flow and Proxy Config Fixes — 2026-12-10

Remediation plan for the review of `eCommerce` at HEAD `e0b88b1`. The working
tree was clean, `dotnet build -c Release` succeeded, and `dotnet test` passed
(197 tests). Each finding below lists the affected code, the scenario that
triggers it, the fix, and the tests that guard it.

The confirmation-flow findings share one root cause: the account-confirmation
`GET` performed a password rotation, and the recovery state ("confirmed, no
usable password") was neither representable nor reachable through the resend
flow.

## Medium

### M-1 — Confirmation link mutates the password from a GET; an abandoned "set your password" page locks the account out

- **Affected:** `eCommerce.Storefront.Controllers/Controllers/AccountRegisterController.cs`
  (`ConfirmEmail`), `Views/AccountRegister/ConfirmEmail.cshtml`,
  `Views/AccountRegister/SetPassword.cshtml`,
  `Services/Implementations/AspNetCoreIdentityAuthentication.cs`.
- **Scenario:** the confirmation URL is a plain `GET` that confirms the address
  and replaces the password with a random value before rendering the
  set-password form. Mail gateways and link scanners (Defender Safe Links,
  Proofpoint, Barracuda) fetch every URL in a message; the account becomes
  confirmed with a password nobody knows, and the scanner discards the form.
  The customer's later click fails because the password change invalidated the
  stamp-bound confirmation token. `ResendConfirmation` ignores confirmed
  accounts, and the storefront has no forgot-password endpoint, so only a
  backoffice administrator can recover. The same dead end occurs when a user
  opens the link and closes the tab before submitting the form.
- **Fix:** make the confirmation `GET` side-effect free (render a page whose
  button posts the token). The `POST` performs confirmation plus the password
  change in one database transaction. Replace "rotate to a random password"
  with `UserManager.RemovePasswordAsync`: the account is left in an explicit
  "no password" state, which is both unusable by the attacker and detectable.
  `ResendConfirmation` re-sends the confirmation link for confirmed accounts
  that have no password. Add a `GET` resend page and link it from the sign-in
  page so the recovery path is discoverable.
- **Tests:** `GET ConfirmEmail` performs no Identity call; `POST` confirms,
  removes the password, and shows the set-password form; invalid token and
  removal failure render the failure page without touching the password;
  confirmed-without-password resend sends the confirmation link while
  confirmed-with-password resend sends nothing.

### M-2 — Changing the email address silently invalidates the password

- **Affected:** `CustomerController.SendEmailChangeConfirmationAsync`,
  `AccountRegisterController.ConfirmEmail`.
- **Scenario:** the email-change flow reuses the registration confirmation
  endpoint, so confirming a new address also resets the password and shows the
  registration-flavoured "Set your password" page. `EmailChangePending` tells
  the customer to confirm and log on, which is no longer true; abandoning the
  unexpected page produces the lockout from M-1.
- **Fix:** add a dedicated `ConfirmEmailChange` action that only confirms the
  address (GET renders a prompt, POST confirms). Mark the account with an
  `ecommerce:account-flow = email-change-pending` claim when the address is
  changed, clear it on confirmation, and use it so the resend flow sends the
  email-change link (never the registration link) for those accounts.
- **Tests:** the email-change notice links to `ConfirmEmailChange` and marks the
  account; confirming an email change never removes or resets the password;
  resend for a pending email change sends the change link.

### M-3 — Confirmation is committed before the password change

- **Affected:** `AccountRegisterController.ConfirmEmail`.

- **Scenario:** `ConfirmEmailAsync` persists `EmailConfirmed` before the
  password is changed. If the subsequent Identity call fails (changed or
  mismatched data-protection key ring, store update reported as `false`), the
  action reports failure while the account is active with the password chosen
  at registration — the pre-account hijack that double opt-in is meant to stop.
- **Fix:** wrap confirmation, password removal, and token generation in one
  explicit EF Core transaction and roll back on any failure.
- **Tests:** password-removal failure and token-generation failure leave the
  account unconfirmed and never render the set-password form.

### M-4 — Forwarded-header configuration fails open on an unparsable entry

- **Affected:** `Program.cs` (forwarded-header block),
  `eCommerce.Storefront.UI.Web.MVC/Infrastructure/SecurityConfiguration.cs`.
- **Scenario:** as soon as at least one `ReverseProxy:KnownProxies` /
  `KnownNetworks` entry exists, startup clears the framework's loopback
  defaults; entries that fail `IPAddress.TryParse` / `IPNetwork.TryParse` are
  silently dropped. If all entries fail to parse (for example a CIDR in
  `KnownProxies` or a hostname such as `proxy.internal`), both lists are empty
  and `ForwardedHeadersMiddleware` trusts `X-Forwarded-For` from any client.
  Every per-IP rate limit then keys on a client-controlled value and is
  bypassed by rotating the header.
- **Fix:** parse the configured entries at startup and throw on any unparsable
  value; only replace the framework defaults with parsed, validated entries.
- **Tests:** valid IP/CIDR entries parse; a CIDR in `KnownProxies`, a hostname,
  and garbage in `KnownNetworks` each throw; whitespace entries are ignored.

## Low

### L-1 — A security test asserts a compile-time constant

- **Affected:** `eCommerce.Storefront.Tests/Infrastructure/SecurityConfigurationTests.cs`
  (`AdminCookie_IsSecurePrefixedAndScopedToApi`).
- **Scenario:** the test compares the `const` cookie name with `"__Secure-"`, so
  it can never fail and cannot catch a regression to an insecure cookie.
- **Fix:** move the admin cookie configuration into a testable
  `SecurityConfiguration.ConfigureAdminCookie` method used by `BootStrapper`,
  and assert the configured options for production and development.
- **Tests:** production name is `__Secure-`-prefixed, path is `/api`, `HttpOnly`,
  `SameSite=Strict`, `SecurePolicy=Always`; development uses the plain name and
  `SameAsRequest`.

## Implementation notes

- No database migration is required; the pending-email-change marker is an
  Identity user claim (`AspNetUserClaims`).
- Registration and email-change links keep carrying the token in the query
  string; `Referrer-Policy: no-referrer` covers the new action too.
- The set-password token still travels in the hidden form field, so the POST
  remains antiforgery-protected by the global filter.
- Behaviour changes for operators: confirmation now requires one explicit
  button click, and accounts that never complete password setup can recover
  through the resend form instead of requiring an administrator.
