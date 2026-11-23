using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using SharedKernel.Messaging.Abstractions.Integration;
using SharedKernel.Messaging.Implementation.Integration.Postgres;
using Xunit;

namespace SharedKernel.UnitTests.Messaging;

public class PostgresMessageBusTests
{
    public record PostgresSampleEvent(string Message) : IntegrationEvent;

    private sealed class EventCapture
    {
        public List<PostgresSampleEvent> Events { get; } = [];
        public SemaphoreSlim Signal { get; } = new(0);
    }

    private sealed class SampleEventHandler(EventCapture capture) : IIntegrationEventHandler<PostgresSampleEvent>
    {
        public Task HandleAsync(PostgresSampleEvent integrationEvent, CancellationToken cancellationToken = default)
        {
            capture.Events.Add(integrationEvent);
            capture.Signal.Release();
            return Task.CompletedTask;
        }
    }

    private sealed class CapturingLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Messages.Add($"{logLevel}: {formatter(state, exception)} {exception}");
        }
    }

    private sealed class FailingEventHandler : IIntegrationEventHandler<PostgresSampleEvent>
    {
        public async Task HandleAsync(PostgresSampleEvent integrationEvent, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            throw new InvalidOperationException("Handler exploded");
        }
    }

    [Fact]
    public void AddPostgresMessageBus_Should_Throw_WhenConnectionStringIsMissing()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging();

        // Act
        var returned = services.AddPostgresMessageBus();
        using var provider = services.BuildServiceProvider();

        // Assert
        returned.Should().BeSameAs(services);
        var act = () => provider.GetRequiredService<NpgsqlDataSource>();
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*ConnectionString must be configured*");
    }

    [Fact]
    public async Task AddPostgresMessageBus_Should_RegisterDataSourceBusAndHostedServices()
    {
        // Arrange
        await using var server = new FakePostgresServer();
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddPostgresMessageBus(opts =>
        {
            opts.ConnectionString = server.ConnectionString;
            opts.SchemaName = "custom_schema";
            opts.TableName = "custom_outbox";
            opts.BatchSize = 25;
            opts.PollingInterval = TimeSpan.FromMilliseconds(50);
        });

        await using var provider = services.BuildServiceProvider();

        // Assert
        var options = provider.GetRequiredService<IOptions<PostgresMessageBusOptions>>().Value;
        options.SchemaName.Should().Be("custom_schema");
        options.TableName.Should().Be("custom_outbox");
        options.BatchSize.Should().Be(25);

        provider.GetRequiredService<NpgsqlDataSource>().Should().NotBeNull();
        provider.GetRequiredService<IMessageBus>().Should().BeOfType<PostgresMessageBus>();

        var hostedServices = provider.GetServices<IHostedService>().ToList();
        hostedServices.Should().Contain(s => s is PostgresMessageBusInitializer);
        hostedServices.Should().Contain(s => s is PostgresMessageBusHostedService);
    }

    [Fact]
    public async Task PostgresMessageBus_PublishAsync_Should_InsertSerializedEvent()
    {
        // Arrange
        await using var server = new FakePostgresServer();
        await using var dataSource = NpgsqlDataSource.Create(server.ConnectionString);
        var options = Microsoft.Extensions.Options.Options.Create(new PostgresMessageBusOptions
        {
            SchemaName = "app_msg",
            TableName = "events_outbox"
        });
        var bus = new PostgresMessageBus(dataSource, options);
        var evt = new PostgresSampleEvent("hello postgres");

        // Act
        await bus.PublishAsync(evt);

        // Assert
        var insertQuery = server.ExecutedQueries.Should()
            .ContainSingle(q => q.Sql.Contains("INSERT INTO app_msg.events_outbox", StringComparison.Ordinal))
            .Subject;
        insertQuery.Parameters.Should().HaveCount(4);
        var eventTypeText = Encoding.UTF8.GetString(insertQuery.Parameters[1]!);
        var payloadText = Encoding.UTF8.GetString(insertQuery.Parameters[2]!);
        eventTypeText.Should().Contain(nameof(PostgresSampleEvent));
        payloadText.Should().Contain("hello postgres");
    }

    [Fact]
    public async Task PostgresMessageBusInitializer_Should_ExecuteSchemaDdl_AndStopCleanly()
    {
        // Arrange
        await using var server = new FakePostgresServer();
        await using var dataSource = NpgsqlDataSource.Create(server.ConnectionString);
        var options = Microsoft.Extensions.Options.Options.Create(new PostgresMessageBusOptions
        {
            SchemaName = "init_schema",
            TableName = "init_table"
        });
        var initializer = new PostgresMessageBusInitializer(
            dataSource,
            options,
            NullLogger<PostgresMessageBusInitializer>.Instance);

        // Act
        await initializer.StartAsync(CancellationToken.None);
        await initializer.StopAsync(CancellationToken.None);

        // Assert
        server.ExecutedQueries.Should().Contain(q => q.Sql.Contains("CREATE SCHEMA IF NOT EXISTS init_schema", StringComparison.Ordinal));
        server.ExecutedQueries.Should().Contain(q => q.Sql.Contains("CREATE TABLE IF NOT EXISTS init_schema.init_table", StringComparison.Ordinal));
        server.ExecutedQueries.Should().Contain(q => q.Sql.Contains("CREATE INDEX IF NOT EXISTS ix_init_table_unprocessed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PostgresMessageBusHostedService_Should_ProcessPendingMessages_AndHandleInvalidCases()
    {
        // Arrange
        await using var server = new FakePostgresServer();
        await using var dataSource = NpgsqlDataSource.Create(server.ConnectionString);

        var capture = new EventCapture();
        var services = new ServiceCollection();
        services.AddSingleton(capture);
        services.AddScoped<IIntegrationEventHandler<PostgresSampleEvent>, SampleEventHandler>();
        await using var provider = services.BuildServiceProvider();

        var validEvent = new PostgresSampleEvent("processed-payload");
        var validId = Guid.NewGuid();
        var unknownTypeId = Guid.NewGuid();
        var nullPayloadId = Guid.NewGuid();

        server.EnqueueRow(new FakePostgresServer.OutboxRow(
            validId,
            typeof(PostgresSampleEvent).AssemblyQualifiedName!,
            JsonSerializer.Serialize(validEvent)));
        server.EnqueueRow(new FakePostgresServer.OutboxRow(
            unknownTypeId,
            "NonExistent.Namespace.MissingEvent, MissingAssembly",
            "{}"));
        server.EnqueueRow(new FakePostgresServer.OutboxRow(
            nullPayloadId,
            typeof(PostgresSampleEvent).AssemblyQualifiedName!,
            "null"));

        var options = Microsoft.Extensions.Options.Options.Create(new PostgresMessageBusOptions
        {
            PollingInterval = TimeSpan.FromMilliseconds(20),
            BatchSize = 10
        });

        var logger = new CapturingLogger<PostgresMessageBusHostedService>();
        var hostedService = new PostgresMessageBusHostedService(
            dataSource,
            provider.GetRequiredService<IServiceScopeFactory>(),
            options,
            logger);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await hostedService.StartAsync(cts.Token);

        // Wait for valid event to be handled and updates to complete
        try
        {
            await capture.Signal.WaitAsync(cts.Token);
            await WaitUntilAsync(() => server.ExecutedQueries.Count(q => q.Sql.Contains("UPDATE ", StringComparison.Ordinal)) >= 3, cts.Token);
        }
        catch (OperationCanceledException)
        {
            throw new Xunit.Sdk.XunitException(
                $"Timed out. Queries={server.ExecutedQueries.Count}, Trace={string.Join(",", server.ProtocolTrace)}, ServerErrors={string.Join("; ", server.ServerErrors)}, Logs={string.Join(" | ", logger.Messages)}");
        }
        await hostedService.StopAsync(CancellationToken.None);

        // Assert
        capture.Events.Should().ContainSingle(e => e.Message == "processed-payload");

        var updates = server.ExecutedQueries
            .Where(q => q.Sql.Contains("UPDATE ", StringComparison.Ordinal))
            .ToList();
        updates.Should().HaveCountGreaterThanOrEqualTo(3);

        // First update (valid) has null error_message ($2) and matching id ($3)
        updates[0].Parameters[1].Should().BeNull();
        new Guid(updates[0].Parameters[2]!, bigEndian: true).Should().Be(validId);
        // Second update (unknown type) has error_message ($2)
        Encoding.UTF8.GetString(updates[1].Parameters[1]!).Should().Contain("Unknown event type");
        // Third update (null payload) has error_message ($2)
        Encoding.UTF8.GetString(updates[2].Parameters[1]!).Should().Be("Failed to deserialize payload");
    }

    [Fact]
    public async Task PostgresMessageBusHostedService_Should_RecordError_WhenHandlerThrows_AndRecoverFromPollingError()
    {
        // Arrange
        await using var server = new FakePostgresServer();
        await using var dataSource = NpgsqlDataSource.Create(server.ConnectionString);

        var services = new ServiceCollection();
        services.AddScoped<IIntegrationEventHandler<PostgresSampleEvent>, FailingEventHandler>();
        await using var provider = services.BuildServiceProvider();

        // First poll fails at DB level, second poll returns 0 rows, third poll processes row whose handler throws
        server.FailNextCommand = true;

        var options = Microsoft.Extensions.Options.Options.Create(new PostgresMessageBusOptions
        {
            PollingInterval = TimeSpan.FromMilliseconds(20),
            BatchSize = 10
        });

        var hostedService = new PostgresMessageBusHostedService(
            dataSource,
            provider.GetRequiredService<IServiceScopeFactory>(),
            options,
            NullLogger<PostgresMessageBusHostedService>.Instance);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await hostedService.StartAsync(cts.Token);

        await WaitUntilAsync(() => server.ExecutedQueries.Any(q => q.Sql.Contains("SELECT id, event_type, payload", StringComparison.Ordinal)), cts.Token);

        server.EnqueueRow(new FakePostgresServer.OutboxRow(
            Guid.NewGuid(),
            typeof(PostgresSampleEvent).AssemblyQualifiedName!,
            JsonSerializer.Serialize(new PostgresSampleEvent("will-throw"))));

        await WaitUntilAsync(() => server.ExecutedQueries.Any(q => q.Sql.Contains("UPDATE ", StringComparison.Ordinal)), cts.Token);
        await hostedService.StopAsync(CancellationToken.None);

        // Assert
        var update = server.ExecutedQueries.First(q => q.Sql.Contains("UPDATE ", StringComparison.Ordinal));
        Encoding.UTF8.GetString(update.Parameters[1]!).Should().Be("Handler exploded");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
    {
        while (!condition())
        {
            await Task.Delay(15, ct);
        }
    }
}
