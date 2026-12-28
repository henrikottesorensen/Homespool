using System;

using Microsoft.AspNetCore.Http;

using Serilog.Events;

namespace Homespool.Host.Middleware;

/// <summary>
/// The level of the request-completion line Serilog writes for every request.
/// </summary>
/// <remarks>
/// Serilog's own rule, with one exception: an exception or a 5xx is an Error, everything else
/// Information - except a 502 from an endpoint marked <see cref="LogBadGatewayAsWarningAttribute"/>,
/// which is a device's failure rather than Homespool's and is written at Warning.
/// </remarks>
public static class RequestLogLevel
{
    /// <summary>
    /// The level for a finished request. The shape of <c>RequestLoggingOptions.GetLevel</c>.
    /// </summary>
    public static LogEventLevel For(HttpContext context, double elapsedMilliseconds, Exception? exception)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (exception is not null)
        {
            return LogEventLevel.Error;
        }

        int status = context.Response.StatusCode;

        if (status == StatusCodes.Status502BadGateway &&
            context.GetEndpoint()?.Metadata.GetMetadata<LogBadGatewayAsWarningAttribute>() is not null)
        {
            return LogEventLevel.Warning;
        }

        return status >= StatusCodes.Status500InternalServerError ? LogEventLevel.Error : LogEventLevel.Information;
    }
}
