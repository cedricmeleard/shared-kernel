using FluentAssertions;
using FluentValidation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SharedKernel.Messaging;
using SharedKernel.Messaging.Abstractions;
using SharedKernel.Messaging.Abstractions.Commands;
using SharedKernel.Messaging.Abstractions.Events;
using SharedKernel.Messaging.Abstractions.Integration;
using SharedKernel.Messaging.Abstractions.Queries;
using SharedKernel.Messaging.Implementation.Integration;
using SharedKernel.Results;
using Xunit;

namespace SharedKernel.UnitTests.Messaging;

public class MessagingDependencyInjectionTests
{
    public record PingCommand(string Message) : ICommand<string>;
    public record PingQuery(int Number) : IQuery<int>;
    public record ScannedIntegrationEvent(string Data) : IntegrationEvent;

    public sealed class PingCommandValidator : AbstractValidator<PingCommand>
    {
        public PingCommandValidator() => RuleFor(x => x.Message).NotEmpty().WithMessage("Message required");
    }

    public sealed class PingCommandHandler : ICommandHandler<PingCommand, string>
    {
        public Task<Result<string>> Handle(PingCommand request, CancellationToken cancellationToken) =>
            Task.FromResult(Result.Success($"pong:{request.Message}"));
    }

    public sealed class PingQueryHandler : IQueryHandler<PingQuery, int>
    {
        public Task<Result<int>> Handle(PingQuery request, CancellationToken cancellationToken) =>
            Task.FromResult(Result.Success(request.Number * 2));
    }

    public abstract class AbstractIntegrationHandler : IIntegrationEventHandler<ScannedIntegrationEvent>
    {
        public abstract Task HandleAsync(ScannedIntegrationEvent integrationEvent, CancellationToken cancellationToken = default);
    }

    public sealed class ConcreteScannedIntegrationHandler : IIntegrationEventHandler<ScannedIntegrationEvent>
    {
        public Task HandleAsync(ScannedIntegrationEvent integrationEvent, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    [Fact]
    public void AddMessaging_Should_RegisterAllCoreServicesAndScannedIntegrationHandlers()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging();

        // Act
        var returned = services.AddMessaging(typeof(MessagingDependencyInjectionTests).Assembly);
        using var provider = services.BuildServiceProvider();

        // Assert
        returned.Should().BeSameAs(services);
        provider.GetService<ISender>().Should().NotBeNull();
        provider.GetService<IEventPublisher>().Should().NotBeNull();

        var concreteBus = provider.GetRequiredService<InMemoryMessageBus>();
        var interfaceBus = provider.GetRequiredService<IMessageBus>();
        interfaceBus.Should().BeSameAs(concreteBus);

        provider.GetServices<IHostedService>()
            .Should()
            .ContainSingle(s => s is ChannelMessageBusHostedService);

        using var scope = provider.CreateScope();
        var handlers = scope.ServiceProvider.GetServices<IIntegrationEventHandler<ScannedIntegrationEvent>>().ToList();
        handlers.Should().Contain(h => h is ConcreteScannedIntegrationHandler);
        handlers.Should().NotContain(h => h is AbstractIntegrationHandler);
    }

    [Fact]
    public async Task AddMessaging_Should_WireMediatRHandlers_AndValidationPipeline()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped<IValidator<PingCommand>, PingCommandValidator>();
        services.AddMessaging(typeof(MessagingDependencyInjectionTests).Assembly);

        using var provider = services.BuildServiceProvider();
        var sender = provider.GetRequiredService<ISender>();

        // Act
        var invalidResult = await sender.Send(new PingCommand(""));
        var validCommandResult = await sender.Send(new PingCommand("hi"));
        var queryResult = await sender.Send(new PingQuery(21));

        // Assert
        invalidResult.Value.Should().Be(new Error("Validation.Error", "Message required"));
        validCommandResult.Value.Should().Be(new Success<string>("pong:hi"));
        queryResult.Value.Should().Be(new Success<int>(42));
    }
}
