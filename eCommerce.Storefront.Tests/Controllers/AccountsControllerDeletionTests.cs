using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using eCommerce.Backoffice.Server;
using eCommerce.Backoffice.Server.Controllers;
using eCommerce.Backoffice.Shared.Model.Accounts;
using eCommerce.Storefront.Model.Customers;
using eCommerce.Storefront.Model.Orders;
using eCommerce.Storefront.Model.Products;
using eCommerce.Storefront.Model.Shipping;
using eCommerce.Storefront.Repository.EntityFrameworkCore;
using eCommerce.Storefront.Repository.EntityFrameworkCore.Repositories.Implementations;
using eCommerce.Storefront.Services.Interfaces;
using eCommerce.Storefront.Tests.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace eCommerce.Storefront.Tests.Controllers
{
    /// <summary>
    /// Exercises the order-preserving branch of <c>AccountsController.DeleteAccount</c>
    /// against a real schema: the delivery address rows are removed for
    /// data-protection reasons, which nulls the order's address reference. The
    /// surviving order is financial history and must stay valid.
    /// </summary>
    [TestClass]
    public class AccountsControllerDeletionTests
    {
        [TestMethod]
        public async Task DeleteAccount_ForCustomerWithOrders_KeepsAValidOrderWithoutThePersonalAddress()
        {
            using var connection = new SqliteConnection("Filename=:memory:");
            connection.Open();

            var options = new DbContextOptionsBuilder<ShopDataContext>()
                .UseSqlite(connection)
                .Options;

            using var context = new ShopDataContext(options);
            await context.Database.EnsureCreatedAsync();

            var (customer, address, order) = await SeedPaidOrderAsync(context);
            var orderId = order.Id;
            var deliveryId = address.Id;
            var customerId = customer.Id;

            context.ChangeTracker.Clear();

            var controller = CreateController(context);
            var result = await controller.DeleteAccount(
                "user-1",
                new DeleteAccountRequest { CurrentPassword = "AdminPassword123!" });

            Assert.IsInstanceOfType(result, typeof(NoContentResult));

            context.ChangeTracker.Clear();

            // Load through the real repository so the order arrives with the same
            // graph the application uses (customer, items, shipping service, address).
            var orderRepository = new OrderRepository(new UnitOfWork(context), context);
            var storedOrder = await orderRepository.FindByAsync(orderId);

            Assert.AreEqual(OrderStatus.Submitted, storedOrder.Status);
            Assert.AreEqual(1, storedOrder.Items.Count);
            // The address is personal data and is gone; the order row is not.
            Assert.IsNull(storedOrder.DeliveryAddress);
            Assert.IsNull(await context.Set<DeliveryAddress>().FirstOrDefaultAsync(d => d.Id == deliveryId));

            // The invariant must hold for the rows the delete path leaves behind.
            storedOrder.ThrowExceptionIfInvalid();

            var storedCustomer = await context.Set<Customer>().FirstAsync(c => c.Id == customerId);

            Assert.AreEqual(AccountAnonymizer.DeletedFirstName, storedCustomer.FirstName);
            Assert.AreEqual(AccountAnonymizer.DeletedSecondName, storedCustomer.SecondName);
            StringAssert.StartsWith(storedCustomer.UserId, "deleted-");
        }

        private static async Task<(Customer Customer, DeliveryAddress Address, Order Order)> SeedPaidOrderAsync(
            ShopDataContext context)
        {
            var customer = new Customer
            {
                UserId = "user-1",
                FirstName = "Jane",
                SecondName = "Doe"
            };

            var address = new DeliveryAddress
            {
                Customer = customer,
                Name = "Jane",
                AddressLine = "1 Road",
                City = "Town",
                State = "State",
                ZipCode = "12345",
                Country = "IT"
            };

            customer.AddAddress(address);

            var shippingService = await context.Set<ShippingService>().FirstAsync();
            var product = await context.Set<Product>()
                .Include(p => p.Title)
                .FirstAsync(p => p.Id == 1);

            var order = new Order
            {
                ShippingCharge = 0m,
                ShippingService = shippingService,
                Customer = customer,
                DeliveryAddress = address
            };

            order.AddItem(product, 2);
            order.SetPayment(new Payment(DateTime.UtcNow, "transaction-1", "merchant-1", order.Total()));
            order.Status = OrderStatus.Submitted;
            customer.Orders.Add(order);

            context.Add(customer);
            await context.SaveChangesAsync();

            return (customer, address, order);
        }

        private static AccountsController CreateController(ShopDataContext context)
        {
            var admin = new IdentityUser
            {
                Id = "admin-1",
                UserName = "admin@test.com",
                Email = "admin@test.com"
            };

            var target = new IdentityUser
            {
                Id = "user-1",
                UserName = "user@test.com",
                Email = "user@test.com"
            };

            var userManager = new Mock<UserManager<IdentityUser>>(
                Mock.Of<IUserStore<IdentityUser>>(),
                Options.Create(new IdentityOptions()),
                new PasswordHasher<IdentityUser>(),
                null,
                null,
                null,
                null,
                null,
                null);

            userManager.Setup(x => x.Users).Returns(new List<IdentityUser> { admin, target }.AsAsyncQueryable());
            userManager.Setup(x => x.GetUserAsync(It.IsAny<ClaimsPrincipal>())).ReturnsAsync(admin);
            userManager.Setup(x => x.IsInRoleAsync(target, "Admin")).ReturnsAsync(false);
            userManager.Setup(x => x.DeleteAsync(target)).ReturnsAsync(IdentityResult.Success);

            var signInManager = new Mock<SignInManager<IdentityUser>>(
                userManager.Object,
                Mock.Of<IHttpContextAccessor>(),
                Mock.Of<IUserClaimsPrincipalFactory<IdentityUser>>(),
                Options.Create(new IdentityOptions()),
                Mock.Of<ILogger<SignInManager<IdentityUser>>>(),
                Mock.Of<IAuthenticationSchemeProvider>(),
                Mock.Of<IUserConfirmation<IdentityUser>>());

            signInManager
                .Setup(x => x.CheckPasswordSignInAsync(admin, "AdminPassword123!", true))
                .ReturnsAsync(Microsoft.AspNetCore.Identity.SignInResult.Success);

            return new AccountsController(
                Mock.Of<IEmailService>(),
                signInManager.Object,
                Mock.Of<IConfiguration>(),
                context,
                Mock.Of<IWebHostEnvironment>(),
                Mock.Of<ILogger<AccountsController>>(),
                Mock.Of<IAccountActionThrottle>())
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext()
                }
            };
        }
    }
}
