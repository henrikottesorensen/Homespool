using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Serilog.Core;
using Serilog.Events;

namespace Homespool.Host.E2ETest;

/// <summary>
/// A Serilog <see cref="ILogEventSink"/> that records every event, registered in DI so
/// <c>Program.cs</c>'s <c>.ReadFrom.Services(services)</c> picks it up automatically alongside the
/// console sink - a bare <c>Microsoft.Extensions.Logging.ILoggerProvider</c> registered the same way
/// does <b>not</b> work here, because <c>AddSerilog</c> replaces <c>ILoggerFactory</c> with a bridge
/// to the one configured Serilog pipeline rather than fanning out to independently-registered
/// logging providers.
/// </summary>
/// <remarks>
/// Reads structured properties directly off the captured <see cref="LogEvent"/> rather than the
/// rendered message string, so a lookup doesn't depend on message wording or whitespace - the same
/// reasoning <c>Homespool.Host.Test</c>'s <c>PrinterRegistrationTests.CapturingSink</c> (a
/// separate, private nested class in that project) uses for its own assertions, just exposed by
/// property name here instead of by substring.
/// </remarks>
public sealed class CapturingSink : ILogEventSink
{
    private readonly ConcurrentBag<LogEvent> _events = new();

    public void Emit(LogEvent logEvent)
    {
        _events.Add(logEvent);
    }

    /// <summary>
    /// Every event at <see cref="LogEventLevel.Error"/> or above. A request that completes normally
    /// should produce none, which makes this the assertion for "the server handled that without
    /// anything going wrong behind the scenes" - errors thrown after the response has started are
    /// invisible to the client and show up nowhere else.
    /// </summary>
    public IReadOnlyList<LogEvent> Failures =>
        _events.Where(e => e.Level >= LogEventLevel.Error).ToList();

    /// <summary>
    /// Every event with an exception attached, at any level. A request that was refused because of
    /// what the client sent should produce none: the stack trace would be the parser's, which says
    /// nothing about the request and reads as a fault of ours.
    /// </summary>
    public IReadOnlyList<LogEvent> WithException =>
        _events.Where(e => e.Exception is not null).ToList();

    /// <summary>
    /// The first scalar value logged under <paramref name="propertyName"/>, or <c>null</c> if nothing
    /// matches. Strips the surrounding quotes <see cref="ScalarValue"/>'s default rendering adds for
    /// strings.
    /// </summary>
    public string? FindPropertyValue(string propertyName)
    {
        return _events
               .SelectMany(e => e.Properties)
               .Where(p => p.Key == propertyName)
               .Select(p => p.Value is ScalarValue { Value: string s } ? s : p.Value.ToString())
               .FirstOrDefault();
    }

    /// <summary>
    /// The rendered message of every event carrying <paramref name="propertyName"/>: the text a reader
    /// of the console sees, after every enricher has run.
    /// </summary>
    public IReadOnlyList<string> RenderedMessagesWith(string propertyName)
    {
        return _events.Where(e => e.Properties.ContainsKey(propertyName))
                      .Select(e => e.RenderMessage(CultureInfo.InvariantCulture))
                      .ToList();
    }

    /// <summary>
    /// How many events carry every one of <paramref name="properties"/> - for a site that is meant to
    /// speak once however often it is provoked, where "at least one" would pass against a flood.
    /// </summary>
    public int CountEventsWith(params (string name, string value)[] properties)
    {
        return _events.Count(e => properties.All(p =>
                                                     e.Properties.TryGetValue(p.name, out LogEventPropertyValue? v) &&
                                                     Render(v) == p.value));
    }

    /// <summary>
    /// Whether any single event carries every one of <paramref name="properties"/> with the given
    /// value - the assertion for "one log line said both of these", which
    /// <see cref="FindPropertyValue"/> cannot make: it reads properties across events, and the bag
    /// underneath is unordered, so "the first match" is whichever event happened to be enumerated
    /// first. When two requests in one test log the same property, only the conjunction is
    /// meaningful.
    /// </summary>
    public bool HasEventWith(params (string name, string value)[] properties)
    {
        return _events.Any(e => properties.All(p =>
                                                   e.Properties.TryGetValue(p.name, out LogEventPropertyValue? v) &&
                                                   Render(v) == p.value));
    }

    /// <summary>
    /// The level of every event carrying every one of <paramref name="properties"/> - for a line whose
    /// level is the point, which <see cref="Failures"/> can only bound from one side.
    /// </summary>
    public IReadOnlyList<LogEventLevel> LevelsOfEventsWith(params (string name, string value)[] properties)
    {
        return _events.Where(e => properties.All(p =>
                                                     e.Properties.TryGetValue(p.name, out LogEventPropertyValue? v) &&
                                                     Render(v) == p.value))
                      .Select(e => e.Level)
                      .ToList();
    }

    private static string Render(LogEventPropertyValue value)
    {
        return value is ScalarValue { Value: string s } ? s : value.ToString();
    }
}
