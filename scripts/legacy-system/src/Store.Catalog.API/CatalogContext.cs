using Microsoft.EntityFrameworkCore;

namespace Store.Catalog;

public class CatalogContext(DbContextOptions<CatalogContext> options) : DbContext(options)
{
    public DbSet<Product> Products => Set<Product>();

    public DbSet<Category> Categories => Set<Category>();

    public DbSet<Offer> Offers => Set<Offer>();
}

public class Product
{
    public Guid Id { get; set; }

    public string Name { get; set; } = "";

    public decimal Price { get; set; }

    public double Weight { get; set; }

    public ProductState State { get; set; }

    public Size? Size { get; set; }

    public Guid CategoryId { get; set; }

    public Category? Category { get; set; }

    public void ChangePrice(decimal price) => Price = price > 0 ? price : throw new ArgumentException("price");
}

public class Category
{
    public Guid Id { get; set; }

    public string Name { get; set; } = "";
}

public record Size(int Width, int Height);

public enum ProductState { Draft, OnSale, Retired }

public class Offer
{
    public Guid Id { get; set; }

    [System.ComponentModel.DataAnnotations.MaxLength(60)]
    public string Name { get; set; } = "";

    public DateTime From { get; set; }

    public DateTime? To { get; set; }
}
