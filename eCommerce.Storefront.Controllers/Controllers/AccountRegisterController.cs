using System;
using System.Threading.Tasks;
using eCommerce.Storefront.Controllers.ActionArguments;
using eCommerce.Storefront.Controllers.ViewModels.Account;
using eCommerce.Storefront.Services.Interfaces;
using eCommerce.Storefront.Services.Messaging.CustomerService;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using eCommerce.Storefront.Controllers.Services.Interfaces;
using eCommerce.Storefront.Model;
using eCommerce.Storefront.Controllers.Models;
using eCommerce.Storefront.Repository.EntityFrameworkCore;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace eCommerce.Storefront.Controllers.Controllers
{
    [AllowAnonymous]
    public class AccountRegisterController(ILocalAuthenticationService authenticationService,
        ICustomerService customerService,
        ICookieAuthentication cookieAuthentication,
        IActionArguments actionArguments,
        IEmailService emailService,
        IConfiguration configuration,
        IWebHostEnvironment environment,
        ILogger<AccountRegisterController> logger,
        ShopDataContext shopDataContext,
        ILookupNormalizer lookupNormalizer,
        IAccountActionThrottle accountActionThrottle) : BaseAccountController(authenticationService,
            customerService,
            cookieAuthentication,
            actionArguments)
    {
        private readonly IEmailService _emailService = emailService;
        private readonly IConfiguration _configuration = configuration;
        private readonly IWebHostEnvironment _environment = environment;
        private readonly ILogger<AccountRegisterController> _logger = logger;
        private readonly ShopDataContext _shopDataContext = shopDataContext;
        private readonly ILookupNormalizer _lookupNormalizer = lookupNormalizer;
        private readonly IAccountActionThrottle _accountActionThrottle = accountActionThrottle;

        // A resend is expensive (mail transport + token generation) and is a
        // mail-bombing primitive when the same address is targeted repeatedly.
        private static readonly TimeSpan ResendCooldown = TimeSpan.FromMinutes(1);

        // Same reasoning for the notice sent when somebody tries to register an
        // address that already has an account. The IP rate limit does not help a
        // distributed attacker, so the target address is throttled as well. The key
        // is namespaced so a notice triggered by an attacker cannot consume the
        // cooldown the address owner needs for their own resend confirmation.
        private static readonly TimeSpan ExistingAccountNoticeCooldown = TimeSpan.FromMinutes(10);
        private const string ExistingAccountNoticeKeyPrefix = "existing-account-notice:";

        public IActionResult Register()
        {
            var accountView = InitializeAccountViewWithIssue(false, string.Empty);

            return View(accountView);
        }

        [HttpPost]
        [EnableRateLimiting("registration")]
        [RequestSizeLimit(32 * 1024)]
        public async Task<IActionResult> Register(string password, string email, string firstName, string secondName, string returnUrl)
        {
            var validationMessage = CredentialInputValidator.ValidateRegistration(email, password, firstName, secondName);

            if (validationMessage != null)
            {
                return RegistrationFailed(email, firstName, secondName, returnUrl, validationMessage);
            }

            await using var transaction = await _shopDataContext.Database.BeginTransactionAsync();

            User user = null;

            try
            {
                // The account stays unconfirmed until the customer proves ownership
                // of the address by following the emailed link.
                user = await _authenticationService.RegisterUserAsync(email, password, false, ["Customer"]);
            }
            catch (AccountAlreadyExistsException)
            {
                await SafeRollbackAsync();

                // Respond exactly like a successful registration. The existing
                // address owner gets a best-effort notice; the caller learns
                // nothing about whether the account exists.
                await TryNotifyExistingAccountAsync(email);

                ViewData["Title"] = "Check your email";
                ViewData["Email"] = email;

                return View("RegistrationPending");
            }
            catch (InvalidOperationException ex)
            {
                await SafeRollbackAsync();

                return RegistrationFailed(email, firstName, secondName, returnUrl, ex.Message);
            }
            catch (Exception ex)
            {
                await SafeRollbackAsync();
                _logger.LogError(ex, "An error occurred while creating a new account.");

                await TryDeleteUserAsync(user);

                throw;
            }

            if (user is null)
            {
                await SafeRollbackAsync();

                return RegistrationFailed(
                    email,
                    firstName,
                    secondName,
                    returnUrl,
                    "Sorry we could not create your account. Please try again.");
            }

            try
            {
                await _customerService.CreateCustomerAsync(new CreateCustomerRequest
                {
                    UserId = user.Id,
                    Email = email,
                    FirstName = firstName,
                    SecondName = secondName
                });

                await _shopDataContext.Database.CommitTransactionAsync();
            }
            catch (EntityBaseIsInvalidException ex)
            {
                await SafeRollbackAsync();
                await TryDeleteUserAsync(user);

                return RegistrationFailed(email, firstName, secondName, returnUrl, ex.Message);
            }
            catch (Exception ex)
            {
                await SafeRollbackAsync();
                _logger.LogError(ex, "An error occurred while creating the customer profile for user {UserId}.", user.Id);

                await TryDeleteUserAsync(user);

                throw;
            }

            try
            {
                await SendConfirmationEmailAsync(user.Id, email, forEmailChange: false);
            }
            catch (Exception ex)
            {
                // The account exists and is valid; a mail-transport failure must not
                // roll it back. Surface the pending state so the customer can retry
                // once the mail configuration is fixed.
                _logger.LogError(ex, "Failed to send the confirmation email for user {UserId}.", user.Id);
            }

            ViewData["Title"] = "Check your email";
            ViewData["Email"] = email;

            return View("RegistrationPending");
        }

        /// <summary>
        /// Renders the confirmation prompt. Mail scanners and link prefetchers fetch
        /// every URL in a message, so this GET must not change the account: the
        /// button posts the same token to <see cref="ConfirmEmailPost"/>.
        /// </summary>
        [HttpGet]
        [EnableRateLimiting("auth")]
        public IActionResult ConfirmEmail(string userId, string code)
        {
            if (!IsAcceptableConfirmationRequest(userId, code))
            {
                return ConfirmationFailed();
            }

            ViewData["Title"] = "Confirm your email";
            ViewData["UserId"] = userId;
            ViewData["Code"] = code;

            return View();
        }

        /// <summary>
        /// Completes the double opt-in: confirms the address, discards the password
        /// chosen at registration, and issues the token for the set-password form.
        /// The writes share one transaction so a partial failure never leaves a
        /// confirmed account holding the attacker-chosen registration password.
        /// </summary>
        [HttpPost]
        [EnableRateLimiting("auth")]
        [RequestSizeLimit(16 * 1024)]
        public async Task<IActionResult> ConfirmEmailPost(string userId, string code)
        {
            if (!IsAcceptableConfirmationRequest(userId, code))
            {
                return ConfirmationFailed();
            }

            var user = await _shopDataContext.Users.AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == userId);

            if (user == null)
            {
                return ConfirmationFailed();
            }

            await using var transaction = await _shopDataContext.Database.BeginTransactionAsync();

            if (!await _authenticationService.ConfirmEmailAsync(userId, code))
            {
                await SafeRollbackAsync();

                return ConfirmationFailed();
            }

            // Double opt-in: the password chosen at registration is discarded. Only
            // the mailbox owner can reach this point, so they choose the real one.
            // Removing the hash (rather than replacing it with a random value) leaves
            // an explicit "no password" state the resend flow can recover from.
            if (!await _authenticationService.RemovePasswordAsync(userId))
            {
                await SafeRollbackAsync();

                return ConfirmationFailed();
            }

            var setPasswordCode = await _authenticationService.GeneratePasswordResetTokenAsync(userId);

            if (string.IsNullOrWhiteSpace(setPasswordCode))
            {
                await SafeRollbackAsync();

                return ConfirmationFailed();
            }

            await transaction.CommitAsync();

            ViewData["Title"] = "Set your password";
            ViewData["Email"] = user.Email;
            ViewData["UserId"] = userId;
            ViewData["ResetToken"] = setPasswordCode;

            return View("SetPassword");
        }

        /// <summary>
        /// Renders the prompt for an email-change confirmation. Kept separate from
        /// <see cref="ConfirmEmail"/> because confirming a new address must not
        /// touch the password the customer already uses.
        /// </summary>
        [HttpGet]
        [EnableRateLimiting("auth")]
        public IActionResult ConfirmEmailChange(string userId, string code)
        {
            if (!IsAcceptableConfirmationRequest(userId, code))
            {
                return ConfirmationFailed();
            }

            ViewData["Title"] = "Confirm your new email";
            ViewData["UserId"] = userId;
            ViewData["Code"] = code;

            return View();
        }

        [HttpPost]
        [EnableRateLimiting("auth")]
        [RequestSizeLimit(16 * 1024)]
        public async Task<IActionResult> ConfirmEmailChangePost(string userId, string code)
        {
            if (!IsAcceptableConfirmationRequest(userId, code))
            {
                return ConfirmationFailed();
            }

            if (!await _authenticationService.ConfirmEmailChangeAsync(userId, code))
            {
                return ConfirmationFailed();
            }

            ViewData["Title"] = "Email confirmed";
            ViewData["Message"] = "Your email address is confirmed and your account is active again.";

            return View("EmailConfirmed");
        }

        [HttpPost]
        [EnableRateLimiting("auth")]
        [RequestSizeLimit(16 * 1024)]
        public async Task<IActionResult> SetPassword(string userId, string code, string password, string confirmPassword)
        {
            if (!CredentialInputValidator.IsAcceptablePassword(password)
                || !string.Equals(password, confirmPassword, StringComparison.Ordinal))
            {
                ViewData["Title"] = "Set your password";
                ViewData["IssueMessage"] = "Choose a password of at most 128 characters and confirm it.";
                ViewData["ResetToken"] = code;
                ViewData["UserId"] = userId;

                return View("SetPassword");
            }

            var reset = await _authenticationService.ResetPasswordAsync(userId, code, password);

            if (!reset)
            {
                ViewData["Title"] = "Set your password";
                ViewData["IssueMessage"] = "The password could not be set. The link may have expired; request a new confirmation email.";
                ViewData["ResetToken"] = code;
                ViewData["UserId"] = userId;

                return View("SetPassword");
            }

            ViewData["Title"] = "Password set";
            ViewData["Message"] = "Your password has been set and your email address is confirmed.";

            return View("EmailConfirmed");
        }

        [HttpGet]
        public IActionResult ResendConfirmation()
        {
            ViewData["Title"] = "Resend confirmation email";

            return View();
        }

        [HttpPost]
        [EnableRateLimiting("registration")]
        [RequestSizeLimit(16 * 1024)]
        public async Task<IActionResult> ResendConfirmation(string email)
        {
            // The response is deliberately identical whether the address exists, is
            // already confirmed, or the mail transport fails: this endpoint must not
            // become an account-enumeration oracle.
            ViewData["Title"] = "Check your email";
            ViewData["Email"] = email;
            ViewData["ResendMessage"] =
                "If the address belongs to an account that is not confirmed yet, a new confirmation link has been sent.";

            if (string.IsNullOrWhiteSpace(email))
            {
                return View("RegistrationPending");
            }

            // Reuse the same normaliser Identity applied when the user was created;
            // ToUpperInvariant only matches the default implementation and silently
            // stops resolving addresses if a custom normaliser is configured.
            var normalizedEmail = _lookupNormalizer.NormalizeEmail(email) ?? string.Empty;
            var user = await _shopDataContext.Users.AsNoTracking()
                .FirstOrDefaultAsync(u => u.NormalizedEmail == normalizedEmail);

            if (user == null)
            {
                return View("RegistrationPending");
            }

            // A pending email change must always receive the change link; sending the
            // registration link would discard the password the customer already uses.
            var emailChangePending = await _authenticationService.IsEmailChangePendingAsync(user.Id);

            // Confirmed accounts normally have nothing to resend. The exception is an
            // account whose set-password step was abandoned: it has no password, so a
            // fresh confirmation link is the only way back in without an administrator.
            var registrationConfirmationPending = !user.EmailConfirmed
                || !await _authenticationService.HasPasswordAsync(user.Id);

            if (!emailChangePending && !registrationConfirmationPending)
            {
                return View("RegistrationPending");
            }

            // Per-address cooldown: the IP rate limiter cannot stop a distributed
            // attacker from mail-bombing one inbox. The response stays neutral.
            if (!_accountActionThrottle.TryAcquire(normalizedEmail, ResendCooldown))
            {
                return View("RegistrationPending");
            }

            try
            {
                await SendConfirmationEmailAsync(user.Id, user.Email ?? email, emailChangePending);
            }
            catch (Exception ex)
            {
                // Log only: the caller gets the neutral message above.
                _logger.LogError(ex, "Failed to resend the confirmation email for user {UserId}.", user.Id);
            }

            return View("RegistrationPending");
        }

        /// <summary>
        /// Warns the owner of an already-registered address that somebody tried to
        /// register it. Best effort: a mail failure must not change the neutral
        /// response returned to the caller.
        /// </summary>
        private async Task TryNotifyExistingAccountAsync(string email)
        {
            try
            {
                var normalizedEmail = _lookupNormalizer.NormalizeEmail(email) ?? string.Empty;
                var user = await _shopDataContext.Users.AsNoTracking()
                    .FirstOrDefaultAsync(u => u.NormalizedEmail == normalizedEmail);

                if (user == null || string.IsNullOrWhiteSpace(user.Email))
                {
                    return;
                }

                // One notice per address per cooldown: without this a targeted
                // address can be mail-bombed by rotating source IPs.
                if (!_accountActionThrottle.TryAcquire(
                        ExistingAccountNoticeKeyPrefix + normalizedEmail,
                        ExistingAccountNoticeCooldown))
                {
                    return;
                }

                var from = _configuration["MailSettings:Smtp:Network:UserName"]
                    ?? _configuration["MailSettingsSmtpNetworkUserName"]
                    ?? string.Empty;

                await _emailService.SendMailAsync(
                    from,
                    user.Email,
                    "Registration attempt for your address",
                    "Somebody tried to create an account with this email address. "
                    + "If it was you, sign in or reset your password. If it was not, no action is required.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send the existing-account notice.");
            }
        }

        private async Task SendConfirmationEmailAsync(string userId, string email, bool forEmailChange)
        {
            var code = await _authenticationService.GenerateEmailConfirmationTokenAsync(userId);

            if (string.IsNullOrWhiteSpace(code))
            {
                throw new InvalidOperationException("Could not generate an email confirmation token.");
            }

            // Build the URL explicitly instead of using Url.Action: the link must be
            // stable in unit tests and must never depend on the request host.
            var action = forEmailChange ? nameof(ConfirmEmailChange) : nameof(ConfirmEmail);
            var relativeUrl = $"/AccountRegister/{action}?userId={Uri.EscapeDataString(userId)}&code={Uri.EscapeDataString(code)}";
            var confirmationUrl = BuildPublicUrl(relativeUrl);

            var from = _configuration["MailSettings:Smtp:Network:UserName"]
                ?? _configuration["MailSettingsSmtpNetworkUserName"]
                ?? string.Empty;

            var subject = forEmailChange ? "Confirm your new email address" : "Confirm your email address";
            var body = forEmailChange
                ? $"You asked to change the email address on your account. Confirm it by opening this link: {confirmationUrl}"
                : $"Welcome! Please confirm your account by opening this link: {confirmationUrl}";

            await _emailService.SendMailAsync(from, email, subject, body);
        }

        /// <summary>
        /// Bounds the token query string before it reaches Identity. The user id is
        /// the Identity key size; the token is a data-protection payload that is
        /// never legitimately close to this large.
        /// </summary>
        private static bool IsAcceptableConfirmationRequest(string userId, string code)
        {
            return !string.IsNullOrWhiteSpace(userId)
                && userId.Length <= 450
                && !string.IsNullOrWhiteSpace(code)
                && code.Length <= 2048;
        }

        private IActionResult ConfirmationFailed()
        {
            ViewData["Title"] = "Confirmation failed";

            return View("ConfirmationFailed");
        }

        /// <summary>
        /// Builds an absolute URL from the configured public base address instead
        /// of trusting the request Host header. Outside Development the setting is
        /// mandatory (Program.cs also validates it at startup).
        /// </summary>
        private string BuildPublicUrl(string relativePath)
        {
            var configuredBaseUrl = _configuration["App:PublicBaseUrl"];

            if (string.IsNullOrWhiteSpace(configuredBaseUrl))
            {
                if (!_environment.IsDevelopment())
                {
                    throw new InvalidOperationException(
                        "App:PublicBaseUrl must be configured in non-development environments.");
                }

                configuredBaseUrl = $"{Request.Scheme}://{Request.Host}";
            }

            return $"{configuredBaseUrl.TrimEnd('/')}/{relativePath?.TrimStart('/')}";
        }

        private IActionResult RegistrationFailed(
            string email,
            string firstName,
            string secondName,
            string returnUrl,
            string message)
        {
            var accountView = InitializeAccountViewWithIssue(true, message);

            ViewData[FormDataKeys.Email.ToString()] = email;
            ViewData[FormDataKeys.FirstName.ToString()] = firstName;
            ViewData[FormDataKeys.SecondName.ToString()] = secondName;
            ViewData["ReturnUrl"] = returnUrl;

            return View("Register", accountView);
        }

        private async Task TryDeleteUserAsync(User user)
        {
            if (user is null || string.IsNullOrWhiteSpace(user.Id))
            {
                return;
            }

            try
            {
                await _authenticationService.DeleteUserAsync(user.Id);
            }
            catch (Exception cleanupEx)
            {
                _logger.LogError(cleanupEx, "Failed to delete orphaned Identity user {UserId}.", user.Id);
            }
        }

        /// <summary>
        /// Rolls back the current database transaction, tolerating the case where the
        /// transaction has already been broken by a failed commit or connection drop.
        /// </summary>
        private async Task SafeRollbackAsync()
        {
            try
            {
                await _shopDataContext.Database.RollbackTransactionAsync();
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogWarning(ex, "Rollback failed (transaction may already be broken).");
            }
        }

        private AccountView InitializeAccountViewWithIssue(bool hasIssue, string message)
        {
            var accountView = new AccountView();

            accountView.CallBackSettings.Action = "Register";
            accountView.CallBackSettings.Controller = "AccountRegister";
            accountView.HasIssue = hasIssue;
            accountView.Message = message;

            var returnUrl = _actionArguments.GetValueForArgument(ActionArgumentKey.ReturnUrl);

            accountView.CallBackSettings.ReturnUrl = GetReturnActionFrom(returnUrl).ToString();

            // Seed the form's hidden returnUrl field (raw URL, e.g. "/Checkout/Checkout")
            // so the POST can bind it and resume the original destination after registering.
            ViewData["ReturnUrl"] = returnUrl;

            return accountView;
        }
    }
}
