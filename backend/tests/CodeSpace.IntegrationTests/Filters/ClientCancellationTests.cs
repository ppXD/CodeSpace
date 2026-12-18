using CodeSpace.Api.Filters;
using CodeSpace.Core.Middlewares.Logging;
using CodeSpace.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace CodeSpace.IntegrationTests.Filters;

public class ClientCancellationTests
{
    [Theory]
    [InlineData(true, true, 499)]
    [InlineData(false, true, 500)]
    [InlineData(true, false, 500)]
    public void Only_disconnected_cancellations_are_client_closed(bool disconnected, bool cancelled, int status)
    {
        var http = new DefaultHttpContext { RequestAborted = new CancellationToken(disconnected) };
        var action = new ActionContext(http, new RouteData(), new ActionDescriptor());
        var context = new ExceptionContext(action, new List<IFilterMetadata>())
        {
            Exception = cancelled ? new OperationCanceledException() : new Exception("内部错误")
        };
        new GlobalExceptionFilter(NullLogger<GlobalExceptionFilter>.Instance).OnException(context);
        context.ExceptionHandled.ShouldBeTrue();
        if (status == 499) context.Result.ShouldBeOfType<StatusCodeResult>().StatusCode.ShouldBe(status);
        else context.Result.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancellation_propagates_and_only_unexpected_cancellation_logs_error(bool requested)
    {
        var logger = new Capture();
        var behavior = new LoggingBehavior<string, string>(logger, new TestCurrentUser(null));
        var error = new OperationCanceledException();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => behavior.Handle("query",
            _ => Task.FromException<string>(error), new CancellationToken(requested)));
        logger.Error.ShouldBe(!requested);
    }

    private sealed class Capture : ILogger<LoggingBehavior<string, string>>
    {
        public bool Error { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Error |= level >= LogLevel.Error;
    }
}
