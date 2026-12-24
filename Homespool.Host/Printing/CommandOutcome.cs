namespace Homespool.Host.Printing;

/// <summary>
/// The printer's answer to a sent command, e.g. <c>(Finished, null)</c> or
/// <c>(Rejected, "No print to pause")</c> - confirmed against firmware source
/// (Prusa-Firmware-Buddy planner.cpp:667-790 at the pinned ref): a command's outcome always arrives
/// as an ordinary event carrying the same <c>command_id</c>, not a distinct reply channel.
/// </summary>
/// <param name="EventType">
/// The event the printer answered with - <c>Finished</c>, <c>Rejected</c>, <c>StateChanged</c> or
/// <c>TransferInfo</c>. All are real answers; only <c>Rejected</c> means the printer declined.
/// <c>TransferInfo</c> is how a transfer-starting command succeeds: firmware answers
/// <c>START_CONNECT_DOWNLOAD</c> with a <c>TRANSFER_INFO</c> carrying the command's own id, never
/// with <c>Finished</c> (planner.cpp:801-824). Nothing here has to enumerate them - correlation is
/// on <c>command_id</c> alone - but callers judging success by event type do. <c>Accepted</c> says
/// only that the printer took the command: it is the outcome when the command ended without its
/// answer reaching us, when it was neither answered nor reported running within the response
/// timeout, when the connection ended or a reset stopped it first, and for a command whose
/// <see cref="PrusaConnect.Commands.ISendableCommand.AcceptedIsAnswer"/> is true.
/// </param>
/// <param name="Reason">
/// The printer's own words when it rejected the command, e.g. "No print to pause". Null for the
/// outcomes that carry no explanation, which is most of them.
/// </param>
public sealed record CommandOutcome(Model.PrinterEventType EventType, string? Reason)
{
    /// <summary>
    /// The state the printer reported in its answer - every event it sends carries one - or null when
    /// it named a state this does not know.
    /// </summary>
    /// <remarks>
    /// What <see cref="PrusaConnect.Commands.SendStateInfo"/> is asked for: the printer's own word on
    /// what it is doing, as of its answer rather than its last telemetry.
    /// </remarks>
    public Model.PrinterStatus? PrinterStatus { get; init; }

    /// <summary>
    /// Firmware's machine-readable companion to <see cref="Reason"/> - <c>TRANSFER_IN_PROGRESS</c>,
    /// <c>STORAGE_FAILURE</c> and the rest of <c>to_str(MachineReason)</c> - or null where the event
    /// carried none, which is most of them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This is what a refusal should be judged on, not <see cref="Reason"/>.</b> The prose is
    /// firmware's own wording and is free to change between releases; the code is a fixed vocabulary.
    /// Anything classifying a rejection - deciding whether retrying could ever help - belongs here.
    /// </para>
    /// <para>
    /// Supplementary rather than positional so the outcome's shape stays what a caller usually cares
    /// about. The cost is that a new construction site can forget it; there are two, and one copies
    /// the other.
    /// </para>
    /// </remarks>
    public string? MachineReason { get; init; }

    /// <summary>The id the answered command went out under.</summary>
    /// <remarks>
    /// What a transfer's terminal event quotes back as <c>start_cmd_id</c>, so it is how an attempt
    /// the printer accepted is recognised when it ends. Null only for an outcome built by hand.
    /// </remarks>
    public uint? CommandId { get; init; }

    /// <summary>
    /// The transfer the printer named in its answer - the one it was running at the time, whatever file
    /// that is for - or null when it was running none.
    /// </summary>
    public uint? TransferId { get; init; }
}

/// <summary>
/// A <see cref="CommandOutcome"/> from a command that asked the printer a question, with the answer
/// parsed into the shape that command declared.
/// </summary>
/// <typeparam name="TAnswer">
/// The answering event's <c>data</c>, from
/// <see cref="PrusaConnect.Commands.ISendableCommand{TAnswer}"/>.
/// </typeparam>
/// <param name="EventType">As <see cref="CommandOutcome.EventType"/>.</param>
/// <param name="Reason">As <see cref="CommandOutcome.Reason"/>.</param>
/// <param name="Answer">
/// The parsed payload, or null when the printer answered without one - which a <c>Rejected</c>
/// always does. <b>A verdict is still an answer</b>: a refusal arrives here with
/// <see cref="EventType"/> set and this null, and callers must read the two together rather than
/// treating null as failure.
/// </param>
public sealed record CommandOutcome<TAnswer>(Model.PrinterEventType EventType, string? Reason, TAnswer? Answer)
{
    /// <summary>As <see cref="CommandOutcome.MachineReason"/>.</summary>
    public string? MachineReason { get; init; }

    /// <summary>As <see cref="CommandOutcome.TransferId"/>.</summary>
    public uint? TransferId { get; init; }
}
