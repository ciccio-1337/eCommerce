# Antiforgery Failure Signal and Mixed-CoolDown Expiry Fixes — 2026-12-18

Follow-up plan for the review of `9863ba0` (`main`, clean working tree).
The previous commit introduced two follow-up issues: the backoffice client's
antiforgery failure heuristic does not match real MVC responses, and the new
10-minute duplicate-registration notice cooldown shares a dictionary whose
cleanup expires entries with the current caller's cooldown.

## Findings

### M-1 (Medium) — Antiforgery failure detection does not match real responses

- **Affected:** `eCommerce.Backoffice.Client/Services/Implementations/AntiforgeryTokenHandler.cs`
  (`IsAntiforgeryFailure`).
- **Scenario:** the handler treats a `400` with a missing or zero
  `Content-Length` as a bodiless antiforgery rejection.
  - Every backoffice controller has `[ApiController]`, so MVC maps an actual
    `AntiforgeryValidationFailedResult` to a JSON `ProblemDetails` response
    with a body. If `Content-Length` is present (for example behind a buffering
    proxy), genuine antiforgery failures are no longer detected and a stale
    cached token is never invalidated.
  - Business `400` responses from controllers (JSON, `BadRequest("...")`,
    `ProblemDetails`) are normally chunked on HTTP/1.1 or sent without a
    `Content-Length` header on HTTP/2. `ContentLength` is therefore `null`,
    `GetValueOrDefault()` returns `0`, and ordinary business rejections still
    invalidate the valid token — the exact behavior the previous change meant
    to remove.
  - The unit tests use `StringContent` (which computes a non-zero length) and a
    bare `HttpResponseMessage` (which is truly empty); neither matches the real
    server response shape.
- **Fix:** make the server signal antiforgery failures explicitly and have the
  client invalidate only on that signal:
  - add a shared response header constant in `eCommerce.Backoffice.Shared`;
  - replace the global `AutoValidateAntiforgeryTokenAttribute` with a custom
    authorization filter that preserves the same safe-method and
    `[IgnoreAntiforgeryToken]` behavior, sets the failure header, and returns
    `AntiforgeryValidationFailedResult`;
  - in `AntiforgeryTokenHandler`, invalidate only when a `400` response carries
    the failure header.
- **Tests:** backoffice handler tests for a `ProblemDetails` body with the
  failure header (invalidates), a business `400` without the header (keeps the
  token, including an unknown-length/chunked body), and existing GET/verb
  coverage; filter tests for invalid tokens, valid requests, safe HTTP methods,
  and `[IgnoreAntiforgeryToken]`.

### L-1 (Low) — Shared throttle cleanup expires longer cooldowns early

- **Affected:** `eCommerce.Storefront.Services/Implementations/AccountActionThrottle.cs`,
  `eCommerce.Storefront.Controllers/Controllers/AccountRegisterController.cs`
  (`ExistingAccountNoticeCooldown`).
- **Scenario:** the duplicate-registration notice now inserts keys with a
  10-minute cooldown into the same `AccountActionThrottle` dictionary used by
  1-minute callers (`ResendConfirmation`, `ForgotPassword`). The cleanup loop
  removes any entry older than the **current caller's** cooldown. Once the
  dictionary exceeds 10,000 keys, a 1-minute cooldown call purges
  `existing-account-notice:*` entries after only one minute instead of ten,
  weakening the anti-mail-bombing cooldown. The cleanup also removes an entry
  even if another thread refreshed it between enumeration and removal.
- **Fix:** store each entry's own expiry timestamp in the dictionary; cleanup
  removes only entries whose stored expiry has passed and only when the value
  is unchanged.
- **Tests:** a throttle test that fills the dictionary over the cleanup
  threshold, triggers cleanup via a 1-millisecond cooldown, and verifies the
  still-active 10-minute key remains blocked.

## Implementation status (2026-12-18)

Implemented in this pass:

- **M-1:** `AntiforgeryProtocol.FailureHeaderName` in
  `eCommerce.Backoffice.Shared`; `AntiforgeryValidationFilter` replaces the
  global auto-validation filter; `AntiforgeryTokenHandler` checks the header;
  covered by `AntiforgeryTokenHandlerTests` and
  `AntiforgeryValidationFilterTests`.
- **L-1:** `AccountActionThrottle` stores per-entry expiry timestamps and
  conditionally removes expired entries; covered by
  `InputValidationTests`.

`dotnet build -c Release` is clean and the full test suite passes.
