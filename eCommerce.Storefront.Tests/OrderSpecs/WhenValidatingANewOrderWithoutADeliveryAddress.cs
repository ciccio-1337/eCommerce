using eCommerce.Storefront.Model;
using eCommerce.Storefront.Model.Orders;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace eCommerce.Storefront.Tests.OrderSpecs
{
    [TestClass]
    public class WhenValidatingANewOrderWithoutADeliveryAddress
    {
        private Order _order;

        [TestInitialize]
        public void Given()
        {
            _order = OrderSpecTestData.CreateOrderWithoutDeliveryAddress();
        }

        [TestMethod]
        public void ThenTheOrderIsRejected()
        {
            // Checkout validates the order before it is stored (identity still 0),
            // so a new order can never be created without a delivery address.
            var exception = Assert.Throws<EntityBaseIsInvalidException>(() => _order.ThrowExceptionIfInvalid());

            StringAssert.Contains(exception.Message, "delivery address");
        }
    }
}
