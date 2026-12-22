

using Domain.Models;
using Microsoft.EntityFrameworkCore.Storage;
using Application.Interfaces;
namespace Infrastructure.Interfaces
{
	public interface IUnitOfWork:IDisposable 
	{
		ICategoryRepository Category { get;  }
		IProductRepository Product { get;  }
		IPaymentRepository Payment { get; }
		ISubCategoryRepository SubCategory { get; }
		ICartRepository Cart { get; }
		IOrderRepository Order { get; }
		public IProductVariantRepository ProductVariant { get; }
		ICollectionRepository Collection { get; }
		IWareHouseRepository WareHouse { get; }
		IProductInventoryRepository ProductInventory { get; }
		IImageRepository Image { get; }
		ICustomerAddressRepository CustomerAddress { get; }
		IPromoCodeRepository PromoCode { get; }
		public Task<IDbContextTransaction> BeginTransactionAsync();
		bool HasActiveTransaction { get; }
		IRepository<T> Repository<T>() where T : BaseEntity;
		public Task<int> CommitAsync();
	}

}
