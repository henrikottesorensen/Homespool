using System;

using AwesomeAssertions;

using Microsoft.AspNetCore.Http;

using Serilog.Events;

using Homespool.Host.Middleware;

namespace Homespool.Host.Test;

/// <summary>
/// The request line's level: Serilog's own rule, except a marked endpoint's 502.
/// </summary>
public class RequestLogLevelTests
{
    [Fact]
    public void AMarkedEndpointsBadGatewayIsAWarning()
    {
        RequestLogLevel.For(Context(StatusCodes.Status502BadGateway, marked: true), 0, null)
                       .Should().Be(LogEventLevel.Warning);
    }

    [Fact]
    public void AnUnmarkedEndpointsBadGatewayIsAnError()
    {
        RequestLogLevel.For(Context(StatusCodes.Status502BadGateway, marked: false), 0, null)
                       .Should().Be(LogEventLevel.Error);
    }

    /// <summary>
    /// The mark is about the device behind the endpoint failing, so it softens nothing else: a 500
    /// from the same endpoint is Homespool's own fault.
    /// </summary>
    [Fact]
    public void AMarkedEndpointsOtherServerErrorsAreStillErrors()
    {
        RequestLogLevel.For(Context(StatusCodes.Status500InternalServerError, marked: true), 0, null)
                       .Should().Be(LogEventLevel.Error);
    }

    [Fact]
    public void AnExceptionIsAnErrorWhateverTheStatus()
    {
        RequestLogLevel.For(Context(StatusCodes.Status502BadGateway, marked: true), 0, new InvalidOperationException())
                       .Should().Be(LogEventLevel.Error);
    }

    /// <summary>
    /// A request no endpoint matched, or one a middleware answered first, has no metadata to read.
    /// </summary>
    [Fact]
    public void ABadGatewayWithNoEndpointIsAnError()
    {
        DefaultHttpContext context = new();
        context.Response.StatusCode = StatusCodes.Status502BadGateway;

        RequestLogLevel.For(context, 0, null).Should().Be(LogEventLevel.Error);
    }

    [Theory]
    [InlineData(StatusCodes.Status200OK)]
    [InlineData(StatusCodes.Status204NoContent)]
    [InlineData(StatusCodes.Status404NotFound)]
    [InlineData(499)]
    public void AnythingUnderFiveHundredIsInformation(int status)
    {
        RequestLogLevel.For(Context(status, marked: false), 0, null).Should().Be(LogEventLevel.Information);
    }

    private static DefaultHttpContext Context(int status, bool marked)
    {
        DefaultHttpContext context = new();
        context.Response.StatusCode = status;

        EndpointMetadataCollection metadata = marked ? new(new LogBadGatewayAsWarningAttribute()) : new();
        context.SetEndpoint(new Endpoint(requestDelegate: null, metadata, displayName: "test"));

        return context;
    }
}
