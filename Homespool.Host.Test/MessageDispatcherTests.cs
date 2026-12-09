using System;
using System.Linq;
using System.Text.Json;

using AwesomeAssertions;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;

using Homespool.Host.PrusaConnect;
using Homespool.Host.PrusaConnect.DTO.Telemetry;
using Homespool.Host.Telemetry;

namespace Homespool.Host.Test;

/// <summary>
/// <see cref="MessageDispatcher.Classify(int, JsonElement)"/> - one parsed wire message in, one typed
/// <see cref="ConnectionMessage"/> out. Pure classification: what the actor <i>does</i> with each
/// message (correlation, the sink) is covered by <see cref="PrinterConnectionActorTests"/>.
/// </summary>
public class MessageDispatcherTests
{
    private static MessageDispatcher NewDispatcher()
    {
        return new(NullLogger<MessageDispatcher>.Instance, NewTracker(), TimeProvider.System,
                   PrinterTrafficLogTests.Off,
                   new PrinterWireComplaints(NullLogger<PrinterWireComplaints>.Instance));
    }

    private static UnknownFieldTracker NewTracker()
    {
        return new(NullLogger<UnknownFieldTracker>.Instance);
    }

    /// <summary>
    /// The <c>InlineRequest</c> shape from firmware's <c>render.cpp:100-119</c>
    /// (<c>transfers::Download::InlineRequest</c>) - the printer asking for the next chunk of a
    /// Connect-initiated file upload. No captured message of this shape exists, so this is built
    /// from the documented firmware source rather than replayed. Has neither <c>"event"</c> nor
    /// <c>"state"</c>, which is exactly what
    /// would previously have mis-routed it into the telemetry branch.
    /// </summary>
    private const string InlineTransferChunkRequest =
        """{"transfer":"inline","hash":"abc123","team_id":7,"transfer_id":42,"chunk":4096,"file_id":123456789,"start":0,"end":262144}""";

    [Fact]
    public void InlineTransferRequestIsRecognisedRatherThanMisroutedToTelemetry()
    {
        // Arrange
        using JsonDocument document = JsonDocument.Parse(InlineTransferChunkRequest);

        // Act
        // TelemetryDTO.Status is required, so mis-routing this into the telemetry branch would throw
        // a JsonException here - which WebSocketHandler would in turn treat as a protocol violation
        // and close the printer's socket mid-upload.
        ConnectionMessage? message = NewDispatcher().Classify(printerId: 1, document.RootElement);

        // Assert
        message.Should().BeOfType<InboundTransferRequestMessage>();
    }

    /// <summary>
    /// A root that is not an object is refused with <see cref="JsonException"/> - the one exception
    /// both transports treat as the printer's protocol violation. <see cref="JsonElement"/>'s
    /// property accessors would otherwise throw <see cref="InvalidOperationException"/>, which the
    /// HTTP transport answered with a 500 and the socket closed on as if nothing were wrong.
    /// </summary>
    /// <param name="json">Valid JSON of every kind but an object.</param>
    [Theory]
    [InlineData("[1]")]
    [InlineData("\"PRINTING\"")]
    [InlineData("42")]
    [InlineData("null")]
    public void ARootThatIsNotAnObjectIsAProtocolViolation(string json)
    {
        // Arrange
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;

        // Act
        Action classify = () => NewDispatcher().Classify(printerId: 1, root);

        // Assert
        classify.Should().Throw<JsonException>();
    }

    /// <summary>
    /// A <c>transfer</c> that is not a string is not an inline request, and must not throw on the way
    /// to finding that out - <see cref="JsonElement.ValueEquals(string)"/> throws on any other kind.
    /// </summary>
    [Fact]
    public void ATransferThatIsNotAStringFallsThroughToTelemetry()
    {
        // Arrange
        using JsonDocument document = JsonDocument.Parse("""{"transfer":5,"state":"IDLE"}""");

        // Act
        ConnectionMessage? message = NewDispatcher().Classify(printerId: 1, document.RootElement);

        // Assert
        message.Should().BeOfType<InboundTelemetryMessage>();
    }

    /// <summary>Minimal valid telemetry - only the one required field, <c>state</c>. Every other
    /// field is nullable on the telemetry DTO, so this is the true happy-path floor.</summary>
    private const string MinimalTelemetry = """{"state":"PRINTING"}""";

    [Fact]
    public void TelemetryMessageClassifiesAsTelemetry()
    {
        // Arrange
        using JsonDocument document = JsonDocument.Parse(MinimalTelemetry);

        // Act
        // No "event" and no "transfer":"inline" marker, so this must fall through to the telemetry
        // branch - the case the other two branches exist to route around.
        ConnectionMessage? message = NewDispatcher().Classify(printerId: 1, document.RootElement);

        // Assert
        InboundTelemetryMessage telemetry = message.Should().BeOfType<InboundTelemetryMessage>().Subject;
        telemetry.Telemetry.Status.Should().Be("PRINTING");
    }

    /// <summary>
    /// The status is a string on the wire, so the trace line carries it cleaned and cut to the length
    /// of a status - while the message itself keeps what was sent, for whatever reads it next.
    /// </summary>
    [Fact]
    public void TheTelemetryTraceCarriesTheStatusCleaned()
    {
        // Arrange - the escape spelt as JSON spells it
        using JsonDocument document = JsonDocument.Parse("{\"state\":\"IDLE\\u001B[2J" + new string('x', 100) + "\"}");
        FakeLogger<MessageDispatcher> logger = new();
        MessageDispatcher dispatcher = new(logger, NewTracker(), TimeProvider.System, PrinterTrafficLogTests.Off,
                                           new PrinterWireComplaints(NullLogger<PrinterWireComplaints>.Instance));

        // Act
        dispatcher.Classify(printerId: 1, document.RootElement);

        // Assert
        logger.Collector.GetSnapshot().Should()
              .ContainSingle(record => record.Level == LogLevel.Trace)
              .Which.StructuredState.Should().Contain(
                  pair => pair.Key == "State" &&
                          pair.Value!.StartsWith("IDLE\uFFFD[2Jx", StringComparison.Ordinal) &&
                          pair.Value.EndsWith("<108 characters in all>", StringComparison.Ordinal));
    }

    /// <summary>Minimal valid event - <c>event</c> and <c>state</c> are the only required fields.</summary>
    private const string MinimalEvent = """{"event":"INFO","state":"IDLE"}""";

    [Fact]
    public void EventMessageClassifiesAsEvent()
    {
        // Arrange
        using JsonDocument document = JsonDocument.Parse(MinimalEvent);

        // Act
        ConnectionMessage? message = NewDispatcher().Classify(printerId: 1, document.RootElement);

        // Assert
        InboundEventMessage inboundEvent = message.Should().BeOfType<InboundEventMessage>().Subject;
        inboundEvent.Event.EventType.Should().Be(Homespool.Model.PrinterEventType.Info);
    }

    /// <summary>The <c>command_id</c> a command ack correlates on must survive classification - it
    /// is the one field the actor's correlation depends on.</summary>
    private const string FinishedEventWithCommandId = """{"event":"FINISHED","state":"IDLE","command_id":42}""";

    [Fact]
    public void CommandIdSurvivesClassification()
    {
        // Arrange
        using JsonDocument document = JsonDocument.Parse(FinishedEventWithCommandId);

        // Act
        ConnectionMessage? message = NewDispatcher().Classify(printerId: 1, document.RootElement);

        // Assert
        InboundEventMessage inboundEvent = message.Should().BeOfType<InboundEventMessage>().Subject;
        inboundEvent.Event.CommandId.Should().Be(42u);
        inboundEvent.Event.EventType.Should().Be(Homespool.Model.PrinterEventType.Finished);
    }

    /// <summary>
    /// An event word this build has no mapping for posts nothing and says which word it was, once per
    /// window however often it repeats. It must not throw: on the socket a <see cref="JsonException"/>
    /// closes the connection, so a firmware release adding one word would cost every printer on it
    /// its connection, every time the word is sent.
    /// </summary>
    [Fact]
    public void AnUnknownEventWordPostsNothingAndIsReportedByName()
    {
        // Arrange
        using JsonDocument document = JsonDocument.Parse("""{"event":"SPOOL_JOINED","state":"IDLE","command_id":42}""");
        FakeLogger<PrinterWireComplaints> complaintLog = new();
        MessageDispatcher dispatcher = new(NullLogger<MessageDispatcher>.Instance, NewTracker(), TimeProvider.System,
                                           PrinterTrafficLogTests.Off,
                                           new PrinterWireComplaints(complaintLog) { Interval = TimeSpan.FromMinutes(10) });

        // Act
        for (int i = 0; i < 50; i++)
        {
            dispatcher.Classify(printerId: 7, document.RootElement).Should().BeNull();
        }

        // Assert
        FakeLogRecord warning = complaintLog.Collector.GetSnapshot().Should().ContainSingle("fifty of them are one line").Subject;

        warning.Level.Should().Be(LogLevel.Warning);
        warning.StructuredState.Should().Contain(pair => pair.Key == "PrinterId" && pair.Value == "7");
        warning.StructuredState.Should().Contain(pair => pair.Key == "Detail" && pair.Value == "\"SPOOL_JOINED\"");
    }

    /// <summary>
    /// The word is the sender's to choose, so the line carries it cleaned and cut rather than as sent.
    /// </summary>
    [Fact]
    public void AnUnknownEventWordIsLoggedCleanedAndCut()
    {
        // Arrange - an escape sequence, then far more than any word: 504 characters once decoded
        string padding = new('X', 500);
        using JsonDocument document = JsonDocument.Parse($$"""{"event":"\u001b[2J{{padding}}","state":"IDLE"}""");
        FakeLogger<PrinterWireComplaints> complaintLog = new();
        MessageDispatcher dispatcher = new(NullLogger<MessageDispatcher>.Instance, NewTracker(), TimeProvider.System,
                                           PrinterTrafficLogTests.Off, new PrinterWireComplaints(complaintLog));

        // Act
        ConnectionMessage? message = dispatcher.Classify(printerId: 7, document.RootElement);

        // Assert
        message.Should().BeNull();
        complaintLog.Collector.GetSnapshot().Should().ContainSingle()
                    .Which.StructuredState.Should().Contain(
                        pair => pair.Key == "Detail" &&
                                pair.Value!.StartsWith("\"\uFFFD[2JX", StringComparison.Ordinal) &&
                                pair.Value.EndsWith("<504 characters in all>\"", StringComparison.Ordinal));
    }

    /// <summary>
    /// An <c>event</c> that is not a string is not a word firmware added but a message that is not
    /// the shape it claims, and is refused as one.
    /// </summary>
    [Theory]
    [InlineData("""{"event":5,"state":"IDLE"}""")]
    [InlineData("""{"event":null,"state":"IDLE"}""")]
    public void AnEventThatIsNotAStringIsStillRefused(string json)
    {
        // Arrange
        using JsonDocument document = JsonDocument.Parse(json);

        // Act
        Action classify = () => NewDispatcher().Classify(printerId: 1, document.RootElement);

        // Assert
        classify.Should().Throw<JsonException>();
    }

    /// <summary>
    /// A mended message is classified like any other, and is reported as mended: what is stored
    /// will show no reading where the printer sent one of these, and that line is what explains why.
    /// </summary>
    [Fact]
    public void AMendedMessageIsClassifiedAndReportedAsMended()
    {
        // Arrange - as mended from a FILE_INFO carrying layer_height nan and max_layer_z inf, twice nan
        using JsonDocument document = JsonDocument.Parse(
            """{"event":"FILE_INFO","state":"IDLE","data":{"layer_height":"NaN","max_layer_z":"Infinity","x":"NaN"}}""");
        FakeLogger<PrinterWireComplaints> complaintLog = new();
        MessageDispatcher dispatcher = new(NullLogger<MessageDispatcher>.Instance, NewTracker(), TimeProvider.System,
                                           PrinterTrafficLogTests.Off, new PrinterWireComplaints(complaintLog));

        // Act
        ConnectionMessage? message = dispatcher.Classify(
            printerId: 7,
            document.RootElement,
            [new NonFiniteToken(2, "nan"), new NonFiniteToken(3, "inf"), new NonFiniteToken(4, "nan")]);

        // Assert
        message.Should().BeOfType<InboundEventMessage>();

        FakeLogRecord warning = complaintLog.Collector.GetSnapshot().Should().ContainSingle().Subject;

        warning.Level.Should().Be(LogLevel.Warning);
        warning.StructuredState.Should().Contain(pair => pair.Key == "PrinterId" && pair.Value == "7");
        warning.StructuredState.Should().Contain(pair => pair.Key == "Detail" && pair.Value == "3 in this message: nan inf");
    }

    /// <summary>
    /// An <c>INFO</c> whose data will not read keeps the connection and yields no identity - and is
    /// reported through the throttle without its exception, because keeping the connection is
    /// exactly what makes it free to repeat.
    /// </summary>
    [Fact]
    public void AnInfoThatWillNotReadIsReportedOnceAndWithoutItsException()
    {
        // Arrange - firmware is a string on the wire
        using JsonDocument document = JsonDocument.Parse("""{"event":"INFO","state":"IDLE","data":{"firmware":{"not":"a string"}}}""");
        FakeLogger<PrinterWireComplaints> complaintLog = new();
        FakeLogger<MessageDispatcher> dispatcherLog = new();
        MessageDispatcher dispatcher = new(dispatcherLog, NewTracker(), TimeProvider.System, PrinterTrafficLogTests.Off,
                                           new PrinterWireComplaints(complaintLog) { Interval = TimeSpan.FromMinutes(10) });

        // Act
        ConnectionMessage? message = null;

        for (int i = 0; i < 50; i++)
        {
            message = dispatcher.Classify(printerId: 7, document.RootElement);
        }

        // Assert
        message.Should().BeOfType<InboundEventMessage>().Which.Identity.Should().BeNull();

        FakeLogRecord warning = complaintLog.Collector.GetSnapshot().Should().ContainSingle("fifty of them are one line").Subject;

        warning.Exception.Should().BeNull();
        warning.StructuredState.Should().Contain(
            pair => pair.Key == "Complaint" && pair.Value == "sent an INFO event whose data could not be read");

        dispatcherLog.Collector.GetSnapshot().Should().NotContain(record => record.Level >= LogLevel.Warning);
    }

    /// <summary>
    /// An <c>INFO</c> whose nozzle diameter was mended to a quoted literal still yields its identity,
    /// carrying the float the literal names. Read without accepting that form, the payload "could
    /// not be read" and the whole identity - firmware, model, serial - would be dropped with it.
    /// </summary>
    [Fact]
    public void AnInfoWithAQuotedLiteralStillYieldsItsIdentity()
    {
        // Arrange - as mended from "nozzle_diameter":inf
        using JsonDocument document = JsonDocument.Parse(
            """{"event":"INFO","state":"IDLE","data":{"firmware":"6.10.1","nozzle_diameter":"Infinity"}}""");

        // Act
        ConnectionMessage? message = NewDispatcher().Classify(printerId: 1, document.RootElement, [new NonFiniteToken(3, "inf")]);

        // Assert
        InboundEventMessage inboundEvent = message.Should().BeOfType<InboundEventMessage>().Subject;

        inboundEvent.Identity.Should().NotBeNull();
        inboundEvent.Identity.Firmware.Should().Be("6.10.1");
        inboundEvent.Identity.NozzleDiameter.Should().Be(float.PositiveInfinity, "judging it is the writer's job, where it would be stored");
    }

    /// <summary>
    /// An <c>INFO</c> with a <c>null</c> nozzle diameter - the printer's own, or one tool's - still
    /// yields its identity, with that diameter unreported. Read into a plain <c>float</c> the
    /// <c>null</c> threw, the payload "could not be read", and firmware, model and serial went with it.
    /// </summary>
    [Fact]
    public void AnInfoWithANullNozzleDiameterStillYieldsItsIdentity()
    {
        // Arrange
        using JsonDocument document = JsonDocument.Parse(
            """{"event":"INFO","state":"IDLE","data":{"firmware":"6.10.1","nozzle_diameter":null,"tools":{"1":{"nozzle_diameter":null,"high_flow":true,"hardened":false,"material":"PETG"},"2":{"nozzle_diameter":0.6,"high_flow":false,"hardened":true,"material":"PLA"}}}}""");

        // Act
        ConnectionMessage? message = NewDispatcher().Classify(printerId: 1, document.RootElement);

        // Assert
        InboundEventMessage inboundEvent = message.Should().BeOfType<InboundEventMessage>().Subject;

        inboundEvent.Identity.Should().NotBeNull();
        inboundEvent.Identity.Firmware.Should().Be("6.10.1");
        inboundEvent.Identity.NozzleDiameter.Should().BeNull();

        inboundEvent.Identity.Tools.Should().HaveCount(2);
        inboundEvent.Identity.Tools![0].NozzleDiameter.Should().BeNull();
        inboundEvent.Identity.Tools[0].HighFlow.Should().BeTrue("the rest of the tool is still read");
        inboundEvent.Identity.Tools[1].NozzleDiameter.Should().Be(0.6f);
    }

    /// <summary>
    /// An <c>INFO</c> naming a tool position as <c>null</c> - what firmware 8.0 sends for a head the
    /// printer does not have - yields its identity and the tools that are there. Reading the null
    /// threw a <see cref="NullReferenceException"/>, which nothing on the read path catches.
    /// </summary>
    [Fact]
    public void AnInfoWithANullToolStillYieldsItsIdentityAndTheOtherTools()
    {
        // Arrange
        using JsonDocument document = JsonDocument.Parse(
            """{"event":"INFO","state":"IDLE","data":{"firmware":"6.10.1","tools":{"1":{"nozzle_diameter":0.4,"high_flow":false,"hardened":false,"material":"PLA"},"2":null,"3":{"nozzle_diameter":0.6,"high_flow":false,"hardened":true,"material":"PETG"}}}}""");

        // Act
        ConnectionMessage? message = NewDispatcher().Classify(printerId: 1, document.RootElement);

        // Assert
        InboundEventMessage inboundEvent = message.Should().BeOfType<InboundEventMessage>().Subject;

        inboundEvent.Identity.Should().NotBeNull();
        inboundEvent.Identity.Firmware.Should().Be("6.10.1");
        inboundEvent.Identity.Tools!.Select(tool => tool.ToolNumber).Should().Equal(1, 3);
    }

    /// <summary>
    /// A firmware 8.0 <c>INFO</c> from an XL with two of its five heads, as <c>render.cpp</c> writes it
    /// at <c>v8.0.3</c>: typed tools keyed 0-based, empty positions <c>null</c>, the material nested in
    /// a package. Read as the flat shape, it yielded no tools or a second head named as the first.
    /// </summary>
    [Fact]
    public void AFirmwareEightInfoYieldsItsToolsNumberedFromOne()
    {
        // Arrange
        using JsonDocument document = JsonDocument.Parse(
            """
            {"event":"INFO","state":"IDLE","data":{"firmware":"8.0.3+12345","printer_type":"3.1.0","sn":"SN2","appendix":false,"tool_count":5,
             "tools":{"0":{"type":"FFF_PRINT_HEAD","features":{"nozzle_diameter":0.40,"nozzle_hardened":false,"nozzle_high_flow":false},"material_package_instance":null},
                      "1":{"type":"FFF_PRINT_HEAD","features":{"nozzle_diameter":0.60,"nozzle_hardened":true,"nozzle_high_flow":true},
                           "material_package_instance":{"class":"FFF","package":{"class":"FFF","material":{"class":"FFF","abbreviation":"PETG","primary_color":{"color_rgba":"#ff6600"},"tags":["abrasive"]}}}},
                      "2":null,"3":null,"4":null}}}
            """);

        // Act
        ConnectionMessage? message = NewDispatcher().Classify(printerId: 1, document.RootElement);

        // Assert
        InboundEventMessage inboundEvent = message.Should().BeOfType<InboundEventMessage>().Subject;

        inboundEvent.Identity.Should().NotBeNull();
        inboundEvent.Identity.NozzleDiameter.Should().Be(0.4f);
        inboundEvent.Identity.Tools.Should().Equal(new PrinterToolUpdate(1, 0.4f, Hardened: false, HighFlow: false, null),
                                                   new PrinterToolUpdate(2, 0.6f, Hardened: true, HighFlow: true, "PETG"));
    }

    /// <summary>
    /// Firmware 8.0 telemetry's typed tools are read into the message rather than left unknown -
    /// <c>tools</c> is a field now, and its empty positions are <c>null</c>.
    /// </summary>
    [Fact]
    public void FirmwareEightTelemetryCarriesItsTypedTools()
    {
        // Arrange
        UnknownFieldTracker tracker = NewTracker();
        MessageDispatcher dispatcher = new(NullLogger<MessageDispatcher>.Instance, tracker, TimeProvider.System,
                                           PrinterTrafficLogTests.Off,
                                           new PrinterWireComplaints(NullLogger<PrinterWireComplaints>.Instance));

        using JsonDocument document = JsonDocument.Parse(
            """{"temp_bed":60.1,"tools":{"0":{"type":"FFF_PRINT_HEAD","active":true,"nozzle_temp":215.3,"nozzle_target_temp":null,"heatbreak_fan_rpm":5000,"print_fan_rpm":3000,"consumed_weight":null,"odometer_id":3,"odometer_e":1234},"1":null},"state":"PRINTING"}""");

        // Act
        ConnectionMessage? message = dispatcher.Classify(printerId: 1, document.RootElement);

        // Assert
        TelemetryDTO telemetry = message.Should().BeOfType<InboundTelemetryMessage>().Subject.Telemetry;

        telemetry.Tools.Should().ContainKeys("0", "1");
        telemetry.Tools!["0"]!.NozzleTemperature.Should().Be(215.3f);
        telemetry.Tools["0"]!.NozzleTargetTemperature.Should().BeNull();
        telemetry.Tools["1"].Should().BeNull();
        tracker.DistinctFields.Should().BeEmpty();
    }

    [Fact]
    public void AnOrdinaryMessageSaysNothingAboutNonFiniteNumbers()
    {
        // Arrange
        using JsonDocument document = JsonDocument.Parse(MinimalEvent);
        FakeLogger<PrinterWireComplaints> complaintLog = new();
        MessageDispatcher dispatcher = new(NullLogger<MessageDispatcher>.Instance, NewTracker(), TimeProvider.System,
                                           PrinterTrafficLogTests.Off, new PrinterWireComplaints(complaintLog));

        // Act
        dispatcher.Classify(printerId: 7, document.RootElement);

        // Assert
        complaintLog.Collector.GetSnapshot().Should().BeEmpty();
    }

    [Fact]
    public void ReceivedAtIsStampedAtClassificationTime()
    {
        // Arrange
        using JsonDocument document = JsonDocument.Parse(MinimalTelemetry);
        DateTimeOffset before = DateTimeOffset.UtcNow;

        // Act
        ConnectionMessage? message = NewDispatcher().Classify(printerId: 1, document.RootElement);

        // Assert
        // The timestamp is taken here, on the read loop, not when the actor gets around to the
        // message - so a backlog in the mailbox can never skew when a sample claims to have arrived.
        DateTimeOffset after = DateTimeOffset.UtcNow;
        InboundTelemetryMessage telemetry = message.Should().BeOfType<InboundTelemetryMessage>().Subject;
        telemetry.ReceivedAt.Should().BeOnOrAfter(before).And.BeOnOrBefore(after);
    }
}
