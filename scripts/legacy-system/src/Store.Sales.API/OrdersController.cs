using Microsoft.AspNetCore.Mvc;

namespace Store.Sales;

[ApiController]
[Route("api/[controller]")]
public class OrdersController(SalesContext db, CatalogClient catalog, CourierClient courier) : ControllerBase
{
    [HttpGet("{id:int}")]
    public ActionResult<Order> Get(int id) => db.Orders.Find(id) is { } order ? order : NotFound();

    [HttpPost]
    public async Task<ActionResult<Order>> Create(NewOrder order)
    {
        var name = await catalog.NameOf(order.ProductId);
        return db.Add(new Order { Product = name, Units = order.Units }).Entity;
    }

    [HttpPost("{id:int}/ship")]
    public async Task<IActionResult> Ship(int id)
    {
        await courier.Collect(id);
        return NoContent();
    }
}

public record NewOrder(Guid ProductId, int Units);
