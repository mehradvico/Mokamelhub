using Application.Services.Order.SnappPaySrv.Dto;
using Application.Services.Order.SnappPaySrv.Iface;
using Entities.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Persistence.Interface;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Application.Services.Order.SnappPaySrv
{
    public class SnappPayOrderBuilder : ISnappPayOrderBuilder
    {
        private readonly IDataBaseContext _context;
        private readonly SnappPayOptions _options;

        // id دسته -> id والد؛ برای پیدا کردن «نهایی‌ترین» دستهٔ هر محصول.
        // در LoadOrderAsync پر می‌شود و Build از آن استفاده می‌کند.
        private Dictionary<long, long?> _categoryParents;

        public SnappPayOrderBuilder(IDataBaseContext context, IOptions<SnappPayOptions> options)
        {
            _context = context;
            _options = options.Value;
        }

        public async Task<ProductOrder> LoadOrderAsync(string orderId, bool tracking = false)
        {
            var query = _context.ProductOrders
                .Include(x => x.User)
                .Include(x => x.Rebate)
                .Include(x => x.ProductOrderStores)
                    .ThenInclude(x => x.ProductOrderItems)
                        .ThenInclude(x => x.ProductItem)
                            .ThenInclude(x => x.Product)
                                .ThenInclude(x => x.Category)
                .Include(x => x.ProductOrderStores)
                    .ThenInclude(x => x.ProductOrderItems)
                        .ThenInclude(x => x.ProductItem)
                            .ThenInclude(x => x.Product)
                                .ThenInclude(x => x.Categories)
                .AsQueryable();

            if (tracking)
                query = query.AsTracking();

            var order = await query.FirstOrDefaultAsync(x => x.Id == orderId && !x.Deleted);
            if (order != null)
            {
                _categoryParents = await _context.Categories
                    .AsNoTracking()
                    .Where(c => !c.Deleted)
                    .ToDictionaryAsync(c => c.Id, c => c.ParentId);
            }

            return order;
        }

        public SnappPayOrderPayload Build(ProductOrder order)
        {
            if (order == null)
                throw new ArgumentNullException(nameof(order));

            var request = new SnappPayOrderRequest();
            var activeStores = order.ProductOrderStores?.Where(x => !x.Deleted).ToList()
                ?? new System.Collections.Generic.List<ProductOrderStore>();

            foreach (var store in activeStores)
            {
                // ارسال سمت ما همیشه «رایگان» یا «پس‌کرایه» است و هزینه‌ای در پرداخت اسنپ‌پی لحاظ نمی‌شود.
                // پس ShippingAmount همیشه صفر است و جمع سبد فقط از آیتم‌ها محاسبه می‌شود.
                if (store.DeliveryPrice > 0)
                    throw new InvalidOperationException("هزینهٔ ارسال سفارش‌های اسنپ‌پی باید رایگان یا پس‌کرایه باشد.");

                var cart = new SnappPayCartRequest
                {
                    CartId = store.Id,
                    // مثل نمونهٔ خود اسنپ‌پی (tmp/snapp_docs/Postman-Collection): هزینهٔ ارسال و مالیات
                    // جدا از جمع آیتم‌ها محاسبه نمی‌شوند (ص ۱۴ مستند).
                    IsShipmentIncluded = true,
                    IsTaxIncluded = true,
                    ShippingAmount = 0,
                    TaxAmount = 0
                };

                foreach (var item in store.ProductOrderItems?.Where(x => !x.Deleted && x.Count > 0) ?? Enumerable.Empty<ProductOrderItem>())
                {
                    var product = item.ProductItem?.Product;
                    var finalItemAmountRial = ToRial(item.Price);
                    cart.CartItems.Add(new SnappPayCartItemRequest
                    {
                        Id = item.Id,
                        Amount = finalItemAmountRial,
                        Count = item.Count,
                        Name = Limit(product?.Name ?? item.Description ?? $"محصول {item.ProductItemId}", 255),
                        Category = Limit(ResolveCategoryName(product) ?? "مکمل", 255),
                        CommissionType = (_options.CommissionType > 0 ? _options.CommissionType : 100).ToString()
                    });

                }

                if (cart.CartItems.Count == 0)
                    continue;

                cart.TotalAmount = checked(cart.CartItems.Sum(x => checked(x.Amount * x.Count)) + cart.ShippingAmount + cart.TaxAmount);
                request.CartList.Add(cart);
            }

            if (request.CartList.Count == 0)
                throw new InvalidOperationException("سفارش هیچ آیتم فعالی برای ارسال به اسنپ‌پی ندارد.");

            var totalRial = request.CartList.Sum(x => x.TotalAmount);
            // Recalculate the voucher from the current items for both the initial
            // payment-token request and every later update request. This prevents
            // a stale persisted RebatePrice from being sent as discountAmount.
            var currentRebatePrice = CalculateRebatePrice(order, activeStores);
            request.DiscountAmount = ToRial(currentRebatePrice);
            request.DiscountAmount = Math.Min(request.DiscountAmount, totalRial);

            var afterDiscount = totalRial - request.DiscountAmount;
            request.ExternalSourceAmount = 0;
            request.Amount = afterDiscount - request.ExternalSourceAmount;

            if (request.Amount <= 0)
                throw new InvalidOperationException("مبلغ قابل پرداخت سفارش برای اسنپ‌پی باید بیشتر از صفر باشد.");

            return new SnappPayOrderPayload
            {
                Request = request,
                ExpectedAmountRial = request.Amount
            };
        }

        public void Recalculate(ProductOrder order)
        {
            if (order == null)
                throw new ArgumentNullException(nameof(order));

            foreach (var store in order.ProductOrderStores ?? Enumerable.Empty<ProductOrderStore>())
            {
                var activeItems = store.ProductOrderItems?.Where(x => !x.Deleted && x.Count > 0).ToList()
                    ?? new System.Collections.Generic.List<ProductOrderItem>();

                store.Deleted = activeItems.Count == 0;
                store.BasePrice = activeItems.Sum(x => x.BasePrice * x.Count);
                store.Price = activeItems.Sum(x => x.Price * x.Count);
                store.DiscountPrice = Math.Max(0, store.BasePrice - store.Price);
                store.PaymentPrice = store.Deleted ? 0 : store.Price + store.DeliveryPrice;
                store.Edited = true;
            }

            var activeStores = order.ProductOrderStores?.Where(x => !x.Deleted).ToList()
                ?? new System.Collections.Generic.List<ProductOrderStore>();

            order.BasePrice = activeStores.Sum(x => x.BasePrice);
            order.Price = activeStores.Sum(x => x.Price);
            order.DiscountPrice = Math.Max(0, order.BasePrice - order.Price);
            order.DeliveryPrice = activeStores.Sum(x => x.DeliveryPrice);
            order.RebatePrice = CalculateRebatePrice(order, activeStores);
            order.PaymentPrice = Math.Max(0, order.Price + order.DeliveryPrice - order.RebatePrice);
        }

        private static double CalculateRebatePrice(
            ProductOrder order,
            System.Collections.Generic.IReadOnlyCollection<ProductOrderStore> activeStores)
        {
            // A cart-level voucher must be recalculated after every SnappPay update.
            // Product discounts are already reflected in ProductOrderItem.Price and
            // must not be added to SnappPay's discountAmount again.
            if (order.Rebate == null)
                return Math.Min(Math.Max(0, order.RebatePrice), Math.Max(0, order.Price));

            var rebateBasePrice = order.Price;
            if (order.Rebate.ProductId.HasValue)
            {
                var productId = order.Rebate.ProductId.Value;
                rebateBasePrice = activeStores
                    .SelectMany(store => store.ProductOrderItems ?? Enumerable.Empty<ProductOrderItem>())
                    .Where(item => !item.Deleted &&
                                   item.Count > 0 &&
                                   item.ProductItem?.ProductId == productId)
                    .Sum(item => item.Price * item.Count);
            }

            var calculatedRebate = order.Rebate.IsPriceRebate
                ? order.Rebate.PriceValue
                : Math.Round(rebateBasePrice * (order.Rebate.PriceValue / 100));

            return Math.Min(Math.Max(0, calculatedRebate), Math.Max(0, rebateBasePrice));
        }

        // اسنپ‌پی «نهایی‌ترین» دسته را می‌خواهد (مثلاً «وی پروتئین» نه «پروتئین»).
        // محصول می‌تواند چند دسته داشته باشد؛ عمیق‌ترین دسته انتخاب می‌شود.
        private string ResolveCategoryName(Product product)
        {
            if (product == null)
                return null;

            var candidates = (product.Categories ?? Enumerable.Empty<Category>())
                .Append(product.Category)
                .Where(c => c != null && !c.Deleted && !string.IsNullOrWhiteSpace(c.Name))
                .GroupBy(c => c.Id)
                .Select(g => g.First())
                .ToList();

            if (candidates.Count == 0)
                return null;

            return candidates
                .OrderByDescending(GetCategoryDepth)
                .ThenBy(c => c.Id == product.CategoryId ? 0 : 1)
                .ThenBy(c => c.Id)
                .First()
                .Name;
        }

        private int GetCategoryDepth(Category category)
        {
            var depth = 0;
            var parentId = category.ParentId;

            // سقف ۲۰ برای جلوگیری از حلقهٔ احتمالی در دادهٔ والد/فرزند
            while (parentId.HasValue && depth < 20)
            {
                depth++;
                if (_categoryParents == null || !_categoryParents.TryGetValue(parentId.Value, out var next))
                    break;

                parentId = next;
            }

            return depth;
        }

        private static long ToRial(double toman)
        {
            if (double.IsNaN(toman) || double.IsInfinity(toman) || toman < 0)
                throw new InvalidOperationException("مبلغ نامعتبر در سفارش ثبت شده است.");

            return checked((long)Math.Round((decimal)toman * 10m, MidpointRounding.AwayFromZero));
        }

        private static string Limit(string value, int maxLength)
        {
            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;

            value = value.Trim();
            return value.Length <= maxLength ? value : value[..maxLength];
        }
    }
}
