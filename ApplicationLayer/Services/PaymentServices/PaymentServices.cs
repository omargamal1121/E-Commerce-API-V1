using Application.DtoModels.PaymentDtos;
using Application.Interfaces;
using Application.Services.CollectionServices;
using Application.Services.EmailServices;
using Application.Services.OrderServices;
using Application.Services.PaymentMethodsServices;
using Application.Services.PaymentProccessor;
using Application.Services.PayMobServices;
using Application.Services.ProductServices;
using Application.Services.ProductVariantServices;
using Application.Services.SubCategoryServices;
using Application.Services.UserOperationServices;
using Domain.Enums;
using Domain.Models;
using Hangfire;
using Infrastructure.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Application.Services.PaymentServices
{
    public interface IPaymentServices
    {
        Task<Result<PaymentResponseDto>> CreateOrderPaymentAsync(string ordernumber, string? currency, string? notes, string? userid);
        Task<Result<PaymentResponseDto>> CreatePaymentMethod(string ordernumber, CreatePaymentOfCustomer paymentdto, string? userid);
        Task<Result<PaymentResponseDto>> CreatePaymentByMethodId(string ordernumber, CreatePaymentByMethodIdDto paymentdto, string? userid);
        Task<Result<int>> UpdatePaymentAfterPaid(int orderid, string TransactionId, long orderidofpaymob, PaymentStatus status);
        Task<Result<int>> UpdateCashOnDeliveryPaymentToPaid(int paymentId, string transactionId);
    }

    public class PaymentServices : IPaymentServices
    {
        private readonly IPaymentMethodsServices _paymentMethodsServices;
		private readonly IProductVariantCacheHelper _productVariantCacheHelper;
		private readonly IProductCacheManger _productCacheManger;
		private readonly ICollectionCacheHelper _collectionCacheHelper;
		private readonly ISubCategoryCacheHelper _subCategoryCacheHelper;
		private readonly IOrderServices _orderservices;
        private readonly IBackgroundJobClient _backgroundJobClient;
        private readonly IPaymentProcessor _paymentProcessor;
        private readonly IPaymobIntentionService _paymobIntentionService;
        private readonly IErrorNotificationService _errorNotificationService;
        private readonly IUserOperationServices _UserOperationServices;
        private readonly IUnitOfWork _unitOfWork;
        private readonly IOrderCacheHelper _orderCacheHelper;   
		private readonly ILogger<PaymentServices> _logger;

        public PaymentServices(
			  ISubCategoryCacheHelper subCategoryCacheHelper,
			IProductVariantCacheHelper productVariantCacheHelper,
			IProductCacheManger productCacheManger,
			ICollectionCacheHelper collectionCacheHelper,
			IOrderCacheHelper orderCacheHelper,
			IOrderServices orderservices,
            IUserOperationServices UserOperationServices,
            IPaymentProcessor paymentProcessor,
            IPaymentMethodsServices paymentMethodsServices, 
            IUnitOfWork unitOfWork, 
            ILogger<PaymentServices> logger, 
            IBackgroundJobClient backgroundJobClient, 
            IErrorNotificationService errorNotificationService,
            IPaymobIntentionService? paymobIntentionService = null)
        {
			_subCategoryCacheHelper = subCategoryCacheHelper;
			_productVariantCacheHelper = productVariantCacheHelper;
			_collectionCacheHelper = collectionCacheHelper;
			_productCacheManger = productCacheManger;
			_orderCacheHelper = orderCacheHelper;
			_UserOperationServices = UserOperationServices;
            _orderservices = orderservices;
            _paymentProcessor = paymentProcessor;
            _paymobIntentionService = paymobIntentionService!;
            _paymentMethodsServices = paymentMethodsServices;
            _unitOfWork = unitOfWork;
            _backgroundJobClient = backgroundJobClient;
            _errorNotificationService = errorNotificationService;
            _logger = logger;
        }

        public async Task<Result<int>> UpdatePaymentAfterPaid(int orderId, string transactionId, long providerOrderId, PaymentStatus status)
        {
            _logger.LogInformation("Starting UpdatePaymentAfterPaid for order {OrderId} with status {Status}", orderId, status);

            try
            {
                if (string.IsNullOrEmpty(transactionId))
                {
                    _logger.LogWarning("Transaction ID is null or empty for order {OrderId}", orderId);
                    return Result<int>.Fail("Transaction ID is required", 400, null);
                }

                var latestPayment = await _unitOfWork.Repository<Payment>()
                    .GetAll()
                    .Where(p => p.OrderId == orderId && p.ProviderOrderId == providerOrderId)
                    .OrderByDescending(p => p.Id)
                    .FirstOrDefaultAsync();

                if (latestPayment == null)
                {
                    _logger.LogWarning("Payment not found for order {OrderId} with provider order ID {ProviderOrderId}", orderId, providerOrderId);
                    return Result<int>.Fail("Payment not found", 404, null);
                }

                await _unitOfWork.Payment.LockPaymentForUpdateAsync(latestPayment.Id);
                var payment= await _unitOfWork.Repository<Payment>().GetByIdAsync(latestPayment.Id);
                if (payment is null)
                {
                    _logger.LogWarning("Payment {PaymentId} not found after lock", latestPayment.Id);
                    return Result<int>.Fail("Payment not found", 404, null);
                }

                if (payment.Status == status)
                {
                    _logger.LogWarning("Payment {PaymentId} already has status {Status}, duplicate payment attempt", latestPayment.Id, status);
                    return Result<int>.Fail("Payment is already in this status", 400, null);
                }

                if (payment.Status == PaymentStatus.Completed)
                {
                    _logger.LogWarning("Payment {PaymentId} is already completed, cannot update to {Status}", latestPayment.Id, status);
                    return Result<int>.Fail("Payment is already completed", 400, null);
                }

				payment.Status = status;
				payment.TransactionId = transactionId;
				payment.ModifiedAt = DateTime.UtcNow;

                _logger.LogInformation("Updating payment {PaymentId} with status {Status} and transaction ID {TransactionId}",
					payment.Id, status, transactionId);

                var updated = _unitOfWork.Repository<Payment>().Update(payment);
                if (!updated)
                {
                    _logger.LogError("Payment update failed for Payment ID {PaymentId}", payment.Id);
                    return Result<int>.Fail("Failed to update payment", 500, null);
                }
				
                _logger.LogInformation("Payment {PaymentId} updated successfully", payment.Id);
				_ = RemoveCacheAndRelated();
				return Result<int>.Ok(payment.Id);
            }
            catch (DbUpdateConcurrencyException e)
            {
                _logger.LogWarning(e, "Concurrency conflict while updating payment for order {OrderId}", orderId);
                return Result<int>.Fail("Payment was modified by another process.", 409, null);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error updating payment for order {OrderId}", orderId);
                
                _backgroundJobClient.Enqueue(() =>
                    _errorNotificationService.SendErrorNotificationAsync("Error in UpdatePaymentAfterPaid", ex.Message));
                
                return Result<int>.Fail("Error while updating payment", 500, null);
            }
        }

        public async Task<Result<int>> UpdateCashOnDeliveryPaymentToPaid(int paymentId, string transactionId)
        {
            _logger.LogInformation("Starting UpdateCashOnDeliveryPaymentToPaid for payment {PaymentId}", paymentId);

            try
            {
               
                var tran= await _unitOfWork.BeginTransactionAsync();

                await _unitOfWork.Payment.LockPaymentForUpdateAsync(paymentId);
                var payment = await _unitOfWork.Payment.GetCODPayment(paymentId);

                if (payment == null)
                {
					await tran.RollbackAsync();

					_logger.LogWarning("Payment not found with ID {PaymentId}", paymentId);
                    return Result<int>.Fail("Payment not found", 404, null);
                }

                if (payment.Status == PaymentStatus.Completed)
                {
					await tran.RollbackAsync();

					_logger.LogWarning("Payment {PaymentId} is not a cash on delivery payment. Current status: {Status}", paymentId, payment.Status);
                    return Result<int>.Fail("Payment is Already Paid", 400, null);
                }

               

                payment.Status = PaymentStatus.Completed;
                payment.TransactionId = transactionId;
                payment.ModifiedAt = DateTime.UtcNow;

                _logger.LogInformation("Updating cash on delivery payment {PaymentId} to completed with transaction ID {TransactionId}",
                    payment.Id, transactionId);

                var updated = _unitOfWork.Repository<Payment>().Update(payment);
                if (!updated)
                {
					await tran.RollbackAsync();

					_logger.LogError("Payment update failed for Payment ID {PaymentId}", payment.Id);
                    return Result<int>.Fail("Failed to update payment", 500, null);
                }

                var orderUpdateResult = await _orderservices.UpdateOrderAfterPaid(payment.OrderId, OrderStatus.Confirmed);
                if (!orderUpdateResult.Success)
                {
                   await  tran.RollbackAsync();
                    _logger.LogError("Failed to update order status to Confirmed for payment {PaymentId}", paymentId);
                    return Result<int>.Fail("Failed to update order status", 500, null);
                }
                await _unitOfWork.CommitAsync();
				await tran.CommitAsync();


				_logger.LogInformation("Cash on delivery payment {PaymentId} updated successfully", payment.Id);
                _ = RemoveCacheAndRelated();
                return Result<int>.Ok(payment.Id);
            }
            catch (DbUpdateConcurrencyException e)
            {
                _logger.LogWarning(e, "Concurrency conflict while updating cash on delivery payment {PaymentId}", paymentId);
                return Result<int>.Fail("Payment was modified by another process.", 409, null);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error updating cash on delivery payment {PaymentId}", paymentId);
                
                _backgroundJobClient.Enqueue(() =>
                    _errorNotificationService.SendErrorNotificationAsync("Error in UpdateCashOnDeliveryPaymentToPaid", ex.Message));
                
                return Result<int>.Fail("Error while updating payment", 500, null);
            }
        }

        public Task<Result<PaymentResponseDto>> CreateOrderPaymentAsync(string ordernumber, string? currency, string? notes, string? userid)
        {
            _logger.LogInformation("Starting CreateOrderPaymentAsync for order {OrderNumber} by user {UserId}", ordernumber, userid);

            return CreatePaymentCoreAsync(
                ordernumber,
                paymentMethodId: null,
                paymentMethodEnum: null,
                walletPhoneNumber: null,
                currency: string.IsNullOrWhiteSpace(currency) ? "EGP" : currency,
                notes: notes,
                userid: userid);
        }

        public async Task<Result<PaymentResponseDto>> CreatePaymentMethod(string ordernumber, CreatePaymentOfCustomer paymentdto, string? userid)
        {
            _logger.LogInformation("Starting CreatePaymentMethod for order {OrderNumber} by user {UserId}", ordernumber, userid);

            if (paymentdto == null)
            {
                _logger.LogWarning("CreatePaymentMethod called with null DTO by user {UserId}", userid);
                return Result<PaymentResponseDto>.Fail("Payment data is required.");
            }

            return await CreatePaymentCoreAsync(
                ordernumber,
                paymentMethodId: null,
                paymentMethodEnum: paymentdto.PaymentMethod,
                walletPhoneNumber: paymentdto.WalletPhoneNumber,
                currency: paymentdto.Currency,
                notes: paymentdto.Notes,
                userid: userid);
        }

        public async Task<Result<PaymentResponseDto>> CreatePaymentByMethodId(string ordernumber, CreatePaymentByMethodIdDto paymentdto, string? userid)
        {
            _logger.LogInformation("Starting CreatePaymentByMethodId for order {OrderNumber} by user {UserId}",
                ordernumber, userid);

            if (paymentdto == null)
            {
                _logger.LogWarning("CreatePaymentByMethodId called with null DTO by user {UserId}", userid);
                return Result<PaymentResponseDto>.Fail("Payment data is required.");
            }

            return await CreatePaymentCoreAsync(
                ordernumber,
                paymentMethodId: paymentdto.PaymentMethodId,
                paymentMethodEnum: null,
                walletPhoneNumber: null,
                currency: paymentdto.Currency,
                notes: paymentdto.Notes,
                userid: userid);
        }

        private async Task<Result<PaymentResponseDto>> CreatePaymentCoreAsync(
            string ordernumber,
            int? paymentMethodId,
            PaymentMethodEnums? paymentMethodEnum,
            string? walletPhoneNumber,
            string currency,
            string? notes,
            string? userid)
        {
            if (string.IsNullOrEmpty(ordernumber))
            {
                _logger.LogWarning("CreatePayment called with null order number by user {UserId}", userid);
                return Result<PaymentResponseDto>.Fail("Order number is required.");
            }

            using var transaction = await _unitOfWork.BeginTransactionAsync();
            
            try
            {
            
                var order= await _unitOfWork.Order
                   .GetOrderByNumberAsync(ordernumber);
                if (order == null)
                {
                    _logger.LogWarning("Order not found with number {OrderNumber}", ordernumber);
                    await transaction.RollbackAsync();
                    return Result<PaymentResponseDto>.Fail("Order not found.");
                }
                
                await _unitOfWork.Order.LockOrderForUpdateAsync(order.Id);

                bool isGuestOrder = string.IsNullOrEmpty(order.CustomerId);
                bool isGuestRequest = string.IsNullOrEmpty(userid);

                if ((isGuestOrder && !isGuestRequest) || (!isGuestOrder && order.CustomerId != userid))
                {
                    _logger.LogWarning("Order {OrderId} access mismatch. Order Customer: '{OrderCust}', Request User: '{ReqUser}'", 
                        order.Id, order.CustomerId, userid);
                    await transaction.RollbackAsync();
                    return Result<PaymentResponseDto>.Fail("Unauthorized access to this order.");
                }

                if (order.Status is OrderStatus.Confirmed or OrderStatus.Processing or OrderStatus.Shipped or OrderStatus.Delivered or OrderStatus.Complete)
                {
                    _logger.LogWarning("Order {OrderId} is already paid. Current status: {Status}", order.Id, order.Status);
                    await transaction.RollbackAsync();
                    return Result<PaymentResponseDto>.Fail("Order is already paid.", 400);
                }

                if (order.Status is OrderStatus.CancelledByUser or OrderStatus.CancelledByAdmin)
                {
                    _logger.LogWarning("Order {OrderId} is cancelled. Current status: {Status}", order.Id, order.Status);
                    await transaction.RollbackAsync();
                    return Result<PaymentResponseDto>.Fail("Order is cancelled.", 400);
                }

                if (order.PaymentType == PaymentType.Online &&
                    (order.Status == OrderStatus.PaymentExpired || order.CreatedAt?.AddMinutes(30) <= DateTime.UtcNow))
                {
                    bool transitionedToExpired = false;
                    if (order.Status == OrderStatus.PendingPayment)
                    {
                        order.Status = OrderStatus.PaymentExpired;
                        await _unitOfWork.CommitAsync();
                        await transaction.CommitAsync();
                        transitionedToExpired = true;
                    }
                    else
                    {
                        await transaction.RollbackAsync();
                    }

                    if (transitionedToExpired)
                    {
                        _backgroundJobClient.Enqueue(() => _orderservices.RestockOrderItemsInBackground(order.Id));
                    }

                    return Result<PaymentResponseDto>.Fail("Order expired. Please create a new order.", 400);
                }

                if (order.Status != OrderStatus.PendingPayment)
                {
                    _logger.LogWarning("Order {OrderId} is not eligible for payment. Current status: {Status}", order.Id, order.Status);
                    await transaction.RollbackAsync();
                    return Result<PaymentResponseDto>.Fail("This order cannot be paid due to its current status.", 400);
                }

                var lastpayment = await _unitOfWork.Repository<Payment>().GetAll()
                    .Where(p => p.OrderId == order.Id)
                    .OrderBy(p => p.CreatedAt)
                    .ThenBy(p => p.Id)
                    .LastOrDefaultAsync();

                if (order.PaymentType == PaymentType.COD)
                {
                    var codMethodId = await _unitOfWork.Repository<PaymentMethod>()
                        .GetAll()
                        .Where(p => p.Method == PaymentMethodEnums.CashOnDelivery && p.IsActive && p.DeletedAt == null)
                        .Select(p => (int?)p.Id)
                        .FirstOrDefaultAsync();

                    var paymobProviderId = await _unitOfWork.Repository<PaymentProvider>()
                        .GetAll()
                        .Where(p => p.Provider == PaymentProviderEnums.Paymob)
                        .Select(p => p.Id)
                        .FirstOrDefaultAsync();

                    if (paymobProviderId == 0)
                    {
                        await transaction.RollbackAsync();
                        return Result<PaymentResponseDto>.Fail("Payment provider not configured.", 500);
                    }

                    var codPayment = new Payment
                    {
                        Amount = order.Total,
                        Status = PaymentStatus.Pending,
                        PaymentMethodId = codMethodId,
                        PaymentProviderId = paymobProviderId,
                        OrderId = order.Id,
                        CustomerId = string.IsNullOrWhiteSpace(userid) ? null : userid,
                        CreatedAt = DateTime.UtcNow
                    };

                    var createdCodPayment = await _unitOfWork.Repository<Payment>().CreateAsync(codPayment);
                    if (createdCodPayment == null)
                    {
                        await transaction.RollbackAsync();
                        return Result<PaymentResponseDto>.Fail("Error while creating payment.");
                    }

                    if (!string.IsNullOrWhiteSpace(userid))
                    {
                        await _UserOperationServices.AddUserOpreationAsync(
                            $"Created payment for order {order.Id}",
                            Opreations.AddOpreation,
                            userid,
                            createdCodPayment.Id);
                    }

                    await _unitOfWork.CommitAsync();
                    await transaction.CommitAsync();

                    _backgroundJobClient.Enqueue(() => _orderservices.ConfirmOrderAsync(order.Id, userid, true, false, null));

                    return Result<PaymentResponseDto>.Ok(new PaymentResponseDto
                    {
                        IsRedirectRequired = false,
                        RedirectUrl = null,
                        Message = "Cash on Delivery selected. No redirect required.",
                        Paymentid = createdCodPayment.Id
                    });
                }

                // Online payment: reuse unexpired ClientSecret if amount matches; reject if intention expired
                if (lastpayment is not null &&
                    lastpayment.Status == PaymentStatus.Pending &&
                    !string.IsNullOrWhiteSpace(lastpayment.ClientSecret))
                {
                    if (lastpayment.ExpiresAt.HasValue && lastpayment.ExpiresAt.Value <= DateTime.UtcNow)
                    {
                        await transaction.RollbackAsync();
                        _logger.LogInformation("Payment intention expired for order {OrderId}", order.Id);
                        return Result<PaymentResponseDto>.Fail("payment time is over", 400);
                    }

                    if (lastpayment.ExpiresAt.HasValue &&
                        lastpayment.ExpiresAt.Value > DateTime.UtcNow &&
                        lastpayment.Amount == order.Total)
                    {
                        var checkoutUrlResult = await _paymobIntentionService.BuildCheckoutUrlAsync(lastpayment.ClientSecret);
                        if (!checkoutUrlResult.Success || string.IsNullOrWhiteSpace(checkoutUrlResult.Data))
                        {
                            await transaction.RollbackAsync();
                            return Result<PaymentResponseDto>.Fail(checkoutUrlResult.Message ?? "Failed to build checkout URL.", checkoutUrlResult.StatusCode);
                        }

                        await transaction.RollbackAsync();
                        _logger.LogInformation("Reusing active Paymob intention {IntentionId} for order {OrderId}",
                            lastpayment.IntentionId, order.Id);

                        return Result<PaymentResponseDto>.Ok(new PaymentResponseDto
                        {
                            IsRedirectRequired = true,
                            RedirectUrl = checkoutUrlResult.Data,
                            Message = "Redirect to the provided link to complete payment.",
                            Paymentid = lastpayment.Id,
                            ProviderOrderId = lastpayment.ProviderOrderId
                        });
                    }
                }

                var providerId = await _unitOfWork.Repository<PaymentProvider>()
                    .GetAll()
                    .Where(p => p.Provider == PaymentProviderEnums.Paymob)
                    .Select(p => p.Id)
                    .FirstOrDefaultAsync();

                if (providerId == 0)
                {
                    await transaction.RollbackAsync();
                    return Result<PaymentResponseDto>.Fail("Payment provider not configured.", 500);
                }

                if (lastpayment != null && lastpayment.Status == PaymentStatus.Pending)
                {
                    lastpayment.Status = PaymentStatus.Failed;
                    lastpayment.ModifiedAt = DateTime.UtcNow;
                    _unitOfWork.Repository<Payment>().Update(lastpayment);
                }

                var payment = new Payment
                {
                    Amount = order.Total,
                    Status = PaymentStatus.Pending,
                    PaymentMethodId = null,
                    PaymentProviderId = providerId,
                    OrderId = order.Id,
                    CustomerId = string.IsNullOrWhiteSpace(userid) ? null : userid,
                    CreatedAt = DateTime.UtcNow
                };

                var onlinePaymentDto = new CreatePaymentOfCustomer
                {
                    Currency = currency,
                    Notes = notes
                };
                var onlinePaymentResult = await ProcessOnlinePayment(onlinePaymentDto, order, payment);
                if (!onlinePaymentResult.Success)
                {
                    await transaction.RollbackAsync();
                    return Result<PaymentResponseDto>.Fail(onlinePaymentResult.Message);
                }

                var response = onlinePaymentResult.Data!;
              
                var createdPayment = await _unitOfWork.Repository<Payment>().CreateAsync(payment);
                // await _unitOfWork.CommitAsync();  // Removed intermediate commit

                if (createdPayment == null)
                {
                    _logger.LogError("Payment creation failed for user {UserId}", userid);
                    await transaction.RollbackAsync();
                    return Result<PaymentResponseDto>.Fail("Error while creating payment.");
                }

                if (!string.IsNullOrWhiteSpace(userid))
                {
                    var logResult = await _UserOperationServices.AddUserOpreationAsync(
                        $"Created payment for order {order.Id}",
                        Opreations.AddOpreation,
                        userid,
                        createdPayment.Id
                    );

                    if (!logResult.Success)
                    {
                        _logger.LogWarning("Failed to log user operation for Payment ID {Id}", createdPayment.Id);
                    }
                }
                await _unitOfWork.CommitAsync();
                await transaction.CommitAsync();

                response!.Paymentid = createdPayment.Id;

                _logger.LogInformation("Payment created successfully with ID {Id}", createdPayment.Id);
                
                _backgroundJobClient.Schedule(() =>
                    CheckAndUpdatePaymentStatusAsync(createdPayment.Id),
                    TimeSpan.FromMinutes(21));

				return Result<PaymentResponseDto>.Ok(response!);
            }
           
            catch (DbUpdateException e)
            {
                _logger.LogWarning(e,
                    "Unique constraint violation while creating payment. Order: {OrderNumber}, User: {UserId}",
                    ordernumber, userid);

                await transaction.RollbackAsync();

                var inner = e.InnerException;
                var isDuplicate = false;
                if (inner is MySqlConnector.MySqlException mysqlEx1 && mysqlEx1.Number == 1062)
                {
                    isDuplicate = true;
                }
                else if (inner?.GetType().FullName == "MySql.Data.MySqlClient.MySqlException")
                {
                    var numberProp = inner.GetType().GetProperty("Number");
                    if (numberProp != null && numberProp.GetValue(inner) is int num && num == 1062)
                    {
                        isDuplicate = true;
                    }
                }
                else if (inner?.Message?.Contains("Duplicate entry", StringComparison.OrdinalIgnoreCase) == true
                    || inner?.Message?.Contains("IX_Payments_OrderId_Status_PaymentMethodId", StringComparison.OrdinalIgnoreCase) == true)
                {
                    isDuplicate = true;
                }

                if (isDuplicate)
                {
                    return Result<PaymentResponseDto>.Fail(
                        "A payment is already in progress for this order. Please check your payments history.",
                        409);
                }

                return Result<PaymentResponseDto>.Fail("Database update error.", 500);
            }

            catch (Exception ex)
            {
                _logger.LogError(ex, "Error occurred while creating payment for user {UserId}", userid);

                await transaction.RollbackAsync();

                _backgroundJobClient.Enqueue(() =>
                    _errorNotificationService.SendErrorNotificationAsync("Error in CreatePaymentMethod", ex.Message));

                return Result<PaymentResponseDto>.Fail("Internal server error.", 500);
            }
        }

        private async Task<Result<PaymentResponseDto>> ProcessOnlinePayment(CreatePaymentOfCustomer paymentdto, Domain.Models.Order order, Payment payment)
        {
            var expirationTime = order.CreatedAt?.AddMinutes(30);
            
            if (expirationTime is null || expirationTime <= DateTime.UtcNow)
            {
                return Result<PaymentResponseDto>.Fail("Order has expired.", 400);
            }

            const int intentionExpirationSeconds = 1200; // 20 minutes

            string? governorate = order.Governorate;
            string? city = order.City;
            string? street = order.Street;
           
            string? customerName = order.CustomerName;
            string? phoneNumber = order.PhoneNumber;
            string? email = order.Email;

            if (order.CustomerAddressId.HasValue)
            {
                var address = await _unitOfWork.CustomerAddress.GetAddressByIdAsync(order.CustomerAddressId.Value);
                if (address != null)
                {
                    governorate = address.Country;
                    city = address.City;
                    street = address.StreetAddress;
                  
                    if (string.IsNullOrEmpty(phoneNumber))
                    {
                        phoneNumber = address.PhoneNumber;
                    }
                }
            }

            CreatePayment createPayment = new CreatePayment
            {
                Amount = payment.Amount,
                Currency = paymentdto.Currency,
                CustomerId = payment.CustomerId ?? string.Empty, 
                Notes = paymentdto.Notes,
                Ordernumber = order.OrderNumber,
                PaymentMethod = paymentdto.PaymentMethod,
                WalletPhoneNumber = paymentdto.WalletPhoneNumber,
                CustomerName = customerName,
                PhoneNumber = phoneNumber,
                Email = email,
                Governorate = governorate,
                City = city,
                Street = street,
            };

            var intentionResult = await _paymobIntentionService.CreateIntentionAsync(createPayment, intentionExpirationSeconds);

            if (!intentionResult.Success || intentionResult.Data == null)
            {
                _logger.LogError("Failed to create Paymob intention for order {OrderId}: {Error}", order.Id, intentionResult.Message);
                return Result<PaymentResponseDto>.Fail(intentionResult.Message ?? "Failed to initiate payment.");
            }

            payment.IntentionId = intentionResult.Data.IntentionId;
            payment.ProviderOrderId = intentionResult.Data.PaymobOrderId;
            payment.ClientSecret = intentionResult.Data.ClientSecret;
            payment.ExpiresAt = intentionResult.Data.ExpiresAtUtc;
            payment.IntentionMethods = intentionResult.Data.PaymentMethodsSignature;

            return Result<PaymentResponseDto>.Ok(new PaymentResponseDto
            {
                IsRedirectRequired = true,
                RedirectUrl = intentionResult.Data.CheckoutUrl,
                Message = "Redirect to the provided link to complete payment.",
                ProviderOrderId = intentionResult.Data.PaymobOrderId
            });
        }

        public async Task CheckAndUpdatePaymentStatusAsync(int paymentId)
        {
            _logger.LogInformation("Starting CheckAndUpdatePaymentStatusAsync for payment {PaymentId}", paymentId);

            using var transaction = await _unitOfWork.BeginTransactionAsync();
            
            try
            {
                var payment = await _unitOfWork.Repository<Payment>().GetByIdAsync(paymentId);
                if (payment == null)
                {
                    _logger.LogWarning("Payment {PaymentId} not found", paymentId);
                    return;
                }

                // Lock payment row while we refresh its status
                await _unitOfWork.Payment.LockPaymentForUpdateAsync(paymentId);

                if (payment.Status != PaymentStatus.Pending)
                {
                    _logger.LogInformation("Payment {PaymentId} is not pending (current status: {Status})", paymentId, payment.Status);
                    await transaction.RollbackAsync();
                    return;
                }

                var order = await _unitOfWork.Repository<Domain.Models.Order>().GetByIdAsync(payment.OrderId);
                if (order == null || order.PaymentType == PaymentType.COD)
                {
                    _logger.LogInformation("Skipping status check for payment {PaymentId}: order missing or COD", paymentId);
                    await transaction.RollbackAsync();
                    return;
                }

                var statusResponse = await _paymentProcessor.GetPaymentStatusAsync(payment.ProviderOrderId);

                if (!statusResponse.Success || statusResponse.Data == null)
                {
                    _logger.LogWarning("Failed to fetch status for payment {PaymentId}: {Error}", paymentId, statusResponse.Message);
                    await transaction.RollbackAsync();
                    return;
                }

                var remoteStatus = statusResponse.Data.Status;

                PaymentStatus newStatus = remoteStatus switch
                {
                    "Paid" => PaymentStatus.Completed,
                    "Unpaid" => PaymentStatus.Failed,
                    _ => PaymentStatus.Pending
                };

                if (newStatus == payment.Status)
                {
                    _logger.LogInformation("Payment {PaymentId} status unchanged ({Status})", paymentId, newStatus);
                    await transaction.RollbackAsync();
                    return;
                }

                if (newStatus == PaymentStatus.Failed)
                {
                    bool isIntentionExpired = !payment.ExpiresAt.HasValue || payment.ExpiresAt.Value <= DateTime.UtcNow;
                    bool isOrderExpired = !order.CreatedAt.HasValue || order.CreatedAt.Value.AddMinutes(30) <= DateTime.UtcNow;

                    if (!isIntentionExpired && !isOrderExpired)
                    {
                        _logger.LogInformation(
                            "Payment {PaymentId} is still within active intention/order window; keeping Pending for retry.",
                            paymentId);
                        await transaction.RollbackAsync();
                        return;
                    }

                    payment.Status = PaymentStatus.Failed;
                    payment.ModifiedAt = DateTime.UtcNow;

                    bool shouldExpireOrder = isOrderExpired && order.Status == OrderStatus.PendingPayment;
                    if (shouldExpireOrder)
                    {
                        var expireResult = await _orderservices.UpdateOrderAfterPaid(payment.OrderId, OrderStatus.PaymentExpired);
                        if (!expireResult.Success)
                        {
                            _logger.LogError("Failed to expire order {OrderId} for payment {PaymentId}", payment.OrderId, paymentId);
                            await transaction.RollbackAsync();
                            return;
                        }
                    }

                    await _unitOfWork.CommitAsync();
                    await transaction.CommitAsync();

                    if (shouldExpireOrder)
                    {
                        _backgroundJobClient.Enqueue(() => _orderservices.RestockOrderItemsInBackground(payment.OrderId));
                    }

                    _ = RemoveCacheAndRelated();
                    _logger.LogInformation("Payment {PaymentId} marked Failed (OrderExpired={OrderExpired})", paymentId, shouldExpireOrder);
                    return;
                }

                payment.Status = newStatus;
                payment.ModifiedAt = DateTime.UtcNow;

                var orderUpdateResult = await _orderservices.UpdateOrderAfterPaid(payment.OrderId, OrderStatus.Confirmed);
                if (!orderUpdateResult.Success)
                {
                    _logger.LogError("Failed to update order status to Confirmed for payment {PaymentId}", paymentId);
                    await transaction.RollbackAsync();
                    return;
                }

                await _unitOfWork.CommitAsync();
                await transaction.CommitAsync();
                _ = RemoveCacheAndRelated();
                _logger.LogInformation("Payment {PaymentId} updated to {Status}", paymentId, newStatus);
            }
            catch (DbUpdateConcurrencyException e)
            {
                _logger.LogWarning(e, "Concurrency conflict while updating payment status for {PaymentId}", paymentId);
                await transaction.RollbackAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in CheckAndUpdatePaymentStatusAsync for payment {PaymentId}", paymentId);
                await transaction.RollbackAsync();
                
        
                _backgroundJobClient.Schedule(() =>
                    CheckAndUpdatePaymentStatusAsync(paymentId),
                    TimeSpan.FromMinutes(5));
            }
        }
		private async Task RemoveCacheAndRelated()
		{
			await _orderCacheHelper.ClearOrderCache();
			await _productVariantCacheHelper.RemoveProductCachesAsync();
			await _productCacheManger.ClearProductCache();
			await _collectionCacheHelper.ClearCollectionCache();
			await _subCategoryCacheHelper.ClearSubCategoryCache();

		}
	}
}


