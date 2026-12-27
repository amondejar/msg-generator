namespace Store.Messages;

public record ProductPriceChanged(Guid ProductId, decimal Price);
