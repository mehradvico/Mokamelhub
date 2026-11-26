using Application.Common.Dto.Result;
using Application.Common.Enumerable;
using Application.Services.ProductSrvs.DiscountSrv.Dto;
using Application.Services.ProductSrvs.DiscountSrv.IFace;
using Application.Services.ProductSrvs.ProductSrv.Iface;
using Application.Services.Setting.CodeSrv.Iface;
using Application.Services.StoreSrv.Iface;
using AutoMapper;
using Entities.Entities;
using Microsoft.EntityFrameworkCore;
using Persistence.Interface;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace Application.Services.ProductSrvs.DiscountSrv
{
    public class DiscountService : IDiscountService
    {
        private readonly IDataBaseContext _context;
        private readonly IMapper mapper;
        private readonly ICodeService _codeService;
        private readonly IProductService _productService;
        private readonly IStoreService _storeService;
        public DiscountService(IDataBaseContext _context, IMapper mapper, IStoreService storeService, ICodeService codeService, IProductService productService)
        {
            this._context = _context;
            this.mapper = mapper;
            this._codeService = codeService;
            this._productService = productService;
            this._storeService = storeService;
        }

        public async Task SyncExpiredAsync()
        {
            var expireds = _context.Discounts.IgnoreAutoIncludes().AsTracking().Include(s => s.Type).Where(s => s.Active && s.EndDate.HasValue && s.EndDate.Value < DateTime.Now.Date).ToList();

            if (expireds.Any())
            {
                expireds.ForEach(s => s.Active = false);
                await _context.SaveChangesAsync();

                foreach (var discount in expireds)
                {
                    await UpdateDiscountsAsync(discount);
                }
            }
        }
        private async Task UpdateDiscountsAsync(Discount discount)
        {
            var updateType = ProductUpdateTypeEnum.Store;
            var updateId = discount.StoreId;

            var type = discount.Type;
            if (type != null)
            {
                if (type.Label == DiscountTypeEnum.DiscountType_Category.ToString())
                {
                    updateType = ProductUpdateTypeEnum.Category;
                    updateId = discount.CategoryId.Value;
                }
                if (type.Label == DiscountTypeEnum.DiscountType_Brand.ToString())
                {

                    updateType = ProductUpdateTypeEnum.Brand;
                    updateId = discount.BrandId.Value;
                }
                if (type.Label == DiscountTypeEnum.DiscountType_Product.ToString())
                {

                    updateType = ProductUpdateTypeEnum.Product;
                    updateId = discount.ProductId.Value;
                }
                if (type.Label == DiscountTypeEnum.DiscountType_ProductItem.ToString())
                {
                    updateType = ProductUpdateTypeEnum.ProductItem;
                    updateId = discount.ProductItemId.Value;
                }
            }
            await _productService.UpdateProductPriceAsync(updateType, Id: updateId.ToString());
            await SetStoreMaxDiscountAsync(discount.StoreId);
        }
        public async Task<BaseResultDto> ActiveAsync(DiscountDto discount)
        {
            var item = await _context.Discounts
                .IgnoreAutoIncludes()
                .AsTracking()
                .Include(s => s.Type)
                .FirstOrDefaultAsync(s => s.Id == discount.Id && !s.Deleted);
            if (item != null)
            {
                item.Active = discount.Active;
                await _context.SaveChangesAsync();
                await UpdateDiscountsAsync(item);

                return new BaseResultDto(true);
            }
            return new BaseResultDto(false);
        }

        public async Task<BaseResultDto> DeleteAsync(long id)
        {
            // The default no-tracking query auto-loads ProductItem/Product and
            // their shared campaign. Reattaching that graph with Update creates
            // duplicate DiscountGroup instances. Track only the rule and its type.
            var item = await _context.Discounts
                .IgnoreAutoIncludes()
                .AsTracking()
                .Include(s => s.Type)
                .FirstOrDefaultAsync(s => s.Id == id && !s.Deleted);
            if (item != null)
            {
                item.Deleted = true;
                item.Active = false;
                await _context.SaveChangesAsync();

                await UpdateDiscountsAsync(item);

                return new BaseResultDto(true);
            }
            return new BaseResultDto(false);
        }

        public async Task<BaseResultDto> FindAsyncDto(long id)
        {
            var Discount = await _context.Discounts.Include(s => s.Type).Include(s => s.Store).Include(s => s.Category).Include(s => s.Brand).Include(s => s.Product).Include(s => s.Product).FirstOrDefaultAsync(s => s.Id.Equals(id) && !s.Deleted);
            if (Discount != null)
            {
                return new BaseResultDto<DiscountDto>(true, mapper.Map<DiscountDto>(Discount));
            }
            return new BaseResultDto(false, val: Resource.Notification.ResourceNotFind);
        }

        public async Task<BaseResultDto<DiscountVDto>> FindDetailAsync(long id)
        {
            var discount = await _context.Discounts
                .Include(s => s.Type)
                .Include(s => s.Store)
                .Include(s => s.Category)
                .Include(s => s.Brand)
                .Include(s => s.Product)
                .Include(s => s.DiscountGroup)
                .Include(s => s.ProductItem).ThenInclude(s => s.Product)
                .Include(s => s.ProductItem).ThenInclude(s => s.VarietyItem)
                .Include(s => s.ProductItem).ThenInclude(s => s.VarietyItem2)
                .FirstOrDefaultAsync(s => s.Id == id && !s.Deleted);

            if (discount == null)
                return new BaseResultDto<DiscountVDto>(false, val: Resource.Notification.ResourceNotFind, data: null);

            return new BaseResultDto<DiscountVDto>(true, mapper.Map<DiscountVDto>(discount));
        }


        public async Task<BaseResultDto> InsertAsync(DiscountDto discount)
        {
            try
            {
                if (discount.EndDate != null)
                    discount.EndDate = discount.EndDate.Value.Date;
                if (discount.Percent < 1 || discount.Percent > 99)
                {
                    return new BaseResultDto(false, val1: Resource.Notification.ThePercentageRangeNotCorrect, val2: nameof(discount.Percent));
                }
                else if (discount.EndDate < DateTime.Now.Date)
                {
                    return new BaseResultDto(false, val1: Resource.Notification.TheDateNotCorrect, val2: nameof(discount.EndDate));
                }
                var updateType = ProductUpdateTypeEnum.Store;
                var updateId = discount.StoreId;
                var isTargetedDiscount = false;

                var type = await _codeService.GetByIdAsync(discount.TypeId);
                if (type != null)
                {
                    if (type.Label == DiscountTypeEnum.DiscountType_Category.ToString())
                    {

                        if (!discount.CategoryId.HasValue)
                        {
                            return new BaseResultDto<DiscountDto>(isSuccess: false, val: string.Format(Resource.Pattern.PleaseSelectT1, Resource.Field.Category), data: discount);
                        }
                        discount.BrandId = null;
                        discount.ProductId = null;
                        discount.ProductItemId = null;
                        updateType = ProductUpdateTypeEnum.Category;
                        updateId = discount.CategoryId.Value;
                    }
                    if (type.Label == DiscountTypeEnum.DiscountType_Brand.ToString())
                    {

                        if (!discount.BrandId.HasValue)
                        {
                            return new BaseResultDto<DiscountDto>(isSuccess: false, val: string.Format(Resource.Pattern.PleaseSelectT1, Resource.Field.Brand), data: discount);
                        }
                        discount.CategoryId = null;
                        discount.ProductId = null;
                        discount.ProductItemId = null;
                        updateType = ProductUpdateTypeEnum.Brand;
                        updateId = discount.BrandId.Value;
                    }
                    if (type.Label == DiscountTypeEnum.DiscountType_Product.ToString())
                    {

                        if (!discount.ProductId.HasValue)
                        {
                            return new BaseResultDto<DiscountDto>(isSuccess: false, val: string.Format(Resource.Pattern.PleaseSelectT1, Resource.Field.Product), data: discount);
                        }
                        discount.CategoryId = null;
                        discount.BrandId = null;
                        discount.ProductItemId = null;
                        updateType = ProductUpdateTypeEnum.Product;
                        updateId = discount.ProductId.Value;
                        isTargetedDiscount = true;
                    }
                    if (type.Label == DiscountTypeEnum.DiscountType_ProductItem.ToString())
                    {

                        if (!discount.ProductItemId.HasValue)
                        {
                            return new BaseResultDto<DiscountDto>(isSuccess: false, val: string.Format(Resource.Pattern.PleaseSelectT1, Resource.Field.ProductItem), data: discount);
                        }
                        discount.CategoryId = null;
                        discount.BrandId = null;
                        discount.ProductId = null;
                        updateType = ProductUpdateTypeEnum.ProductItem;
                        updateId = discount.ProductItemId.Value;
                        isTargetedDiscount = true;
                    }
                }
                if (isTargetedDiscount)
                {
                    var existing = await _context.Discounts.AsTracking()
                        .Where(d => !d.Deleted && d.TypeId == discount.TypeId &&
                            d.StoreId == discount.StoreId && d.ProductId == discount.ProductId &&
                            d.ProductItemId == discount.ProductItemId)
                        .OrderByDescending(d => d.Id)
                        .ToListAsync();

                    if (existing.Count > 0)
                    {
                        var current = existing[0];
                        current.DiscountGroupId = discount.DiscountGroupId;
                        current.Percent = discount.Percent;
                        current.EndDate = discount.EndDate;
                        current.Active = discount.Active;
                        current.Synced = false;
                        foreach (var duplicate in existing.Skip(1))
                        {
                            duplicate.Active = false;
                            duplicate.Deleted = true;
                        }
                    }
                    else
                    {
                        await _context.Discounts.AddAsync(mapper.Map<Discount>(discount));
                    }
                }
                else
                {
                    await _context.Discounts.AddAsync(mapper.Map<Discount>(discount));
                }
                await _context.SaveChangesAsync();
                await _productService.UpdateProductPriceAsync(updateType, Id: updateId.ToString());
                await SetStoreMaxDiscountAsync(discount.StoreId);

                return new BaseResultDto(true);
            }
            catch (Exception ex)
            {
                return new BaseResultDto<DiscountDto>(isSuccess: false, val: ex.Message, data: discount);
            }
        }

        public DiscountSearchDto Search(DiscountInputDto searchDto)
        {
            var query = _context.Discounts
                .Include(s => s.Category)
                .Include(s => s.Brand)
                .Include(s => s.Product).ThenInclude(s => s.Category)
                .Include(s => s.ProductItem).ThenInclude(s => s.Product).ThenInclude(s => s.Category)
                .Include(s => s.ProductItem).ThenInclude(s => s.VarietyItem)
                .Include(s => s.ProductItem).ThenInclude(s => s.VarietyItem2)
                .Include(s => s.DiscountGroup)
                .Where(s => !s.Deleted)
                .AsQueryable();
            if (searchDto.Available == true)
            {
                query = query.Where(s => s.Active && (s.EndDate == null || (s.EndDate.HasValue && s.EndDate > DateTime.Now)));
            }
            if (searchDto.StoreId.HasValue)
            {
                query = query.Where(s => s.StoreId == searchDto.StoreId);
            }
            if (searchDto.CategoryId.HasValue)
            {
                query = query.Where(s => s.CategoryId == searchDto.CategoryId);
            }
            if (searchDto.BrandId.HasValue)
            {
                query = query.Where(s => s.BrandId == searchDto.BrandId);
            }
            if (searchDto.ProductId.HasValue)
            {
                var product = _context.Products.Include(s => s.Category).Include(s => s.Categories).Include(s => s.ProductItems.Where(s => searchDto.StoreId.HasValue ? s.StoreId == searchDto.StoreId : true)).AsTracking().FirstOrDefault(s => s.Id == searchDto.ProductId);
                if (product != null)
                {
                    var categoryIds = product.Categories.Select(s => s.Id).ToList();
                    var itemIds = product.ProductItems.Select(s => s.Id).ToList();
                    query = query.Where(s => s.ProductId == searchDto.ProductId || (s.CategoryId.HasValue && categoryIds.Any(a => a.Equals(s.CategoryId))) || (s.BrandId.HasValue && s.BrandId == product.BrandId) || (searchDto.StoreId.HasValue && s.StoreId == searchDto.StoreId.Value) || (s.ProductItemId.HasValue && itemIds.Any(a => a.Equals(s.ProductItemId.Value))));

                }
                else
                {
                    query = query.Where(s => s.ProductId == searchDto.ProductId);

                }

            }
            if (searchDto.ProductItemId.HasValue)
            {
                var productItem = _context.ProductItems.Include(s => s.Product).ThenInclude(s => s.Category).Include(s => s.Product).ThenInclude(s => s.Categories).FirstOrDefault(s => s.Id == searchDto.ProductItemId);
                if (productItem != null)
                {
                    var categoryIds = productItem.Product.Categories.Select(s => s.Id).ToList();

                    query = query.Where(s => s.ProductItemId == searchDto.ProductItemId || s.ProductId == productItem.ProductId || (s.CategoryId.HasValue && categoryIds.Any(a => a == s.CategoryId)) || (s.BrandId.HasValue && s.BrandId == productItem.Product.BrandId) || (searchDto.StoreId.HasValue ? s.StoreId == searchDto.StoreId : true));

                }
                else
                {
                    query = query.Where(s => s.ProductItemId == searchDto.ProductItemId);

                }
            }
            if (searchDto.DiscountType.HasValue)
            {
                query = query.Where(s => s.Type.Label == searchDto.DiscountType.ToString());
            }
            if (searchDto.SortBy != Common.Enumerable.SortEnum.Default)
            {
                switch (searchDto.SortBy)
                {
                    case Common.Enumerable.SortEnum.Default:
                        {
                            query = query.OrderByDescending(s => s.Id);

                            break;
                        }
                    case Common.Enumerable.SortEnum.New:
                        {
                            query = query.OrderByDescending(s => s.Id);
                            break;
                        }
                    case Common.Enumerable.SortEnum.Old:
                        {
                            query = query.OrderBy(s => s.Id);
                            break;
                        }
                    case Common.Enumerable.SortEnum.Inexpensive:
                        {
                            query = query.OrderBy(s => s.Percent);
                            break;
                        }
                    case Common.Enumerable.SortEnum.Expensive:
                        {
                            query = query.OrderByDescending(s => s.Percent);
                            break;
                        }

                    default:
                        break;
                }
            }
            return new DiscountSearchDto(searchDto, query, mapper);
        }

        private async Task SetStoreMaxDiscountAsync(long storeId)
        {
            var maxDiscount = _context.Discounts.AsTracking().Where(s => s.StoreId == storeId && s.Active && s.Deleted == false && (s.EndDate == null || s.EndDate >= DateTime.Now.Date));
            var percent = await maxDiscount.Select(s => (int?)s.Percent).MaxAsync() ?? 0;
            await _storeService.SetMaxDiscountAsync(storeId: storeId, maxDiscount: percent);
        }
    }
}
