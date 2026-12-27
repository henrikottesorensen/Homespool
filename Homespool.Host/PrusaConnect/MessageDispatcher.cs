using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text.Json;

using Microsoft.Extensions.Logging;

using Homespool.Host.PrusaConnect.DTO;
using Homespool.Host.PrusaConnect.DTO.EventMessages;
using Homespool.Host.PrusaConnect.DTO.Telemetry;
using Homespool.Host.PrusaConnect.DTO.Transfers;
using Homespool.Host.PrusaConnect.Enums;
using Homespool.Host.Services;

namespace Homespool.Host.PrusaConnect;

/// <summary>
/// Classifies one parsed WebSocket message into a typed <see cref="ConnectionMessage"/> for the
/// printer's <see cref="PrinterConnectionActor"/>. Pure: deserializes and logs, no side effects on
/// connection state - correlation and persistence happen on the actor's loop. Deliberately
/// transport-agnostic - takes the parsed <see cref="JsonElement"/> plus an already-resolved printer
/// id, touches neither <c>HttpContext</c> nor the socket - so the deferred HTTP transport
/// (<c>POST /p/telemetry</c>, <c>POST /p/events</c>) can reuse it unchanged.
/// </summary>
/// <remarks>
/// Deserialization stays here, on the read loop, rather than moving to the actor: a message that
/// fails to deserialize is a protocol violation, and <see cref="WebSocketHandler"/>'s
/// <see cref="JsonException"/> handling - close the socket on garbage - only works if the throw
/// happens on its call stack. The log lines stay too - they were the only visibility into the
/// stream before persistence existed, and remain useful for anything not yet queryable from the
/// database.
/// </remarks>
public class MessageDispatcher
{
    /// <summary>The longest wire status is <c>ATTENTION</c>; anything past this is not a status.</summary>
    private const int MaxLoggedStatusLength = 32;

    /// <summary>The longest wire event word is <c>CANCELABLE_CHANGED</c>; an unknown one is cut past this.</summary>
    private const int MaxLoggedEventLength = 32;

    private readonly ILogger<MessageDispatcher> _logger;
    private readonly UnknownFieldTracker _unknownFields;
    private readonly TimeProvider _timeProvider;
    private readonly PrinterTrafficLog _traffic;
    private readonly PrinterWireComplaints _complaints;

    public MessageDispatcher(ILogger<MessageDispatcher> logger,
                             UnknownFieldTracker unknownFields,
                             TimeProvider timeProvider,
                             PrinterTrafficLog traffic,
                             PrinterWireComplaints complaints)
    {
        _logger = logger;
        _unknownFields = unknownFields;
        _timeProvider = timeProvider;
        _traffic = traffic;
        _complaints = complaints;
    }

    /// <summary>
    /// Records a message that is not JSON, and so never reaches <see cref="Classify(int, JsonElement)"/>,
    /// in the traffic log. Does nothing when that is off.
    /// </summary>
    /// <remarks>
    /// Here because this is where both transports meet. Only the record: refusing the message, and
    /// saying so in the application log, stays with the transport.
    /// </remarks>
    /// <param name="printerId">The printer the bytes came from.</param>
    /// <param name="received">What arrived, from the start of the message on.</param>
    public void RecordUnparseable(int printerId, ReadOnlySequence<byte> received)
    {
        _traffic.RecordUnparseable(printerId, received);
    }

    /// <summary>
    /// Sorts one parsed message off the wire into its typed form: an <c>event</c> property means the
    /// event path, anything else is telemetry. This is the only place that decision is made.
    /// </summary>
    /// <returns>The typed message to post to the printer's actor. Null means "post nothing": an event
    /// whose word this build does not know, already complained about, and test spies observing the
    /// stream without an actor.</returns>
    /// <exception cref="JsonException">The document is not a printer message: a root that is not an
    /// object, or an object that does not deserialize as the shape it claims to be.</exception>
    public ConnectionMessage? Classify(int printerId, JsonElement root)
    {
        return Classify(printerId, root, []);
    }

    /// <inheritdoc cref="Classify(int, JsonElement)"/>
    /// <param name="printerId">The printer the message came from.</param>
    /// <param name="root">The parsed message.</param>
    /// <param name="nonFinite">The non-finite numbers <see cref="NonFiniteNumberPatcher"/> replaced
    /// with their quoted literals so that <paramref name="root"/> could be parsed at all; empty for a
    /// message that parsed as it arrived.</param>
    public virtual ConnectionMessage? Classify(int printerId, JsonElement root, IReadOnlyList<NonFiniteToken> nonFinite)
    {
        DateTimeOffset receivedAt = _timeProvider.GetUtcNow();

        // Before any deserialization below, deliberately: a message that will not deserialize is one
        // with little other evidence behind it, since it costs the connection and leaves only an
        // exception. Off unless somebody turned it on. What is not JSON at all never gets here, and is
        // RecordUnparseable's.
        _traffic.RecordInbound(printerId, root, nonFinite);

        // Said here, once for both transports - and through the throttle, because a printer can
        // send these as fast as the socket will carry them.
        if (nonFinite.Count > 0)
        {
            _complaints.Mended(printerId, nonFinite);
        }

        // Every message either reference client renders is an object. Checked here because
        // JsonElement's property accessors throw InvalidOperationException on anything else, and
        // both transports handle garbage by catching JsonException alone.
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException($"A printer message must be a JSON object, not {root.ValueKind}.");
        }

        if (root.TryGetProperty("event", out JsonElement eventWord))
        {
            // Before deserialising, because the converter would refuse the word as malformed JSON, and
            // that costs the connection. A word firmware added is not malformed: it costs this one
            // message, and the warning names it. Anything but a string still falls through to the
            // converter's refusal, which is right for it.
            if (eventWord.ValueKind == JsonValueKind.String &&
                eventWord.GetString() is string word &&
                !PrusaEventWireMapping.TryParse(word, out _))
            {
                _complaints.Refused(printerId,
                                    WireComplaint.UnknownEventWord,
                                    $"\"{LogText.Clean(word, MaxLoggedEventLength)}\"");

                return null;
            }

            EventDTO eventDto = root.Deserialize<EventDTO>(InboundWireJson.Options)!;

            _logger.LogDebug("event {EventType}", eventDto.EventType);

            // Qualified by event type: an unmodelled envelope key on a FILE_INFO and the same key on
            // a STATE_CHANGED are two findings, not one. Only the envelope - eventDto.Data is raw and
            // is never walked, for the reason UnknownFieldTracker's remarks give at length.
            _unknownFields.Record(printerId, $"event:{eventDto.EventType}", eventDto.Unknown);

            return new InboundEventMessage(receivedAt, eventDto, ExtractIdentity(printerId, eventDto));
        }

        // ValueEquals throws on anything but a string, so the kind is checked first.
        if (root.TryGetProperty("transfer", out JsonElement transfer) &&
            transfer.ValueKind == JsonValueKind.String &&
            transfer.ValueEquals("inline"))
        {
            // transfers::Download::InlineRequest (render.cpp:100-119) - the printer requesting the
            // next chunk of a Connect-initiated file upload. Has neither "event" nor "state", so it
            // would otherwise fall into the telemetry branch and fail TelemetryDTO's required Status.
            InlineRequestDTO request = root.Deserialize<InlineRequestDTO>(InboundWireJson.Options)!;

            _logger.LogDebug("transfer chunk request file_id={FileId} {Start}..{End}",
                             request.FileId, request.Start, request.End);

            return new InboundTransferRequestMessage(receivedAt, request);
        }

        TelemetryDTO telemetryDto = root.Deserialize<TelemetryDTO>(InboundWireJson.Options)!;

        // Trace, one level below the others: telemetry arrives roughly once a second per printer,
        // vs. events/transfer requests, which are merely frequent-per-printer rather than continuous.
        _logger.LogTrace("telemetry state={State}", LogText.Clean(telemetryDto.Status, MaxLoggedStatusLength));

        // Each nested shape named explicitly rather than walked by reflection. The explicitness is
        // the safeguard: there is no traversal that could wander into somewhere unbounded, and
        // adding a shape is a deliberate edit. "slot" is absent on purpose - SlotsTelemetryDTO
        // already spends its one permitted extension-data property on the numbered slots themselves.
        _unknownFields.Record(printerId, "telemetry", telemetryDto.Unknown);
        _unknownFields.Record(printerId, "telemetry.chamber", telemetryDto.Chamber?.Unknown);
        _unknownFields.Record(printerId, "telemetry.enclosure", telemetryDto.Enclosure?.Unknown);

        return new InboundTelemetryMessage(receivedAt, telemetryDto);
    }

    /// <summary>
    /// The parsed identity payload of an <c>INFO</c> event, or null for every other event and for
    /// an <c>INFO</c> whose data will not parse. Lives here rather than in
    /// <see cref="PrusaTelemetryMapping"/> because the parse feeds unknown-field accounting - the
    /// one place an event's typed data is read at all; INFO's key set is firmware-rendered and
    /// closed, so a new key there is a finding, unlike the FILE_INFO payload's gcode flood.
    /// </summary>
    private Telemetry.PrinterIdentityUpdate? ExtractIdentity(int printerId, EventDTO eventDto)
    {
        if (eventDto.EventType != Model.PrinterEventType.Info || eventDto.Data is not JsonElement data)
        {
            return null;
        }

        try
        {
            if (data.Deserialize<InfoEventDataDTO>(InboundWireJson.Options) is InfoEventDataDTO info)
            {
                _unknownFields.Record(printerId, "event:Info.data", info.Unknown);

                return PrusaTelemetryMapping.ToIdentity(info);
            }
        }
        catch (JsonException e)
        {
            // Off the wire and attacker-shaped, so a malformed INFO must not cost the connection.
            // The event row itself is still persisted, payload and all. Which is also why this is
            // throttled: it costs the sender nothing to repeat.
            _complaints.Refused(printerId, WireComplaint.UnreadableInfo, e);
        }

        return null;
    }
}
