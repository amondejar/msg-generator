namespace Store.Sales;

public class CatalogClient(HttpClient http)
{
    public async Task<string> NameOf(Guid id) => (await http.GetFromJsonAsync<Item>($"/api/products/{id}"))!.Name;

    private sealed record Item(string Name);
}

public class CourierClient(HttpClient http, IConfiguration settings)
{
    public Task Collect(int order) => http.PostAsync(settings["Courier:Url"], null);
}
