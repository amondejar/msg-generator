using Microsoft.EntityFrameworkCore;

namespace Store.Sales;

public class SalesContext(DbContextOptions<SalesContext> options) : DbContext(options)
{
    public DbSet<Order> Orders { get; set; } = null!;
}

public class Order
{
    public int Id { get; set; }

    public string Product { get; set; } = "";

    public int Units { get; set; }
}
