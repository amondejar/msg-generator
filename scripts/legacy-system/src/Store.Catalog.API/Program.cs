using Microsoft.EntityFrameworkCore;
using Store.Catalog;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddDbContext<CatalogContext>(o => o.UseNpgsql(builder.Configuration.GetConnectionString("Catalog")));
var app = builder.Build();
app.MapGet("/health", () => "ok");
app.MapGroup("/api").MapProducts();
app.Run();
