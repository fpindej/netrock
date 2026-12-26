using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using MyProject.WebApi.Middlewares;
using Serilog;

namespace MyProject.Api.Tests.Middlewares;

/// <summary>
/// Tests how <see cref="ExceptionHandlingMiddleware"/> treats a cancellation: one caused by the client
/// aborting the request ends with 499 and no body, any other cancellation is still a server error.
/// </summary>
public class ExceptionHandlingMiddlewareTests
{
    private readonly IProblemDetailsService _problemDetailsService = Substitute.For<IProblemDetailsService>();
    private readonly IDiagnosticContext _diagnosticContext = Substitute.For<IDiagnosticContext>();

    private ExceptionHandlingMiddleware CreateMiddleware(RequestDelegate next) =>
        new(next, NullLogger<ExceptionHandlingMiddleware>.Instance, Substitute.For<IHostEnvironment>(),
            _problemDetailsService, _diagnosticContext);

    [Fact]
    public async Task Invoke_CancelledByClientAbort_Returns499WithoutBody()
    {
        using var aborted = new CancellationTokenSource();
        await aborted.CancelAsync();
        var context = new DefaultHttpContext { RequestAborted = aborted.Token };
        var middleware = CreateMiddleware(ctx => throw new OperationCanceledException(ctx.RequestAborted));

        await middleware.Invoke(context);

        Assert.Equal(StatusCodes.Status499ClientClosedRequest, context.Response.StatusCode);
        await _problemDetailsService.DidNotReceive().WriteAsync(Arg.Any<ProblemDetailsContext>());
        _diagnosticContext.DidNotReceive().SetException(Arg.Any<Exception>());
    }

    [Fact]
    public async Task Invoke_CancelledWithoutClientAbort_Returns500()
    {
        var context = new DefaultHttpContext();
        var middleware = CreateMiddleware(_ => throw new OperationCanceledException());

        await middleware.Invoke(context);

        Assert.Equal(StatusCodes.Status500InternalServerError, context.Response.StatusCode);
        await _problemDetailsService.Received(1).WriteAsync(
            Arg.Is<ProblemDetailsContext>(c => c.ProblemDetails.Status == StatusCodes.Status500InternalServerError));
        _diagnosticContext.Received(1).SetException(Arg.Any<OperationCanceledException>());
    }
}
