using MassTransit;

namespace Store.Messages
{
    public record ProductPriceChanged(Guid ProductId, decimal Price, string Currency);

    public record ProductRetired(Guid ProductId);
}

namespace Store.Sales
{
    using Store.Messages;

    public class PriceConsumer : IConsumer<ProductPriceChanged>, IConsumer<ProductRetired>
    {
        public Task Consume(ConsumeContext<ProductPriceChanged> context) => Task.CompletedTask;

        public Task Consume(ConsumeContext<ProductRetired> context) => Task.CompletedTask;
    }
}
