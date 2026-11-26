using Application.Common.Enumerable;
using Application.Services.Order.ProductOrderSrv;
using Entities.Entities;

Payment Pay(long id, MerchantEnum gateway, string status = null) => new() { Id = id, Merchant = new Merchant { BankId = (long)gateway }, GatewayStatus = status };
ProductOrder Order(string id, double amount, params Payment[] payments) => new() { Id = id, IsPaid = true, PaymentPrice = amount, ProductOrderStateId = 22, ProductOrderStatusId = 20, Payments = payments };
void Expect(bool value, string message) { if (!value) throw new Exception(message); Console.WriteLine("PASS " + message); }

var cash = Order("cash", 100, Pay(1, MerchantEnum.zarinpal));
var snapp = Order("snapp", 200, Pay(2, MerchantEnum.snapppay, "SETTLE"));
var returned = Order("returned", 500, Pay(3, MerchantEnum.snapppay, "REVERT"));
var canceled = Order("canceled", 700, Pay(4, MerchantEnum.zarinpal));
canceled.ProductOrderStateId = 25;
var canceledStatus = Order("canceled-status", 800, Pay(5, MerchantEnum.zarinpal));
canceledStatus.ProductOrderStatusId = 21;
var pending = Order("pending", 900, Pay(6, MerchantEnum.zarinpal));
pending.IsPaid = false;
var retried = Order("retried", 300, Pay(7, MerchantEnum.snapppay, "CANCEL"), Pay(8, MerchantEnum.zarinpal));
var partialReturn = Order("partial", 80, Pay(9, MerchantEnum.snapppay, " settle "));
partialReturn.ProductOrderStateId = 24;
var orders = new[] { cash, snapp, returned, canceled, canceledStatus, pending, retried, partialReturn }.AsQueryable();
Expect(orders.WithPaymentGateway(MerchantEnum.snapppay).Count() == 3, "gateway filtering uses the latest payment");
Expect(orders.WithPaymentGateway(MerchantEnum.zarinpal).Count() == 5, "retried payments belong to their final gateway");
Expect(orders.SuccessfulPayments().Sum(o => o.PaymentPrice) == 680, "successful total excludes unpaid, canceled and reversed orders");
Expect(orders.WithPaymentGateway(MerchantEnum.snapppay).SuccessfulPayments().Sum(o => o.PaymentPrice) == 280, "gateway totals retain updated amounts for partial returns");
Expect(orders.WithPaymentGateway(null).Count() == 8, "clearing the gateway keeps all matching orders");
