using Store.Messages;
using Store.Messaging;

namespace Store.Catalog;

public static class ProductsApi
{
    private const string Route = "/products";

    public static RouteGroupBuilder MapProducts(this RouteGroupBuilder api)
    {
        var products = api.MapGroup(Route);
        products.MapGet("/", (CatalogContext db) => db.Products);
        products.MapGet("/{id:guid}", (Guid id, CatalogContext db) => db.Products.Find(id));
        products.MapPost("/", Create);
        products.MapPut("/{id:guid}/price", ChangePrice);
        return api;
    }

    private static async Task<Product> Create(NewProduct product, CatalogContext db)
    {
        var created = new Product { Id = Guid.NewGuid(), Name = product.Name, Price = product.Price };
        db.Add(created);
        await db.SaveChangesAsync();
        return created;
    }

    private static async Task<IResult> ChangePrice(Guid id, NewPrice price, CatalogContext db, Announcer announcer)
    {
        var product = await db.Products.FindAsync(id);
        product!.ChangePrice(price.Price);
        await db.SaveChangesAsync();
        await announcer.Tell(new ProductPriceChanged(id, price.Price));
        return Results.NoContent();
    }
}

public record NewProduct(string Name, decimal Price);

public record NewPrice(decimal Price);
