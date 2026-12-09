using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

using AwesomeAssertions;

namespace Homespool.FakePrinter.Test;

/// <summary>
/// Event JSON against the firmware's renderer (render.cpp:268-679): field order, <c>state</c>
/// always present, <c>event</c> last, and the INFO data block's contents.
/// </summary>
public class EventMessageBuilderTests
{
    /// <summary>
    /// A rejection renders reason before state, command id after it, and the event name last -
    /// the firmware's exact ordering.
    /// </summary>
    [Fact]
    public void ARejectionRendersTheFirmwareFieldOrder()
    {
        byte[] message = EventMessageBuilder.Build("REJECTED", "IDLE", 5, "No print to pause");

        using JsonDocument document = JsonDocument.Parse(message);
        List<string> names = document.RootElement.EnumerateObject().Select(p => p.Name).ToList();

        names.Should().Equal("reason", "state", "command_id", "event");
        document.RootElement.GetProperty("reason").GetString().Should().Be("No print to pause");
        document.RootElement.GetProperty("state").GetString().Should().Be("IDLE");
        document.RootElement.GetProperty("command_id").GetUInt32().Should().Be(5);
        document.RootElement.GetProperty("event").GetString().Should().Be("REJECTED");
    }

    /// <summary>A FINISHED with a job carries job_id first; state is always present.</summary>
    [Fact]
    public void AFinishedWithAJobCarriesJobIdFirst()
    {
        byte[] message = EventMessageBuilder.Build("FINISHED", "PAUSED", 7, jobId: 301);

        using JsonDocument document = JsonDocument.Parse(message);
        List<string> names = document.RootElement.EnumerateObject().Select(p => p.Name).ToList();

        names.Should().Equal("job_id", "state", "command_id", "event");
        document.RootElement.GetProperty("job_id").GetInt32().Should().Be(301);
    }

    /// <summary>
    /// The INFO data block carries the full 50-character fingerprint and the serial - the one
    /// place either appears on <c>/p/ws</c> (render.cpp:344, confirmed by the capture).
    /// </summary>
    [Fact]
    public void InfoCarriesTheFullFingerprintAndSerial()
    {
        PrinterIdentity identity = PrinterIdentity.CreateRandom();
        byte[] message = EventMessageBuilder.BuildInfo(identity, "IDLE", 320);

        using JsonDocument document = JsonDocument.Parse(message);
        JsonElement data = document.RootElement.GetProperty("data");

        data.GetProperty("fingerprint").GetString().Should().Be(identity.Fingerprint);
        data.GetProperty("sn").GetString().Should().Be(identity.SerialNumber);
        data.GetProperty("firmware").GetString().Should().Be(identity.Firmware);
        data.GetProperty("printer_type").GetString().Should().Be(identity.PrinterType);
        data.GetProperty("tools").GetProperty("1").GetProperty("material").GetString().Should().Be("PLA");

        // The footer still applies: data before state, event last.
        List<string> names = document.RootElement.EnumerateObject().Select(p => p.Name).ToList();
        names.Should().Equal("data", "state", "command_id", "event");
        document.RootElement.GetProperty("event").GetString().Should().Be("INFO");
    }

    /// <summary>Without a command id (the connect-time INFO) the field is simply absent.</summary>
    [Fact]
    public void InfoWithoutACommandIdOmitsTheField()
    {
        byte[] message = EventMessageBuilder.BuildInfo(PrinterIdentity.CreateRandom(), "IDLE");

        using JsonDocument document = JsonDocument.Parse(message);

        document.RootElement.TryGetProperty("command_id", out _).Should().BeFalse();
    }

    /// <summary>
    /// An 8.0 identity's INFO puts the nozzle under <c>tools.0.features</c> and the material in a
    /// package instance, says <c>tool_count</c> for <c>slots</c>, and drops the top-level nozzle.
    /// </summary>
    [Fact]
    public void AFirmwareEightInfoCarriesTheTypedHead()
    {
        PrinterIdentity identity = OnFirmware("8.0.3+12345");

        using JsonDocument document = JsonDocument.Parse(EventMessageBuilder.BuildInfo(identity, "IDLE", material: "PETG"));
        JsonElement data = document.RootElement.GetProperty("data");

        data.TryGetProperty("nozzle_diameter", out _).Should().BeFalse();
        data.TryGetProperty("slots", out _).Should().BeFalse();
        data.GetProperty("tool_count").GetInt32().Should().Be(1);
        data.GetProperty("tools").EnumerateObject().Select(p => p.Name).Should().Equal("0");

        JsonElement head = data.GetProperty("tools").GetProperty("0");
        head.GetProperty("type").GetString().Should().Be("FFF_PRINT_HEAD");
        head.GetProperty("features").GetProperty("nozzle_diameter").GetDouble().Should().Be(0.4);
        head.GetProperty("feeder").ValueKind.Should().Be(JsonValueKind.Null, "an MMU-capable build with the MMU off");
        head.GetProperty("material_package_instance").GetProperty("package").GetProperty("material")
            .GetProperty("abbreviation").GetString().Should().Be("PETG");
    }

    /// <summary>Nothing loaded is a null package instance in the typed shape, and three dashes in the old.</summary>
    [Fact]
    public void NothingLoadedIsNullTypedAndDashesFlat()
    {
        using JsonDocument typed = JsonDocument.Parse(
            EventMessageBuilder.BuildInfo(OnFirmware("8.0.0"), "IDLE", material: null));
        using JsonDocument flat = JsonDocument.Parse(
            EventMessageBuilder.BuildInfo(PrinterIdentity.CreateRandom(), "IDLE", material: null));

        typed.RootElement.GetProperty("data").GetProperty("tools").GetProperty("0")
             .GetProperty("material_package_instance").ValueKind.Should().Be(JsonValueKind.Null);
        flat.RootElement.GetProperty("data").GetProperty("tools").GetProperty("1")
            .GetProperty("material").GetString().Should().Be(FakeDevice.NoMaterial);
    }

    private static PrinterIdentity OnFirmware(string firmware)
    {
        PrinterIdentity random = PrinterIdentity.CreateRandom();

        return new PrinterIdentity { Fingerprint = random.Fingerprint, SerialNumber = random.SerialNumber, Firmware = firmware };
    }
}
