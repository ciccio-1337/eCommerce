using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using eCommerce.Storefront.Services.Interfaces;

namespace eCommerce.Storefront.Services.Implementations
{
    /// <summary>
    /// In-memory, process-local cooldown. A multi-instance deployment should
    /// replace this with a shared store (for example Redis) so the cooldown is
    /// global; the interface keeps that swap local.
    /// </summary>
    public sealed class AccountActionThrottle : IAccountActionThrottle
    {
        private const int CleanupThreshold = 10_000;

        private readonly ConcurrentDictionary<string, Entry> _lastAttempts =
            new(StringComparer.OrdinalIgnoreCase);

        public bool TryAcquire(string accountKey, TimeSpan cooldown)
        {
            if (string.IsNullOrWhiteSpace(accountKey))
            {
                return false;
            }

            var now = DateTimeOffset.UtcNow;
            var expiresAt = now + cooldown;
            var newEntry = new Entry(expiresAt);
            var acquired = false;

            while (true)
            {
                if (_lastAttempts.TryGetValue(accountKey, out var existing))
                {
                    if (existing.ExpiresAt > now)
                    {
                        break;
                    }

                    if (_lastAttempts.TryUpdate(accountKey, newEntry, existing))
                    {
                        acquired = true;
                        break;
                    }
                }
                else if (_lastAttempts.TryAdd(accountKey, newEntry))
                {
                    acquired = true;
                    break;
                }
            }

            // Bound the dictionary so an attacker cannot grow it without limit by
            // cycling addresses. Each entry carries its own expiry so a short
            // cooldown caller cannot purge an entry that is still inside a longer
            // cooldown. Remove only if the value is unchanged to avoid dropping an
            // entry another thread refreshed between enumeration and removal.
            if (_lastAttempts.Count > CleanupThreshold)
            {
                foreach (var entry in _lastAttempts)
                {
                    if (entry.Value.ExpiresAt <= now)
                    {
                        ((ICollection<KeyValuePair<string, Entry>>)_lastAttempts).Remove(entry);
                    }
                }
            }

            return acquired;
        }

        private readonly record struct Entry(DateTimeOffset ExpiresAt);
    }
}
