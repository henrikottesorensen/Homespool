using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Serilog;
using Serilog.Core;

using Homespool.Host.PrusaConnect.Commands;
using Homespool.Host.Services;

namespace Homespool.Host.PrusaConnect;

/// <summary>
/// An optional record of the messages exchanged with printers, both directions, written to its own
/// file as one JSON object per line.
/// </summary>
/// <remarks>
/// <para>
/// <b>This is the one place message bodies are written to disk, and that is its whole purpose.</b>
/// Every other log site in the connection path deliberately records a wire name and an id and
/// nothing more, because a payload can carry anything. The rule is not relaxed here so much as
/// moved: the file is off by default, it is not the log an operator reads by accident, and
/// <see cref="IsSecretKey"/> is what keeps a credential out of it. Adding a field to that list is
/// cheaper than explaining a leaked token.
/// </para>
/// <para>
/// <b>Its own Serilog pipeline, not the application's.</b> Routing this through the ordinary logger
/// would put message bodies on the console sink and into whatever an operator pipes that to, which
/// is the opposite of the containment above. A separate pipeline also means the traffic log's own
/// volume cannot push anything out of the application log.
/// </para>
/// <para>
/// <b>Message-level, not frame-level.</b> Frame boundaries are gone before this can see them: the
/// controller presents the socket as a byte stream and the read loop parses documents out of it, so
/// there is nothing here that knows a message arrived in 184 pieces. Recovering that would mean
/// owning the receive loop instead of <c>WebSocketStream</c>, and the corpus says it would buy
/// little - 8 of 30 750 captured messages were fragmented at all.
/// </para>
/// </remarks>
public sealed class PrinterTrafficLog : IDisposable
{
    /// <summary>What replaces a redacted value. Not the empty string: an operator reading this needs
    /// to see that something was removed rather than that a field was absent.</summary>
    private const string Redacted = "<redacted>";

    /// <summary>
    /// Longest string value written verbatim. Past this a marker naming the original length replaces
    /// it.
    /// </summary>
    /// <remarks>
    /// This exists for one measured shape: a <c>FILE_INFO</c> whose <c>preview</c> is an 89 KB
    /// base64 PNG, in a message of 92 831 bytes. A thumbnail explains nothing about a misbehaving
    /// printer, and at that size a handful of them is the whole file. Applied to every string rather
    /// than to <c>preview</c> by name, so a future firmware field carrying something equally large
    /// is bounded without anyone having to notice it first.
    /// </remarks>
    private const int MaxStringLength = 512;

    /// <summary>
    /// How much of each end of an over-long run is kept in a message that is not JSON.
    /// </summary>
    /// <remarks>
    /// <see cref="WriteStringValue"/> drops an over-long string whole, which is right for one the
    /// parser delimited. Here the ends are where the damage shows: a string that was never closed runs
    /// on into whatever followed it.
    /// </remarks>
    private const int KeptRunEnd = 64;

    /// <summary>
    /// Longest text written for a message that is not JSON, after redaction and elision.
    /// </summary>
    /// <remarks>
    /// A document that never closes is refused only once it passes
    /// <see cref="PrusaConnectOptions.MaxIncomingMessageBytes"/>, and by then it is mostly the messages
    /// sent after the broken one. What broke is at the front.
    /// </remarks>
    private const int MaxUnparseableLength = 64 * 1024;

    /// <summary>
    /// Field names whose values never reach the file, matched case-insensitively at any depth and in
    /// either direction.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One list for both directions because the two halves of the problem are the same shape.
    /// Inbound, an <c>INFO</c> event carries <c>fingerprint</c>, <c>sn</c> and <c>api_key</c> - and
    /// the last of those is the printer's PrusaLink password. Outbound, <c>SET_TOKEN</c> carries a
    /// printer's replacement credential, <c>START_CONNECT_DOWNLOAD</c>'s <c>hash</c> is a live
    /// capability token, and <c>START_ENCRYPTED_DOWNLOAD</c> carries an AES key and its IV.
    /// </para>
    /// <para>
    /// <b>Matched by name, not by type.</b> A type-driven rule would cover today's commands and miss
    /// the next firmware field that happens to carry the same secret under the same name - and this
    /// file is the one somebody pastes into an issue.
    /// </para>
    /// </remarks>
    private static readonly HashSet<string> SecretKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "api_key",
        "fingerprint",
        "hash",
        "iv",
        "key",
        "password",
        "sn",
        "token",
    };

    /// <summary>
    /// Finds a secret field and its value in text that is not JSON.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Where a value ends is a guess here, so every guess errs towards redacting too much.</b> A
    /// quote ends one only when what follows is what follows a value: another property, or the end of
    /// the object. That way a stray quote inside a password, which may be the very thing that broke the
    /// message, does not leave the rest of the password in the file. With no such end in sight, or a
    /// value that is an object or an array, everything from there on goes.
    /// </para>
    /// <para>
    /// The name is matched without its opening quote, since that may be what is missing. A longer name
    /// that ends in one of these is therefore redacted too.
    /// </para>
    /// </remarks>
    private static readonly Regex SecretInBrokenText = BuildSecretInBrokenText();

    /// <summary>
    /// Writer settings for every line this log emits: the same non-escaping encoder the wire uses.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Because the default encoder makes this file misreport the traffic it records.</b> It
    /// escapes <c>+ &amp; ' &lt; &gt;</c> and all non-ASCII, and it does so in <i>both</i> directions -
    /// so a printer that sent a bare <c>+</c> would be recorded as having sent <c>\u002B</c>.
    /// The tell is in this log's own envelope: an <c>iso</c> of <c>...5499102\u002B00:00</c> is a
    /// .NET timestamp that never went near a socket, and a <c>firmware</c> of
    /// <c>6.8.1\u002B16182</c> is this writer escaping a <c>+</c> the printer sent unescaped.
    /// </para>
    /// <para>
    /// <b>Escapes here are not evidence about the wire.</b> Reading them as such points at the printer
    /// when the fault is in <see cref="Commands.CommandWireEncoder"/>, because a capture rendered
    /// through a serialiser is not a capture. Matching the encoder does not make this file one, and
    /// nothing below should be read as one; it only stops it inventing escapes that were never sent.
    /// </para>
    /// <para>
    /// <b>Safe here for the same reason it is safe on the wire</b>, and it is worth saying because the
    /// type is named "unsafe": the hazard is HTML embedding, and these bytes go to a <c>.jsonl</c> file
    /// on disk that no page renders.
    /// </para>
    /// </remarks>
    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly Logger? _sink;
    private readonly bool _telemetry;

    public PrinterTrafficLog(IOptions<PrinterTrafficLogOptions> options, ILogger<PrinterTrafficLog> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        PrinterTrafficLogOptions settings = options.Value;

        _telemetry = settings.Telemetry;

        if (!settings.Enabled)
        {
            return;
        }

        // Three arguments here are load-bearing and none of them is the default.
        //
        // The output template renders the composed record and nothing else: Serilog's own formatters
        // would wrap it in an envelope of theirs, forking the shape away from what the capture
        // decoders read.
        //
        // retainedFileCountLimit is null against a default of 31, so nothing is ever deleted. A
        // record that expires before somebody thinks to look at it is not a record, and the case
        // this was built for was four occurrences spread over six days.
        //
        // buffered stays off because a traffic log's worst moment is the one before a crash, which
        // is exactly what a buffered write loses.
        _sink = new LoggerConfiguration()
                .WriteTo.File(settings.Path,
                              outputTemplate: "{Message:l}{NewLine}",
                              rollingInterval: RollingInterval.Day,
                              retainedFileCountLimit: null,
                              buffered: false)
                .CreateLogger();

        // At Warning because it is one: this writes message bodies to disk, and an operator who
        // turned it on to chase something last month should be told it is still running.
        logger.LogWarning("Printer traffic log is ON, writing to {Path}. Telemetry messages are {Telemetry}.",
                          settings.Path, _telemetry ? "included" : "excluded");
    }

    /// <summary>Whether anything is being recorded. Callers need not check - every record method
    /// returns immediately when it is off - but the hot paths read better for saying so.</summary>
    public bool IsEnabled => _sink is not null;

    /// <summary>
    /// Records one message as it arrived from a printer.
    /// </summary>
    /// <remarks>
    /// <b>Called before the message is deserialized</b>, so JSON that is not a message this build can
    /// read is in the file rather than absent from it. Text that is not JSON at all never gets as far
    /// as an element, and is <see cref="RecordUnparseable"/>'s.
    /// </remarks>
    public void RecordInbound(int printerId, JsonElement root)
    {
        RecordInbound(printerId, root, []);
    }

    /// <inheritdoc cref="RecordInbound(int, JsonElement)"/>
    /// <param name="printerId">The printer the message came from.</param>
    /// <param name="root">The parsed message.</param>
    /// <param name="nonFinite">The non-finite numbers that were replaced with a quoted literal before
    /// <paramref name="root"/> could be parsed. Each is written back as the printer spelled it, bare,
    /// where it stood - so <b>a line recording one is not valid JSON, exactly as the message was
    /// not</b>. The quoted literal there would be this file reporting a string the printer never
    /// sent.</param>
    public void RecordInbound(int printerId, JsonElement root, IReadOnlyList<NonFiniteToken> nonFinite)
    {
        if (_sink is null || (!_telemetry && IsTelemetryShaped(root)))
        {
            return;
        }

        ArrayBufferWriter<byte> buffer = new();

        using (Utf8JsonWriter writer = new(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            WriteEnvelope(writer, printerId, "p2s");
            writer.WritePropertyName("json");
            WriteRedacted(writer, root, nonFinite.Count == 0 ? null : new WireSpellings(nonFinite));
            writer.WriteEndObject();
        }

        Emit(buffer);
    }

    /// <summary>
    /// Records what a printer sent when it is not JSON, as text under <c>unparseable</c> where another
    /// record has <c>json</c>.
    /// </summary>
    /// <param name="printerId">The printer the bytes came from.</param>
    /// <param name="received">The bytes from the start of the message on. On the socket that is what had
    /// arrived when it was refused: the message's end may be missing, and messages sent after it may
    /// follow. They are kept even where an end was found, since a stray quote can put it too early.</param>
    /// <remarks>
    /// <para>
    /// <b>Recorded whether or not telemetry is.</b> What cannot be parsed cannot be told apart from an
    /// event, and on the socket it costs the connection, so it does not arrive at telemetry's rate.
    /// </para>
    /// <para>
    /// <c>bytes</c> is what was received, before anything was redacted or left out. Bytes that are not
    /// UTF-8 are written as replacement characters.
    /// </para>
    /// </remarks>
    public void RecordUnparseable(int printerId, ReadOnlySequence<byte> received)
    {
        if (_sink is null)
        {
            return;
        }

        ArrayBufferWriter<byte> buffer = new();

        using (Utf8JsonWriter writer = new(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            WriteEnvelope(writer, printerId, "p2s");
            writer.WriteNumber("bytes", received.Length);
            writer.WriteString("unparseable", RedactBrokenText(Encoding.UTF8.GetString(received)));
            writer.WriteEndObject();
        }

        Emit(buffer);
    }

    /// <summary>
    /// Records one command as it was handed to a printer.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Composed from the command's own wire name and arguments rather than from the encoded frame,
    /// because reading the frame back would mean encoding it twice and parsing it again to redact it.
    /// </para>
    /// <para>
    /// <b>So this records the command's values, not the bytes that went out</b> - and the two are no
    /// longer even the same shape, since <see cref="Commands.CommandWireEncoder"/> picks its escaping
    /// from the peer's <see cref="PrinterDialect"/> while this writer has one setting. The values
    /// match the wire; the bytes need not, and a wire-encoding bug hides in exactly that gap. To answer
    /// a question about bytes, read the frames.
    /// </para>
    /// <para>
    /// <b>Only commands that were handed over reach this.</b> A send that timed out or faulted never
    /// reached the printer, so it is not traffic; the actor logs those itself, at Error, where a
    /// failure belongs.
    /// </para>
    /// </remarks>
    public void RecordOutbound(int printerId, uint commandId, ISendableCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (_sink is null)
        {
            return;
        }

        ArrayBufferWriter<byte> buffer = new();

        using (Utf8JsonWriter writer = new(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            WriteEnvelope(writer, printerId, "s2p");
            writer.WriteNumber("command_id", commandId);

            writer.WritePropertyName("json");
            writer.WriteStartObject();
            writer.WriteString("command", command.WireName);

            if (command is ISendableGcodeCommand gcodeCommand)
            {
                // The G-frame's body is the line itself rather than a JSON document. Written under a
                // key of its own so a reader can tell the two frame types apart, which the wire does
                // by its first byte and this file otherwise could not.
                writer.WritePropertyName("gcode");
                WriteStringValue(writer, gcodeCommand.Line);
            }
            else if (command.Arguments is IReadOnlyDictionary<string, object?> arguments)
            {
                writer.WritePropertyName("kwargs");
                writer.WriteStartObject();

                foreach (KeyValuePair<string, object?> argument in arguments)
                {
                    if (IsSecretKey(argument.Key))
                    {
                        writer.WriteString(argument.Key, Redacted);

                        continue;
                    }

                    writer.WritePropertyName(argument.Key);
                    JsonSerializer.Serialize(writer, argument.Value);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        Emit(buffer);
    }

    /// <summary>
    /// The fields every record carries: when, which printer, which way.
    /// </summary>
    /// <remarks>
    /// <c>t</c>, <c>iso</c> and <c>dir</c> are named as <c>tools/captures/decode_captures.py</c>
    /// writes them, so anything that reads a decoded capture reads this too. <c>printer</c> replaces
    /// that tool's <c>stream</c>: a capture is one TCP connection and this file is every printer at
    /// once, which is a difference worth naming rather than papering over.
    /// </remarks>
    private static void WriteEnvelope(Utf8JsonWriter writer, int printerId, string direction)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;

        writer.WriteNumber("t", now.ToUnixTimeMilliseconds() / 1000.0);
        writer.WriteString("iso", now.ToString("O"));
        writer.WriteNumber("printer", printerId);
        writer.WriteString("dir", direction);
    }

    /// <summary>
    /// Copies one element through, replacing secret values and shortening long strings.
    /// </summary>
    /// <remarks>
    /// Recursion is bounded by the parse that produced the element:
    /// <see cref="JsonDocument"/> enforces a maximum depth of 64, and nothing reaches this that was
    /// not parsed first.
    /// </remarks>
    private static void WriteRedacted(Utf8JsonWriter writer, JsonElement element, WireSpellings? spellings)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();

                foreach (JsonProperty property in element.EnumerateObject())
                {
                    if (IsSecretKey(property.Name))
                    {
                        writer.WriteString(property.Name, Redacted);

                        // Not written, but still counted: a replacement is known by which string of
                        // the document it is, and the ones in here are strings of the document too.
                        spellings?.Skip(property.Value);

                        continue;
                    }

                    writer.WritePropertyName(property.Name);
                    WriteRedacted(writer, property.Value, spellings);
                }

                writer.WriteEndObject();

                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();

                foreach (JsonElement item in element.EnumerateArray())
                {
                    WriteRedacted(writer, item, spellings);
                }

                writer.WriteEndArray();

                break;

            case JsonValueKind.String when spellings?.Next() is string spelling:
                // Unvalidated on purpose - it is not JSON, which is the thing being recorded. The
                // patcher's grammar is what keeps it to a sign and ASCII letters.
                writer.WriteRawValue(spelling, skipInputValidation: true);

                break;

            case JsonValueKind.String:
                WriteStringValue(writer, element.GetString());

                break;

            default:
                element.WriteTo(writer);

                break;
        }
    }

    /// <summary>
    /// Hands each replacement its wire spelling back, by counting every string value of the document
    /// in the order the patcher counted them - document order, which is the order
    /// <see cref="WriteRedacted"/> walks in.
    /// </summary>
    private sealed class WireSpellings(IReadOnlyList<NonFiniteToken> tokens)
    {
        private int _stringsSeen;
        private int _next;

        /// <summary>Counts one string value. Its wire spelling if it is a replacement, otherwise null.</summary>
        public string? Next()
        {
            int ordinal = _stringsSeen++;

            if (_next < tokens.Count && tokens[_next].StringOrdinal == ordinal)
            {
                return tokens[_next++].Spelling;
            }

            return null;
        }

        /// <summary>Counts the string values of a value that is not being written.</summary>
        public void Skip(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (JsonProperty property in element.EnumerateObject())
                    {
                        Skip(property.Value);
                    }

                    break;

                case JsonValueKind.Array:
                    foreach (JsonElement item in element.EnumerateArray())
                    {
                        Skip(item);
                    }

                    break;

                case JsonValueKind.String:
                    Next();

                    break;

                default:
                    break;
            }
        }
    }

    /// <summary>Writes a string, or a marker naming its length when it is past
    /// <see cref="MaxStringLength"/>.</summary>
    private static void WriteStringValue(Utf8JsonWriter writer, string? value)
    {
        if (value is not null && value.Length > MaxStringLength)
        {
            writer.WriteStringValue($"<{value.Length} characters elided>");

            return;
        }

        writer.WriteStringValue(value);
    }

    /// <summary>
    /// Text that is not JSON, without its secrets and without the middle of anything long.
    /// </summary>
    /// <remarks>
    /// Redacted before it is shortened: a cut could separate a secret's name from its value, and the
    /// name is all there is to know it by.
    /// </remarks>
    private static string RedactBrokenText(string text)
    {
        string redacted = SecretInBrokenText.Replace(text, match =>
            match.Groups["rest"].Success ?
                $"{match.Groups["name"].Value}{Redacted}<{match.Groups["rest"].Length} characters to the end>" :
                $"{match.Groups["name"].Value}\"{Redacted}\"");

        // Between quotes rather than by string: which side of a quote is inside a string is what a
        // broken message no longer says.
        string shortened = string.Join('"', redacted.Split('"').Select(ShortenRun));

        string kept = PrintableText.Cut(shortened, MaxUnparseableLength)!;

        return kept.Length == shortened.Length ?
            shortened :
            $"{kept}<{shortened.Length - kept.Length} more characters>";
    }

    /// <summary>
    /// The run, or its two ends around a marker naming how much was between them. Neither cut splits a
    /// surrogate pair: half of one would be written as a replacement character the printer never sent.
    /// </summary>
    private static string ShortenRun(string run)
    {
        if (run.Length <= MaxStringLength)
        {
            return run;
        }

        string head = PrintableText.Cut(run, KeptRunEnd)!;
        int tail = run.Length - KeptRunEnd;

        if (char.IsLowSurrogate(run[tail]))
        {
            tail++;
        }

        return $"{head}<{tail - head.Length} characters elided>{run[tail..]}";
    }

    private static Regex BuildSecretInBrokenText()
    {
        string name = $@"(?<name>(?:{string.Join('|', SecretKeys.Select(Regex.Escape))})[""\\\s]*:\s*)";

        // What may follow a value: the next property with its colon, the end of the object followed by
        // something that can follow one, or the end of the text. Never a closing square bracket: a
        // value with a name is in an object, so a bracket straight after it is damage or the value's own.
        const string End = @"(?=\s*(?:,\s*""[^""\\]*""\s*:|}\s*(?:[,}\]{]|\z)|\z))";

        // A run of whitespace is one step, or looking for the end from each space of a long one would
        // take time in the square of its length.
        const string Characters = @"(?:\\.|(?>\s+)|[^\\\s])*?";

        const string Quoted = @"""" + Characters + @"""" + End;
        const string Bare = @"(?![""\[{])" + Characters + @"""?" + End;

        // Always matches, so a value the two above cannot find an end for is never left in place.
        const string Rest = "(?<rest>.*)";

        return new Regex($"{name}(?:{Quoted}|{Bare}|{Rest})",
                         RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);
    }

    private static bool IsSecretKey(string name)
    {
        return SecretKeys.Contains(name);
    }

    /// <summary>
    /// Whether this message is telemetry, for the volume switch alone.
    /// </summary>
    /// <remarks>
    /// <b>Not a second classifier.</b> <see cref="MessageDispatcher.Classify(int, JsonElement)"/> owns what a message
    /// <em>is</em>, and this must not grow into a rival: it answers only "may this be skipped", and
    /// a message it guesses wrong about is one record too many or too few in a diagnostic file. The
    /// test is deliberately the cheap half of the dispatcher's - anything with an <c>event</c> or a
    /// <c>transfer</c> key is kept, everything else is treated as the 1 Hz stream.
    /// </remarks>
    private static bool IsTelemetryShaped(JsonElement root)
    {
        return root.ValueKind == JsonValueKind.Object &&
               !root.TryGetProperty("event", out _) &&
               !root.TryGetProperty("transfer", out _);
    }

    /// <summary>
    /// Writes the composed line.
    /// </summary>
    /// <remarks>
    /// The record is already complete JSON by the time it gets here; the sink's output template
    /// renders it and nothing else, which is what keeps the file one JSON object per line. The
    /// <c>:l</c> on the template is conventional rather than load-bearing - measured, and the file
    /// is byte-identical without it.
    /// </remarks>
    private void Emit(ArrayBufferWriter<byte> buffer)
    {
        _sink!.Information("{Line:l}", Encoding.UTF8.GetString(buffer.WrittenSpan));
    }

    public void Dispose()
    {
        // Flushes and closes the file. The sink is unbuffered, so this is about the handle rather
        // than about losing records.
        _sink?.Dispose();
    }
}
