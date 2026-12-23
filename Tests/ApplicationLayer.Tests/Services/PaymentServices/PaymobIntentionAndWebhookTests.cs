using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Application.DtoModels.PaymentDtos;
using Application.Interfaces;
using Application.Services;
using Application.Services.AdminOperationServices;
using Application.Services.CartServices;
using Application.Services.CollectionServices;
using Application.Services.EmailServices;
using Application.Services.OrderServices;
using Application.Services.PaymentMethodsServices;
using Application.Services.PaymentProccessor;
using Application.Services.PaymentServices;
using Application.Services.PaymentWebhookService;
using Application.Services.PayMobServices;
using Application.Services.ProductServices;
using Application.Services.ProductVariantServices;
using Application.Services.PromoCodeServices;
using Application.Services.SubCategoryServices;
using Application.Services.UserOperationServices;
using Domain.Enums;
using Domain.Models;
using Hangfire;
using Infrastructure.Context;
using Infrastructure.Repository;
using Infrastructure.UOW;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json.Linq;
using Xunit;

namespace ApplicationLayer.Tests.Services.PaymentServices
{
    public class PaymobIntentionAndWebhookTests : IDisposable
    {
        private const string TestHmacSecret = "3CFB5ABCC9A4EBB40FFA9C1E8E80630C";

        private readonly SqliteConnection _connection;
        private readonly AppDbContext _dbContext;
        private readonly UnitOfWork _unitOfWork;
        private readonly OrderCommandService _orderCommandService;
        private readonly Application.Services.PaymentServices.PaymentServices _paymentServices;
        private readonly PaymentWebhookService _webhookService;

        private readonly Mock<IPaymobIntentionService> _mockIntentionService = new();
        private readonly Mock<IPaymentProcessor> _mockPaymentProcessor = new();
        private readonly Mock<IBackgroundJobClient> _mockBackgroundJobs = new();
        private readonly Mock<IOrderCacheHelper> _mockOrderCache = new();
        private readonly Mock<IProductVariantCacheHelper> _mockVariantCache = new();
        private readonly Mock<IProductCacheManger> _mockProductCache = new();
        private readonly Mock<ICollectionCacheHelper> _mockCollectionCache = new();
        private readonly Mock<ISubCategoryCacheHelper> _mockSubCategoryCache = new();

        public PaymobIntentionAndWebhookTests()
        {
            _connection = new SqliteConnection("DataSource=:memory:");
            _connection.Open();

            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(_connection)
                .Options;

            _dbContext = new AppDbContext(options);
            _dbContext.Database.EnsureCreated();

            var loggerFactory = NullLoggerFactory.Instance;
            var orderRepo = new SqliteOrderRepository(_dbContext, loggerFactory.CreateLogger<OrderRepository>());
            var paymentRepo = new SqlitePaymentRepository(_dbContext, loggerFactory.CreateLogger<PaymentRepository>());

            _unitOfWork = new UnitOfWork(
                _dbContext,
                paymentRepo,
                new ProductVariantRepository(_dbContext, loggerFactory.CreateLogger<ProductVariantRepository>()),
                new SubCategoryRepository(_dbContext, loggerFactory.CreateLogger<SubCategoryRepository>()),
                new ProductRepository(_dbContext, loggerFactory.CreateLogger<ProductRepository>()),
                new CartRepository(_dbContext, loggerFactory.CreateLogger<CartRepository>()),
                orderRepo,
                new CollectionRepository(_dbContext, loggerFactory.CreateLogger<CollectionRepository>()),
                new WareHouseRepository(_dbContext, loggerFactory.CreateLogger<WareHouseRepository>()),
                new ProductInventoryRepository(_dbContext, loggerFactory.CreateLogger<ProductInventoryRepository>()),
                new CategoryRepository(_dbContext, loggerFactory.CreateLogger<CategoryRepository>()),
                loggerFactory,
                new ImageRepository(_dbContext, loggerFactory.CreateLogger<ImageRepository>()),
                new CustomerAddressRepository(_dbContext, loggerFactory.CreateLogger<CustomerAddressRepository>()),
                new PromoCodeRepository(_dbContext, loggerFactory.CreateLogger<PromoCodeRepository>())
            );

            var userStore = new Mock<IUserStore<Customer>>();
            var userManager = new Mock<UserManager<Customer>>(
                userStore.Object, null!, null!, null!, null!, null!, null!, null!, null!);

            _orderCommandService = new OrderCommandService(
                new Mock<Infrastructure.Interfaces.ICartRepository>().Object,
                _mockSubCategoryCache.Object,
                _mockVariantCache.Object,
                _mockProductCache.Object,
                _mockCollectionCache.Object,
                new Mock<ICartMapper>().Object,
                new Mock<IProductCatalogService>().Object,
                _mockBackgroundJobs.Object,
                new Mock<IErrorNotificationService>().Object,
                userManager.Object,
                new Mock<IUserOperationServices>().Object,
                NullLogger<OrderCommandService>.Instance,
                _unitOfWork,
                orderRepo,
                new Mock<ICartServices>().Object,
                new Mock<IAdminOpreationServices>().Object,
                _mockOrderCache.Object,
                new Mock<IProductVariantCommandService>().Object,
                new Mock<IPromoCodeService>().Object
            );

            var orderServicesWrapper = new Mock<IOrderServices>();
            orderServicesWrapper
                .Setup(s => s.UpdateOrderAfterPaid(It.IsAny<int>(), It.IsAny<OrderStatus>()))
                .Returns((int id, OrderStatus status) => _orderCommandService.UpdateOrderAfterPaid(id, status));

            _paymentServices = new Application.Services.PaymentServices.PaymentServices(
                _mockSubCategoryCache.Object,
                _mockVariantCache.Object,
                _mockProductCache.Object,
                _mockCollectionCache.Object,
                _mockOrderCache.Object,
                orderServicesWrapper.Object,
                new Mock<IUserOperationServices>().Object,
                _mockPaymentProcessor.Object,
                new Mock<IPaymentMethodsServices>().Object,
                _unitOfWork,
                NullLogger<Application.Services.PaymentServices.PaymentServices>.Instance,
                _mockBackgroundJobs.Object,
                new Mock<IErrorNotificationService>().Object,
                _mockIntentionService.Object
            );

            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Security:Paymob:HMAC"] = TestHmacSecret
                })
                .Build();

            _webhookService = new PaymentWebhookService(
                new Mock<IErrorNotificationService>().Object,
                orderServicesWrapper.Object,
                _paymentServices,
                _unitOfWork,
                NullLogger<PaymentWebhookService>.Instance,
                config,
                _mockBackgroundJobs.Object
            );
        }

        private async Task<(PaymentProvider provider, PaymentMethod visaMethod, PaymentMethod walletMethod, Order order)> SeedBaseAsync(
            decimal orderTotal = 250m,
            OrderStatus status = OrderStatus.PendingPayment,
            PaymentType paymentType = PaymentType.Online,
            DateTime? createdAt = null,
            DateTime? restockedAt = null)
        {
            var provider = new PaymentProvider
            {
                Name = "Paymob",
                ApiEndpoint = "https://accept.paymob.com",
                PublicKey = "egy_pk_test_123",
                SecretKey = "egy_sk_test_123",
                Hmac = TestHmacSecret,
                Provider = PaymentProviderEnums.Paymob
            };
            _dbContext.PaymentProviders.Add(provider);
            await _dbContext.SaveChangesAsync();

            var visaMethod = new PaymentMethod
            {
                Name = "Visa",
                Method = PaymentMethodEnums.Visa,
                PaymentProviderId = provider.Id,
                IntegrationId = "5903896",
                IsActive = true
            };
            var walletMethod = new PaymentMethod
            {
                Name = "Wallet",
                Method = PaymentMethodEnums.Wallet,
                PaymentProviderId = provider.Id,
                IntegrationId = "6108811",
                IsActive = true
            };
            _dbContext.PaymentMethods.AddRange(visaMethod, walletMethod);
            await _dbContext.SaveChangesAsync();

            var order = new Order
            {
                CustomerId = null,
                OrderNumber = $"ORD-{Guid.NewGuid():N}"[..16],
                Status = status,
                PaymentType = paymentType,
                Subtotal = orderTotal,
                Total = orderTotal,
                RestockedAt = restockedAt,
                CreatedAt = createdAt ?? DateTime.UtcNow
            };
            _dbContext.Orders.Add(order);
            await _dbContext.SaveChangesAsync();

            return (provider, visaMethod, walletMethod, order);
        }

        [Fact]
        public async Task CreateOrderPaymentAsync_ReusesUnexpiredClientSecret_WithoutCallingPaymobAgain()
        {
            var (provider, _, _, order) = await SeedBaseAsync(orderTotal: 300m);

            var existingPayment = new Payment
            {
                OrderId = order.Id,
                PaymentMethodId = null,
                PaymentProviderId = provider.Id,
                Amount = 300m,
                Status = PaymentStatus.Pending,
                IntentionId = "pi_existing_1",
                ProviderOrderId = 777001,
                ClientSecret = "csk_existing_secret",
                ExpiresAt = DateTime.UtcNow.AddMinutes(15),
                CreatedAt = DateTime.UtcNow.AddMinutes(-2)
            };
            _dbContext.Payments.Add(existingPayment);
            await _dbContext.SaveChangesAsync();

            _mockIntentionService
                .Setup(s => s.BuildCheckoutUrlAsync("csk_existing_secret"))
                .ReturnsAsync(Result<string>.Ok("https://accept.paymob.com/unifiedcheckout/?publicKey=egy_pk_test_123&clientSecret=csk_existing_secret"));

            var result = await _paymentServices.CreateOrderPaymentAsync(order.OrderNumber, "EGP", null, userid: null);

            Assert.True(result.Success);
            Assert.NotNull(result.Data);
            Assert.Equal(existingPayment.Id, result.Data!.Paymentid);
            Assert.Equal(777001, result.Data.ProviderOrderId);
            Assert.Contains("csk_existing_secret", result.Data.RedirectUrl);

            _mockIntentionService.Verify(
                s => s.CreateIntentionAsync(It.IsAny<CreatePayment>(), It.IsAny<int>()),
                Times.Never);
        }

        [Fact]
        public async Task CreateOrderPaymentAsync_RejectsWithPaymentTimeIsOver_WhenIntentionExpiredBeforeOrderExpiry()
        {
            var (provider, _, _, order) = await SeedBaseAsync(
                orderTotal: 450m,
                createdAt: DateTime.UtcNow.AddMinutes(-22));

            var expiredIntention = new Payment
            {
                OrderId = order.Id,
                PaymentMethodId = null,
                PaymentProviderId = provider.Id,
                Amount = 450m,
                Status = PaymentStatus.Pending,
                IntentionId = "pi_expired_1",
                ProviderOrderId = 777002,
                ClientSecret = "csk_expired_1",
                ExpiresAt = DateTime.UtcNow.AddMinutes(-2),
                CreatedAt = DateTime.UtcNow.AddMinutes(-22)
            };
            _dbContext.Payments.Add(expiredIntention);
            await _dbContext.SaveChangesAsync();

            var result = await _paymentServices.CreateOrderPaymentAsync(order.OrderNumber, "EGP", null, userid: null);

            Assert.False(result.Success);
            Assert.Equal(400, result.StatusCode);
            Assert.Contains("payment time is over", result.Message, StringComparison.OrdinalIgnoreCase);

            _mockIntentionService.Verify(
                s => s.CreateIntentionAsync(It.IsAny<CreatePayment>(), It.IsAny<int>()),
                Times.Never);
        }

        [Fact]
        public async Task CodOrder_CreatesPaymentWithoutRedirect_AndIsNotExpiredByBackgroundJob()
        {
            var (_, _, _, order) = await SeedBaseAsync(
                orderTotal: 199m,
                paymentType: PaymentType.COD,
                createdAt: DateTime.UtcNow.AddHours(-2));

            var result = await _paymentServices.CreateOrderPaymentAsync(order.OrderNumber, "EGP", null, userid: null);

            Assert.True(result.Success);
            Assert.False(result.Data!.IsRedirectRequired);
            Assert.Null(result.Data.RedirectUrl);

            await _orderCommandService.ExpireUnpaidOrderInBackground(order.Id);

            _dbContext.ChangeTracker.Clear();
            var reloaded = await _dbContext.Orders.FindAsync(order.Id);
            Assert.Equal(OrderStatus.PendingPayment, reloaded!.Status);
        }

        [Fact]
        public async Task HandlePaymobAsync_VerifiesHmac_SetsMethodFromSourceData_AndIsIdempotent()
        {
            var (provider, visaMethod, _, order) = await SeedBaseAsync(orderTotal: 250m);

            var payment = new Payment
            {
                OrderId = order.Id,
                PaymentMethodId = null,
                PaymentProviderId = provider.Id,
                Amount = 250m,
                Status = PaymentStatus.Pending,
                IntentionId = "pi_hook_1",
                ProviderOrderId = 999111,
                ClientSecret = "csk_hook_1",
                ExpiresAt = DateTime.UtcNow.AddMinutes(15),
                CreatedAt = DateTime.UtcNow
            };
            _dbContext.Payments.Add(payment);
            await _dbContext.SaveChangesAsync();

            string declinedJson = BuildPaymobWebhookJson(
                txnId: 50001,
                paymobOrderId: 999111,
                merchantOrderId: order.OrderNumber,
                amountCents: 25000,
                success: false,
                pending: false,
                createdAt: "2026-12-23T14:15:30.123456");

            string declinedHmac = ComputePaymobHmac(declinedJson, TestHmacSecret);
            Assert.True(await _webhookService.HandlePaymobAsync(declinedJson, declinedHmac));

            _dbContext.ChangeTracker.Clear();
            Assert.Equal(PaymentStatus.Pending, (await _dbContext.Payments.FindAsync(payment.Id))!.Status);
            Assert.Equal(OrderStatus.PendingPayment, (await _dbContext.Orders.FindAsync(order.Id))!.Status);

            Assert.False(await _webhookService.HandlePaymobAsync(declinedJson, "deadbeef"));

            string successJson = BuildPaymobWebhookJson(
                txnId: 50002,
                paymobOrderId: 999111,
                merchantOrderId: order.OrderNumber,
                amountCents: 25000,
                success: true,
                pending: false,
                createdAt: "2026-12-23T14:16:00.654321");

            string successHmac = ComputePaymobHmac(successJson, TestHmacSecret);
            Assert.True(await _webhookService.HandlePaymobAsync(successJson, successHmac));

            _dbContext.ChangeTracker.Clear();
            var paymentAfterSuccess = await _dbContext.Payments.FindAsync(payment.Id);
            var orderAfterSuccess = await _dbContext.Orders.FindAsync(order.Id);
            Assert.Equal(PaymentStatus.Completed, paymentAfterSuccess!.Status);
            Assert.Equal(visaMethod.Id, paymentAfterSuccess.PaymentMethodId);
            Assert.Equal(OrderStatus.Confirmed, orderAfterSuccess!.Status);

            Assert.True(await _webhookService.HandlePaymobAsync(successJson, successHmac));

            _dbContext.ChangeTracker.Clear();
            Assert.Equal(OrderStatus.Confirmed, (await _dbContext.Orders.FindAsync(order.Id))!.Status);
        }

        [Fact]
        public async Task HandlePaymobAsync_LateSuccessForExpiredOrder_RecordsPendingManualReviewWithoutConfirming()
        {
            var restockedAt = DateTime.UtcNow.AddMinutes(-5);
            var (provider, _, walletMethod, order) = await SeedBaseAsync(
                orderTotal: 250m,
                status: OrderStatus.PaymentExpired,
                restockedAt: restockedAt);

            var payment = new Payment
            {
                OrderId = order.Id,
                PaymentMethodId = null,
                PaymentProviderId = provider.Id,
                Amount = 250m,
                Status = PaymentStatus.Pending,
                IntentionId = "pi_late_1",
                ProviderOrderId = 999222,
                ClientSecret = "csk_late_1",
                ExpiresAt = DateTime.UtcNow.AddMinutes(-10),
                CreatedAt = DateTime.UtcNow.AddMinutes(-35)
            };
            _dbContext.Payments.Add(payment);
            await _dbContext.SaveChangesAsync();

            string lateSuccessJson = BuildPaymobWebhookJson(
                txnId: 60001,
                paymobOrderId: 999222,
                merchantOrderId: order.OrderNumber,
                amountCents: 25000,
                success: true,
                pending: false,
                createdAt: "2026-12-23T14:20:00.111111",
                sourceType: "wallet");

            string hmac = ComputePaymobHmac(lateSuccessJson, TestHmacSecret);
            Assert.True(await _webhookService.HandlePaymobAsync(lateSuccessJson, hmac));

            _dbContext.ChangeTracker.Clear();
            var reloadedPayment = await _dbContext.Payments.FindAsync(payment.Id);
            var reloadedOrder = await _dbContext.Orders.FindAsync(order.Id);

            Assert.Equal(PaymentStatus.PendingManualReview, reloadedPayment!.Status);
            Assert.Equal(walletMethod.Id, reloadedPayment.PaymentMethodId);
            Assert.Equal(OrderStatus.PaymentExpired, reloadedOrder!.Status);
        }

        [Fact]
        public async Task CheckAndUpdatePaymentStatusAsync_DoesNotExpireActiveIntention_AndRestocksWhenExpired()
        {
            // 1. Active intention (< 20 min) & active order (< 30 min) -> Unpaid must NOT expire order or fail payment
            var (provider, _, _, activeOrder) = await SeedBaseAsync(
                orderTotal: 250m,
                createdAt: DateTime.UtcNow.AddMinutes(-8));

            var activePayment = new Payment
            {
                OrderId = activeOrder.Id,
                PaymentMethodId = null,
                PaymentProviderId = provider.Id,
                Amount = 250m,
                Status = PaymentStatus.Pending,
                IntentionId = "pi_active_check",
                ProviderOrderId = 999333,
                ClientSecret = "csk_active_check",
                ExpiresAt = DateTime.UtcNow.AddMinutes(12),
                CreatedAt = DateTime.UtcNow.AddMinutes(-8)
            };
            _dbContext.Payments.Add(activePayment);
            await _dbContext.SaveChangesAsync();

            _mockPaymentProcessor
                .Setup(p => p.GetPaymentStatusAsync(999333))
                .ReturnsAsync(Result<PayMobServices.PaymobPaymentStatusDto>.Ok(
                    new PayMobServices.PaymobPaymentStatusDto { Status = "Unpaid" }));

            await _paymentServices.CheckAndUpdatePaymentStatusAsync(activePayment.Id);

            _dbContext.ChangeTracker.Clear();
            Assert.Equal(PaymentStatus.Pending, (await _dbContext.Payments.FindAsync(activePayment.Id))!.Status);
            Assert.Equal(OrderStatus.PendingPayment, (await _dbContext.Orders.FindAsync(activeOrder.Id))!.Status);

            // 2. Expired order (> 30 min) -> Unpaid marks Payment Failed, Order PaymentExpired, and enqueues restock
            var (_, _, _, expiredOrder) = await SeedBaseAsync(
                orderTotal: 250m,
                createdAt: DateTime.UtcNow.AddMinutes(-35));

            var expiredPayment = new Payment
            {
                OrderId = expiredOrder.Id,
                PaymentMethodId = null,
                PaymentProviderId = provider.Id,
                Amount = 250m,
                Status = PaymentStatus.Pending,
                IntentionId = "pi_expired_check",
                ProviderOrderId = 999444,
                ClientSecret = "csk_expired_check",
                ExpiresAt = DateTime.UtcNow.AddMinutes(-15),
                CreatedAt = DateTime.UtcNow.AddMinutes(-35)
            };
            _dbContext.Payments.Add(expiredPayment);
            await _dbContext.SaveChangesAsync();

            _mockPaymentProcessor
                .Setup(p => p.GetPaymentStatusAsync(999444))
                .ReturnsAsync(Result<PayMobServices.PaymobPaymentStatusDto>.Ok(
                    new PayMobServices.PaymobPaymentStatusDto { Status = "Unpaid" }));

            await _paymentServices.CheckAndUpdatePaymentStatusAsync(expiredPayment.Id);

            _dbContext.ChangeTracker.Clear();
            Assert.Equal(PaymentStatus.Failed, (await _dbContext.Payments.FindAsync(expiredPayment.Id))!.Status);
            Assert.Equal(OrderStatus.PaymentExpired, (await _dbContext.Orders.FindAsync(expiredOrder.Id))!.Status);
            _mockBackgroundJobs.Verify(
                j => j.Create(
                    It.Is<Hangfire.Common.Job>(job => job.Method.Name == nameof(IOrderServices.RestockOrderItemsInBackground)),
                    It.IsAny<Hangfire.States.IState>()),
                Times.Once);
        }

        private static string BuildPaymobWebhookJson(
            int txnId,
            long paymobOrderId,
            string merchantOrderId,
            long amountCents,
            bool success,
            bool pending,
            string createdAt,
            string sourceType = "card")
        {
            return $@"{{
  ""type"": ""TRANSACTION"",
  ""obj"": {{
    ""id"": {txnId},
    ""pending"": {(pending ? "true" : "false")},
    ""amount_cents"": {amountCents},
    ""success"": {(success ? "true" : "false")},
    ""is_auth"": false,
    ""is_capture"": false,
    ""is_standalone_payment"": true,
    ""is_voided"": false,
    ""is_refunded"": false,
    ""is_3d_secure"": true,
    ""integration_id"": 5903896,
    ""has_parent_transaction"": false,
    ""created_at"": ""{createdAt}"",
    ""currency"": ""EGP"",
    ""error_occured"": false,
    ""owner"": 12345,
    ""order"": {{
      ""id"": {paymobOrderId},
      ""merchant_order_id"": ""{merchantOrderId}"",
      ""amount_cents"": {amountCents},
      ""currency"": ""EGP""
    }},
    ""source_data"": {{
      ""pan"": ""2346"",
      ""sub_type"": ""MasterCard"",
      ""type"": ""{sourceType}""
    }}
  }}
}}";
        }

        private static string ComputePaymobHmac(string rawJson, string secret)
        {
            var root = Newtonsoft.Json.JsonConvert.DeserializeObject<JObject>(
                rawJson,
                new Newtonsoft.Json.JsonSerializerSettings { DateParseHandling = Newtonsoft.Json.DateParseHandling.None })!;
            var obj = (JObject)root["obj"]!;

            string[] fields =
            {
                "amount_cents", "created_at", "currency", "error_occured", "has_parent_transaction",
                "id", "integration_id", "is_3d_secure", "is_auth", "is_capture", "is_refunded",
                "is_standalone_payment", "is_voided", "order.id", "owner", "pending",
                "source_data.pan", "source_data.sub_type", "source_data.type", "success"
            };

            var sb = new StringBuilder();
            foreach (var f in fields)
            {
                JToken? cur = obj;
                foreach (var part in f.Split('.'))
                {
                    cur = cur?[part];
                }

                if (cur == null || cur.Type == JTokenType.Null)
                    sb.Append("");
                else if (cur.Type == JTokenType.Boolean)
                    sb.Append(cur.Value<bool>() ? "true" : "false");
                else
                    sb.Append(cur.ToString());
            }

            using var hmac = new HMACSHA512(Encoding.UTF8.GetBytes(secret));
            return BitConverter.ToString(hmac.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString())))
                .Replace("-", "")
                .ToLowerInvariant();
        }

        public void Dispose()
        {
            _dbContext.Dispose();
            _connection.Dispose();
        }

        private sealed class SqliteOrderRepository : OrderRepository
        {
            public SqliteOrderRepository(AppDbContext context, ILogger<OrderRepository> logger)
                : base(context, logger) { }

            public override Task LockOrderForUpdateAsync(int id) => Task.CompletedTask;
        }

        private sealed class SqlitePaymentRepository : PaymentRepository
        {
            public SqlitePaymentRepository(AppDbContext context, ILogger<PaymentRepository> logger)
                : base(context, logger) { }

            public override Task LockPaymentForUpdateAsync(int id) => Task.CompletedTask;
        }
    }
}
