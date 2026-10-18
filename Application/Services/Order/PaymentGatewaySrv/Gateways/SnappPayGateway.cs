using Application.Common.Enumerable;
using Application.Services.Order.PaymentGatewaySrv.Dto;
using Application.Services.Order.PaymentGatewaySrv.Iface;
using Application.Services.Order.ProductOrderSrv.Dto;
using Application.Services.Order.SnappPaySrv;
using Application.Services.Order.SnappPaySrv.Dto;
using Application.Services.Order.SnappPaySrv.Iface;
using Entities.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using System;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Application.Services.Order.PaymentGatewaySrv.Gateways
{
    public class SnappPayGateway : IPaymentGateway
    {
        public MerchantEnum Provider => MerchantEnum.snapppay;

        private readonly ISnappPayClient _client;
        private readonly ISnappPayOrderBuilder _orderBuilder;
        private readonly SnappPayOptions _options;

        public SnappPayGateway(
            ISnappPayClient client,
            ISnappPayOrderBuilder orderBuilder,
            IOptions<SnappPayOptions> options)
        {
            _client = client;
            _orderBuilder = orderBuilder;
            _options = options.Value;
        }

        public async Task<GatewayStartResultDto> StartAsync(PaymentStartDto dto, Merchant merchant)
        {
            try
            {
                var orderId = dto.ProductOrderId ?? dto.CallBackId;
                if (string.IsNullOrWhiteSpace(orderId))
                    return Failure("سفارش مرتبط با پرداخت اسنپ‌پی مشخص نیست.");

                if (string.IsNullOrWhiteSpace(dto.CallbackUrl) || !Uri.TryCreate(dto.CallbackUrl, UriKind.Absolute, out var callbackUri) || callbackUri.Scheme != Uri.UriSchemeHttps)
                    return Failure("آدرس بازگشت اسنپ‌پی باید یک آدرس HTTPS معتبر باشد.");

                var order = await _orderBuilder.LoadOrderAsync(orderId);
                if (order == null)
                    return Failure("سفارش مرتبط با پرداخت اسنپ‌پی پیدا نشد.");

                var payload = _orderBuilder.Build(order);
                var expectedToman = payload.ExpectedAmountRial / 10d;
                if (Math.Abs(dto.Amount - expectedToman) >= 1d)
                    return Failure("مبلغ پرداخت با جزئیات سفارش اسنپ‌پی تطابق ندارد.");

                var transactionId = CreateTransactionId(dto.PaymentId);
                var request = new SnappPayPaymentTokenRequest
                {
                    Amount = payload.Request.Amount,
                    CartList = payload.Request.CartList,
                    DiscountAmount = payload.Request.DiscountAmount,
                    ExternalSourceAmount = payload.Request.ExternalSourceAmount,
                    Mobile = NormalizeMobile(order.User?.Mobile ?? dto.User?.Mobile),
                    ForcedPaymentMethodTypes = GetForcedPaymentMethodTypes(),
                    ReturnUrl = dto.CallbackUrl,
                    TransactionId = transactionId
                };

                var response = await _client.CreatePaymentTokenAsync(request);
                if (!response.IsSuccess || string.IsNullOrWhiteSpace(response.Data?.PaymentToken) || string.IsNullOrWhiteSpace(response.Data.PaymentPageUrl))
                    return Failure(response.ErrorMessage ?? "دریافت توکن پرداخت اسنپ‌پی ناموفق بود.");

                return new GatewayStartResultDto
                {
                    IsSuccess = true,
                    PaymentIsLink = true,
                    PaymentUrl = response.Data.PaymentPageUrl,
                    Token = response.Data.PaymentToken,
                    GatewayOrderId = transactionId,
                    GatewayStatus = "PENDING",
                    GatewayAmountRial = payload.ExpectedAmountRial
                };
            }
            catch (Exception ex)
            {
                return Failure(ex.Message);
            }
        }

        public async Task<GatewayCallbackResultDto> CallbackAsync(Payment payment, Merchant merchant, HttpRequest request)
        {
            if (payment == null || string.IsNullOrWhiteSpace(payment.Token) || string.IsNullOrWhiteSpace(payment.GatewayTransactionId))
                return CallbackFailure("اطلاعات تراکنش اسنپ‌پی ناقص است.", false, payment?.GatewayStatus);

            if (!request.HasFormContentType)
                return CallbackFailure("کالبک اسنپ‌پی باید با فرم POST ارسال شود.", false, payment.GatewayStatus);

            var form = await request.ReadFormAsync();
            var transactionId = form["transactionId"].ToString();
            var state = form["state"].ToString();
            var amountText = form["amount"].ToString();

            if (!string.Equals(transactionId, payment.GatewayTransactionId, StringComparison.Ordinal))
                return CallbackFailure("شناسه تراکنش کالبک با سفارش تطابق ندارد.", false, payment.GatewayStatus);

            if (!long.TryParse(amountText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var callbackAmount) ||
                payment.GatewayAmountRial == null || callbackAmount != payment.GatewayAmountRial.Value)
                return CallbackFailure("مبلغ کالبک اسنپ‌پی با سفارش تطابق ندارد.", false, payment.GatewayStatus);

            if (!string.Equals(state, "OK", StringComparison.OrdinalIgnoreCase))
                return CallbackFailure("پرداخت اسنپ‌پی ناموفق یا توسط کاربر لغو شد.", true, "FAILED");

            if (string.Equals(payment.GatewayStatus, "SETTLE", StringComparison.OrdinalIgnoreCase))
                return CallbackSuccess(payment, transactionId, callbackAmount, payment.GatewayVerifiedAt, payment.GatewaySettledAt);

            // طبق مستند (ص ۹) سرویس Verify فقط یک بار فراخوانی می‌شود؛ اگر کاربر چند بار به آدرس بازگشت
            // برگردد یا تراکنش قبلاً Verify شده باشد، Verify دوباره زده نمی‌شود و مستقیم وضعیت استعلام می‌شود.
            return await ReconcileAsync(payment, transactionId, callbackAmount, verifyFirst: !IsAlreadyVerified(payment));
        }

        public async Task<GatewayCallbackResultDto> VerifyPendingAsync(Payment payment, Merchant merchant)
        {
            if (payment == null || string.IsNullOrWhiteSpace(payment.Token) || string.IsNullOrWhiteSpace(payment.GatewayTransactionId))
                return CallbackFailure("اطلاعات تراکنش اسنپ‌پی ناقص است.", false, payment?.GatewayStatus);

            if (payment.GatewayAmountRial == null)
                return CallbackFailure("مبلغ تراکنش اسنپ‌پی ثبت نشده است.", false, payment.GatewayStatus);

            var amountRial = payment.GatewayAmountRial.Value;
            if (string.Equals(payment.GatewayStatus, "SETTLE", StringComparison.OrdinalIgnoreCase))
                return CallbackSuccess(payment, payment.GatewayTransactionId, amountRial, payment.GatewayVerifiedAt, payment.GatewaySettledAt);

            // بدون Verify اولیه: ابتدا وضعیت از اسنپ‌پی استعلام می‌شود (ص ۱۹ تا ۲۱ مستند) و بر اساس آن
            // تراکنش تا Settle جلو می‌رود یا ناموفق اعلام می‌شود.
            return await ReconcileAsync(payment, payment.GatewayTransactionId, amountRial, verifyFirst: false);
        }

        // ماشین حالت Verify/Settle طبق مستند اسنپ‌پی (ص ۱۹ تا ۲۱) که هم کالبک و هم «بررسی مجدد» از آن استفاده می‌کنند.
        private async Task<GatewayCallbackResultDto> ReconcileAsync(Payment payment, string transactionId, long amountRial, bool verifyFirst)
        {
            var verifiedAt = payment.GatewayVerifiedAt;
            string status = null;
            string verifyError = null;

            // مرحله ۱ (ص ۲۰): فراخوانی Verify با Timeout (TimeoutSeconds در تنظیمات، پیش‌فرض ۳۰ ثانیه)
            if (verifyFirst)
            {
                var verify = await _client.VerifyAsync(payment.Token);
                if (verify.IsSuccess)
                {
                    status = "VERIFY";
                    verifiedAt ??= DateTime.Now;
                }
                else
                {
                    verifyError = verify.ErrorMessage;
                }
            }

            // مرحله ۲: Verify پاسخ نداد (Timeout) یا خطا داد، یا قبلاً Verify شده → وضعیت را استعلام کن
            if (status == null)
            {
                var inquiry = await InquireAsync(payment, verifiedAt, verifyError, payment.GatewayStatus);
                if (inquiry.Failure != null)
                    return inquiry.Failure;

                status = inquiry.Status;
            }

            // مرحله ۳: تصمیم‌گیری بر اساس وضعیت
            var pendingRetries = 0;
            while (status != "VERIFY")
            {
                if (status == "SETTLE")
                    return CallbackSuccess(payment, transactionId, amountRial, verifiedAt, DateTime.Now);

                if (status == "CANCEL" || status == "REVERT")
                    return CallbackFailure($"تراکنش اسنپ‌پی در وضعیت {status} قرار دارد.", true, status, verifiedAt);

                if (status != "PENDING")
                    return CallbackFailure($"وضعیت تراکنش اسنپ‌پی برای تسویه معتبر نیست: {status}", false, status, verifiedAt);

                // PENDING → دوباره Verify
                if (pendingRetries++ >= MaxVerifyRetries)
                    return CallbackFailure("تراکنش اسنپ‌پی هنوز در وضعیت PENDING است؛ کمی بعد دوباره بررسی کنید.", false, "PENDING", verifiedAt);

                await Task.Delay(TimeSpan.FromSeconds(2));
                var again = await _client.VerifyAsync(payment.Token);
                if (again.IsSuccess)
                {
                    status = "VERIFY";
                    break;
                }

                var next = await InquireAsync(payment, verifiedAt, again.ErrorMessage, "PENDING");
                if (next.Failure != null)
                    return next.Failure;

                status = next.Status;
            }

            verifiedAt ??= DateTime.Now;

            // Settle (ص ۲۱): اگر Settle پاسخ False داد یا پاسخی نیامد، وضعیت را استعلام کن؛
            // اگر هنوز VERIFY بود دوباره Settle بزن، و اگر SETTLE بود تراکنش موفق است.
            var settle = await _client.SettleAsync(payment.Token);
            if (settle.IsSuccess)
                return CallbackSuccess(payment, transactionId, amountRial, verifiedAt, DateTime.Now);

            for (var attempt = 0; attempt < MaxSettleRetries; attempt++)
            {
                var inquiry = await InquireAsync(payment, verifiedAt, settle.ErrorMessage, "VERIFY");
                if (inquiry.Failure != null)
                    return inquiry.Failure;

                if (inquiry.Status == "SETTLE")
                    return CallbackSuccess(payment, transactionId, amountRial, verifiedAt, DateTime.Now);

                if (inquiry.Status == "CANCEL" || inquiry.Status == "REVERT")
                    return CallbackFailure($"تراکنش اسنپ‌پی در وضعیت {inquiry.Status} قرار دارد.", true, inquiry.Status, verifiedAt);

                if (inquiry.Status != "VERIFY")
                    return CallbackFailure(settle.ErrorMessage, false, inquiry.Status, verifiedAt);

                await Task.Delay(TimeSpan.FromSeconds(2));
                settle = await _client.SettleAsync(payment.Token);
                if (settle.IsSuccess)
                    return CallbackSuccess(payment, transactionId, amountRial, verifiedAt, DateTime.Now);
            }

            // آخرین استعلام بعد از آخرین تلاش Settle
            var last = await InquireAsync(payment, verifiedAt, settle.ErrorMessage, "VERIFY");
            if (last.Failure != null)
                return last.Failure;

            if (last.Status == "SETTLE")
                return CallbackSuccess(payment, transactionId, amountRial, verifiedAt, DateTime.Now);

            if (last.Status == "CANCEL" || last.Status == "REVERT")
                return CallbackFailure($"تراکنش اسنپ‌پی در وضعیت {last.Status} قرار دارد.", true, last.Status, verifiedAt);

            return CallbackFailure(settle.ErrorMessage, false, last.Status, verifiedAt);
        }

        // سرویس Get Payment Status (ص ۱۹): وضعیت را برمی‌گرداند یا یک نتیجهٔ ناموفق آمادهٔ برگشت.
        private async Task<(string Status, GatewayCallbackResultDto Failure)> InquireAsync(
            Payment payment, DateTime? verifiedAt, string preferredError, string failureStatus)
        {
            var result = await _client.GetPaymentStatusAsync(payment.Token);
            if (!result.IsSuccess)
                return (null, CallbackFailure(preferredError ?? result.ErrorMessage, false, failureStatus, verifiedAt));

            if (!AmountMatches(result.Data, payment.GatewayAmountRial))
                return (null, CallbackFailure("مبلغ استعلام اسنپ‌پی با سفارش تطابق ندارد.", true, "FAILED", verifiedAt));

            return (NormalizeStatus(result.Data?.Status), null);
        }

        private static bool IsAlreadyVerified(Payment payment) =>
            payment.GatewayVerifiedAt != null ||
            string.Equals(payment.GatewayStatus, "VERIFY", StringComparison.OrdinalIgnoreCase);

        private static GatewayStartResultDto Failure(string message) => new()
        {
            IsSuccess = false,
            ErrorMessage = message
        };

        private static GatewayCallbackResultDto CallbackSuccess(Payment payment, string transactionId, long amountRial, DateTime? verifiedAt, DateTime? settledAt) => new()
        {
            IsSuccess = true,
            IsFinal = true,
            RefNumber = transactionId,
            Token = payment.Token,
            GatewayStatus = "SETTLE",
            GatewayAmountRial = amountRial,
            VerifiedAt = verifiedAt,
            SettledAt = settledAt,
            Description = "پرداخت اسنپ‌پی با موفقیت Verify و Settle شد."
        };

        private static GatewayCallbackResultDto CallbackFailure(string message, bool isFinal, string status, DateTime? verifiedAt = null) => new()
        {
            IsSuccess = false,
            IsFinal = isFinal,
            ErrorMessage = message,
            Description = message,
            GatewayStatus = status,
            // اگر Verify انجام شده ولی Settle نه، زمان Verify ذخیره می‌شود تا تلاش بعدی Verify را تکرار نکند.
            VerifiedAt = verifiedAt
        };

        private static bool AmountMatches(SnappPayPaymentStatusResponse status, long? expectedAmount) =>
            status != null && expectedAmount.HasValue && status.Amount == expectedAmount.Value;

        private static string NormalizeStatus(string status) => status?.Trim().ToUpperInvariant();

        private static string NormalizeMobile(string mobile)
        {
            var digits = new string((mobile ?? string.Empty).Where(char.IsDigit).ToArray());
            if (digits.StartsWith("0098")) digits = digits[4..];
            else if (digits.StartsWith("98")) digits = digits[2..];
            if (digits.StartsWith("0")) digits = digits[1..];

            if (digits.Length != 10 || !digits.StartsWith("9"))
                throw new InvalidOperationException("شماره موبایل سفارش برای اسنپ‌پی معتبر نیست.");

            return $"+98{digits}";
        }

        private const int MaxSettleRetries = 3;

        // وضعیت PENDING در مستند یعنی «دوباره Verify»؛ حداکثر این تعداد بار تلاش می‌شود.
        private const int MaxVerifyRetries = 3;

        // اسنپ‌پی می‌خواهد این پارامتر در حالت عادی کلاً ارسال نشود؛ لیست خالی هم ارسال حساب می‌شود.
        private System.Collections.Generic.List<string> GetForcedPaymentMethodTypes()
        {
            var types = _options.PaymentMethodTypes?.Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
            return types != null && types.Count > 0 ? types : null;
        }

        private static string CreateTransactionId(long paymentId)
        {
            const string alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
            var value = paymentId;
            var builder = new StringBuilder();
            do
            {
                builder.Insert(0, alphabet[(int)(value % 36)]);
                value /= 36;
            } while (value > 0);

            var encoded = builder.ToString().PadLeft(4, '0');
            var result = $"M{encoded}";
            if (result.Length > 10)
                throw new InvalidOperationException("شناسه پرداخت برای ساخت transactionId اسنپ‌پی بیش از حد بزرگ است.");

            return result;
        }
    }
}
