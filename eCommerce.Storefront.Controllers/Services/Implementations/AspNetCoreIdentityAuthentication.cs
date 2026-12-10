using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using eCommerce.Storefront.Controllers.Models;
using eCommerce.Storefront.Controllers.Services.Interfaces;
using eCommerce.Storefront.Model;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;

namespace eCommerce.Storefront.Controllers.Services.Implementations
{
    public class AspNetCoreIdentityAuthentication(
        SignInManager<IdentityUser> signInManager,
        ILogger<AspNetCoreIdentityAuthentication> logger) : ILocalAuthenticationService
    {
        private readonly SignInManager<IdentityUser> _signInManager = signInManager;
        private readonly ILogger<AspNetCoreIdentityAuthentication> _logger = logger;

        /// <summary>
        /// Identity user claim that records why an address is waiting for
        /// confirmation. It lets the resend flow tell a pending email change apart
        /// from a new registration, so the wrong link type is never emailed.
        /// </summary>
        public const string AccountFlowClaimType = "ecommerce:account-flow";
        public const string EmailChangePendingClaimValue = "email-change-pending";

        // Verifying a real password costs the same whether or not the account
        // exists. Hashing a throwaway value at startup lets the unknown-user
        // branch perform the same work instead of returning noticeably faster
        // (an account-enumeration timing oracle).
        private static readonly string DummyPasswordHash =
            new PasswordHasher<IdentityUser>().HashPassword(new IdentityUser(), Guid.NewGuid().ToString());

        public async Task<User> LoginAsync(string email, string password)
        {
            // Reject oversized credentials before Identity hashes them. PBKDF2 runs
            // over the whole password, so an unbounded value is a cheap CPU burn.
            if (!CredentialInputValidator.IsAcceptableEmailForLookup(email)
                || !CredentialInputValidator.IsAcceptablePasswordForVerification(password))
            {
                _logger.LogWarning("Storefront sign-in refused: credential length is outside the accepted bounds.");

                throw new InvalidOperationException("Sorry we could not log you in. Please try again.");
            }

            var user = new User();
            var identityUser = await _signInManager.UserManager.FindByEmailAsync(email ?? string.Empty);

            if (identityUser is null)
            {
                _signInManager.UserManager.PasswordHasher.VerifyHashedPassword(
                    new IdentityUser(),
                    DummyPasswordHash,
                    password ?? string.Empty);

                _logger.LogWarning("Storefront sign-in failed: unknown account.");

                throw new InvalidOperationException("Sorry we could not log you in. Please try again.");
            }

            if (!(await _signInManager.CheckPasswordSignInAsync(identityUser, password, true)).Succeeded)
            {
                _logger.LogWarning("Storefront sign-in failed for user {UserId}.", identityUser.Id);

                throw new InvalidOperationException("Sorry we could not log you in. Please try again.");
            }

            // CheckPasswordSignInAsync returns Success for a correct password even
            // when the account has 2FA enabled (it merely skips the lockout reset).
            // Issuing a password-only cookie here would silently bypass the second
            // factor, so fail closed until a supported challenge flow exists.
            if (await _signInManager.UserManager.GetTwoFactorEnabledAsync(identityUser))
            {
                _logger.LogWarning("Storefront sign-in refused for user {UserId}: two-factor authentication is enabled.", identityUser.Id);

                throw new InvalidOperationException(
                    "This account requires two-factor authentication, which is not available on this sign-in page.");
            }

            // CheckPasswordSignInAsync already enforces RequireConfirmedEmail through
            // PreSignInCheck/CanSignInAsync. Keep the explicit check only to surface a
            // clearer, actionable message to the customer.
            if (!await _signInManager.UserManager.IsEmailConfirmedAsync(identityUser))
            {
                throw new InvalidOperationException(
                    "Please confirm your email address before signing in. Check your inbox for the confirmation link.");
            }

            user.Id = identityUser.Id;
            // Use the canonical email stored in the Identity store, not the raw login
            // input. The auth-token cookie drives later lookups (GetAuthenticationToken)
            // and the customer profile; echoing raw case variants would silently
            // re-canonicalise the registered address on the next profile save.
            user.Email = identityUser.Email ?? email;
            user.IsAuthenticated = true;
            user.Roles = await _signInManager.UserManager.GetRolesAsync(identityUser);

            _logger.LogInformation("Storefront sign-in succeeded for user {UserId}.", identityUser.Id);

            return user;
        }

        public async Task<bool> ValidatePasswordAsync(string email, string password)
        {
            if (string.IsNullOrWhiteSpace(email) || string.IsNullOrEmpty(password))
            {
                return false;
            }

            if (!CredentialInputValidator.IsAcceptableEmailForLookup(email)
                || !CredentialInputValidator.IsAcceptablePasswordForVerification(password))
            {
                return false;
            }

            var identityUser = await _signInManager.UserManager.FindByEmailAsync(email);

            if (identityUser is null)
            {
                return false;
            }

            // Validate through the sign-in manager with lockout enabled: this is a
            // password-guessing surface (a stolen session can call it repeatedly),
            // so failures must count towards Identity's lockout. CheckPasswordAsync
            // would verify the password without ever incrementing the counter.
            return (await _signInManager.CheckPasswordSignInAsync(identityUser, password, lockoutOnFailure: true)).Succeeded;
        }

        public async Task<User> RegisterUserAsync(string email, string password, bool confirmEmail, IEnumerable<string> roles)
        {
            if (!CredentialInputValidator.IsAcceptableEmail(email)
                || !CredentialInputValidator.IsAcceptablePassword(password))
            {
                throw new InvalidOperationException(
                    $"An email address must be at most {InputLimits.MaxEmailLength} characters and "
                    + $"a password at most {InputLimits.MaxPasswordLength} characters.");
            }

            var user = new User();
            var identityUser = new IdentityUser
            {
                UserName = email ?? string.Empty,
                Email = email ?? string.Empty,
                EmailConfirmed = confirmEmail
            };
            var result = await _signInManager.UserManager.CreateAsync(identityUser, password ?? string.Empty);

            if (result.Succeeded)
            {
                user.Id = identityUser.Id;
                user.Email = email;
                // A user who still has to confirm their email address must not be
                // issued an authentication cookie yet.
                user.IsAuthenticated = confirmEmail;

                // Materialise once: 'roles' may be a lazy sequence and it is
                // enumerated for the assignment and then stored on the result.
                var roleList = roles?.ToList();

                if (roleList is { Count: > 0 })
                {
                    foreach (var role in roleList)
                    {
                        result = await _signInManager.UserManager.AddToRoleAsync(identityUser, role);

                        if (!result.Succeeded)
                        {
                            // The Identity user has already been created. Delete it
                            // before throwing: callers never receive the user object
                            // on this path, so they cannot clean it up themselves.
                            await _signInManager.UserManager.DeleteAsync(identityUser);
                            user.IsAuthenticated = false;

                            var description = result.Errors?.FirstOrDefault()?.Description
                                ?? "There was a problem assigning the requested role.";

                            throw new InvalidOperationException(description);
                        }
                    }

                    user.Roles = roleList;
                }
            }
            else
            {
                var firstError = result.Errors?.FirstOrDefault();

                if (firstError != null)
                {
                    // Identity's duplicate-account error description quotes the email
                    // ("Username 'a@b.c' is already taken."). Echoing it verbatim lets
                    // attackers probe which addresses are registered, so map those codes
                    // to a neutral message that does not confirm the account exists.
                    if (string.Equals(firstError.Code, "DuplicateUserName", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(firstError.Code, "DuplicateEmail", StringComparison.OrdinalIgnoreCase))
                    {
                        // The caller turns this into the same "check your email"
                        // response as a successful registration, so the endpoint is
                        // not an account-enumeration oracle.
                        throw new AccountAlreadyExistsException();
                    }

                    throw new InvalidOperationException(firstError.Description);
                }
                else
                {
                    throw new InvalidOperationException("There was a problem creating your account. Please try again.");
                }
            }

            return user;
        }

        public async Task DeleteUserAsync(string userId)
        {
            var identityUser = await _signInManager.UserManager.FindByIdAsync(userId);
            
            if (identityUser != null)
            {
                await _signInManager.UserManager.DeleteAsync(identityUser);
            }
        }

        public async Task<bool> ConfirmEmailAsync(string userId, string code)
        {
            if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(code))
            {
                return false;
            }

            var identityUser = await _signInManager.UserManager.FindByIdAsync(userId);

            if (identityUser is null)
            {
                return false;
            }

            var result = await _signInManager.UserManager.ConfirmEmailAsync(identityUser, code);

            return result.Succeeded;
        }

        public async Task<bool> ConfirmEmailChangeAsync(string userId, string code)
        {
            if (!await ConfirmEmailAsync(userId, code))
            {
                return false;
            }

            var identityUser = await _signInManager.UserManager.FindByIdAsync(userId);

            if (identityUser is null)
            {
                return true;
            }

            var pendingClaim = (await _signInManager.UserManager.GetClaimsAsync(identityUser))
                .FirstOrDefault(claim =>
                    claim.Type == AccountFlowClaimType
                    && claim.Value == EmailChangePendingClaimValue);

            if (pendingClaim is null)
            {
                return true;
            }

            var result = await _signInManager.UserManager.RemoveClaimAsync(identityUser, pendingClaim);

            if (!result.Succeeded)
            {
                // The address is confirmed; a leftover marker only makes the resend
                // flow email the (still valid) change link again, so do not fail.
                _logger.LogWarning(
                    "Could not clear the pending email-change marker for user {UserId}.",
                    userId);
            }

            return true;
        }

        public async Task<bool> HasPasswordAsync(string userId)
        {
            if (string.IsNullOrWhiteSpace(userId))
            {
                return false;
            }

            var identityUser = await _signInManager.UserManager.FindByIdAsync(userId);

            return identityUser is not null
                && await _signInManager.UserManager.HasPasswordAsync(identityUser);
        }

        /// <summary>
        /// Discards the password chosen at registration so the mailbox owner must
        /// set a new one. Removing the hash (instead of replacing it with a random
        /// value) leaves an explicit, detectable "no password" state that the
        /// resend flow can recover from.
        /// </summary>
        public async Task<bool> RemovePasswordAsync(string userId)
        {
            if (string.IsNullOrWhiteSpace(userId))
            {
                return false;
            }

            var identityUser = await _signInManager.UserManager.FindByIdAsync(userId);

            if (identityUser is null)
            {
                return false;
            }

            if (!await _signInManager.UserManager.HasPasswordAsync(identityUser))
            {
                return true;
            }

            var result = await _signInManager.UserManager.RemovePasswordAsync(identityUser);

            return result.Succeeded;
        }

        public async Task MarkEmailChangePendingAsync(string userId)
        {
            if (string.IsNullOrWhiteSpace(userId))
            {
                throw new ArgumentException("A user id is required.", nameof(userId));
            }

            var identityUser = await _signInManager.UserManager.FindByIdAsync(userId)
                ?? throw new InvalidOperationException($"User {userId} was not found.");

            var claims = await _signInManager.UserManager.GetClaimsAsync(identityUser);

            if (claims.Any(claim =>
                claim.Type == AccountFlowClaimType
                && claim.Value == EmailChangePendingClaimValue))
            {
                return;
            }

            var result = await _signInManager.UserManager.AddClaimAsync(
                identityUser,
                new Claim(AccountFlowClaimType, EmailChangePendingClaimValue));

            if (!result.Succeeded)
            {
                throw new InvalidOperationException(
                    "The pending email-change marker could not be stored.");
            }
        }

        public async Task<bool> IsEmailChangePendingAsync(string userId)
        {
            if (string.IsNullOrWhiteSpace(userId))
            {
                return false;
            }

            var identityUser = await _signInManager.UserManager.FindByIdAsync(userId);

            if (identityUser is null)
            {
                return false;
            }

            var claims = await _signInManager.UserManager.GetClaimsAsync(identityUser);

            return claims.Any(claim =>
                claim.Type == AccountFlowClaimType
                && claim.Value == EmailChangePendingClaimValue);
        }

        public async Task<string> GenerateEmailConfirmationTokenAsync(string userId)
        {
            var identityUser = await _signInManager.UserManager.FindByIdAsync(userId);

            if (identityUser is null)
            {
                return null;
            }

            return await _signInManager.UserManager.GenerateEmailConfirmationTokenAsync(identityUser);
        }

        public async Task<string> GeneratePasswordResetTokenAsync(string userId)
        {
            var identityUser = await _signInManager.UserManager.FindByIdAsync(userId);

            if (identityUser is null)
            {
                return null;
            }

            return await _signInManager.UserManager.GeneratePasswordResetTokenAsync(identityUser);
        }

        public async Task<bool> ResetPasswordAsync(string userId, string code, string password)
        {
            if (string.IsNullOrWhiteSpace(userId)
                || string.IsNullOrWhiteSpace(code)
                || !CredentialInputValidator.IsAcceptablePassword(password))
            {
                return false;
            }

            var identityUser = await _signInManager.UserManager.FindByIdAsync(userId);

            if (identityUser is null)
            {
                return false;
            }

            var result = await _signInManager.UserManager.ResetPasswordAsync(identityUser, code, password);

            return result.Succeeded;
        }
    }
}
