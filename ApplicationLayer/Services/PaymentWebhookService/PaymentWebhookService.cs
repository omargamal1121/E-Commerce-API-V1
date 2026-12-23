using Application.DtoModels.PaymentDtos;
using Domain.Enums;
using Application.Interfaces;
using Domain.Models;
using Application.Services.PaymentServices;
using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Application.Services.EmailServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using Infrastructure.Interfaces;
using Microsoft.EntityFrameworkCore.Storage.Internal;
using Hangfire;

namespace Application.Services.PaymentWebhookService
{
	public interface IPaymentWebhookService
	{
		Task<bool> HandlePaymobAsync(PaymobWebhookDto dto, string receivedHmac);
		Task<bool> HandlePaymobAsync(string rawPayload, string receivedHmac);
	}

	public class PaymentWebhookService : IPaymentWebhookService
	{
		private readonly IErrorNotificationService _errorNotificationService;
		private readonly IUnitOfWork _unitOfWork;
		private readonly ILogger<PaymentWebhookService> _logger;
		private readonly IPaymentServices _paymentServices;
		private readonly IOrderServices _orderServices;
		private readonly IConfiguration _configuration;
		private readonly IBackgroundJobClient _backgroundJobClient;

		private static readonly string[] HmacFieldsOrder = new[]
		{
			"amount_cents", "created_at", "currency", "error_occured", "has_parent_transaction",
			"id", "integration_id", "is_3d_secure", "is_auth", "is_capture", "is_refunded",
			"is_standalone_payment", "is_voided", "order.id", "owner", "pending",
			"source_data.pan", "source_data.sub_type", "source_data.type", "success"
		};

		public PaymentWebhookService(
			IErrorNotificationService errorNotificationService,
			IOrderServices orderServices,
			IPaymentServices paymentServices,
			IUnitOfWork unitOfWork,
			ILogger<PaymentWebhookService> logger,
			IConfiguration configuration,
			IBackgroundJobClient backgroundJobClient)
		{
			_errorNotificationService = errorNotificationService;
			_orderServices = orderServices;
			_paymentServices = paymentServices;
			_unitOfWork = unitOfWork;
			_logger = logger;
			_configuration = configuration;
			_backgroundJobClient = backgroundJobClient;
		}

		public Task<bool> HandlePaymobAsync(PaymobWebhookDto dto, string receivedHmac)
		{
			if (dto?.Obj == null)
			{
				_logger.LogWarning("Paymob webhook has null Obj payload. Ignored.");
				return Task.FromResult(false);
			}

			var rawPayload = JsonConvert.SerializeObject(dto);
			return HandlePaymobAsync(rawPayload, receivedHmac);
		}

		public async Task<bool> HandlePaymobAsync(string rawPayload, string receivedHmac)
		{
			if (string.IsNullOrWhiteSpace(rawPayload) || string.IsNullOrWhiteSpace(receivedHmac))
			{
				_logger.LogWarning("Paymob webhook has empty payload or HMAC. Ignored.");
				return false;
			}

			JObject? rootObj;
			PaymobWebhookDto? dto;
			try
			{
				// Preserve exact raw JSON formatting (especially created_at) for HMAC verification
				rootObj = JsonConvert.DeserializeObject<JObject>(rawPayload, new JsonSerializerSettings
				{
					DateParseHandling = DateParseHandling.None
				});
				dto = rootObj?.ToObject<PaymobWebhookDto>();
			}
			catch (Exception ex)
			{
				_logger.LogWarning(ex, "Failed to parse Paymob webhook JSON payload");
				return false;
			}

			var obj = rootObj?["obj"] as JObject;
			if (dto?.Obj == null || obj == null)
			{
				_logger.LogWarning("Paymob webhook has null Obj payload. Ignored.");
				return false;
			}

			// Validate HMAC using DB provider secret first, then configuration fallback
			string? secretKey = await _unitOfWork.Repository<PaymentProvider>()
				.GetAll()
				.Where(p => p.Provider == PaymentProviderEnums.Paymob)
				.Select(p => p.Hmac)
				.FirstOrDefaultAsync();

			if (string.IsNullOrWhiteSpace(secretKey))
			{
				secretKey = _configuration["Security:Paymob:HMAC"];
			}

			if (string.IsNullOrEmpty(secretKey))
			{
				_logger.LogError("Paymob HMAC secret key not configured");
				return false;
			}

			bool isValid = VerifyPaymobHmac(obj, receivedHmac, secretKey);
			if (!isValid)
			{
				_logger.LogError("HMAC validation failed for Paymob webhook TxnId={TxnId}", dto.Obj.Id);
				return false;
			}

			try
			{
				var webhookResult = await ProcessWebhookData(dto);
				if (!webhookResult.Success)
				{
					return false;
				}
				_logger.LogInformation("Successfully processed Paymob webhook for Order {OrderId}", webhookResult.OrderId);
				return true;
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Error while handling Paymob webhook");
				_ = _errorNotificationService.SendErrorNotificationAsync(ex.Message);
				return false;
			}
		}

		private async Task<(bool Success, int OrderId)> ProcessWebhookData(PaymobWebhookDto dto)
		{
			var transaction = dto.Obj;
		
			var webhook = new PaymentWebhook
			{
				TransactionId = transaction.Id,
				OrderId = 0,
				PaymentMethod = transaction.SourceData?.Type ?? "Unknown",
				Success = transaction.Success,
				Status = transaction.Success ? "Approved" : "Declined",
				AmountCents = transaction.AmountCents,
				Currency = transaction.Currency ?? "EGP",
				SourceSubType = transaction.SourceData?.SubType,
				SourceIssuer = dto.IssuerBank,
				CardLast4 = transaction.SourceData?.PanLast4,
				PaymentProvider = "PayMob",
				ProviderOrderId = transaction.Order?.Id.ToString(),
				RawData = string.Empty,
				HmacVerified = true,
				AuthorizationCode = ExtractAuthorizationCode(transaction),
				ReceiptNumber = ExtractReceiptNumber(transaction),
				Is3DSecure = transaction.SourceData?.Type == "card",
				IsCapture = false,
				IsVoided = false,
				IsRefunded = false,
				IntegrationId = transaction.PaymentKeyClaims?.IntegrationId.ToString(),
				ProfileId = transaction.PaymentKeyClaims?.UserId.ToString(),
				ProcessedAt = DateTime.UtcNow,
				RetryCount = 0,
				WebhookUniqueKey = $"{transaction.Id}_{transaction.Order?.Id}_{transaction.AmountCents}"
			};

			if (transaction.Order != null)
			{
				_logger.LogInformation("Paymob order extra: PaidAmountCents={PaidAmountCents}, PaymentStatus={PaymentStatus}",
					transaction.Order.PaidAmountCents, transaction.Order.PaymentStatus);
				webhook.PaymobOrderId = transaction.Order.Id;
			}

			using var dbTransaction = await _unitOfWork.BeginTransactionAsync();
			try
			{
				long providerOrderId = transaction.Order?.Id ?? 0;
				if (providerOrderId <= 0)
				{
					_logger.LogWarning("Webhook missing Paymob order id. TxnId: {TxnId}", transaction.Id);
					await dbTransaction.RollbackAsync();
					return (false, 0);
				}

				var payment = await _unitOfWork.Repository<Payment>()
					.GetAll()
					.Include(p => p.Order)
					.Where(p => p.ProviderOrderId == providerOrderId)
					.OrderByDescending(p => p.Id)
					.FirstOrDefaultAsync();

				if (payment == null || payment.Order == null)
				{
					_logger.LogWarning("Webhook could not find payment for ProviderOrderId={ProviderOrderId}. TxnId: {TxnId}",
						providerOrderId, transaction.Id);
					await dbTransaction.RollbackAsync();
					return (true, 0);
				}

				var order = payment.Order;
				int localOrderId = order.Id;
				webhook.OrderId = localOrderId;

				// Cross-check merchant_order_id if present
				var merchantOrderNumber = transaction.Order?.MerchantOrderId;
				if (!string.IsNullOrWhiteSpace(merchantOrderNumber) &&
					!string.Equals(merchantOrderNumber, order.OrderNumber, StringComparison.OrdinalIgnoreCase))
				{
					_logger.LogError("Webhook merchant_order_id mismatch for ProviderOrderId={ProviderOrderId}. Expected={Expected}, Received={Received}",
						providerOrderId, order.OrderNumber, merchantOrderNumber);
					await dbTransaction.RollbackAsync();
					return (false, localOrderId);
				}

				// Duplicate webhook idempotency check
				bool isExist = await _unitOfWork.Repository<PaymentWebhook>()
					.GetAll()
					.AnyAsync(w => w.WebhookUniqueKey == webhook.WebhookUniqueKey);

				if (isExist)
				{
					_logger.LogInformation("Duplicate webhook detected with key: {WebhookUniqueKey}", webhook.WebhookUniqueKey);
					await dbTransaction.RollbackAsync();
					return (true, localOrderId);
				}

				// Already paid order: never overwrite
				if (order.Status is OrderStatus.Confirmed or OrderStatus.Processing or OrderStatus.Shipped or OrderStatus.Delivered or OrderStatus.Complete
					|| payment.Status == PaymentStatus.Completed)
				{
					_logger.LogInformation("Order {OrderId} / Payment {PaymentId} is already paid. Webhook processing skipped.",
						order.Id, payment.Id);
					await dbTransaction.RollbackAsync();
					return (true, localOrderId);
				}

				// Validate amount and currency
				long expectedAmountCents = (long)Math.Round(payment.Amount * 100, MidpointRounding.AwayFromZero);
				if (transaction.AmountCents != expectedAmountCents)
				{
					_logger.LogError(
						"Amount mismatch for Order {OrderId}: expected {Expected} piastres, received {Received} piastres. TxnId={TxnId}",
						order.Id, expectedAmountCents, transaction.AmountCents, transaction.Id);
					_ = _errorNotificationService.SendErrorNotificationAsync(
						$"Payment amount mismatch on Order {order.OrderNumber}. Expected {expectedAmountCents} piastres, got {transaction.AmountCents}.");
					await dbTransaction.RollbackAsync();
					return (false, localOrderId);
				}

				if (!string.Equals(transaction.Currency, "EGP", StringComparison.OrdinalIgnoreCase))
				{
					_logger.LogError("Currency mismatch for Order {OrderId}: expected EGP, received {Currency}",
						order.Id, transaction.Currency);
					await dbTransaction.RollbackAsync();
					return (false, localOrderId);
				}

				var updateResult = await UpdatePaymentAndOrderStatus(transaction, payment, order);
				if (!updateResult.Success)
				{
					await dbTransaction.RollbackAsync();
					return (false, localOrderId);
				}

				webhook.PaymentId = updateResult.PaymentId;

				await _unitOfWork.Repository<PaymentWebhook>().CreateAsync(webhook);
				await _unitOfWork.CommitAsync();

				await dbTransaction.CommitAsync();

				await _orderServices.RemoveCacheAndRelated();

				return (true, localOrderId);
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Error processing webhook database updates for TxnId={TxnId}", transaction.Id);
				await dbTransaction.RollbackAsync();
				throw;
			}
		}

    private async Task<(bool Success, int? PaymentId)> UpdatePaymentAndOrderStatus(
        PaymobTransactionObj transaction,
        Payment payment,
        Order order)
    {
        try
        {
            if (transaction.Pending)
            {
                return (true, payment.Id);
            }

            if (transaction.Success && transaction.AmountCents > 0)
            {
                // Set PaymentMethodId from source_data.type (card / wallet)
                var sourceType = transaction.SourceData?.Type?.Trim().ToLowerInvariant();
                PaymentMethodEnums? detectedMethod = sourceType switch
                {
                    "card" => PaymentMethodEnums.Visa,
                    "wallet" => PaymentMethodEnums.Wallet,
                    _ => null
                };

                if (detectedMethod.HasValue)
                {
                    var methodId = await _unitOfWork.Repository<PaymentMethod>()
                        .GetAll()
                        .Where(m => m.Method == detectedMethod.Value && m.PaymentProviderId == payment.PaymentProviderId && m.DeletedAt == null)
                        .Select(m => (int?)m.Id)
                        .FirstOrDefaultAsync();

                    if (methodId.HasValue)
                    {
                        payment.PaymentMethodId = methodId.Value;
                    }
                }

                // Late success for an expired or restocked order -> record for manual review, do not mark paid automatically
                if (order.Status == OrderStatus.PaymentExpired || order.RestockedAt.HasValue)
                {
                    payment.Status = PaymentStatus.PendingManualReview;
                    payment.TransactionId = transaction.Id.ToString();
                    payment.ModifiedAt = DateTime.UtcNow;
                    _unitOfWork.Repository<Payment>().Update(payment);

                    _logger.LogError(
                        "Late successful payment {PaymentId} (TxnId={TxnId}) received for expired/restocked order {OrderId} (Status={Status}). Recorded as PendingManualReview.",
                        payment.Id, transaction.Id, order.Id, order.Status);

                    _ = _errorNotificationService.SendErrorNotificationAsync(
                        $"Late successful payment (Txn {transaction.Id}) received for expired/restocked order {order.OrderNumber}. Marked PendingManualReview for refund/review.");

                    return (true, payment.Id);
                }

                payment.Status = PaymentStatus.Completed;
                payment.TransactionId = transaction.Id.ToString();
                payment.ModifiedAt = DateTime.UtcNow;
                _unitOfWork.Repository<Payment>().Update(payment);

                var orderUpdateResult = await _orderServices.UpdateOrderAfterPaid(order.Id, OrderStatus.Confirmed);
                if (!orderUpdateResult.Success)
                {
                    _logger.LogError("Failed to update order status for order {OrderId}", order.Id);
                    return (false, payment.Id);
                }

                return (true, payment.Id);
            }

            // Failed transaction: keep intention retryable if it has not expired yet
            if (payment.Status == PaymentStatus.Pending && payment.ExpiresAt.HasValue && payment.ExpiresAt.Value > DateTime.UtcNow)
            {
                _logger.LogInformation(
                    "Declined transaction {TxnId} for still-active intention on Payment {PaymentId}; keeping Pending for retry.",
                    transaction.Id, payment.Id);
                return (true, payment.Id);
            }

            if (payment.Status == PaymentStatus.Pending)
            {
                payment.Status = PaymentStatus.Failed;
                payment.TransactionId = transaction.Id.ToString();
                payment.ModifiedAt = DateTime.UtcNow;
                _unitOfWork.Repository<Payment>().Update(payment);
            }

            return (true, payment.Id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in UpdatePaymentAndOrderStatus for order {OrderId}", order.Id);
            return (false, null);
        }
    }


    private bool VerifyPaymobHmac(JObject obj, string receivedHmac, string secretKey)
    {
        try
        {
            var sb = new StringBuilder();
            _logger.LogInformation("=== HMAC Field Extraction ===");

            foreach (var field in HmacFieldsOrder)
            {
                string[] parts = field.Split('.');
                JToken? current = obj;

                foreach (var part in parts)
                {
                    if (current == null || current.Type == JTokenType.Null)
                    {
                        current = null;
                        break;
                    }
                    current = current[part];
                }

                string fieldValue = "";
                if (current == null || current.Type == JTokenType.Null)
                {
                    fieldValue = "";
                }
                else if (current.Type == JTokenType.Boolean)
                {
                    fieldValue = current.Value<bool>() ? "true" : "false";
                }
                else
                {
                    fieldValue = current.ToString();
                }

                sb.Append(fieldValue);
            }

            var dataToHash = sb.ToString();

            using var hmac = new HMACSHA512(Encoding.UTF8.GetBytes(secretKey));
            var hashBytes = hmac.ComputeHash(Encoding.UTF8.GetBytes(dataToHash));
            var calculatedHmac = BitConverter.ToString(hashBytes).Replace("-", "").ToLowerInvariant();

            var calculatedBytes = Encoding.UTF8.GetBytes(calculatedHmac);
            var receivedBytes  = Encoding.UTF8.GetBytes(receivedHmac.Trim().ToLowerInvariant());
            bool isValid = calculatedBytes.Length == receivedBytes.Length
                           && CryptographicOperations.FixedTimeEquals(calculatedBytes, receivedBytes);
            _logger.LogInformation("HMAC validation result: {IsValid}", isValid);

            return isValid;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error calculating HMAC for Paymob webhook");
            return false;
        }
    }

		private string? ExtractAuthorizationCode(PaymobTransactionObj obj) =>
			obj.SourceData?.SubType == "card" ? $"AUTH_{obj.Id}" : null;

		private string? ExtractReceiptNumber(PaymobTransactionObj obj) =>
			obj.SourceData?.SubType == "card" ? $"RECEIPT_{obj.Id}" : null;
	}
}


