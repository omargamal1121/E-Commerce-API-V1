using System;
using System.Collections.Generic;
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
using static Application.Services.PayMobServices.PayMobServices;
using Application.Services.ProductServices;
using Application.Services.ProductVariantServices;
using Application.Services.PromoCodeServices;
using Application.Services.SubCategoryServices;
using Application.Services.UserOperationServices;
using Domain.Enums;
using Domain.Models;
using Hangfire;
using Infrastructure.Context;
using Infrastructure.Interfaces;
using Infrastructure.Repository;
using Infrastructure.UOW;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace ApplicationLayer.Tests.Services.OrderServices
{
    public class UpdateOrderAfterPaidTests : IDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly AppDbContext _dbContext;
        private readonly UnitOfWork _unitOfWork;
        private readonly OrderCommandService _orderCommandService;
        private readonly Application.Services.PaymentServices.PaymentServices _paymentServices;

        private readonly Mock<IOrderCacheHelper> _mockOrderCache = new();
        private readonly Mock<IProductVariantCacheHelper> _mockVariantCache = new();
        private readonly Mock<IProductCacheManger> _mockProductCache = new();
        private readonly Mock<ICollectionCacheHelper> _mockCollectionCache = new();
        private readonly Mock<ISubCategoryCacheHelper> _mockSubCategoryCache = new();
        private readonly Mock<IPaymentProcessor> _mockPaymentProcessor = new();
        private readonly Mock<IBackgroundJobClient> _mockBackgroundJobs = new();

        public UpdateOrderAfterPaidTests()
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
                new Mock<ICartRepository>().Object,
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
                new Mock<IErrorNotificationService>().Object
            );
        }

        private async Task<(Order order, Payment payment)> SeedOrderAndPaymentAsync(
            OrderStatus orderStatus = OrderStatus.PendingPayment,
            PaymentStatus paymentStatus = PaymentStatus.Pending,
            DateTime? restockedAt = null,
            DateTime? createdAt = null)
        {
            var provider = new PaymentProvider
            {
                Name = "Paymob",
                ApiEndpoint = "https://accept.paymob.com",
                PublicKey = "pk_test",
                PrivateKey = "sk_test"
            };
            _dbContext.PaymentProviders.Add(provider);
            await _dbContext.SaveChangesAsync();

            var method = new PaymentMethod
            {
                Name = "Card",
                Method = PaymentMethodEnums.Visa,
                PaymentProviderId = provider.Id,
                IsActive = true
            };
            _dbContext.PaymentMethods.Add(method);
            await _dbContext.SaveChangesAsync();

            var order = new Order
            {
                CustomerId = null,
                OrderNumber = $"ORD-{Guid.NewGuid():N}"[..16],
                Status = orderStatus,
                Subtotal = 100m,
                Total = 100m,
                RestockedAt = restockedAt,
                CreatedAt = createdAt ?? DateTime.UtcNow
            };
            _dbContext.Orders.Add(order);
            await _dbContext.SaveChangesAsync();

            var payment = new Payment
            {
                OrderId = order.Id,
                PaymentMethodId = method.Id,
                PaymentProviderId = provider.Id,
                Amount = 100m,
                Status = paymentStatus,
                ProviderOrderId = 999001,
                CreatedAt = DateTime.UtcNow
            };
            _dbContext.Payments.Add(payment);
            await _dbContext.SaveChangesAsync();

            return (order, payment);
        }

        [Fact]
        public async Task UpdateOrderAfterPaid_Standalone_CommitsOwnTransactionAndClearsCache()
        {
            var (order, _) = await SeedOrderAndPaymentAsync(OrderStatus.PendingPayment);

            var result = await _orderCommandService.UpdateOrderAfterPaid(order.Id, OrderStatus.Confirmed);

            Assert.True(result.Success);
            Assert.False(_unitOfWork.HasActiveTransaction);

            _dbContext.ChangeTracker.Clear();
            var reloaded = await _dbContext.Orders.FindAsync(order.Id);
            Assert.NotNull(reloaded);
            Assert.Equal(OrderStatus.Confirmed, reloaded!.Status);

            _mockOrderCache.Verify(c => c.ClearOrderCache(), Times.Once);
        }

        [Fact]
        public async Task CheckAndUpdatePaymentStatusAsync_InsideOuterTransaction_DoesNotThrowNestedTransaction()
        {
            var (order, payment) = await SeedOrderAndPaymentAsync(
                orderStatus: OrderStatus.PendingPayment,
                paymentStatus: PaymentStatus.Pending,
                createdAt: DateTime.UtcNow.AddMinutes(-35));

            _mockPaymentProcessor
                .Setup(p => p.GetPaymentStatusAsync(payment.ProviderOrderId))
                .ReturnsAsync(Result<PaymobPaymentStatusDto>.Ok(new PaymobPaymentStatusDto { Status = "Unpaid" }));

            await _paymentServices.CheckAndUpdatePaymentStatusAsync(payment.Id);

            Assert.False(_unitOfWork.HasActiveTransaction);

            _dbContext.ChangeTracker.Clear();
            var reloadedOrder = await _dbContext.Orders.FindAsync(order.Id);
            var reloadedPayment = await _dbContext.Payments.FindAsync(payment.Id);

            Assert.Equal(OrderStatus.PaymentExpired, reloadedOrder!.Status);
            Assert.Equal(PaymentStatus.Failed, reloadedPayment!.Status);
            _mockOrderCache.Verify(c => c.ClearOrderCache(), Times.Once);
        }

        [Fact]
        public async Task CheckAndUpdatePaymentStatusAsync_InnerFailure_RollsBackOuterTransaction()
        {
            // Order already expired and restocked, but payment webhook/poll reports "Paid"
            var restockedAt = DateTime.UtcNow.AddMinutes(-5);
            var (order, payment) = await SeedOrderAndPaymentAsync(
                orderStatus: OrderStatus.PaymentExpired,
                paymentStatus: PaymentStatus.Pending,
                restockedAt: restockedAt);

            _mockPaymentProcessor
                .Setup(p => p.GetPaymentStatusAsync(payment.ProviderOrderId))
                .ReturnsAsync(Result<PaymobPaymentStatusDto>.Ok(new PaymobPaymentStatusDto { Status = "Paid" }));

            await _paymentServices.CheckAndUpdatePaymentStatusAsync(payment.Id);

            Assert.False(_unitOfWork.HasActiveTransaction);

            _dbContext.ChangeTracker.Clear();
            var reloadedOrder = await _dbContext.Orders.FindAsync(order.Id);
            var reloadedPayment = await _dbContext.Payments.FindAsync(payment.Id);

            // Outer transaction must have rolled back: Payment stays Pending, Order stays PaymentExpired
            Assert.Equal(OrderStatus.PaymentExpired, reloadedOrder!.Status);
            Assert.Equal(restockedAt, reloadedOrder.RestockedAt);
            Assert.Equal(PaymentStatus.Pending, reloadedPayment!.Status);
            _mockOrderCache.Verify(c => c.ClearOrderCache(), Times.Never);
        }

        [Fact]
        public async Task UpdateOrderAfterPaid_RepeatedCalls_AreIdempotentAndNeverOverwritePaidOrder()
        {
            var restockedAt = DateTime.UtcNow.AddMinutes(-10);
            var (expiredOrder, expiredPayment) = await SeedOrderAndPaymentAsync(
                orderStatus: OrderStatus.PaymentExpired,
                paymentStatus: PaymentStatus.Pending,
                restockedAt: restockedAt);

            // 1. Repeated PaymentExpired (inside outer CheckAndUpdatePaymentStatusAsync) succeeds idempotently
            _mockPaymentProcessor
                .Setup(p => p.GetPaymentStatusAsync(expiredPayment.ProviderOrderId))
                .ReturnsAsync(Result<PaymobPaymentStatusDto>.Ok(new PaymobPaymentStatusDto { Status = "Unpaid" }));

            await _paymentServices.CheckAndUpdatePaymentStatusAsync(expiredPayment.Id);

            _dbContext.ChangeTracker.Clear();
            var reloadedExpired = await _dbContext.Orders.FindAsync(expiredOrder.Id);
            var reloadedExpiredPayment = await _dbContext.Payments.FindAsync(expiredPayment.Id);
            Assert.Equal(OrderStatus.PaymentExpired, reloadedExpired!.Status);
            Assert.Equal(restockedAt, reloadedExpired.RestockedAt);
            Assert.Equal(PaymentStatus.Failed, reloadedExpiredPayment!.Status);

            // 2. Calling PaymentExpired on an already Confirmed order must NOT overwrite Confirmed
            var (paidOrder, _) = await SeedOrderAndPaymentAsync(orderStatus: OrderStatus.Confirmed);
            var expirePaidResult = await _orderCommandService.UpdateOrderAfterPaid(paidOrder.Id, OrderStatus.PaymentExpired);

            Assert.True(expirePaidResult.Success);
            _dbContext.ChangeTracker.Clear();
            var reloadedPaid = await _dbContext.Orders.FindAsync(paidOrder.Id);
            Assert.Equal(OrderStatus.Confirmed, reloadedPaid!.Status);
        }

        public void Dispose()
        {
            _dbContext.Dispose();
            _connection.Dispose();
        }

        /// <summary>
        /// SQLite does not support MySQL's SELECT ... FOR UPDATE syntax; this subclass keeps
        /// all real relational EF Core queries while making the MySQL row-lock a no-op.
        /// </summary>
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
