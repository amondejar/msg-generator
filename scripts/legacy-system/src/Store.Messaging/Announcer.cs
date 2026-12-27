using MassTransit;

namespace Store.Messaging;

// A method of its own between who says something and the bus: the reader has to follow it.
public class Announcer(IPublishEndpoint endpoint)
{
    public Task Tell(object message) => endpoint.Publish(message);
}
