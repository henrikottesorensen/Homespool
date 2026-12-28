using System;

namespace Homespool.Host.Middleware;

/// <summary>
/// Logs this endpoint's 502 at Warning rather than Error - see <see cref="RequestLogLevel"/>.
/// </summary>
/// <remarks>
/// For an endpoint that is polled, and whose 502 means a device behind Homespool did not answer.
/// That is expected for as long as the device is down, and is answered again on every poll, so at
/// Error it would bury Homespool's own failures under one line per viewer every couple of seconds.
/// </remarks>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class LogBadGatewayAsWarningAttribute : Attribute;
