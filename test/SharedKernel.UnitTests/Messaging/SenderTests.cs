using FluentAssertions;
using MediatR;
using SharedKernel.Messaging.Abstractions.Commands;
using SharedKernel.Messaging.Abstractions.Queries;
using SharedKernel.Messaging.Implementation;
using SharedKernel.Results;
using Xunit;

namespace SharedKernel.UnitTests.Messaging;

public class SenderTests
{
    public record SampleCommand(string Name) : ICommand;
    public record SampleGenericCommand(int Value) : ICommand<string>;
    public record SampleQuery(int Id) : IQuery<string>;

    private sealed class FakeMediatorSender : ISender
    {
        public object? LastRequest { get; private set; }
        public CancellationToken LastCancellationToken { get; private set; }
        public object? ResponseToReturn { get; set; }

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            LastCancellationToken = cancellationToken;
            return Task.FromResult((TResponse)ResponseToReturn!);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest
            => throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    [Fact]
    public async Task Send_Command_Should_ForwardToMediator_AndReturnResult()
    {
        // Arrange
        var fakeMediator = new FakeMediatorSender { ResponseToReturn = Result.Success() };
        var sender = new Sender(fakeMediator);
        var command = new SampleCommand("create");
        using var cts = new CancellationTokenSource();

        // Act
        var result = await sender.Send(command, cts.Token);

        // Assert
        result.Value.Should().Be(Success.Instance);
        fakeMediator.LastRequest.Should().Be(command);
        fakeMediator.LastCancellationToken.Should().Be(cts.Token);
    }

    [Fact]
    public async Task Send_GenericCommand_Should_ForwardToMediator_AndReturnTypedResult()
    {
        // Arrange
        var fakeMediator = new FakeMediatorSender { ResponseToReturn = Result.Success("done-42") };
        var sender = new Sender(fakeMediator);
        var command = new SampleGenericCommand(42);
        using var cts = new CancellationTokenSource();

        // Act
        var result = await sender.Send(command, cts.Token);

        // Assert
        result.Value.Should().Be(new Success<string>("done-42"));
        fakeMediator.LastRequest.Should().Be(command);
        fakeMediator.LastCancellationToken.Should().Be(cts.Token);
    }

    [Fact]
    public async Task Send_Query_Should_ForwardToMediator_AndReturnTypedResult()
    {
        // Arrange
        var expectedError = new Error("Query.NotFound", "Missing");
        var fakeMediator = new FakeMediatorSender { ResponseToReturn = Result.Failure<string>(expectedError) };
        var sender = new Sender(fakeMediator);
        var query = new SampleQuery(7);
        using var cts = new CancellationTokenSource();

        // Act
        var result = await sender.Send(query, cts.Token);

        // Assert
        result.Value.Should().Be(expectedError);
        fakeMediator.LastRequest.Should().Be(query);
        fakeMediator.LastCancellationToken.Should().Be(cts.Token);
    }
}
