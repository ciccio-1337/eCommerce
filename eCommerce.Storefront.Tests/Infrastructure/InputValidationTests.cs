using System;
using System.Threading;
using eCommerce.Storefront.Controllers.Models;
using eCommerce.Storefront.Model;
using eCommerce.Storefront.Services.Implementations;
using eCommerce.Storefront.Services.Interfaces;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace eCommerce.Storefront.Tests.Infrastructure
{
    [TestClass]
    public class InputValidationTests
    {
        [TestMethod]
        public void CredentialInputValidator_RejectsOverlongEmail()
        {
            Assert.IsFalse(CredentialInputValidator.IsAcceptableEmail(
                new string('a', InputLimits.MaxEmailLength + 1) + "@example.com"));
        }

        [TestMethod]
        public void CredentialInputValidator_RejectsOverlongPassword()
        {
            Assert.IsFalse(CredentialInputValidator.IsAcceptablePassword(
                new string('a', InputLimits.MaxPasswordLength + 1)));
        }

        [TestMethod]
        public void CredentialInputValidator_AcceptsValuesAtTheLimit()
        {
            Assert.IsTrue(CredentialInputValidator.IsAcceptablePassword(
                new string('a', InputLimits.MaxPasswordLength)));
            Assert.IsTrue(CredentialInputValidator.IsAcceptableName(
                new string('a', InputLimits.MaxNameLength)));
        }

        [TestMethod]
        public void CredentialInputValidator_ValidateRegistration_ReturnsMessageForOverlongPassword()
        {
            var message = CredentialInputValidator.ValidateRegistration(
                "user@example.com",
                new string('a', InputLimits.MaxPasswordLength + 1),
                "First",
                "Last");

            Assert.IsNotNull(message);
        }

        [TestMethod]
        public void CredentialInputValidator_ValidateRegistration_ReturnsNullForValidValues()
        {
            var message = CredentialInputValidator.ValidateRegistration(
                "user@example.com",
                "StrongPassword123!",
                "First",
                "Last");

            Assert.IsNull(message);
        }

        [TestMethod]
        public void AccountActionThrottle_BlocksSecondAttemptWithinCooldown()
        {
            IAccountActionThrottle throttle = new AccountActionThrottle();

            Assert.IsTrue(throttle.TryAcquire("user@example.com", TimeSpan.FromMinutes(1)));
            Assert.IsFalse(throttle.TryAcquire("user@example.com", TimeSpan.FromMinutes(1)));
            Assert.IsTrue(throttle.TryAcquire("other@example.com", TimeSpan.FromMinutes(1)));
        }

        [TestMethod]
        public void AccountActionThrottle_AllowsAttemptAfterCooldown()
        {
            IAccountActionThrottle throttle = new AccountActionThrottle();

            Assert.IsTrue(throttle.TryAcquire("user@example.com", TimeSpan.Zero));
            Assert.IsTrue(throttle.TryAcquire("user@example.com", TimeSpan.Zero));
        }

        [TestMethod]
        public void AccountActionThrottle_CleanupKeepsEntriesWithLongerCooldown()
        {
            IAccountActionThrottle throttle = new AccountActionThrottle();
            const string longKey = "existing-account-notice:user@example.com";

            Assert.IsTrue(throttle.TryAcquire(longKey, TimeSpan.FromMinutes(10)));
            Thread.Sleep(25);

            // Fill past the cleanup threshold with equal-cooldown entries. The
            // cleanup triggered on the last fill keeps the still-active entry.
            for (var i = 0; i < 10_000; i++)
            {
                Assert.IsTrue(throttle.TryAcquire($"fill-{i}@example.com", TimeSpan.FromMinutes(10)));
            }

            // A short-cooldown caller triggers cleanup. It must not use its own
            // cooldown to expire the still-active ten-minute entry.
            Assert.IsTrue(throttle.TryAcquire("short-trigger@example.com", TimeSpan.FromMilliseconds(1)));
            Assert.IsFalse(throttle.TryAcquire(longKey, TimeSpan.FromMinutes(10)));
        }

        [TestMethod]
        public void AccountActionThrottle_ConcurrentAttemptsAllowOnlyOneWinner()
        {
            const int workerCount = 16;
            const int rounds = 20;
            var throttle = new AccountActionThrottle();

            for (var round = 0; round < rounds; round++)
            {
                var key = $"concurrent-{round}@example.com";
                using var gate = new ManualResetEventSlim(false);
                using var ready = new CountdownEvent(workerCount);
                var winners = 0;
                var threads = new Thread[workerCount];

                for (var i = 0; i < workerCount; i++)
                {
                    threads[i] = new Thread(() =>
                    {
                        ready.Signal();
                        gate.Wait();

                        if (throttle.TryAcquire(key, TimeSpan.FromMinutes(1)))
                        {
                            Interlocked.Increment(ref winners);
                        }
                    });

                    threads[i].Start();
                }

                ready.Wait();
                gate.Set();

                foreach (var thread in threads)
                {
                    thread.Join();
                }

                Assert.AreEqual(1, winners, $"Round {round} should have exactly one winner.");
            }
        }

        [TestMethod]
        public void AccountActionThrottle_RejectsBlankKey()
        {
            IAccountActionThrottle throttle = new AccountActionThrottle();

            Assert.IsFalse(throttle.TryAcquire("   ", TimeSpan.FromMinutes(1)));
        }
    }
}
