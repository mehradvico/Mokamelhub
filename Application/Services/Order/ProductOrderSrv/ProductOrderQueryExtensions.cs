using Application.Common.Enumerable;
using Entities.Entities;
using System.Linq;

namespace Application.Services.Order.ProductOrderSrv
{
    public static class ProductOrderQueryExtensions
    {
        public static IQueryable<ProductOrder> WithPaymentGateway(this IQueryable<ProductOrder> query, MerchantEnum? gateway)
        {
            if (!gateway.HasValue) return query;
            var bankId = (long)gateway.Value;
            return query.Where(order => order.Payments.OrderByDescending(p => p.Id).Take(1)
                .Any(p => p.Merchant != null && p.Merchant.BankId == bankId));
        }

        public static IQueryable<ProductOrder> SuccessfulPayments(this IQueryable<ProductOrder> query)
        {
            var snappPayId = (long)MerchantEnum.snapppay;
            return query.Where(order => order.IsPaid &&
                order.ProductOrderStateId != (long)ProductOrderStateEnum.ProductOrderState_Canceled &&
                // Status 21 is labeled "canceled" in the panel (legacy enum name).
                order.ProductOrderStatusId != (long)ProductOrderStatusEnum.ProductOrderStatus_Delivered &&
                (!order.Payments.OrderByDescending(p => p.Id).Take(1)
                    .Any(p => p.Merchant != null && p.Merchant.BankId == snappPayId) ||
                 order.Payments.OrderByDescending(p => p.Id).Take(1)
                    .Any(p => p.Merchant != null && p.Merchant.BankId == snappPayId &&
                        p.GatewayStatus != null && p.GatewayStatus.Trim().ToUpper() == "SETTLE")));
        }
    }
}
