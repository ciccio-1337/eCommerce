# Antiforgery Filter Ordering and Throttle Concurrency Fixes — 2026-12-21

Follow-up plan for the review of `4c8ebfa` (`main`, clean working tree).

## Findings

### M-1 (Medium) — Concurrent `TryAcquire` calls can both acquire a key

- **Affected:** `eCommerce.Storefront.Services/Implementations/AccountActionThrottle.cs`
  (`TryAcquire`).
- **Scenario:** `acquired` is set inside the `ConcurrentDictionary.AddOrUpdate`
  delegates. `AddOrUpdate` can invoke a delegate more than once when its
  compare-and-swap loses to another thread. If the retry then observes an
  unexpired entry, it returns the existing entry without clearing `acquired`, so
  more than one concurrent caller receives `true`.
  - Triggered by simultaneous requests for the same key while it is absent or
    just expired, for example concurrent duplicate-registration notices,
    confirmation resends, or forgot-password requests.
  - Defeats the per-address cooldown and can emit multiple emails in one burst.
- **Fix:** replace the captured flag/`AddOrUpdate` call with an explicit
  `TryGetValue` / `TryAdd` / `TryUpdate` loop that returns `true` only for the
  caller whose add or update succeeds.
- **Tests:** a multi-threaded regression test that releases concurrent callers
  against fresh keys and asserts exactly one caller acquires each key, plus
  existing cooldown and cleanup coverage.

### L-1 (Low) — Custom antiforgery filter lost framework ordering/policy behavior

- **Affected:** `eCommerce.Storefront.UI.Web.MVC/Infrastructure/AntiforgeryValidationFilter.cs`.
- **Scenario:** the replaced `AutoValidateAntiforgeryTokenAttribute` uses
  `Order = 1000` and its filter implements `IAntiforgeryPolicy`. The replacement
  uses the default order (`0`) and only implements `IAsyncAuthorizationFilter`.
  - Any MVC authorization/challenge filter with a positive order runs after
    antiforgery validation, so a request that should receive `401`/a redirect can
    instead receive `400` with the failure header.
  - Custom `IAntiforgeryPolicy` implementations are not recognized as policy
    participants.
  - Existing `[Authorize]` endpoints are still handled by endpoint authorization
    middleware before MVC filters, so the impact is currently latent.
- **Fix:** implement `IOrderedFilter` with `Order = 1000` and `IAntiforgeryPolicy`
  on `AntiforgeryValidationFilter`, preserving the safe-method and
  `[IgnoreAntiforgeryToken]` behavior.
- **Tests:** assert the filter implements `IOrderedFilter` and
  `IAntiforgeryPolicy` with order `1000`, while keeping the existing invalid
  token, valid token, safe-method, and ignore-token tests passing.

## Implementation status (2026-12-21)

Implemented in this pass:

- **M-1:** `AccountActionThrottle.TryAcquire` now uses an explicit
  `TryGetValue` / `TryAdd` / `TryUpdate` loop and returns `true` only for the
  caller whose add or update succeeds. Covered by
  `AccountActionThrottle_ConcurrentAttemptsAllowOnlyOneWinner`.
- **L-1:** `AntiforgeryValidationFilter` implements `IOrderedFilter` with
  `Order = 1000` and `IAntiforgeryPolicy`. Covered by
  `Filter_PreservesFrameworkOrderAndPolicyContract`; existing token, safe-method,
  and ignore-token tests continue to pass.

`dotnet test --nologo -v minimal` passes: 251 tests, 0 failures.
