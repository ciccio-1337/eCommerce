using System;
using System.Linq;
using System.Threading.Tasks;
using eCommerce.Storefront.Controllers.ActionArguments;
using eCommerce.Storefront.Controllers.Controllers;
using eCommerce.Storefront.Controllers.Models;
using eCommerce.Storefront.Controllers.Services.Interfaces;
using eCommerce.Storefront.Repository.EntityFrameworkCore;
using eCommerce.Storefront.Services.Interfaces;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace eCommerce.Storefront.Tests.Controllers
{
    [TestClass]
    public class AccountRegisterControllerTests
    {
        private const string NormalizedEmail = "USER@TEST.COM";

        private SqliteConnection _connection;
        private ShopDataContext _context;

        [TestInitialize]
        public void Setup()
        {
            _connection = new SqliteConnection("Filename=:memory:");
            _connection.Open();

            var options = new DbContextOptionsBuilder<ShopDataContext>()
                .UseSqlite(_connection)
                .Options;

            _context = new ShopDataContext(options);
            _context.Database.EnsureCreated();
        }

        [TestCleanup]
        public void Cleanup()
        {
            _context.Dispose();
            _connection.Dispose();
        }

        [TestMethod]
        public async Task ResendConfirmation_UsesTheConfiguredLookupNormalizer()
        {
            var normalizer = new Mock<ILookupNormalizer>();
            normalizer
                .Setup(x => x.NormalizeEmail("User@Test.com"))
                .Returns("user@test.com");

            var controller = CreateController(
                new Mock<ILocalAuthenticationService>(),
                normalizer: normalizer);

            var result = await controller.ResendConfirmation("User@Test.com");

            Assert.IsInstanceOfType(result, typeof(ViewResult));
            // The old code used ToUpperInvariant, which silently diverges from a
            // custom normalizer and makes the resend lookup miss real accounts.
            normalizer.Verify(x => x.NormalizeEmail("User@Test.com"), Times.Once);
        }

        [TestMethod]
        public async Task Register_WithOverlongPassword_ReturnsFormWithoutCallingIdentity()
        {
            var authentication = new Mock<ILocalAuthenticationService>();
            var controller = CreateController(authentication);

            var result = await controller.Register(
                new string('a', 129),
                "user@test.com",
                "First",
                "Last",
                null);

            var view = result as ViewResult;

            Assert.IsNotNull(view);
            Assert.AreEqual("Register", view.ViewName);
            authentication.Verify(
                x => x.RegisterUserAsync(
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<bool>(),
                    It.IsAny<System.Collections.Generic.IEnumerable<string>>()),
                Times.Never);
        }

        [TestMethod]
        public async Task Register_WhenEmailAlreadyExists_ReturnsNeutralPendingView()
        {
            var authentication = new Mock<ILocalAuthenticationService>();
            authentication
                .Setup(x => x.RegisterUserAsync(
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<bool>(),
                    It.IsAny<System.Collections.Generic.IEnumerable<string>>()))
                .ThrowsAsync(new AccountAlreadyExistsException());

            var controller = CreateController(authentication);

            var result = await controller.Register(
                "StrongPassword123!",
                "existing@test.com",
                "First",
                "Last",
                null);

            var view = result as ViewResult;

            Assert.IsNotNull(view);
            Assert.AreEqual("RegistrationPending", view.ViewName);
        }

        [TestMethod]
        public void ConfirmEmailLink_DoesNotChangeTheAccount()
        {
            var authentication = new Mock<ILocalAuthenticationService>();
            var controller = CreateController(authentication);

            var result = controller.ConfirmEmail("user-1", "confirm-code");

            var view = result as ViewResult;

            Assert.IsNotNull(view);
            // A null ViewName resolves to the action name (the prompt page).
            Assert.IsNull(view.ViewName);
            Assert.AreEqual("user-1", view.ViewData["UserId"]);
            Assert.AreEqual("confirm-code", view.ViewData["Code"]);

            // Mail scanners fetch this URL; the GET must never confirm or rotate.
            authentication.Verify(x => x.ConfirmEmailAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            authentication.Verify(x => x.RemovePasswordAsync(It.IsAny<string>()), Times.Never);
            authentication.Verify(x => x.ResetPasswordAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        [TestMethod]
        public async Task Register_WhenEmailAlreadyExists_NotifiesTheOwnerAtMostOncePerCooldown()
        {
            await AddUserAsync(emailConfirmed: true);

            var emailService = new Mock<IEmailService>();
            var authentication = new Mock<ILocalAuthenticationService>();
            authentication
                .Setup(x => x.RegisterUserAsync(
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<bool>(),
                    It.IsAny<System.Collections.Generic.IEnumerable<string>>()))
                .ThrowsAsync(new AccountAlreadyExistsException());

            var acquisitions = 0;
            var throttle = new Mock<IAccountActionThrottle>();
            throttle
                .Setup(x => x.TryAcquire($"existing-account-notice:{NormalizedEmail}", It.IsAny<TimeSpan>()))
                .Returns(() => ++acquisitions == 1);

            var controller = CreateController(
                authentication,
                emailService: emailService,
                normalizer: EmailNormalizer(),
                throttle: throttle);

            await controller.Register("StrongPassword123!", "user@test.com", "First", "Last", null);
            await controller.Register("StrongPassword123!", "user@test.com", "First", "Last", null);

            // The second attempt is inside the cooldown and must stay silent. Without
            // the cooldown a distributed attacker can mail-bomb a chosen address.
            emailService.Verify(
                x => x.SendMailAsync(
                    It.IsAny<string>(),
                    "user@test.com",
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<bool>()),
                Times.Once);
            throttle.Verify(
                x => x.TryAcquire($"existing-account-notice:{NormalizedEmail}", TimeSpan.FromMinutes(10)),
                Times.Exactly(2));
        }

        [TestMethod]
        public async Task Register_WhenTheNoticeCooldownIsActive_SendsNothing()
        {
            await AddUserAsync(emailConfirmed: true);

            var emailService = new Mock<IEmailService>();
            var authentication = new Mock<ILocalAuthenticationService>();
            authentication
                .Setup(x => x.RegisterUserAsync(
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<bool>(),
                    It.IsAny<System.Collections.Generic.IEnumerable<string>>()))
                .ThrowsAsync(new AccountAlreadyExistsException());

            var throttle = new Mock<IAccountActionThrottle>();
            throttle
                .Setup(x => x.TryAcquire(It.IsAny<string>(), It.IsAny<TimeSpan>()))
                .Returns(false);

            var controller = CreateController(
                authentication,
                emailService: emailService,
                normalizer: EmailNormalizer(),
                throttle: throttle);

            var result = await controller.Register("StrongPassword123!", "user@test.com", "First", "Last", null);

            // The caller still sees the neutral pending page: the throttle must not
            // turn the endpoint into an account-enumeration oracle.
            Assert.AreEqual("RegistrationPending", (result as ViewResult)?.ViewName);
            emailService.Verify(
                x => x.SendMailAsync(
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<bool>()),
                Times.Never);
        }

        [TestMethod]
        public async Task ConfirmEmailPost_DiscardsTheRegistrationPasswordAndShowsSetPassword()
        {
            await AddUserAsync(emailConfirmed: false);

            var authentication = new Mock<ILocalAuthenticationService>();
            authentication.Setup(x => x.ConfirmEmailAsync("user-1", "confirm-code")).ReturnsAsync(true);
            authentication.Setup(x => x.RemovePasswordAsync("user-1")).ReturnsAsync(true);
            authentication.Setup(x => x.GeneratePasswordResetTokenAsync("user-1")).ReturnsAsync("set-password-code");

            var controller = CreateController(authentication);

            var result = await controller.ConfirmEmailPost("user-1", "confirm-code");

            var view = result as ViewResult;

            Assert.IsNotNull(view);
            Assert.AreEqual("SetPassword", view.ViewName);
            Assert.AreEqual("set-password-code", view.ViewData["ResetToken"]);
            Assert.AreEqual("user@test.com", view.ViewData["Email"]);
            authentication.Verify(x => x.RemovePasswordAsync("user-1"), Times.Once);
            // The password must be removed, not replaced with a random value nobody knows.
            authentication.Verify(
                x => x.ResetPasswordAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()),
                Times.Never);
        }

        [TestMethod]
        public async Task ConfirmEmailPost_WhenTheTokenIsInvalid_DoesNotTouchThePassword()
        {
            await AddUserAsync(emailConfirmed: false);

            var authentication = new Mock<ILocalAuthenticationService>();
            authentication.Setup(x => x.ConfirmEmailAsync("user-1", "bad-code")).ReturnsAsync(false);

            var controller = CreateController(authentication);

            var result = await controller.ConfirmEmailPost("user-1", "bad-code");

            var view = result as ViewResult;

            Assert.IsNotNull(view);
            Assert.AreEqual("ConfirmationFailed", view.ViewName);
            authentication.Verify(x => x.RemovePasswordAsync(It.IsAny<string>()), Times.Never);
            authentication.Verify(x => x.GeneratePasswordResetTokenAsync(It.IsAny<string>()), Times.Never);
        }

        [TestMethod]
        public async Task ConfirmEmailPost_WhenPasswordRemovalFails_DoesNotShowSetPassword()
        {
            await AddUserAsync(emailConfirmed: false);

            var authentication = new Mock<ILocalAuthenticationService>();
            authentication.Setup(x => x.ConfirmEmailAsync("user-1", "confirm-code")).ReturnsAsync(true);
            authentication.Setup(x => x.RemovePasswordAsync("user-1")).ReturnsAsync(false);

            var controller = CreateController(authentication);

            var result = await controller.ConfirmEmailPost("user-1", "confirm-code");

            var view = result as ViewResult;

            Assert.IsNotNull(view);
            Assert.AreEqual("ConfirmationFailed", view.ViewName);
            authentication.Verify(x => x.GeneratePasswordResetTokenAsync(It.IsAny<string>()), Times.Never);
        }

        [TestMethod]
        public async Task ConfirmEmailPost_WhenPasswordRemovalFails_RollsBackTheConfirmation()
        {
            await AddUserAsync(emailConfirmed: false);

            var authentication = new Mock<ILocalAuthenticationService>();

            // Simulate the store write the real service performs while confirming,
            // so the assertion below checks the transaction, not the mock.
            authentication
                .Setup(x => x.ConfirmEmailAsync("user-1", "confirm-code"))
                .Returns(async () =>
                {
                    var user = await _context.Users.FirstAsync(u => u.Id == "user-1");

                    user.EmailConfirmed = true;

                    await _context.SaveChangesAsync();

                    return true;
                });
            authentication.Setup(x => x.RemovePasswordAsync("user-1")).ReturnsAsync(false);

            var controller = CreateController(authentication);

            var result = await controller.ConfirmEmailPost("user-1", "confirm-code");

            Assert.AreEqual("ConfirmationFailed", (result as ViewResult)?.ViewName);

            _context.ChangeTracker.Clear();

            var stored = await _context.Users.AsNoTracking().FirstAsync(u => u.Id == "user-1");

            // Confirming and then failing to remove the password must not leave the
            // account active with the attacker-chosen registration password.
            Assert.IsFalse(stored.EmailConfirmed);
        }

        [TestMethod]
        public async Task ConfirmEmailPost_WhenTheSetPasswordTokenIsMissing_Fails()
        {
            await AddUserAsync(emailConfirmed: false);

            var authentication = new Mock<ILocalAuthenticationService>();
            authentication.Setup(x => x.ConfirmEmailAsync("user-1", "confirm-code")).ReturnsAsync(true);
            authentication.Setup(x => x.RemovePasswordAsync("user-1")).ReturnsAsync(true);
            authentication
                .Setup(x => x.GeneratePasswordResetTokenAsync("user-1"))
                .ReturnsAsync((string)null);

            var controller = CreateController(authentication);

            var result = await controller.ConfirmEmailPost("user-1", "confirm-code");

            var view = result as ViewResult;

            Assert.IsNotNull(view);
            Assert.AreEqual("ConfirmationFailed", view.ViewName);
        }

        [TestMethod]
        public async Task ConfirmEmailPost_WithOverlongToken_DoesNotCallIdentity()
        {
            var authentication = new Mock<ILocalAuthenticationService>();
            var controller = CreateController(authentication);

            var result = await controller.ConfirmEmailPost("user-1", new string('t', 5000));

            var view = result as ViewResult;

            Assert.IsNotNull(view);
            Assert.AreEqual("ConfirmationFailed", view.ViewName);
            authentication.Verify(x => x.ConfirmEmailAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        [TestMethod]
        public void ConfirmEmailChangeLink_DoesNotConfirmAnything()
        {
            var authentication = new Mock<ILocalAuthenticationService>();
            var controller = CreateController(authentication);

            var result = controller.ConfirmEmailChange("user-1", "change-code");

            var view = result as ViewResult;

            Assert.IsNotNull(view);
            Assert.IsNull(view.ViewName);
            authentication.Verify(
                x => x.ConfirmEmailChangeAsync(It.IsAny<string>(), It.IsAny<string>()),
                Times.Never);
            authentication.Verify(x => x.ConfirmEmailAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        [TestMethod]
        public async Task ConfirmEmailChangePost_ConfirmsWithoutTouchingThePassword()
        {
            var authentication = new Mock<ILocalAuthenticationService>();
            authentication
                .Setup(x => x.ConfirmEmailChangeAsync("user-1", "change-code"))
                .ReturnsAsync(true);

            var controller = CreateController(authentication);

            var result = await controller.ConfirmEmailChangePost("user-1", "change-code");

            var view = result as ViewResult;

            Assert.IsNotNull(view);
            Assert.AreEqual("EmailConfirmed", view.ViewName);
            Assert.IsNotNull(view.ViewData["Message"]);

            // Changing the address must not invalidate the password the customer uses.
            authentication.Verify(x => x.RemovePasswordAsync(It.IsAny<string>()), Times.Never);
            authentication.Verify(
                x => x.ResetPasswordAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()),
                Times.Never);
        }

        [TestMethod]
        public async Task SetPassword_WhenTheResetSucceeds_ShowsEmailConfirmed()
        {
            var authentication = new Mock<ILocalAuthenticationService>();
            authentication
                .Setup(x => x.ResetPasswordAsync("user-1", "set-password-code", "NewPassword123!"))
                .ReturnsAsync(true);

            var controller = CreateController(authentication);

            var result = await controller.SetPassword(
                "user-1",
                "set-password-code",
                "NewPassword123!",
                "NewPassword123!");

            var view = result as ViewResult;

            Assert.IsNotNull(view);
            Assert.AreEqual("EmailConfirmed", view.ViewName);
        }

        [TestMethod]
        public async Task ResendConfirmation_ForConfirmedAccountWithoutPassword_SendsTheRegistrationLink()
        {
            await AddUserAsync(emailConfirmed: true);

            var body = SetupEmail(out var emailService);

            var authentication = new Mock<ILocalAuthenticationService>();
            authentication.Setup(x => x.IsEmailChangePendingAsync("user-1")).ReturnsAsync(false);
            authentication.Setup(x => x.HasPasswordAsync("user-1")).ReturnsAsync(false);
            authentication
                .Setup(x => x.GenerateEmailConfirmationTokenAsync("user-1"))
                .ReturnsAsync("confirm-code");

            var controller = CreateController(
                authentication,
                emailService: emailService,
                normalizer: EmailNormalizer(),
                throttle: AllowingThrottle());

            var result = await controller.ResendConfirmation("user@test.com");

            Assert.IsInstanceOfType(result, typeof(ViewResult));
            emailService.Verify(
                x => x.SendMailAsync(
                    It.IsAny<string>(),
                    "user@test.com",
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<bool>()),
                Times.Once);
            StringAssert.Contains(body(), "/AccountRegister/ConfirmEmail?userId=user-1&code=confirm-code");
        }

        [TestMethod]
        public async Task ResendConfirmation_ForConfirmedAccountWithPassword_SendsNothing()
        {
            await AddUserAsync(emailConfirmed: true);

            var emailService = new Mock<IEmailService>();

            var authentication = new Mock<ILocalAuthenticationService>();
            authentication.Setup(x => x.IsEmailChangePendingAsync("user-1")).ReturnsAsync(false);
            authentication.Setup(x => x.HasPasswordAsync("user-1")).ReturnsAsync(true);

            var controller = CreateController(
                authentication,
                emailService: emailService,
                normalizer: EmailNormalizer(),
                throttle: AllowingThrottle());

            await controller.ResendConfirmation("user@test.com");

            emailService.Verify(
                x => x.SendMailAsync(
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<bool>()),
                Times.Never);
        }

        [TestMethod]
        public async Task ResendConfirmation_ForPendingEmailChange_SendsTheChangeLink()
        {
            await AddUserAsync(emailConfirmed: false);

            var body = SetupEmail(out var emailService);

            var authentication = new Mock<ILocalAuthenticationService>();
            authentication.Setup(x => x.IsEmailChangePendingAsync("user-1")).ReturnsAsync(true);
            authentication.Setup(x => x.HasPasswordAsync("user-1")).ReturnsAsync(true);
            authentication
                .Setup(x => x.GenerateEmailConfirmationTokenAsync("user-1"))
                .ReturnsAsync("change-code");

            var controller = CreateController(
                authentication,
                emailService: emailService,
                normalizer: EmailNormalizer(),
                throttle: AllowingThrottle());

            await controller.ResendConfirmation("user@test.com");

            // The registration link would discard the customer's existing password.
            StringAssert.Contains(body(), "/AccountRegister/ConfirmEmailChange?userId=user-1&code=change-code");
        }

        [TestMethod]
        public async Task ResendConfirmation_WhenTheCooldownIsActive_SendsNothing()
        {
            await AddUserAsync(emailConfirmed: false);

            var emailService = new Mock<IEmailService>();

            var authentication = new Mock<ILocalAuthenticationService>();
            authentication.Setup(x => x.IsEmailChangePendingAsync("user-1")).ReturnsAsync(false);
            authentication.Setup(x => x.HasPasswordAsync("user-1")).ReturnsAsync(false);

            var throttle = new Mock<IAccountActionThrottle>();
            throttle
                .Setup(x => x.TryAcquire(It.IsAny<string>(), It.IsAny<TimeSpan>()))
                .Returns(false);

            var controller = CreateController(
                authentication,
                emailService: emailService,
                normalizer: EmailNormalizer(),
                throttle: throttle);

            await controller.ResendConfirmation("user@test.com");

            emailService.Verify(
                x => x.SendMailAsync(
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<bool>()),
                Times.Never);
        }

        private async Task AddUserAsync(bool emailConfirmed)
        {
            _context.Users.Add(new IdentityUser
            {
                Id = "user-1",
                UserName = "user@test.com",
                Email = "user@test.com",
                NormalizedEmail = NormalizedEmail,
                EmailConfirmed = emailConfirmed
            });

            await _context.SaveChangesAsync();
        }

        private static Func<string> SetupEmail(out Mock<IEmailService> emailService)
        {
            emailService = new Mock<IEmailService>();

            string body = null;

            emailService
                .Setup(x => x.SendMailAsync(
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<bool>()))
                .Callback<string, string, string, string, bool>((_, _, _, mailBody, _) => body = mailBody)
                .Returns(Task.CompletedTask);

            return () => body;
        }

        private static Mock<ILookupNormalizer> EmailNormalizer()
        {
            var normalizer = new Mock<ILookupNormalizer>();
            normalizer.Setup(x => x.NormalizeEmail("user@test.com")).Returns(NormalizedEmail);

            return normalizer;
        }

        private static Mock<IAccountActionThrottle> AllowingThrottle()
        {
            var throttle = new Mock<IAccountActionThrottle>();
            throttle
                .Setup(x => x.TryAcquire(It.IsAny<string>(), It.IsAny<TimeSpan>()))
                .Returns(true);

            return throttle;
        }

        private AccountRegisterController CreateController(
            Mock<ILocalAuthenticationService> authentication,
            Mock<IEmailService> emailService = null,
            Mock<ILookupNormalizer> normalizer = null,
            Mock<IAccountActionThrottle> throttle = null)
        {
            var configuration = new Mock<IConfiguration>();
            configuration.Setup(x => x["App:PublicBaseUrl"]).Returns("https://store.example.com");

            var environment = new Mock<IWebHostEnvironment>();
            environment.SetupGet(x => x.EnvironmentName).Returns(Environments.Development);

            return new AccountRegisterController(
                authentication.Object,
                Mock.Of<ICustomerService>(),
                Mock.Of<ICookieAuthentication>(),
                Mock.Of<IActionArguments>(),
                (emailService ?? new Mock<IEmailService>()).Object,
                configuration.Object,
                environment.Object,
                Mock.Of<ILogger<AccountRegisterController>>(),
                _context,
                (normalizer ?? new Mock<ILookupNormalizer>()).Object,
                (throttle ?? new Mock<IAccountActionThrottle>()).Object);
        }
    }
}
