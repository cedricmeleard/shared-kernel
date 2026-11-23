using FluentAssertions;
using MediatR;
using SharedKernel.Messaging.Abstractions.Events;
using SharedKernel.Messaging.Implementation;
using Xunit;

namespace SharedKernel.UnitTests.Messaging;

public class EventPublisherTests
{
    public record OrderPlacedDomainEvent(Guid OrderId) : IDomainEvent;

    private sealed class FakeMediatorPublisher : IPublisher
    {
        public object? PublishedNotification { get; private set; }
        public CancellationToken LastCancellationToken { get; private set; }

        public Task Publish(object notification, CancellationToken cancellationToken = default)
        {
            PublishedNotification = notification;
            LastCancellationToken = cancellationToken;
            return Task.CompletedTask;
        }

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification
        {
            PublishedNotification = notification;
            LastCancellationToken = cancellationToken;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task PublishAsync_NonGeneric_Should_CreateRuntimeDomainEventNotification_AndPublish()
    {
        // Arrange
        var fakeMediator = new FakeMediatorPublisher();
        var publisher = new EventPublisher(fakeMediator);
        var orderId = Guid.NewGuid();
        IDomainEvent domainEvent = new OrderPlacedDomainEvent(orderId);
        using var cts = new CancellationTokenSource();

        // Act
        await publisher.PublishAsync(domainEvent, cts.Token);

        // Assert
        fakeMediator.LastCancellationToken.Should().Be(cts.Token);
        fakeMediator.PublishedNotification.Should().NotBeNull();
        var notificationType = fakeMediator.PublishedNotification!.GetType();
        notificationType.IsGenericType.Should().BeTrue();
        notificationType.GetGenericArguments().Should().Equal(typeof(OrderPlacedDomainEvent));
        var innerEvent = notificationType.GetProperty("DomainEvent")!.GetValue(fakeMediator.PublishedNotification);
        innerEvent.Should().Be(domainEvent);
    }

    [Fact]
    public async Task PublishAsync_Generic_Should_WrapEventInDomainEventNotification_AndPublish()
    {
        // Arrange
        var fakeMediator = new FakeMediatorPublisher();
        var publisher = new EventPublisher(fakeMediator);
        var domainEvent = new OrderPlacedDomainEvent(Guid.NewGuid());
        using var cts = new CancellationTokenSource();

        // Act
        await publisher.PublishAsync(domainEvent, cts.Token);

        // Assert
        fakeMediator.LastCancellationToken.Should().Be(cts.Token);
        fakeMediator.PublishedNotification.Should().NotBeNull();
        var notificationType = fakeMediator.PublishedNotification!.GetType();
        notificationType.IsGenericType.Should().BeTrue();
        notificationType.GetGenericArguments().Should().Equal(typeof(OrderPlacedDomainEvent));
        var innerEvent = notificationType.GetProperty("DomainEvent")!.GetValue(fakeMediator.PublishedNotification);
        innerEvent.Should().Be(domainEvent);
    }
}
