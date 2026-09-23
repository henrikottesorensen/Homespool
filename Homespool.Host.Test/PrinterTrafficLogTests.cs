using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using AwesomeAssertions;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using NSubstitute;

using Homespool.Host.Exceptions;
using Homespool.Host.PrusaConnect;
using Homespool.Host.PrusaConnect.Commands;

namespace Homespool.Host.Test;

/// <summary>
/// <see cref="PrinterTrafficLog"/> - the one place message bodies are written to disk, and therefore
/// the one place a printer credential could be written to disk by accident.
/// </summary>
/// <remarks>
/// The load-bearing tests here are <see cref="ARotatedTokenIsNeverWritten"/> and
/// <see cref="AnEncryptionKeyIsNeverWritten"/>. Everything else fails noisily when it regresses;
/// those two guard the property whose violation looks like the feature working - a fuller record of
/// what went over the wire - and would put a printer's replacement credential and a transfer's AES
/// key in the file an operator is most likely to attach to a bug report.
/// </remarks>
public sealed class PrinterTrafficLogTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "homespool-traffic-" + Guid.NewGuid().ToString("N"));

    /// <summary>
    /// A traffic log that records nothing, for the several fixtures that have one injected and do
    /// not care about it.
    /// </summary>
    /// <remarks>
    /// Static and shared: a disabled log holds no file handle and no state, so there is nothing for
    /// each fixture to own or dispose - and a local would oblige every one of them to grow disposal
    /// ceremony for an object that does nothing.
    /// </remarks>
    public static readonly PrinterTrafficLog Off =
        new(Options.Create(new PrinterTrafficLogOptions()), NullLogger<PrinterTrafficLog>.Instance);

    private PrinterTrafficLog NewLog(bool telemetry = false)
    {
        return new PrinterTrafficLog(
            Options.Create(new PrinterTrafficLogOptions
            {
                Enabled = true,
                Telemetry = telemetry,
                Path = Path.Combine(_directory, "traffic-.jsonl"),
            }),
            NullLogger<PrinterTrafficLog>.Instance);
    }

    /// <summary>
    /// The written records, parsed. Reads after the sink is disposed, because the sink owns the file
    /// handle until then.
    /// </summary>
    private List<JsonElement> Records()
    {
        if (!Directory.Exists(_directory))
        {
            return [];
        }

        return Directory.EnumerateFiles(_directory)
                        .SelectMany(File.ReadAllLines)
                        .Where(line => !string.IsNullOrWhiteSpace(line))
                        .Select(line => JsonDocument.Parse(line).RootElement.Clone())
                        .ToList();
    }

    private static JsonElement Parse(string json)
    {
        return JsonDocument.Parse(json).RootElement.Clone();
    }

    [Fact]
    public void OffByDefaultNothingIsWritten()
    {
        // Arrange
        PrinterTrafficLog log = Off;

        // Act
        log.RecordInbound(1, Parse("""{"event": "STATE_CHANGED"}"""));
        log.RecordOutbound(1, 7, new PausePrint());

        // Assert
        log.IsEnabled.Should().BeFalse();
        Records().Should().BeEmpty();
    }

    [Fact]
    public void AnInboundEventIsRecordedWithItsBody()
    {
        // Arrange
        PrinterTrafficLog log = NewLog();

        // Act
        log.RecordInbound(4, Parse("""{"event": "JOB_INFO", "job_id": 736, "state": "PRINTING"}"""));
        log.Dispose();

        // Assert
        JsonElement record = Records().Should().ContainSingle().Subject;

        record.GetProperty("dir").GetString().Should().Be("p2s");
        record.GetProperty("printer").GetInt32().Should().Be(4);
        record.GetProperty("json").GetProperty("event").GetString().Should().Be("JOB_INFO");
        record.GetProperty("json").GetProperty("job_id").GetInt32().Should().Be(736);
    }

    [Fact]
    public void AnOutboundCommandIsRecordedWithItsArguments()
    {
        // Arrange
        PrinterTrafficLog log = NewLog();

        // Act
        log.RecordOutbound(4, 12, new StartPrint { Path = "/usb/BENCHY.BGC" });
        log.Dispose();

        // Assert
        JsonElement record = Records().Should().ContainSingle().Subject;

        record.GetProperty("dir").GetString().Should().Be("s2p");
        record.GetProperty("command_id").GetUInt32().Should().Be(12);
        record.GetProperty("json").GetProperty("command").GetString().Should().Be("START_PRINT");
        record.GetProperty("json").GetProperty("kwargs").GetProperty("path").GetString()
              .Should().Be("/usb/BENCHY.BGC");
    }

    /// <summary>
    /// The volume switch. Telemetry is roughly 1 Hz per printer and is nearly all of the bytes, so
    /// leaving it out is what makes the log runnable for days on an appliance writing to an SD card.
    /// </summary>
    [Fact]
    public void TelemetryIsExcludedUnlessAskedFor()
    {
        // Arrange
        PrinterTrafficLog log = NewLog();

        // Act
        log.RecordInbound(1, Parse("""{"state": "PRINTING", "temp_nozzle": 215}"""));
        log.RecordInbound(1, Parse("""{"event": "STATE_CHANGED"}"""));
        log.Dispose();

        // Assert - the event survived, so this is a filter rather than a broken sink
        Records().Should().ContainSingle()
                 .Which.GetProperty("json").GetProperty("event").GetString().Should().Be("STATE_CHANGED");
    }

    [Fact]
    public void TelemetryIsRecordedWhenAskedFor()
    {
        // Arrange
        PrinterTrafficLog log = NewLog(telemetry: true);

        // Act
        log.RecordInbound(1, Parse("""{"state": "PRINTING", "temp_nozzle": 215}"""));
        log.Dispose();

        // Assert
        Records().Should().ContainSingle()
                 .Which.GetProperty("json").GetProperty("temp_nozzle").GetInt32().Should().Be(215);
    }

    /// <summary>
    /// An <c>INFO</c> event carries the printer's <c>fingerprint</c>, its serial, and an
    /// <c>api_key</c> that is the PrusaLink password - nested under <c>data</c>, which is why this
    /// asserts at depth rather than on the envelope.
    /// </summary>
    [Fact]
    public void InboundSecretsAreRedactedAtAnyDepth()
    {
        // Arrange
        PrinterTrafficLog log = NewLog();

        // Act
        log.RecordInbound(1, Parse("""
            {
                "event": "INFO",
                "data": { "sn": "SERIAL9", "fingerprint": "FINGER9", "api_key": "PASSWORD9",
                          "nozzle_diameter": 0.4 }
            }
            """));
        log.Dispose();

        // Assert
        string written = string.Join('\n', Records().Select(record => record.GetRawText()));

        written.Should().NotContain("SERIAL9");
        written.Should().NotContain("FINGER9");
        written.Should().NotContain("PASSWORD9");

        // The message is still worth reading - redaction that removed the event would be a leak
        // fixed by deleting the evidence.
        written.Should().Contain("INFO");
        written.Should().Contain("nozzle_diameter");
    }

    /// <summary>
    /// The same rule as the actor's <c>ARotatedTokenIsNeverLogged</c>, against the file that
    /// deliberately does record arguments. <c>SET_TOKEN</c> is a printer's replacement credential,
    /// issued precisely when one is believed compromised.
    /// </summary>
    /// <remarks>
    /// Asserts both halves. Without the first, a change that silently stopped recording outbound
    /// commands at all would pass this and prove nothing.
    /// </remarks>
    [Fact]
    public void ARotatedTokenIsNeverWritten()
    {
        // Arrange
        PrinterTrafficLog log = NewLog();

        // Act
        log.RecordOutbound(1, 3, new SetToken { Token = "replacement-token99" });
        log.Dispose();

        // Assert
        string written = Records().Should().ContainSingle().Subject.GetRawText();

        written.Should().Contain("SET_TOKEN", "the command has to be in the record, or this proves nothing");
        written.Should().NotContain("replacement-token99");
    }

    /// <summary>
    /// The transfer cipher's key and IV travel as command arguments, and a record holding both is a
    /// record that decrypts the file.
    /// </summary>
    /// <remarks>
    /// <b>Asserted against the hex spelling, which is the one that goes on the wire</b> - the command
    /// hands firmware <c>Convert.ToHexStringLower</c>, not the raw bytes. Written against base64
    /// first, which made this pass whatever the code did: dropping redaction entirely left it green,
    /// because the string it looked for was never going to be in the file. The same shape as the
    /// hollow <c>SetToken</c> marker that made an earlier version of the actor's own token test
    /// unfalsifiable.
    /// </remarks>
    [Fact]
    public void AnEncryptionKeyIsNeverWritten()
    {
        // Arrange
        PrinterTrafficLog log = NewLog();
        byte[] key = Enumerable.Repeat((byte)0xAB, StartEncryptedDownload.KeyLength).ToArray();
        byte[] iv = Enumerable.Repeat((byte)0xCD, StartEncryptedDownload.IvLength).ToArray();

        // Act
        log.RecordOutbound(1, 4, new StartEncryptedDownload
        {
            Path = "/usb/BENCHY.BGC",
            Key = key,
            Iv = iv,
        });

        log.Dispose();

        // Assert
        string written = Records().Should().ContainSingle().Subject.GetRawText();

        written.Should().Contain(StartEncryptedDownload.Wire, "the command has to be in the record, or this proves nothing");
        written.Should().Contain("/usb/BENCHY.BGC");
        written.Should().NotContain(Convert.ToHexStringLower(key));
        written.Should().NotContain(Convert.ToHexStringLower(iv));
    }

    /// <summary>
    /// The measured shape this bound exists for: a <c>FILE_INFO</c> whose <c>preview</c> is an 89 KB
    /// base64 PNG, in a 92 831-byte message. Without this a handful of them is the whole file.
    /// </summary>
    [Fact]
    public void ALongStringIsElidedRatherThanWritten()
    {
        // Arrange
        PrinterTrafficLog log = NewLog();
        string preview = new('A', 20_000);

        // Act
        log.RecordInbound(1, Parse($$"""{"event": "FILE_INFO", "preview": "{{preview}}"}"""));
        log.Dispose();

        // Assert
        JsonElement record = Records().Should().ContainSingle().Subject;

        record.GetProperty("json").GetProperty("preview").GetString()
              .Should().Be("<20000 characters elided>");

        // Short values in the same message are untouched - this is a size bound, not a field filter.
        record.GetProperty("json").GetProperty("event").GetString().Should().Be("FILE_INFO");
    }

    /// <summary>
    /// One JSON object per line, not a log file with JSON in it. Pins the sink's output template:
    /// give it a conventional one - a timestamp, a level, then the message - and every record gains
    /// a prefix that stops it parsing, which is what makes this a format rather than a log.
    /// </summary>
    /// <remarks>
    /// Parses each line rather than checking its first character. The weaker form passed against a
    /// template mutation that a decoder would have choked on.
    /// </remarks>
    [Fact]
    public void EachRecordIsOneUnescapedJsonObjectPerLine()
    {
        // Arrange
        PrinterTrafficLog log = NewLog();

        // Act
        log.RecordInbound(1, Parse("""{"event": "STATE_CHANGED"}"""));
        log.RecordOutbound(1, 1, new PausePrint());
        log.Dispose();

        // Assert
        string[] lines = Directory.EnumerateFiles(_directory)
                                  .SelectMany(File.ReadAllLines)
                                  .Where(line => !string.IsNullOrWhiteSpace(line))
                                  .ToArray();

        lines.Should().HaveCount(2);
        lines.Should().AllSatisfy(line =>
            JsonDocument.Parse(line).RootElement.ValueKind.Should().Be(
                JsonValueKind.Object,
                "a record rendered as a quoted, escaped string parses as a JSON string and no decoder reads it"));
    }

    /// <summary>
    /// The ordering the dispatcher's call site encodes: a message is recorded before anything tries
    /// to deserialize it, so the one message with the least other evidence behind it - the one that
    /// costs the connection and leaves only an exception - is in the file.
    /// </summary>
    /// <remarks>
    /// This is the mutation guard for moving the <c>RecordInbound</c> call below the parse in
    /// <see cref="MessageDispatcher.Classify(int, JsonElement)"/>, which is what a tidying edit would do.
    /// </remarks>
    [Fact]
    public void AMessageThatCannotBeDeserializedIsStillRecorded()
    {
        // Arrange
        PrinterTrafficLog log = NewLog(telemetry: true);
        MessageDispatcher dispatcher = new(NullLogger<MessageDispatcher>.Instance,
                                           new UnknownFieldTracker(NullLogger<UnknownFieldTracker>.Instance),
                                           TimeProvider.System,
                                           log,
                                           new PrinterWireComplaints(NullLogger<PrinterWireComplaints>.Instance));

        // Act - telemetry without the required "state", which throws on the way to a TelemetryDTO
        Action classify = () => dispatcher.Classify(1, Parse("""{"job_id": 736}"""));

        classify.Should().Throw<JsonException>();

        log.Dispose();

        // Assert
        Records().Should().ContainSingle()
                 .Which.GetProperty("json").GetProperty("job_id").GetInt32().Should().Be(736);
    }

    /// <summary>
    /// The shape measured from Buddy 9.2.0: <c>objects_info</c> loses its tail and its closing quote, so
    /// what is outside a string and what is inside one swap places from there on, and the scanner stops at
    /// the first slash of the path.
    /// </summary>
    private const string FileInfoWithAnUnclosedString =
        """{"data":{"printer_model":"COREONE","objects_info":"{\"objects\":[[120.00"filament cost":0.04,"display_name":"D.bgc","path":"/usb/D.BGC"},"state":"IDLE","command_id":7,"event":"FILE_INFO"}""";

    /// <summary>
    /// Runs one payload through the real read loop and the real dispatcher, until the loop ends.
    /// </summary>
    /// <remarks>
    /// The printer hangs up after the payload, except where <paramref name="limit"/> is what is to end
    /// the loop: a closed connection would end it first.
    /// </remarks>
    private static async Task ReadFromSocketAsync(PrinterTrafficLog log, string payload, long? limit = null)
    {
        PrusaConnectOptions options = new();

        if (limit is long bytes)
        {
            options.MaxIncomingMessageBytes = bytes;
        }

        PrinterWireComplaints complaints = new(NullLogger<PrinterWireComplaints>.Instance);

        MessageDispatcher dispatcher = new(NullLogger<MessageDispatcher>.Instance,
                                           new UnknownFieldTracker(NullLogger<UnknownFieldTracker>.Instance),
                                           TimeProvider.System,
                                           log,
                                           complaints);

        WebSocketHandler handler = new(NullLogger<WebSocketHandler>.Instance, dispatcher, TestOptions.Monitor(options), complaints,
                                       new PrinterFloodTimeouts(TimeProvider.System),
                                       TimeProvider.System);

        Pipe wire = new(new PipeOptions(pauseWriterThreshold: 0));

        await wire.Writer.WriteAsync(Encoding.UTF8.GetBytes(payload));

        if (limit is null)
        {
            await wire.Writer.CompleteAsync();
        }

        await handler.HandlePrusaWebsocket(wire.Reader, 2, Substitute.For<IPrinterConnectionActor>(), CancellationToken.None)
                     .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    private static ReadOnlySequence<byte> Bytes(string text)
    {
        return new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(text));
    }

    /// <summary>What one unparseable message was written as.</summary>
    private string RecordedText(string message)
    {
        PrinterTrafficLog log = NewLog();

        log.RecordUnparseable(2, Bytes(message));
        log.Dispose();

        return Records().Should().ContainSingle().Subject.GetProperty("unparseable").GetString()!;
    }

    /// <summary>
    /// A message that is not JSON costs the connection, so what the printer sent has to be in the file:
    /// it is the only copy there is. Telemetry is off here, as it is on a deployment.
    /// </summary>
    [Fact]
    public async Task AMessageThatIsNotJsonIsRecordedAsText()
    {
        // Arrange
        PrinterTrafficLog log = NewLog();

        // Act
        Func<Task> read = () => ReadFromSocketAsync(log, FileInfoWithAnUnclosedString);

        await read.Should().ThrowAsync<JsonException>("the caller still closes the connection on it");

        log.Dispose();

        // Assert
        JsonElement record = Records().Should().ContainSingle().Subject;

        record.GetProperty("printer").GetInt32().Should().Be(2);
        record.GetProperty("dir").GetString().Should().Be("p2s");
        record.GetProperty("bytes").GetInt64().Should().Be(FileInfoWithAnUnclosedString.Length);
        record.GetProperty("unparseable").GetString().Should().Be(FileInfoWithAnUnclosedString);
        record.TryGetProperty("json", out _).Should().BeFalse("a reader tells the two kinds of record apart by which key is there");
    }

    /// <summary>
    /// The record starts where the broken message does, whatever arrived before it.
    /// </summary>
    [Fact]
    public async Task ABrokenMessageIsRecordedFromItsOwnStart()
    {
        // Arrange
        PrinterTrafficLog log = NewLog();

        // Act
        Func<Task> read = () => ReadFromSocketAsync(log, """{"event":"FINISHED","state":"FINISHED"} {"state":"IDLE" / }""");

        await read.Should().ThrowAsync<JsonException>();

        log.Dispose();

        // Assert
        List<JsonElement> records = Records();

        records.Should().HaveCount(2);
        records[0].GetProperty("json").GetProperty("event").GetString().Should().Be("FINISHED");
        records[1].GetProperty("unparseable").GetString().Should().Be("""{"state":"IDLE" / }""");
    }

    /// <summary>JSON the dispatcher refuses was recorded as JSON already, so it is not recorded again.</summary>
    [Fact]
    public async Task AMessageThatIsJsonButRefusedIsRecordedOnce()
    {
        // Arrange
        PrinterTrafficLog log = NewLog(telemetry: true);

        // Act - an ordinary message, then telemetry without its required state
        Func<Task> read = () => ReadFromSocketAsync(log, """{"state":"IDLE"}{"job_id":736}""");

        await read.Should().ThrowAsync<JsonException>();

        log.Dispose();

        // Assert
        List<JsonElement> records = Records();

        records.Should().HaveCount(2);
        records.Should().AllSatisfy(record => record.TryGetProperty("unparseable", out _).Should().BeFalse());
    }

    /// <summary>
    /// A message whose end is never found is refused for its size instead, and is recorded for the same
    /// reason - its front, which is where it broke, and not all of the limit.
    /// </summary>
    [Fact]
    public async Task AMessageThatNeverEndsIsRecordedUpToABound()
    {
        // Arrange
        PrinterTrafficLog log = NewLog();
        string message = """{"broken":"never closed,""" + string.Concat(Enumerable.Repeat("\"a\":[1,", 20_000));

        // Act
        Func<Task> read = () => ReadFromSocketAsync(log, message, limit: 100_000);

        await read.Should().ThrowAsync<PrinterMessageTooLargeException>();

        log.Dispose();

        // Assert
        JsonElement record = Records().Should().ContainSingle().Subject;

        record.GetProperty("bytes").GetInt64().Should().BeGreaterThan(100_000);
        record.GetProperty("unparseable").GetString().Should().StartWith("""{"broken":"never closed,""")
              .And.EndWith(" more characters>")
              .And.Match(text => text.Length < 66_000);
    }

    /// <summary>
    /// A secret is not written from a message that is not JSON either, wherever the damage is.
    /// </summary>
    /// <remarks>
    /// Redacting by name relies on the parser to say where a value ends. Here nothing does, so each of
    /// these is a way of being wrong about it. Every part of every secret is spelled with <c>HUNTER</c>.
    /// </remarks>
    /// <param name="message">The message as it arrived.</param>
    [Theory]
    [InlineData("""{"api_key":"HUNTER2","broken":/}""")]
    [InlineData("""{"broken":"never closed,"api_key":"HUNTER2","event":"INFO"}""")]
    [InlineData("""{"api_key":"HUNTER2,"event":"INFO"}""")]
    [InlineData("""{"api_key":HUNTER2","event":"INFO"}""")]
    [InlineData("""{"api_key":HUNTER,HUNTER","event":"INFO"}""")]
    [InlineData("""{"api_key":"HUNTER"HUNTER","event":"INFO"}""")]
    [InlineData("""{"api_key":"HUNTER",HUNTER","event":"INFO"}""")]
    [InlineData("""{"api_key":"HUNTER","HUNTER","event":"INFO"}""")]
    [InlineData("""{"api_key":HUNTER,"HUNTER","event":"INFO"}""")]
    [InlineData("""{"api_key":"HUNTER"],HUNTER","event":/}""")]
    [InlineData("""{"api_key":"HUNTER"]}HUNTER","event":/}""")]
    [InlineData("""{"api_key":"HUNTER\"HUNTER","event":/}""")]
    [InlineData("""{"api_key":"HUNTER}HUNTER","event":/}""")]
    [InlineData("""{"api_key":"HUNTER2""")]
    [InlineData("""{"api_key":"HUNTER2\""")]
    [InlineData("""{"api_key: "HUNTER2","event":"INFO"}""")]
    [InlineData("""{api_key":"HUNTER2","event":"INFO"}""")]
    [InlineData("""{"API_KEY" : "HUNTER2","event":/}""")]
    [InlineData("""{"token":{"a":"HUNTER","b":"HUNTER"},"event":/}""")]
    [InlineData("""{"token": ["HUNTER","HUNTER"],"event":/}""")]
    [InlineData("""{"sn":"HUNTER","fingerprint":"HUNTER","hash":"HUNTER","iv":"HUNTER","key":"HUNTER","password":"HUNTER",/}""")] // betterleaks:allow - the made-up value the test looks for
    [InlineData("""{"data":{"key":"HUNTER"}}{"key":"HUNTER"/}""")]
    [InlineData("{\"api_key\":\n\"HUNTER\nHUNTER\",\n\"event\":/}")]
    public void ASecretInAMessageThatIsNotJsonIsNeverWritten(string message)
    {
        // Act
        string written = RecordedText(message);

        // Assert
        written.Should().Contain("<redacted>", "the field has to be in the record, or this proves nothing");
        written.Should().NotContain("HUNTER");
    }

    /// <summary>
    /// Redaction takes the value and leaves the rest, or an <c>INFO</c> that broke would be recorded as
    /// little more than its first field.
    /// </summary>
    [Fact]
    public void WhatStandsAroundASecretIsStillWritten()
    {
        // Act
        string written = RecordedText("""{"data":{"firmware":"9.2.0","sn":"S1","fingerprint":"F1","key":12,"appendix":tru},"event":"INFO"}""");

        // Assert
        written.Should().Be("""{"data":{"firmware":"9.2.0","sn":"<redacted>","fingerprint":"<redacted>","key":"<redacted>","appendix":tru},"event":"INFO"}""");
    }

    /// <summary>
    /// A thumbnail is left out here too, but its ends are kept: an unclosed string shows only in what it
    /// runs on into.
    /// </summary>
    /// <remarks>The surrogate pairs are placed so that both cuts would fall inside one.</remarks>
    [Fact]
    public void ALongRunKeepsItsEnds()
    {
        // Arrange
        string preview = "iVBOR" + string.Concat(Enumerable.Repeat("\U0001F600", 5_000)) + "gg==,";

        // Act
        string written = RecordedText($$"""{"preview":"{{preview}}"event":"FILE_INFO"}""");

        // Assert
        written.Should().StartWith("""{"preview":"iVBOR""")
               .And.Contain($"<{preview.Length - 126} characters elided>")
               .And.NotContain("\uFFFD", "half a character would be written as one the printer never sent")
               .And.EndWith("""gg==,"event":"FILE_INFO"}""")
               .And.Match(text => text.Length < 300);
    }

    [Fact]
    public void OffByDefaultAMessageThatIsNotJsonIsNotWritten()
    {
        // Act
        Off.RecordUnparseable(1, Bytes("/"));

        // Assert
        Records().Should().BeEmpty();
    }

    /// <summary>
    /// The printer picks these bytes, up to a megabyte of them, so looking for secrets in them must take
    /// time in proportion to their number and not to its square.
    /// </summary>
    /// <param name="start">What the message starts with.</param>
    /// <param name="filler">What the rest of the megabyte is made of, but for one last character: the
    /// end of the text ends a value too, and running into it would hide a slow search for one.</param>
    [Theory]
    [InlineData("\"key\":x", " ")]
    [InlineData("\"key\":\"", " ")]
    [InlineData("\"key\"", " ")]
    [InlineData("\"key\":x", "}")]
    [InlineData("\"key\":x", ", ")]
    [InlineData("\"key\":x", ",\"")]
    [InlineData("\"key\":\"", "\",")]
    [InlineData("\"key\":x", ",\"a\" ")]
    [InlineData("\"key\":\"", "\" ")]
    [InlineData("\"key\":\"", "\\")]
    [InlineData("", "key")]
    [InlineData("", "\"key\":")]
    [InlineData("", "\"key\":1,\"")]
    [InlineData("", "\"")]
    public void AMegabyteOfAnythingIsRecordedPromptly(string start, string filler)
    {
        // Arrange
        string message = start + string.Concat(Enumerable.Repeat(filler, 1024 * 1024 / filler.Length)) + "x";
        Stopwatch taken = Stopwatch.StartNew();

        // Act
        RecordedText(message);

        // Assert - seconds, where the square of a million is most of an hour
        taken.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
    }

    /// <summary>
    /// The written lines as text. A line recording a non-finite number is not JSON, so
    /// <see cref="Records"/> cannot read it - which is the point of it.
    /// </summary>
    private List<string> Lines()
    {
        return Directory.EnumerateFiles(_directory)
                        .SelectMany(File.ReadAllLines)
                        .Where(line => !string.IsNullOrWhiteSpace(line))
                        .ToList();
    }

    /// <summary>
    /// A non-finite number is recorded as the printer spelled it, bare and where it stood, and a
    /// string the printer did send stays a string beside it - even one spelled <c>"NaN"</c>.
    /// </summary>
    /// <remarks>
    /// The message reaches this log parsed, with a quoted literal standing in for what the parser
    /// could not read. Writing that literal would be this file reporting a string that was never on
    /// the wire, in the one message whose wire form is the whole question.
    /// </remarks>
    [Fact]
    public void ANonFiniteNumberIsRecordedAsThePrinterSpelledIt()
    {
        // Arrange
        PrinterTrafficLog log = NewLog();

        // Act - as mended from {"event":"FILE_INFO","data":{"note":"NaN","layer_height":nan,"arr":[-inf,"NaN"]}}
        log.RecordInbound(4,
                          Parse("""{"event":"FILE_INFO","data":{"note":"NaN","layer_height":"NaN","arr":["-Infinity","NaN"]}}"""),
                          [new NonFiniteToken(2, "nan"), new NonFiniteToken(3, "-inf")]);
        log.Dispose();

        // Assert
        Lines().Should().ContainSingle()
               .Which.Should().EndWith(""","json":{"event":"FILE_INFO","data":{"note":"NaN","layer_height":nan,"arr":[-inf,"NaN"]}}}""");
    }

    /// <summary>
    /// A replacement is known by which string of the document it is, so the strings inside a value
    /// that is redacted rather than written still have to be counted - and a non-finite number that
    /// is itself a secret's value is redacted like any other.
    /// </summary>
    [Fact]
    public void StringsInsideARedactedValueAreStillCounted()
    {
        // Arrange
        PrinterTrafficLog log = NewLog();

        // Act - as mended from {"event":"INFO","token":{"a":"x","b":[nan]},"key":inf,"v":NaN,"w":"NaN"}
        log.RecordInbound(4,
                          Parse("""{"event":"INFO","token":{"a":"x","b":["NaN"]},"key":"Infinity","v":"NaN","w":"NaN"}"""),
                          [new NonFiniteToken(2, "nan"), new NonFiniteToken(3, "inf"), new NonFiniteToken(4, "NaN")]);
        log.Dispose();

        // Assert
        Lines().Should().ContainSingle()
               .Which.Should().EndWith(""","json":{"event":"INFO","token":"<redacted>","key":"<redacted>","v":NaN,"w":"NaN"}}""");
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);

        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}
