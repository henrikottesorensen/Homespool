using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

using AwesomeAssertions;

namespace Homespool.FakePrinter.Test;

/// <summary>
/// The two telemetry shapes against the capture and render.cpp: the job block only with a job,
/// positions only when not printing, fans/filament only when printing, state always last.
/// </summary>
public class TelemetryMessageBuilderTests
{
    /// <summary>An idle machine's slim shape is just the state - nothing else to say.</summary>
    [Fact]
    public void SlimIdleIsJustTheState()
    {
        FakeDevice device = new();

        using JsonDocument document = JsonDocument.Parse(TelemetryMessageBuilder.BuildSlim(device, new TelemetryReadings()));

        document.RootElement.EnumerateObject().Should().HaveCount(1);
        document.RootElement.GetProperty("state").GetString().Should().Be("IDLE");
    }

    /// <summary>A printing machine's slim shape is the capture's five-field form.</summary>
    [Fact]
    public void SlimPrintingIsTheJobBlockPlusState()
    {
        FakeDevice device = new();
        device.StartPrint(jobId: 301);
        TelemetryReadings readings = new(TimePrinting: 4020, TimeRemaining: 10680, Progress: 25);

        using JsonDocument document = JsonDocument.Parse(TelemetryMessageBuilder.BuildSlim(device, readings));

        document.RootElement.GetProperty("job_id").GetInt32().Should().Be(301);
        document.RootElement.GetProperty("time_printing").GetInt32().Should().Be(4020);
        document.RootElement.GetProperty("time_remaining").GetInt32().Should().Be(10680);
        document.RootElement.GetProperty("progress").GetInt32().Should().Be(25);
        document.RootElement.GetProperty("state").GetString().Should().Be("PRINTING");
    }

    /// <summary>
    /// Printing full telemetry has fans and filament but no positions; idle full telemetry has
    /// positions but no fans - the two groups never co-occur (render.cpp:216-232).
    /// </summary>
    [Fact]
    public void PositionAndFanGroupsNeverCoOccur()
    {
        FakeDevice printing = new();
        printing.StartPrint(jobId: 1);
        FakeDevice idle = new();

        using JsonDocument printingDoc = JsonDocument.Parse(TelemetryMessageBuilder.BuildFull(printing, new TelemetryReadings()));
        using JsonDocument idleDoc = JsonDocument.Parse(TelemetryMessageBuilder.BuildFull(idle, new TelemetryReadings()));

        printingDoc.RootElement.TryGetProperty("fan_extruder", out _).Should().BeTrue();
        printingDoc.RootElement.TryGetProperty("axis_x", out _).Should().BeFalse();

        idleDoc.RootElement.TryGetProperty("axis_x", out _).Should().BeTrue();
        idleDoc.RootElement.TryGetProperty("fan_extruder", out _).Should().BeFalse();
        idleDoc.RootElement.TryGetProperty("filament", out _).Should().BeFalse();
    }

    /// <summary>
    /// The groups turn on firmware's <c>has_job</c>, not on the state being <c>PRINTING</c>: a paused
    /// print still reports fans, filament and its job, and a finished one reports positions again and
    /// no job at all.
    /// </summary>
    /// <remarks>
    /// <c>has_job</c> is printing, paused, or attention mid-print (<c>printer_state.cpp:580</c>) - and
    /// not finished, although the fake keeps a finished job's id so <c>SEND_JOB_INFO</c> can name it.
    /// </remarks>
    [Fact]
    public void TheGroupsFollowWhetherThereIsAJobNotWhetherItIsPrinting()
    {
        FakeDevice paused = new();
        paused.StartPrint(jobId: 1);
        paused.Extrude(12.5);
        paused.TryPause().Should().BeTrue();

        FakeDevice finished = new();
        finished.StartPrint(jobId: 2);
        finished.FinishPrint().Should().BeTrue();

        using JsonDocument pausedDoc = JsonDocument.Parse(TelemetryMessageBuilder.BuildFull(paused, new TelemetryReadings()));
        using JsonDocument finishedDoc = JsonDocument.Parse(TelemetryMessageBuilder.BuildFull(finished, new TelemetryReadings()));

        pausedDoc.RootElement.TryGetProperty("fan_extruder", out _).Should().BeTrue();
        pausedDoc.RootElement.TryGetProperty("axis_x", out _).Should().BeFalse();
        pausedDoc.RootElement.GetProperty("filament").GetDouble().Should().Be(2428300.5, "the odometer, moved by what was extruded");
        pausedDoc.RootElement.GetProperty("job_id").GetInt32().Should().Be(1);

        finishedDoc.RootElement.TryGetProperty("axis_x", out _).Should().BeTrue();
        finishedDoc.RootElement.TryGetProperty("filament", out _).Should().BeFalse();
        finishedDoc.RootElement.TryGetProperty("job_id", out _).Should().BeFalse("firmware stops the job block with has_job");
        finishedDoc.RootElement.TryGetProperty("progress", out _).Should().BeFalse();
        finished.JobId.Should().Be(2, "the id is kept for SEND_JOB_INFO; only telemetry stops naming it");
    }

    /// <summary>
    /// <c>filament_change_in</c> is emitted only when a pause is actually scheduled, and in the
    /// firmware's own position - between <c>time_remaining</c> and <c>progress</c>.
    /// </summary>
    /// <remarks>
    /// The field was missing from this builder until 2026-07-27, found by running the real firmware
    /// client and corroborated by Prusa's own <c>render.cpp</c> "Telemetry -
    /// reduced" expectation. It matters more than its size suggests: the firmware gates it on
    /// <c>time_to_pause</c> (render.cpp:164), so an ordinary print omits it and the committed capture
    /// contains none - meaning this builder is the only way anything exercises the field's path from
    /// wire to database. On a single-tool printer it is the countdown to an M600 colour swap, and the
    /// only predictive signal available for warning a user before the printer stops and waits.
    /// </remarks>
    [Fact]
    public void FilamentChangeCountdownIsEmittedOnlyWhenAPauseIsScheduled()
    {
        // Arrange
        FakeDevice device = new();
        device.StartPrint(jobId: 42);

        // Act
        using JsonDocument without = JsonDocument.Parse(
            TelemetryMessageBuilder.BuildSlim(device, new TelemetryReadings()));
        using JsonDocument with = JsonDocument.Parse(
            TelemetryMessageBuilder.BuildSlim(device, new TelemetryReadings(TimeToFilamentChange: 300)));

        // Assert
        without.RootElement.TryGetProperty("filament_change_in", out _)
               .Should().BeFalse("no scheduled pause means the field is absent, not zero");

        with.RootElement.GetProperty("filament_change_in").GetInt32().Should().Be(300);

        // Explicit array, not the params overload: with a trailing "because" string that overload
        // reads the reason as one more expected element.
        string[] firmwareOrder = ["job_id", "time_printing", "time_remaining", "filament_change_in", "progress", "state"];

        with.RootElement.EnumerateObject().Select(p => p.Name)
            .Should().Equal(firmwareOrder,
                            "the field sits between time_remaining and progress, matching the firmware's own order");
    }

    /// <summary>
    /// A single-tool printer sends no <c>slot</c> object at all, matching firmware's
    /// <c>enabled_tool_cnt() &gt; 1</c> gate - and it is the default, so every existing run keeps the
    /// capture printer's shape exactly.
    /// </summary>
    [Fact]
    public void ASingleToolPrinterSendsNoSlotObject()
    {
        FakeDevice device = new();

        using JsonDocument document = JsonDocument.Parse(
            TelemetryMessageBuilder.BuildFull(device, new TelemetryReadings()));

        document.RootElement.TryGetProperty("slot", out _).Should().BeFalse(
            "firmware emits the slot object only above one tool, so the committed capture has none");
    }

    /// <summary>
    /// Above one tool the <c>slot</c> object carries a 1-based numbered sub-object per tool beside
    /// <c>active</c>, as the committed capture shows.
    /// </summary>
    /// <remarks>
    /// The keys being 1-based and the fan values being floats are both things the wire does and an
    /// obvious implementation would not: <c>fan_hotend</c>/<c>fan_print</c> are <c>uint16_t</c> in
    /// firmware but rendered with <c>JSON_FIELD_FFIXED</c>, so they arrive as <c>8185.0</c>.
    /// </remarks>
    [Fact]
    public void MultipleToolsSendANumberedSlotObjectPerTool()
    {
        FakeDevice device = new();

        using JsonDocument document = JsonDocument.Parse(
            TelemetryMessageBuilder.BuildFull(device, new TelemetryReadings { Tools = 5, ActiveTool = 3 }));

        JsonElement slot = document.RootElement.GetProperty("slot");

        slot.GetProperty("active").GetInt32().Should().Be(3);

        foreach (int tool in Enumerable.Range(1, 5))
        {
            JsonElement entry = slot.GetProperty(tool.ToString());

            entry.GetProperty("material").GetString().Should().Be("PLA");
            entry.GetProperty("temp").GetDouble().Should().Be(25.0 + tool - 1,
                                                              "each tool reports a distinguishable temperature, so the persisted rows are not identical");
            entry.GetProperty("fan_hotend").ValueKind.Should().Be(JsonValueKind.Number);
        }

        slot.TryGetProperty("1", out _).Should().BeTrue("slot keys are 1-based on the wire");
        slot.TryGetProperty("0", out _).Should().BeFalse("a zero-based key would be our invention, not firmware's");
    }

    /// <summary>
    /// The MMU pair is absent rather than zero on a non-MMU printer, because absent and zero mean
    /// different things - "cannot have one" versus "has one, idle".
    /// </summary>
    [Fact]
    public void TheMmuFieldsAreAbsentUnlessAskedFor()
    {
        FakeDevice device = new();

        using JsonDocument without = JsonDocument.Parse(
            TelemetryMessageBuilder.BuildFull(device, new TelemetryReadings { Tools = 2 }));
        using JsonDocument with = JsonDocument.Parse(
            TelemetryMessageBuilder.BuildFull(device, new TelemetryReadings { Tools = 2, MmuState = 3, MmuCommand = "C" }));

        without.RootElement.GetProperty("slot").TryGetProperty("state", out _).Should().BeFalse();
        without.RootElement.GetProperty("slot").TryGetProperty("command", out _).Should().BeFalse();

        with.RootElement.GetProperty("slot").GetProperty("state").GetInt32().Should().Be(3);
        with.RootElement.GetProperty("slot").GetProperty("command").GetString().Should().Be("C");
    }

    /// <summary>An active tool outside the range is clamped rather than sent as nonsense.</summary>
    [Fact]
    public void AnOutOfRangeActiveToolIsClamped()
    {
        FakeDevice device = new();

        using JsonDocument document = JsonDocument.Parse(
            TelemetryMessageBuilder.BuildFull(device, new TelemetryReadings { Tools = 2, ActiveTool = 9 }));

        document.RootElement.GetProperty("slot").GetProperty("active").GetInt32().Should().Be(2);
    }

    /// <summary>
    /// An empty tool is reported as <c>---</c>, never omitted: firmware's <c>FilamentType::none</c>
    /// has that name, and render.cpp sends any non-empty name.
    /// </summary>
    [Fact]
    public void AnEmptyToolIsReportedAsThreeDashes()
    {
        FakeDevice device = new();
        device.UnloadFilament(2);

        using JsonDocument document = JsonDocument.Parse(
            TelemetryMessageBuilder.BuildFull(device, new TelemetryReadings { Tools = 2, ActiveTool = 2 }));

        document.RootElement.GetProperty("material").GetString().Should().Be("---");
        document.RootElement.GetProperty("slot").GetProperty("2").GetProperty("material").GetString().Should().Be("---");
        document.RootElement.GetProperty("slot").GetProperty("1").GetProperty("material").GetString().Should().Be("PLA");
    }

    /// <summary>
    /// The top-level <c>material</c> is the active tool's, or the first tool's when none is picked -
    /// firmware's <c>preferred_slot</c>.
    /// </summary>
    [Theory]
    [InlineData(2, "PETG")]
    [InlineData(0, "ASA")]
    public void TheTopLevelMaterialIsThePreferredTools(int activeTool, string expected)
    {
        FakeDevice device = new();
        device.LoadFilament("ASA", tool: 1);
        device.LoadFilament("PETG", tool: 2);

        using JsonDocument document = JsonDocument.Parse(
            TelemetryMessageBuilder.BuildFull(device, new TelemetryReadings { Tools = 2, ActiveTool = activeTool }));

        document.RootElement.GetProperty("material").GetString().Should().Be(expected);
    }

    /// <summary>
    /// A change of material makes the next synthetic message the full shape even when a slim one
    /// was due, as firmware's <c>want_full = changes</c> does - the slim shape has no material field.
    /// </summary>
    [Fact]
    public void AChangeOfMaterialSendsTheFullShape()
    {
        FakeDevice device = new();
        SyntheticTelemetrySource source = new() { FullShapeEvery = 0 };

        source.NextMessage(device);
        HasMaterial(source.NextMessage(device)!).Should().BeFalse("with nothing changed the second message is slim");

        device.UnloadFilament();

        HasMaterial(source.NextMessage(device)!).Should().BeTrue("the change is sent in full");
        HasMaterial(source.NextMessage(device)!).Should().BeFalse("and only once");
    }

    /// <summary>A material change completes the device's change signal, which is what wakes the telemetry loop.</summary>
    [Fact]
    public void AChangeOfMaterialCompletesTheChangeSignal()
    {
        FakeDevice device = new();
        Task changed = device.NextTelemetryChange;

        changed.IsCompleted.Should().BeFalse();

        device.LoadFilament("PETG");

        changed.IsCompleted.Should().BeTrue();
        device.NextTelemetryChange.IsCompleted.Should().BeFalse("each change hands out a fresh signal");
    }

    /// <summary>
    /// While the transfer slot is held, both shapes open with the transfer block, as firmware's do -
    /// its presence is how a printer says the slot is taken - and neither carries it once released.
    /// </summary>
    [Fact]
    public void BothShapesCarryTheTransferBlockExactlyWhileTheSlotIsHeld()
    {
        FakeDevice device = new();
        FakeTransfer transfer = device.TryBeginTransfer("hash", teamId: 1, "/usb/BENCHY.BGC", totalSize: 1000,
                                                        startCommandId: 9)!;

        foreach (byte[] message in BothShapes(device))
        {
            using JsonDocument document = JsonDocument.Parse(message);

            document.RootElement.EnumerateObject().First().Name.Should().Be("transfer_id");
            document.RootElement.GetProperty("transfer_id").GetInt32().Should().Be(transfer.TransferId);
            document.RootElement.GetProperty("transfer_transferred").GetInt64().Should().Be(0);
            document.RootElement.GetProperty("transfer_progress").GetDouble().Should().Be(0.0);
        }

        device.EndTransfer();

        foreach (byte[] message in BothShapes(device))
        {
            using JsonDocument document = JsonDocument.Parse(message);

            document.RootElement.TryGetProperty("transfer_id", out _).Should().BeFalse();
        }
    }

    /// <summary>
    /// Taking the slot and releasing it each complete the change signal, as the events that come with
    /// them bring firmware's telemetry forward; and telemetry runs at the short interval meanwhile.
    /// </summary>
    [Fact]
    public void TheTransferSlotChangingBringsTelemetryForward()
    {
        FakeDevice device = new();
        SyntheticTelemetrySource source = new();
        Task taken = device.NextTelemetryChange;

        device.TryBeginTransfer("hash", teamId: 1, "/usb/BENCHY.BGC", totalSize: 1000, startCommandId: 9);

        taken.IsCompleted.Should().BeTrue();
        source.DelayBeforeNext(device).Should().Be(source.PrintingInterval, "firmware's want_short takes a transfer as it takes a print");

        Task released = device.NextTelemetryChange;
        device.EndTransfer();

        released.IsCompleted.Should().BeTrue();
        source.DelayBeforeNext(device).Should().Be(source.IdleInterval);
    }

    private static byte[][] BothShapes(FakeDevice device)
    {
        return [TelemetryMessageBuilder.BuildSlim(device, new TelemetryReadings()),
                TelemetryMessageBuilder.BuildFull(device, new TelemetryReadings())];
    }

    private static bool HasMaterial(byte[] message)
    {
        using JsonDocument document = JsonDocument.Parse(message);

        return document.RootElement.TryGetProperty("material", out _);
    }

    /// <summary>
    /// On firmware 8.0 the nozzle, its target, the fans, the material, <c>filament</c> and the
    /// <c>slot</c> block all give way to <c>tools</c>, job or no job, and a single head is
    /// <c>"0"</c>.
    /// </summary>
    [Fact]
    public void TypedFullTelemetryCarriesTheHeadInToolsAndNotInTheOldFields()
    {
        FakeDevice device = new() { ReportsTypedTools = true };
        device.StartPrint(jobId: 301);
        TelemetryReadings readings = new(NozzleTemperature: 214.83, TargetNozzle: 215, FanExtruder: 3100, FanPrint: 4200);

        using JsonDocument document = JsonDocument.Parse(TelemetryMessageBuilder.BuildFull(device, readings));
        JsonElement root = document.RootElement;

        foreach (string gone in new[] { "temp_nozzle", "target_nozzle", "material", "fan_extruder", "fan_print", "filament", "slot" })
        {
            root.TryGetProperty(gone, out _).Should().BeFalse($"{gone} is not sent from 8.0");
        }

        root.TryGetProperty("temp_bed", out _).Should().BeTrue("the bed is unchanged");
        root.GetProperty("tools").EnumerateObject().Select(p => p.Name).Should().Equal("0");

        JsonElement head = root.GetProperty("tools").GetProperty("0");
        head.GetProperty("type").GetString().Should().Be("FFF_PRINT_HEAD");
        head.GetProperty("active").GetBoolean().Should().BeTrue();
        head.GetProperty("nozzle_temp").GetDouble().Should().Be(214.8, "one decimal, as firmware renders it");
        head.GetProperty("nozzle_target_temp").GetInt32().Should().Be(215);
        head.GetProperty("heatbreak_fan_rpm").GetInt32().Should().Be(3100);
        head.GetProperty("print_fan_rpm").GetInt32().Should().Be(4200);
        head.GetProperty("consumed_weight").ValueKind.Should().Be(JsonValueKind.Null);
        head.TryGetProperty("feeder", out _).Should().BeFalse("there is no MMU");
    }

    /// <summary>
    /// A zero target is <c>null</c>, the fans are sent without a job too, and a lone head is the
    /// picked one even with no tool number picked.
    /// </summary>
    [Fact]
    public void TypedTelemetrySendsNoTargetAsNullAndTheFansWhileIdle()
    {
        FakeDevice device = new() { ReportsTypedTools = true };

        using JsonDocument document = JsonDocument.Parse(
            TelemetryMessageBuilder.BuildFull(device, new TelemetryReadings(FanExtruder: 1500, ActiveTool: 0)));

        JsonElement head = document.RootElement.GetProperty("tools").GetProperty("0");
        head.GetProperty("active").GetBoolean().Should().BeTrue();
        head.GetProperty("nozzle_target_temp").ValueKind.Should().Be(JsonValueKind.Null);
        head.GetProperty("heatbreak_fan_rpm").GetInt32().Should().Be(1500);
    }

    /// <summary>
    /// A toolchanger's heads are keyed from <c>"0"</c>; only the active one is marked active and
    /// reports the target.
    /// </summary>
    [Fact]
    public void TypedToolchangerTelemetryHasAHeadPerToolFromZero()
    {
        FakeDevice device = new() { ReportsTypedTools = true };
        TelemetryReadings readings = new(NozzleTemperature: 200, TargetNozzle: 210, Tools: 3, ActiveTool: 2);

        using JsonDocument document = JsonDocument.Parse(TelemetryMessageBuilder.BuildFull(device, readings));
        JsonElement tools = document.RootElement.GetProperty("tools");

        tools.EnumerateObject().Select(p => p.Name).Should().Equal("0", "1", "2");
        tools.EnumerateObject().Select(p => p.Value.GetProperty("active").GetBoolean()).Should().Equal(false, true, false);
        tools.EnumerateObject().Select(p => p.Value.GetProperty("nozzle_temp").GetDouble()).Should().Equal(200, 201, 202);
        tools.GetProperty("1").GetProperty("nozzle_target_temp").GetInt32().Should().Be(210);
        tools.GetProperty("0").GetProperty("nozzle_target_temp").ValueKind.Should().Be(JsonValueKind.Null);
        tools.GetProperty("2").GetProperty("nozzle_target_temp").ValueKind.Should().Be(JsonValueKind.Null);
    }

    /// <summary>
    /// With an MMU there is one head carrying the feeder, and a <c>"0.n"</c> slot per tool, the
    /// loaded one active; an idle MMU's command is left out.
    /// </summary>
    [Fact]
    public void TypedMmuTelemetryHasOneHeadAndASlotPerTool()
    {
        FakeDevice device = new() { ReportsTypedTools = true };
        TelemetryReadings readings = new(Tools: 5, ActiveTool: 3, MmuState: 1);

        using JsonDocument document = JsonDocument.Parse(TelemetryMessageBuilder.BuildFull(device, readings));
        JsonElement tools = document.RootElement.GetProperty("tools");

        tools.EnumerateObject().Select(p => p.Name).Should().Equal("0", "0.0", "0.1", "0.2", "0.3", "0.4");

        JsonElement feeder = tools.GetProperty("0").GetProperty("feeder");
        feeder.GetProperty("mmu_progress_code").GetInt32().Should().Be(1);
        feeder.TryGetProperty("mmu_command_in_progress", out _).Should().BeFalse("an idle MMU leaves it out");

        tools.EnumerateObject()
             .Skip(1)
             .Select(p => p.Value.GetProperty("active").GetBoolean())
             .Should().Equal(false, false, true, false, false);
        tools.GetProperty("0.2").GetProperty("type").GetString().Should().Be("FFF_FEEDER_SLOT");
    }

    /// <summary>An MMU at work names its command in the feeder.</summary>
    [Fact]
    public void TypedMmuTelemetryNamesTheCommandInProgress()
    {
        FakeDevice device = new() { ReportsTypedTools = true };
        TelemetryReadings readings = new(Tools: 5, MmuState: 3, MmuCommand: "T2");

        using JsonDocument document = JsonDocument.Parse(TelemetryMessageBuilder.BuildFull(device, readings));

        document.RootElement.GetProperty("tools").GetProperty("0").GetProperty("feeder")
                .GetProperty("mmu_command_in_progress").GetString().Should().Be("T2");
    }
}
