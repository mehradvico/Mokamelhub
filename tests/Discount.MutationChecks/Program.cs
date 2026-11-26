using System.Reflection;
using Application.Common.Enumerable;
using Application.Services.ProductSrvs.DiscountSrv;
using Application.Services.ProductSrvs.DiscountSrv.Dto;
using Application.Services.ProductSrvs.ProductSrv.Iface;
using Application.Services.StoreSrv.Iface;
using Entities.Entities;
using Microsoft.EntityFrameworkCore;
using Persistence.Context;

// Exercise the actual service and EF model. Only external price/store services
// are substituted; this suite never opens a production database connection.
foreach (var operation in new[] { "delete", "deactivate", "expire" })
{
    var options = new DbContextOptionsBuilder<DataBaseContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString(), o => o.EnableNullChecks(false))
        .Options;
    await using (var seed = new DataBaseContext(options))
    {
        var group = new DiscountGroup { Id = 10, Name = "Campaign", Active = true };
        var product = new Product
        {
            Id = 20, Name = "Product", DiscountGroup = group,
            Status = new Code { Id = 41, Label = "ProductStatus_Available" },
            Type = new Code { Id = 42, Label = "ProductType_Normal" }
        };
        var item = new ProductItem { Id = 30, Product = product, DiscountGroup = group };
        seed.Discounts.Add(new Discount
        {
            Id = 39, Active = true, Percent = 6, Store = new Store { Id = 1, Name = "Store" },
            DiscountGroup = group, ProductItem = item,
            Type = new Code { Id = 40, Label = "DiscountType_ProductItem" },
            EndDate = operation == "expire" ? DateTime.Today.AddDays(-1) : DateTime.Today.AddDays(1)
        });
        await seed.SaveChangesAsync();
    }

    await using var context = new DataBaseContext(options);
    var productService = DispatchProxy.Create<IProductService, ServiceCalls>();
    var storeService = DispatchProxy.Create<IStoreService, ServiceCalls>();
    var service = new DiscountService(context, null, storeService, null, productService);
    if (operation == "delete")
        Check((await service.DeleteAsync(39)).IsSuccess, "Delete succeeds");
    else if (operation == "deactivate")
        Check((await service.ActiveAsync(new DiscountDto { Id = 39, Active = false })).IsSuccess, "Deactivate succeeds");
    else
        await service.SyncExpiredAsync();

    await using var verify = new DataBaseContext(options);
    var discount = await verify.Discounts.IgnoreAutoIncludes().SingleAsync();
    Check(!discount.Active, $"{operation}: discount is inactive");
    Check(discount.Deleted == (operation == "delete"), $"{operation}: correct deletion state");
    Check((await verify.DiscountGroups.SingleAsync()).Active, $"{operation}: campaign unchanged");
    Check(!context.ChangeTracker.Entries().Any(e => e.Entity is Product || e.Entity is ProductItem || e.Entity is DiscountGroup),
        $"{operation}: unrelated pricing graph is not attached for update");
    var pricing = (ServiceCalls)(object)productService;
    Check(pricing.Calls.Count == 1 && pricing.Calls[0].Name == "UpdateProductPriceAsync"
        && (ProductUpdateTypeEnum)pricing.Calls[0].Args[0] == ProductUpdateTypeEnum.ProductItem
        && (string)pricing.Calls[0].Args[1] == "30", $"{operation}: recalculate only the affected item");
    var store = (ServiceCalls)(object)storeService;
    Check(store.Calls.Count == 1 && (long)store.Calls[0].Args[0] == 1 && (int)store.Calls[0].Args[1] == 0,
        $"{operation}: reset maximum discount when no active discounts remain");
    if (operation == "delete")
    {
        Check(!(await service.DeleteAsync(39)).IsSuccess, "Already deleted discount is not processed again");
        Check(!(await service.DeleteAsync(999)).IsSuccess, "Missing discount is rejected");
        Check(pricing.Calls.Count == 1, "Missing/deleted discounts do not recalculate pricing");
    }
    Console.WriteLine($"PASS: ProductItem discount {operation}");
}

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

public class ServiceCalls : DispatchProxy
{
    public List<(string Name, object[] Args)> Calls { get; } = new();
    protected override object Invoke(MethodInfo method, object[] args)
    {
        Calls.Add((method.Name, args));
        if (method.ReturnType == typeof(Task)) return Task.CompletedTask;
        throw new NotSupportedException(method.Name);
    }
}
