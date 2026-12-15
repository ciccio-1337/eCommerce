using eCommerce.Storefront.Model.Orders;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace eCommerce.Storefront.Tests.OrderSpecs
{
    [TestClass]
    public class WhenValidatingAStoredOrderWithoutADeliveryAddress
    {
        private Order _order;

        [TestInitialize]
        public void Given()
        {
            _order = OrderSpecTestData.CreateOrderWithoutDeliveryAddress();
            // A stored order (the identity is assigned on the first save).
            _order.Id = 42;
        }

        [TestMethod]
        public void ThenTheOrderRemainsValid()
        {
            // Deleting a customer removes their address rows for data-protection
            // reasons, which nulls the order's delivery address. The order is
            // financial history and must stay loadable and savable.
            _order.ThrowExceptionIfInvalid();
        }
    }
}
