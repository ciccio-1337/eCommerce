using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using eCommerce.Storefront.Model.Customers;
using eCommerce.Storefront.Model.Products;
using eCommerce.Storefront.Model.Shipping;

namespace eCommerce.Storefront.Model.Orders
{
    public class Order : EntityBase<long>
    {
        private readonly List<OrderItem> _items;
        private readonly DateTime _created;
        private readonly Lock _paymentLock = new();
        private Payment _payment;

        public Order()
        {
            _created = DateTime.UtcNow;
            _items = [];
            Status = OrderStatus.Open;
        }

        public DateTime Created
        {
            get { return _created; }
        }

        public decimal ShippingCharge { get; set; }

        public ShippingService ShippingService { get; set; }

        public decimal ItemTotal()
        {
            return Items.Sum(i => i.LineTotal());
        }

        public decimal Total()
        {
            return Items.Sum(i => i.LineTotal()) + ShippingCharge;
        }

        public Payment Payment
        {
            get { return _payment; }
        }

        public void SetPayment(Payment payment)
        {
            ArgumentNullException.ThrowIfNull(payment);

            lock (_paymentLock)
            {
                if (HasBeenPaidFor())
                {
                    throw new OrderAlreadyPaidForException(GetDetailsOnExisitingPayment());
                }

                if (OrderTotalMatches(payment))
                {
                    _payment = payment;
                }
                else
                {
                    throw new PaymentAmountDoesNotEqualOrderTotalException(GetDetailsOnIssueWith(payment));
                }
            }
        }

        private string GetDetailsOnExisitingPayment()
        {
            return string.Format("Order has already been paid for. {0} was paid on {1}. Payment token '{2}'", Payment.Amount, Payment.DatePaid, Payment.TransactionId);
        }

        private string GetDetailsOnIssueWith(Payment payment)
        {
            return string.Format("Payment amount is invalid. Order total is {0} but payment for {1}. Payment token '{2}'", Total(), payment.Amount, payment.TransactionId);
        }

        public bool OrderHasBeenPaidFor()
        {
            lock (_paymentLock)
            {
                return HasBeenPaidFor();
            }
        }

        private bool HasBeenPaidFor()
        {
            return Payment != null && OrderTotalMatches(Payment);
        }

        private bool OrderTotalMatches(Payment payment)
        {
            // Money values are decimals with at most 2 decimal places throughout
            // (order total, PayPal mc_gross round-trip via "0.00" currency strings),
            // so an exact comparison is correct. A tolerance here would silently accept
            // an under- or over-payment of up to half a cent and record it as paid.
            return Total() == payment.Amount;
        }

        public Customer Customer { get; set; }

        public DeliveryAddress DeliveryAddress { get; set; }

        // Expose items through a read-only view so callers cannot mutate the
        // collection, add new lines, or drop existing lines out-of-band. EF Core
        // materializes the items by writing to the backing field, exactly like
        // Basket.Items and ProductTitle.Products.
        public IReadOnlyList<OrderItem> Items
        {
            get { return _items.AsReadOnly(); }
        }

        public OrderStatus Status { get; set; }

        public void AddItem(Product product, int qty)
        {
            ArgumentNullException.ThrowIfNull(product);

            if (CanAddProduct())
            {
                var existingItem = _items.FirstOrDefault(i => i.Contains(product));

                if (existingItem != null)
                {
                    // Order items are immutable — replace the line with an aggregated quantity
                    // instead of silently dropping the product from the order.
                    var index = _items.IndexOf(existingItem);
                    
                    _items[index] = new OrderItem(product, this, existingItem.Qty + qty);
                }
                else
                {
                    _items.Add(new OrderItem(product, this, qty));
                }
            }
            else
            {
                throw new CannotAmendOrderException(string.Format("You cannot add an item to an order with the status of '{0}'.", Status.ToString()));
            }
        }

        private bool CanAddProduct()
        {
            if (Status == OrderStatus.Open)
            {
                return true;
            }
            else
            {
                return false;
            }
        }

        protected override void Validate()
        {
            if (Created == DateTime.MinValue)
            {
                AddBrokenRule(new BusinessRule() { Property = nameof(Created), Rule = "An order must have a created date." });
            }

            if (Customer == null)
            {
                AddBrokenRule(new BusinessRule() { Property = nameof(Customer), Rule = "An order must be associated with a customer." });
            }

            // The address is required while the order is being created: checkout
            // validates the order before its first save, when the identity is still
            // unassigned. Once stored, the order is financial history — deleting the
            // customer removes the personal data around it (the address rows are
            // deleted, which nulls this reference) — so the surviving row must stay
            // loadable and savable instead of failing validation forever.
            if (DeliveryAddress == null && Id == 0L)
            {
                AddBrokenRule(new BusinessRule() { Property = nameof(DeliveryAddress), Rule = "An order must have a valid delivery address." });
            }

            if (Items == null || !Items.Any())
            {
                AddBrokenRule(new BusinessRule() { Property = nameof(Items), Rule = "An order must contain at least one order item." });
            }
            else
            {
                if (Items.Any(i => i.GetBrokenRules().Any()))
                {
                    foreach (OrderItem item in Items.Where(i => i.GetBrokenRules().Any()))
                    {
                        foreach (BusinessRule businessRule in item.GetBrokenRules())
                        {
                            AddBrokenRule(businessRule);
                        }
                    }
                }
            }

            if (ShippingService == null)
            {
                AddBrokenRule(new BusinessRule() { Property = nameof(ShippingService), Rule = "An order must have a shipping service set." });
            }

            if (ShippingCharge < 0)
            {
                AddBrokenRule(new BusinessRule() { Property = nameof(ShippingCharge), Rule = "The shipping charge cannot be negative." });
            }
        }

        public override string ToString()
        {
            var orderInfo = new StringBuilder();

            foreach (OrderItem item in _items)
            {
                orderInfo.AppendLine(string.Format("{0} of {1} ", item.Qty, item.Product?.Name ?? "<unknown product>"));
            }

            orderInfo.AppendLine(string.Format("Shipping: {0}", ShippingCharge));
            orderInfo.AppendLine(string.Format("Total: {0}", Total()));

            return orderInfo.ToString();
        }
    }
}
