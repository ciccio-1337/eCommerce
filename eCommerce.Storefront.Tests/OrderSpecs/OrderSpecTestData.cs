using eCommerce.Storefront.Model.Customers;
using eCommerce.Storefront.Model.Orders;
using eCommerce.Storefront.Model.Products;
using eCommerce.Storefront.Model.Shipping;

namespace eCommerce.Storefront.Tests.OrderSpecs
{
    internal static class OrderSpecTestData
    {
        /// <summary>
        /// A complete order without a delivery address: customer, shipping service
        /// and a priced line. Only the address rule is under test.
        /// </summary>
        public static Order CreateOrderWithoutDeliveryAddress()
        {
            var order = new Order
            {
                ShippingCharge = 0m,
                ShippingService = new ShippingService(),
                Customer = new Customer
                {
                    UserId = "user-1",
                    FirstName = "Jane",
                    SecondName = "Doe"
                }
            };

            order.AddItem(
                new Product
                {
                    Title = new ProductTitle
                    {
                        Name = "Product",
                        Price = 10m
                    }
                },
                1);

            return order;
        }
    }
}
