using System.Collections.Generic;
using System.Linq;
using MapsterMapper;
using eCommerce.Storefront.Model.Basket;
using eCommerce.Storefront.Model.Shipping;
using eCommerce.Storefront.Services.Interfaces;
using eCommerce.Storefront.Services.Messaging.ProductCatalogService;
using eCommerce.Storefront.Services.ViewModels;
using eCommerce.Storefront.Repository.EntityFrameworkCore.Repositories.Interfaces;
using eCommerce.Storefront.Repository.EntityFrameworkCore;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;

namespace eCommerce.Storefront.Services.Implementations
{
    public class BasketService(IBasketRepository basketRepository,
        IProductRepository productRepository,
        IDeliveryOptionRepository deliveryOptionRepository,
        IUnitOfWork uow,
        IMapper mapper,
        ICustomerRepository customerRepository) : IBasketService
    {
        private readonly IBasketRepository _basketRepository = basketRepository;
        private readonly IProductRepository _productRepository = productRepository;
        private readonly IDeliveryOptionRepository _deliveryOptionRepository = deliveryOptionRepository;
        private readonly IUnitOfWork _uow = uow;
        private readonly IMapper _mapper = mapper;
        private readonly ICustomerRepository _customerRepository = customerRepository;

        public async Task<GetBasketResponse> GetBasketAsync(GetBasketRequest basketRequest)
        {
            var response = new GetBasketResponse();
            var basket = await _basketRepository.FindByAsync(basketRequest.BasketId);

            BasketView basketView;

            if (basket != null)
            {
                basketView = _mapper.Map<Basket, BasketView>(basket);
            }
            else
            {
                basketView = new BasketView();
            }

            response.Basket = basketView;

            return response;
        }

        public async Task<CreateBasketResponse> CreateBasketAsync(CreateBasketRequest basketRequest)
        {
            var response = new CreateBasketResponse();
            var customer = await _customerRepository.FindByAsync(basketRequest.CustomerEmail) ??
                throw new CustomerNotFoundException(basketRequest.CustomerEmail);

            // The repository populated Email from the Identity user, which is the
            // canonical value; do not overwrite it with the raw request value.

            // A customer may only have one basket. If one already exists (e.g. the basket
            // cookie was cleared or expired but the DB row survived, or a concurrent tab
            // created it), reuse it rather than throwing — BasketController.AddToBasket
            // falls back here when the cookie's basket id is invalid, so a throw would be
            // an unhandled 500 on a reachable path.
            Basket basket;

            if (customer.Basket != null)
            {
                basket = customer.Basket;
            }
            else
            {
                var deliveryOption = await GetCheapestDeliveryOptionAsync()
                    ?? throw new DeliveryOptionNotFoundException();

                basket = new Basket();

                basket.SetDeliveryOption(deliveryOption);
                basket.SetCustomer(customer);
            }

            var productsAdded = await AddProductsToBasketAsync(basketRequest.ProductsToAdd, basket);

            // The controller only calls this from the add-to-basket path, so a
            // request that names products but resolves none is a stale or tampered
            // product id, not an empty visit. Fail instead of persisting an empty
            // basket and reporting success to the client.
            if (basketRequest.ProductsToAdd?.Any() == true && productsAdded == 0)
            {
                throw new ProductNotFoundException();
            }

            // Never persist an empty basket that has no products in it. This only
            // applies to a brand-new basket; an existing basket is always persisted
            // by ModifyBasketAsync, including when the last line is removed.
            if (!basket.Items.Any())
            {
                response.Basket = _mapper.Map<Basket, BasketView>(basket);

                return response;
            }

            if (customer.Basket == null)
            {
                await _basketRepository.AddAsync(basket);
                customer.AddBasket(basket);
                basket.ThrowExceptionIfInvalid();
                customer.ThrowExceptionIfInvalid();
            }

            try
            {
                _customerRepository.Save(customer);
                await _uow.CommitAsync();
            }
            catch (DbUpdateException)
            {
                // Two concurrent first-adds can both read customer.Basket == null and each
                // insert a basket; the unique one-to-one CustomerId FK makes exactly one
                // win and the loser hits a DbUpdateException here. Recover by reloading
                // the winner's basket and adding the products to it instead of 500ing.
                // The failed basket is still tracked as Added, so it must be detached
                // first: otherwise the retry would re-submit the same insert and throw
                // again (this time uncaught).
                _uow.ClearChangeTracker();

                var latest = await _customerRepository.FindByAsync(basketRequest.CustomerEmail);

                if (latest?.Basket == null)
                {
                    throw;
                }

                await AddProductsToBasketAsync(basketRequest.ProductsToAdd, latest.Basket);
                _customerRepository.Save(latest);
                await _uow.CommitAsync();

                customer = latest;
                basket = latest.Basket;
            }

            response.Basket = _mapper.Map<Basket, BasketView>(basket);

            return response;
        }

        private async Task<DeliveryOption> GetCheapestDeliveryOptionAsync()
        {
            return await _deliveryOptionRepository.FindAll().OrderBy(d => d.Cost).FirstOrDefaultAsync();
        }

        public async Task<ModifyBasketResponse> ModifyBasketAsync(ModifyBasketRequest request)
        {
            var response = new ModifyBasketResponse();
            var basket = await _basketRepository.FindByAsync(request.BasketId) ??
                throw new BasketDoesNotExistException();

            var productsAdded = await AddProductsToBasketAsync(request.ProductsToAdd, basket);
            await UpdateLineQtysAsync(request.ItemsToUpdate, basket);
            await RemoveItemsFromBasketAsync(request.ItemsToRemove, basket);

            if (request.ProductsToAdd?.Any() == true && productsAdded == 0)
            {
                // A stale or tampered product id must not look like a successful add.
                throw new ProductNotFoundException();
            }

            if (request.SetShippingServiceIdTo != 0)
            {
                var deliveryOption = await _deliveryOptionRepository.FindByAsync(request.SetShippingServiceIdTo) ??
                    throw new DeliveryOptionNotFoundException(request.SetShippingServiceIdTo);

                basket.SetDeliveryOption(deliveryOption);
            }

            // Persist even when the basket is now empty: removing the last line is a
            // legitimate modification and must delete the BasketItem row. (The
            // "never persist an empty basket" guard belongs to CreateBasketAsync,
            // where an empty basket means "nothing was ever added".)
            basket.ThrowExceptionIfInvalid();
            _basketRepository.Save(basket);
            await _uow.CommitAsync();

            response.Basket = _mapper.Map<Basket, BasketView>(basket);

            return response;
        }

        private async Task RemoveItemsFromBasketAsync(IList<long> productsToRemove, Basket basket)
        {
            if (productsToRemove == null || !productsToRemove.Any())
            {
                return;
            }

            var products = await _productRepository.FindBy(c => productsToRemove.Contains(c.Id)).ToListAsync();
            var productById = products.ToDictionary(p => p.Id);

            foreach (long productId in productsToRemove)
            {
                if (productById.TryGetValue(productId, out var product))
                {
                    basket.Remove(product);
                }
            }
        }

        private async Task UpdateLineQtysAsync(IList<ProductQtyUpdateRequest> productQtyUpdateRequests, Basket basket)
        {
            if (productQtyUpdateRequests == null || !productQtyUpdateRequests.Any())
            {
                return;
            }

            var productIds = productQtyUpdateRequests.Select(r => r.ProductId).ToList();
            var products = await _productRepository.FindBy(c => productIds.Contains(c.Id)).ToListAsync();
            var productById = products.ToDictionary(p => p.Id);

            foreach (ProductQtyUpdateRequest productQtyUpdateRequest in productQtyUpdateRequests)
            {
                if (productById.TryGetValue(productQtyUpdateRequest.ProductId, out var product))
                {
                    // A qty of 0 (or less) from the basket UI means the line should be
                    // removed. BasketItem.ChangeItemQtyTo rejects non-positive quantities,
                    // so a zero/negative entry can never represent a valid line.
                    if (productQtyUpdateRequest.NewQty <= 0)
                    {
                        basket.Remove(product);
                    }
                    else
                    {
                        basket.ChangeQtyOfProduct(productQtyUpdateRequest.NewQty, product);
                    }
                }
            }
        }

        private async Task<int> AddProductsToBasketAsync(IList<long> productsToAdd, Basket basket)
        {
            if (productsToAdd == null || !productsToAdd.Any())
            {
                return 0;
            }

            var products = await _productRepository.FindBy(c => productsToAdd.Contains(c.Id)).ToListAsync();
            var productById = products.ToDictionary(p => p.Id);
            var productsAdded = 0;

            foreach (long productId in productsToAdd)
            {
                if (productById.TryGetValue(productId, out var product))
                {
                    basket.Add(product);
                    productsAdded++;
                }
            }

            return productsAdded;
        }

        public GetAllDispatchOptionsResponse GetAllDispatchOptions()
        {
            var response = new GetAllDispatchOptionsResponse
            {
                DeliveryOptions = [.. _deliveryOptionRepository.FindAll().OrderBy(d => d.Cost).AsEnumerable().Select(_mapper.Map<DeliveryOption, DeliveryOptionView>)]
            };

            return response;
        }
    }
}