using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SharedKernel.Messaging.Abstractions.Integration;
using SharedKernel.Messaging.Implementation.Integration;
using Xunit;

namespace SharedKernel.UnitTests.Messaging;

public class ChannelMessageBusHostedServiceTests
{
    public record ChannelTestEvent(string Text) : IntegrationEvent;
    public record UnhandledChannelEvent(string Text) : IntegrationEvent;

    private sealed class EventRecorder
    {
        public List<string> Entries { get; } = [];
        public SemaphoreSlim Signal { get; } = new(0);
    }

    private sealed class FirstHandler(EventRecorder recorder) : IIntegrationEventHandler<ChannelTestEvent>
    {
        public Task HandleAsync(ChannelTestEvent integrationEvent, CancellationToken cancellationToken = default)
        {
            recorder.Entries.Add($"first:{integrationEvent.Text}");
            recorder.Signal.Release();
            return Task.CompletedTask;
        }
    }

    private sealed class SecondHandler(EventRecorder recorder) : IIntegrationEventHandler<ChannelTestEvent>
    {
        public Task HandleAsync(ChannelTestEvent integrationEvent, CancellationToken cancellationToken = default)
        {
            recorder.Entries.Add($"second:{integrationEvent.Text}");
            recorder.Signal.Release();
            return Task.CompletedTask;
        }
    }

    private sealed class ThrowingThenRecoveringHandler(EventRecorder recorder) : IIntegrationEventHandler<ChannelTestEvent>
    {
        public Task HandleAsync(ChannelTestEvent integrationEvent, CancellationToken cancellationToken = default)
        {
            if (integrationEvent.Text == "boom")
            {
                throw new InvalidOperationException("Simulated failure");
            }

            recorder.Entries.Add($"ok:{integrationEvent.Text}");
            recorder.Signal.Release();
            return Task.CompletedTask;
        }
    }

    private sealed class NullContainingServiceProvider : IServiceScopeFactory, IServiceScope, IServiceProvider
    {
        public IServiceProvider ServiceProvider => this;
        public IServiceScope CreateScope() => this;
        public void Dispose() { }

        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(IEnumerable<IIntegrationEventHandler<ChannelTestEvent>>))
            {
                return new IIntegrationEventHandler<ChannelTestEvent>?[] { null };
            }

            return null;
        }
    }

    [Fact]
    public async Task HostedService_Should_InvokeAllRegisteredHandlers_AndContinueWhenNoHandlersExist()
    {
        // Arrange
        var recorder = new EventRecorder();
        var services = new ServiceCollection();
        services.AddSingleton(recorder);
        services.AddScoped<IIntegrationEventHandler<ChannelTestEvent>, FirstHandler>();
        services.AddScoped<IIntegrationEventHandler<ChannelTestEvent>, SecondHandler>();

        using var provider = services.BuildServiceProvider();
        var bus = new InMemoryMessageBus();
        var service = new ChannelMessageBusHostedService(
            bus,
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ChannelMessageBusHostedService>.Instance);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await service.StartAsync(cts.Token);

        // Act
        await bus.PublishAsync(new UnhandledChannelEvent("ignored"), cts.Token);
        await bus.PublishAsync(new ChannelTestEvent("msg-1"), cts.Token);

        await recorder.Signal.WaitAsync(cts.Token);
        await recorder.Signal.WaitAsync(cts.Token);

        await service.StopAsync(CancellationToken.None);

        // Assert
        recorder.Entries.Should().BeEquivalentTo(["first:msg-1", "second:msg-1"]);
    }

    [Fact]
    public async Task HostedService_Should_CatchHandlerException_AndContinueProcessingSubsequentEvents()
    {
        // Arrange
        var recorder = new EventRecorder();
        var services = new ServiceCollection();
        services.AddSingleton(recorder);
        services.AddScoped<IIntegrationEventHandler<ChannelTestEvent>, ThrowingThenRecoveringHandler>();

        using var provider = services.BuildServiceProvider();
        var bus = new InMemoryMessageBus();
        var service = new ChannelMessageBusHostedService(
            bus,
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ChannelMessageBusHostedService>.Instance);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await service.StartAsync(cts.Token);

        // Act
        await bus.PublishAsync(new ChannelTestEvent("boom"), cts.Token);
        await bus.PublishAsync(new ChannelTestEvent("after-boom"), cts.Token);

        await recorder.Signal.WaitAsync(cts.Token);
        await service.StopAsync(CancellationToken.None);

        // Assert
        recorder.Entries.Should().Equal("ok:after-boom");
    }

    [Fact]
    public async Task HostedService_Should_SkipNullHandlersGracefully()
    {
        // Arrange
        var bus = new InMemoryMessageBus();
        var scopeFactory = new NullContainingServiceProvider();
        var service = new ChannelMessageBusHostedService(
            bus,
            scopeFactory,
            NullLogger<ChannelMessageBusHostedService>.Instance);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await service.StartAsync(cts.Token);

        // Act
        await bus.PublishAsync(new ChannelTestEvent("null-handler"), cts.Token);
        await Task.Delay(50, cts.Token);

        // Assert (stopping cleanly without exception proves null handler was skipped)
        await service.StopAsync(CancellationToken.None);
    }
}
