using FluentAssertions;
using SharedKernel.Messaging.Abstractions.Integration;
using SharedKernel.Messaging.Implementation.Integration;
using Xunit;

namespace SharedKernel.UnitTests.Messaging;

public record TestIntegrationEvent(string Payload) : IntegrationEvent;

public class InMemoryMessageBusTests
{
    [Fact]
    public async Task PublishAsync_Should_WriteIntegrationEventToChannel()
    {
        // Arrange
        var messageBus = new InMemoryMessageBus();
        var integrationEvent = new TestIntegrationEvent("Hello Channel");

        // Act
        await messageBus.PublishAsync(integrationEvent);

        // Assert
        var itemRead = await messageBus.Reader.ReadAsync();
        itemRead.Should().Be(integrationEvent);
        ((TestIntegrationEvent)itemRead).Payload.Should().Be("Hello Channel");
    }

    [Fact]
    public async Task ExplicitInterfacePublishAsync_Should_WriteIntegrationEventToChannel()
    {
        // Arrange
        var concreteBus = new InMemoryMessageBus();
        IMessageBus messageBus = concreteBus;
        var integrationEvent = new TestIntegrationEvent("Explicit Interface");

        // Act
        await messageBus.PublishAsync(integrationEvent);

        // Assert
        var itemRead = await concreteBus.Reader.ReadAsync();
        itemRead.Should().Be(integrationEvent);
    }
}
