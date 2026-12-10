using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using eCommerce.Storefront.Controllers.Services.Implementations;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace eCommerce.Storefront.Tests.Controllers
{
    [TestClass]
    public class AspNetCoreIdentityAuthenticationTests
    {
        [TestMethod]
        public async Task LoginAsync_WhenTwoFactorEnabled_FailsClosed()
        {
            var identityUser = new IdentityUser { Id = "user-1", Email = "user@test.com" };
            var userManager = CreateUserManager();
            var signInManager = CreateSignInManager(userManager);

            userManager.Setup(x => x.FindByEmailAsync("user@test.com")).ReturnsAsync(identityUser);
            signInManager
                .Setup(x => x.CheckPasswordSignInAsync(identityUser, "password", true))
                .ReturnsAsync(SignInResult.Success);
            userManager.Setup(x => x.GetTwoFactorEnabledAsync(identityUser)).ReturnsAsync(true);

            var sut = new AspNetCoreIdentityAuthentication(
                signInManager.Object,
                Mock.Of<ILogger<AspNetCoreIdentityAuthentication>>());

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => sut.LoginAsync("user@test.com", "password"));
        }

        [TestMethod]
        public async Task LoginAsync_WhenTwoFactorDisabled_ReturnsAuthenticatedUser()
        {
            var identityUser = new IdentityUser { Id = "user-1", Email = "user@test.com" };
            var userManager = CreateUserManager();
            var signInManager = CreateSignInManager(userManager);

            userManager.Setup(x => x.FindByEmailAsync("user@test.com")).ReturnsAsync(identityUser);
            signInManager
                .Setup(x => x.CheckPasswordSignInAsync(identityUser, "password", true))
                .ReturnsAsync(SignInResult.Success);
            userManager.Setup(x => x.GetTwoFactorEnabledAsync(identityUser)).ReturnsAsync(false);
            userManager.Setup(x => x.IsEmailConfirmedAsync(identityUser)).ReturnsAsync(true);
            userManager
                .Setup(x => x.GetRolesAsync(identityUser))
                .ReturnsAsync(new List<string> { "Customer" });

            var sut = new AspNetCoreIdentityAuthentication(
                signInManager.Object,
                Mock.Of<ILogger<AspNetCoreIdentityAuthentication>>());

            var result = await sut.LoginAsync("user@test.com", "password");

            Assert.IsTrue(result.IsAuthenticated);
            Assert.AreEqual("user-1", result.Id);
            Assert.AreEqual("user@test.com", result.Email);
            CollectionAssert.Contains(new List<string>(result.Roles), "Customer");
        }

        [TestMethod]
        public async Task LoginAsync_WithUnknownAccount_Throws()
        {
            var userManager = CreateUserManager();
            var signInManager = CreateSignInManager(userManager);

            userManager
                .Setup(x => x.FindByEmailAsync("missing@test.com"))
                .ReturnsAsync((IdentityUser)null);

            var sut = new AspNetCoreIdentityAuthentication(
                signInManager.Object,
                Mock.Of<ILogger<AspNetCoreIdentityAuthentication>>());

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => sut.LoginAsync("missing@test.com", "password"));
        }

        [TestMethod]
        public async Task ValidatePasswordAsync_UsesLockoutAwarePasswordCheck()
        {
            var identityUser = new IdentityUser { Id = "user-1", Email = "user@test.com" };
            var userManager = CreateUserManager();
            var signInManager = CreateSignInManager(userManager);

            userManager.Setup(x => x.FindByEmailAsync("user@test.com")).ReturnsAsync(identityUser);
            signInManager
                .Setup(x => x.CheckPasswordSignInAsync(identityUser, "wrong", true))
                .ReturnsAsync(SignInResult.Failed);

            var sut = new AspNetCoreIdentityAuthentication(
                signInManager.Object,
                Mock.Of<ILogger<AspNetCoreIdentityAuthentication>>());

            var result = await sut.ValidatePasswordAsync("user@test.com", "wrong");

            Assert.IsFalse(result);
            signInManager.Verify(
                x => x.CheckPasswordSignInAsync(identityUser, "wrong", true),
                Times.Once);
            userManager.Verify(
                x => x.CheckPasswordAsync(It.IsAny<IdentityUser>(), It.IsAny<string>()),
                Times.Never);
        }

        [TestMethod]
        public async Task RegisterUserAsync_WhenRoleAssignmentFails_DeletesTheCreatedUser()
        {
            var store = new Mock<IUserStore<IdentityUser>>();
            store
                .Setup(x => x.UpdateAsync(It.IsAny<IdentityUser>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(IdentityResult.Success);
            store
                .Setup(x => x.DeleteAsync(It.IsAny<IdentityUser>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(IdentityResult.Success);

            var userManager = CreateUserManager(store);
            var signInManager = CreateSignInManager(userManager);

            userManager
                .Setup(x => x.CreateAsync(It.IsAny<IdentityUser>(), "password"))
                .Callback<IdentityUser, string>((user, _) => user.Id = "created-user")
                .ReturnsAsync(IdentityResult.Success);
            userManager
                .Setup(x => x.AddToRoleAsync(It.IsAny<IdentityUser>(), "Customer"))
                .ReturnsAsync(IdentityResult.Failed(new IdentityError
                {
                    Code = "RoleFailure",
                    Description = "The role could not be assigned."
                }));

            var sut = new AspNetCoreIdentityAuthentication(
                signInManager.Object,
                Mock.Of<ILogger<AspNetCoreIdentityAuthentication>>());

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                sut.RegisterUserAsync("user@test.com", "password", false, ["Customer"]));

            userManager.Verify(x => x.DeleteAsync(It.IsAny<IdentityUser>()), Times.Once);
        }

        [TestMethod]
        public async Task RemovePasswordAsync_WhenTheAccountHasNoPassword_DoesNotUpdateIdentity()
        {
            var identityUser = new IdentityUser { Id = "user-1" };
            var userManager = CreateUserManager();
            var signInManager = CreateSignInManager(userManager);

            userManager.Setup(x => x.FindByIdAsync("user-1")).ReturnsAsync(identityUser);
            userManager.Setup(x => x.HasPasswordAsync(identityUser)).ReturnsAsync(false);

            var sut = new AspNetCoreIdentityAuthentication(
                signInManager.Object,
                Mock.Of<ILogger<AspNetCoreIdentityAuthentication>>());

            Assert.IsTrue(await sut.RemovePasswordAsync("user-1"));
            userManager.Verify(x => x.RemovePasswordAsync(It.IsAny<IdentityUser>()), Times.Never);
        }

        [TestMethod]
        public async Task RemovePasswordAsync_WhenTheAccountHasAPassword_RemovesIt()
        {
            var identityUser = new IdentityUser { Id = "user-1" };
            var userManager = CreateUserManager();
            var signInManager = CreateSignInManager(userManager);

            userManager.Setup(x => x.FindByIdAsync("user-1")).ReturnsAsync(identityUser);
            userManager.Setup(x => x.HasPasswordAsync(identityUser)).ReturnsAsync(true);
            userManager
                .Setup(x => x.RemovePasswordAsync(identityUser))
                .ReturnsAsync(IdentityResult.Success);

            var sut = new AspNetCoreIdentityAuthentication(
                signInManager.Object,
                Mock.Of<ILogger<AspNetCoreIdentityAuthentication>>());

            Assert.IsTrue(await sut.RemovePasswordAsync("user-1"));
            userManager.Verify(x => x.RemovePasswordAsync(identityUser), Times.Once);
        }

        [TestMethod]
        public async Task HasPasswordAsync_WhenTheUserDoesNotExist_ReturnsFalse()
        {
            var userManager = CreateUserManager();
            var signInManager = CreateSignInManager(userManager);

            userManager.Setup(x => x.FindByIdAsync("missing")).ReturnsAsync((IdentityUser)null);

            var sut = new AspNetCoreIdentityAuthentication(
                signInManager.Object,
                Mock.Of<ILogger<AspNetCoreIdentityAuthentication>>());

            Assert.IsFalse(await sut.HasPasswordAsync("missing"));
        }

        [TestMethod]
        public async Task ConfirmEmailChangeAsync_WhenTheTokenIsInvalid_ReturnsFalse()
        {
            var identityUser = new IdentityUser { Id = "user-1" };
            var userManager = CreateUserManager();
            var signInManager = CreateSignInManager(userManager);

            userManager.Setup(x => x.FindByIdAsync("user-1")).ReturnsAsync(identityUser);
            userManager
                .Setup(x => x.ConfirmEmailAsync(identityUser, "bad-code"))
                .ReturnsAsync(IdentityResult.Failed(new IdentityError { Code = "InvalidToken" }));

            var sut = new AspNetCoreIdentityAuthentication(
                signInManager.Object,
                Mock.Of<ILogger<AspNetCoreIdentityAuthentication>>());

            Assert.IsFalse(await sut.ConfirmEmailChangeAsync("user-1", "bad-code"));
            userManager.Verify(x => x.GetClaimsAsync(It.IsAny<IdentityUser>()), Times.Never);
        }

        [TestMethod]
        public async Task ConfirmEmailChangeAsync_ClearsThePendingMarker()
        {
            var identityUser = new IdentityUser { Id = "user-1" };
            var userManager = CreateUserManager();
            var signInManager = CreateSignInManager(userManager);
            var marker = new System.Security.Claims.Claim(
                AspNetCoreIdentityAuthentication.AccountFlowClaimType,
                AspNetCoreIdentityAuthentication.EmailChangePendingClaimValue);

            userManager.Setup(x => x.FindByIdAsync("user-1")).ReturnsAsync(identityUser);
            userManager
                .Setup(x => x.ConfirmEmailAsync(identityUser, "change-code"))
                .ReturnsAsync(IdentityResult.Success);
            userManager
                .Setup(x => x.GetClaimsAsync(identityUser))
                .ReturnsAsync(new List<System.Security.Claims.Claim> { marker });
            userManager
                .Setup(x => x.RemoveClaimAsync(identityUser, marker))
                .ReturnsAsync(IdentityResult.Success);

            var sut = new AspNetCoreIdentityAuthentication(
                signInManager.Object,
                Mock.Of<ILogger<AspNetCoreIdentityAuthentication>>());

            Assert.IsTrue(await sut.ConfirmEmailChangeAsync("user-1", "change-code"));
            userManager.Verify(x => x.RemoveClaimAsync(identityUser, marker), Times.Once);
        }

        [TestMethod]
        public async Task MarkEmailChangePendingAsync_AddsTheMarkerWhenAbsent()
        {
            var identityUser = new IdentityUser { Id = "user-1" };
            var userManager = CreateUserManager();
            var signInManager = CreateSignInManager(userManager);

            userManager.Setup(x => x.FindByIdAsync("user-1")).ReturnsAsync(identityUser);
            userManager
                .Setup(x => x.GetClaimsAsync(identityUser))
                .ReturnsAsync(new List<System.Security.Claims.Claim>());
            userManager
                .Setup(x => x.AddClaimAsync(identityUser, It.IsAny<System.Security.Claims.Claim>()))
                .ReturnsAsync(IdentityResult.Success);

            var sut = new AspNetCoreIdentityAuthentication(
                signInManager.Object,
                Mock.Of<ILogger<AspNetCoreIdentityAuthentication>>());

            await sut.MarkEmailChangePendingAsync("user-1");

            userManager.Verify(
                x => x.AddClaimAsync(
                    identityUser,
                    It.Is<System.Security.Claims.Claim>(claim =>
                        claim.Type == AspNetCoreIdentityAuthentication.AccountFlowClaimType
                        && claim.Value == AspNetCoreIdentityAuthentication.EmailChangePendingClaimValue)),
                Times.Once);
        }

        [TestMethod]
        public async Task MarkEmailChangePendingAsync_WhenTheMarkerExists_DoesNotDuplicateIt()
        {
            var identityUser = new IdentityUser { Id = "user-1" };
            var userManager = CreateUserManager();
            var signInManager = CreateSignInManager(userManager);

            userManager.Setup(x => x.FindByIdAsync("user-1")).ReturnsAsync(identityUser);
            userManager
                .Setup(x => x.GetClaimsAsync(identityUser))
                .ReturnsAsync(new List<System.Security.Claims.Claim>
                {
                    new(
                        AspNetCoreIdentityAuthentication.AccountFlowClaimType,
                        AspNetCoreIdentityAuthentication.EmailChangePendingClaimValue)
                });

            var sut = new AspNetCoreIdentityAuthentication(
                signInManager.Object,
                Mock.Of<ILogger<AspNetCoreIdentityAuthentication>>());

            await sut.MarkEmailChangePendingAsync("user-1");

            userManager.Verify(
                x => x.AddClaimAsync(It.IsAny<IdentityUser>(), It.IsAny<System.Security.Claims.Claim>()),
                Times.Never);
        }

        [TestMethod]
        public async Task IsEmailChangePendingAsync_ReturnsTrueForTheMarker()
        {
            var identityUser = new IdentityUser { Id = "user-1" };
            var userManager = CreateUserManager();
            var signInManager = CreateSignInManager(userManager);

            userManager.Setup(x => x.FindByIdAsync("user-1")).ReturnsAsync(identityUser);
            userManager
                .Setup(x => x.GetClaimsAsync(identityUser))
                .ReturnsAsync(new List<System.Security.Claims.Claim>
                {
                    new(
                        AspNetCoreIdentityAuthentication.AccountFlowClaimType,
                        AspNetCoreIdentityAuthentication.EmailChangePendingClaimValue)
                });

            var sut = new AspNetCoreIdentityAuthentication(
                signInManager.Object,
                Mock.Of<ILogger<AspNetCoreIdentityAuthentication>>());

            Assert.IsTrue(await sut.IsEmailChangePendingAsync("user-1"));
        }

        private static Mock<UserManager<IdentityUser>> CreateUserManager(
            Mock<IUserStore<IdentityUser>> store = null) =>
            new(
                store?.Object ?? Mock.Of<IUserStore<IdentityUser>>(),
                null,
                new PasswordHasher<IdentityUser>(),
                null,
                null,
                null,
                null,
                null,
                null);

        private static Mock<SignInManager<IdentityUser>> CreateSignInManager(
            Mock<UserManager<IdentityUser>> userManager) =>
            new(
                userManager.Object,
                Mock.Of<IHttpContextAccessor>(),
                Mock.Of<IUserClaimsPrincipalFactory<IdentityUser>>(),
                null,
                null,
                null,
                null);
    }
}
