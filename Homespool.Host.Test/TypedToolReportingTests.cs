using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

using AwesomeAssertions;

using Homespool.Host.PrusaConnect;
using Homespool.Host.PrusaConnect.DTO.EventMessages;
using Homespool.Host.PrusaConnect.DTO.Telemetry;
using Homespool.Host.Telemetry;

namespace Homespool.Host.Test;

/// <summary>
/// <see cref="TypedToolReporting"/> - firmware 8.0's typed <c>tools</c>, in <c>INFO</c> and in
/// telemetry, read into the 1-based slot numbering the flat shape used. The shapes are written from
/// <c>render.cpp</c> at <c>v8.0.3</c>; no 8.0 traffic has been captured.
/// </summary>
public class TypedToolReportingTests
{
    private const string Petg =
        """{"class":"FFF","package":{"class":"FFF","material":{"class":"FFF","abbreviation":"PETG","tags":[],"properties":{"min_print_temperature":240,"max_print_temperature":240}}}}""";

    private const string Pla =
        """{"class":"FFF","package":{"class":"FFF","material":{"class":"FFF","abbreviation":"PLA","tags":[]}}}""";

    private const string Head04 =
        """ "type":"FFF_PRINT_HEAD","features":{"nozzle_diameter":0.40,"nozzle_hardened":false,"nozzle_high_flow":false}""";

    private const string Head06Hardened =
        """ "type":"FFF_PRINT_HEAD","features":{"nozzle_diameter":0.60,"nozzle_hardened":true,"nozzle_high_flow":true}""";

    private const string CapturedMk35Info =
        """{"firmware":"8.0.0+17068","printer_type":"1.3.5","sn":"00000-0000000000000000","appendix":false,"transfer_paused":false,"tools":{"0":{"type":"FFF_PRINT_HEAD","features":{"nozzle_diameter":0.4,"nozzle_hardened":true,"nozzle_high_flow":false},"feeder":null,"material_package_instance":null}},"tool_count":1}""";

    private const string CapturedCoreOnePlusInfo =
        """{"firmware":"8.0.3+17111","printer_type":"7.1.0","sn":"00000-0000000000000000","appendix":false,"transfer_paused":false,"tools":{"0":{"type":"FFF_PRINT_HEAD","features":{"nozzle_diameter":0.4,"nozzle_hardened":false,"nozzle_high_flow":false},"feeder":null,"material_package_instance":{"class":"FFF","package":{"class":"FFF","material":{"class":"FFF","abbreviation":"PLA","tags":[],"properties":{"min_print_temperature":215,"max_print_temperature":215,"preheat_temperature":170,"min_chamber_temperature":15,"max_chamber_temperature":38,"chamber_temperature":20,"min_bed_temperature":60,"max_bed_temperature":60}}}}}},"addon_power":true,"tool_count":1}""";

    [Fact]
    public void ASingleHeadIsToolOneWithItsNozzleAndMaterial()
    {
        // Arrange - an MK4 or Core One without an MMU: the head holds the material itself
        InfoEventDataDTO info = Info("""{"tool_count":1,"tools":{"0":{@HEAD06@,"material_package_instance":@PETG@}}}""");

        // Act
        PrinterIdentityUpdate identity = PrusaTelemetryMapping.ToIdentity(info);

        // Assert
        identity.Tools.Should().ContainSingle()
                .Which.Should().Be(new PrinterToolUpdate(1, 0.6f, Hardened: true, HighFlow: true, "PETG"));
        identity.NozzleDiameter.Should().Be(0.6f);
        identity.HasMmu.Should().BeNull("a build without MMU support sends no feeder at all");
    }

    [Fact]
    public void AnEmptyHeadHasNoMaterialAndAFeederOfNullIsAnMmuSwitchedOff()
    {
        // Arrange
        InfoEventDataDTO info = Info("""{"tool_count":1,"tools":{"0":{@HEAD04@,"feeder":null,"material_package_instance":null}}}""");

        // Act
        PrinterIdentityUpdate identity = PrusaTelemetryMapping.ToIdentity(info);

        // Assert
        identity.Tools.Should().ContainSingle().Which.Material.Should().BeNull();
        identity.HasMmu.Should().BeFalse();
    }

    [Fact]
    public void WithTheMmuOnEachSlotIsAToolWithTheHeadsNozzle()
    {
        // Arrange - "0" is the head, "0.0".."0.4" its slots; slot 2 is empty
        InfoEventDataDTO info = Info(
            """
            {"tool_count":1,"tools":{
              "0":{@HEAD06@,"feeder":{"type":"MMU","model":"MMU3","base_model":"MMU3","slot_count":5}},
              "0.0":{"type":"FFF_FEEDER_SLOT","material_package_instance":@PLA@},
              "0.1":{"type":"FFF_FEEDER_SLOT","material_package_instance":null},
              "0.2":{"type":"FFF_FEEDER_SLOT","material_package_instance":@PETG@},
              "0.3":{"type":"FFF_FEEDER_SLOT","material_package_instance":null},
              "0.4":{"type":"FFF_FEEDER_SLOT","material_package_instance":null}}}
            """);

        // Act
        PrinterIdentityUpdate identity = PrusaTelemetryMapping.ToIdentity(info);

        // Assert
        identity.HasMmu.Should().BeTrue();
        identity.Tools!.Select(tool => (tool.ToolNumber, tool.Material))
                .Should().Equal((1, "PLA"), (2, null), (3, "PETG"), (4, null), (5, null));
        identity.Tools.Should().AllSatisfy(tool =>
        {
            tool.NozzleDiameter.Should().Be(0.6f);
            tool.Hardened.Should().BeTrue();
        });
    }

    [Fact]
    public void ASlotOnAHeadOtherThanTheFirstIsSkipped()
    {
        // Arrange - only head 0 carries an MMU, so "1.1" names nothing
        InfoEventDataDTO info = Info(
            """
            {"tool_count":1,"tools":{
              "0":{@HEAD06@,"feeder":{"type":"MMU","model":"MMU3","base_model":"MMU3","slot_count":5}},
              "0.0":{"type":"FFF_FEEDER_SLOT","material_package_instance":@PLA@},
              "1.1":{"type":"FFF_FEEDER_SLOT","material_package_instance":@PETG@}}}
            """);

        // Act
        PrinterIdentityUpdate identity = PrusaTelemetryMapping.ToIdentity(info);

        // Assert
        identity.Tools.Should().ContainSingle().Which.Material.Should().Be("PLA");
    }

    [Fact]
    public void EitherATypedEntryOrAToolCountMakesAnInfoTyped()
    {
        // Arrange
        InfoEventDataDTO typedEntryOnly = Info("""{"tools":{"0":{@HEAD06@,"material_package_instance":@PETG@}}}""");
        InfoEventDataDTO toolCountOnly = Info("""{"tool_count":1,"nozzle_diameter":0.4,"tools":{}}""");

        // Act
        PrinterIdentityUpdate fromEntry = PrusaTelemetryMapping.ToIdentity(typedEntryOnly);
        PrinterIdentityUpdate fromCount = PrusaTelemetryMapping.ToIdentity(toolCountOnly);

        // Assert
        TypedToolReporting.IsTyped(typedEntryOnly).Should().BeTrue();
        TypedToolReporting.IsTyped(toolCountOnly).Should().BeTrue();
        fromEntry.Tools.Should().ContainSingle().Which.ToolNumber.Should().Be(1);
        fromCount.NozzleDiameter.Should().BeNull("a typed message's nozzle is the first head's, and it has none");
    }

    [Fact]
    public void AZeroNozzleDiameterIsNoNozzleDiameter()
    {
        // Arrange
        InfoEventDataDTO info = Info("""{"tool_count":1,"tools":{"0":{"type":"FFF_PRINT_HEAD","features":{"nozzle_diameter":0}}}}""");

        // Act
        PrinterIdentityUpdate identity = PrusaTelemetryMapping.ToIdentity(info);

        // Assert
        identity.Tools.Should().ContainSingle().Which.NozzleDiameter.Should().BeNull();
        identity.NozzleDiameter.Should().BeNull();
    }

    /// <summary>
    /// Two <c>INFO</c>s as real printers sent them - an MK3.5 on 8.0.0 with nothing loaded and a
    /// Core One+ on 8.0.3 with PLA - stored by a running server, the serial numbers replaced and the
    /// network and storage blocks left out. The only 8.0 shapes here not written from firmware source.
    /// </summary>
    [Theory]
    [InlineData(CapturedMk35Info, true, null)]
    [InlineData(CapturedCoreOnePlusInfo, false, "PLA")]
    public void ACapturedInfoReadsAsItsPrinterIs(string json, bool hardened, string? material)
    {
        // Arrange
        InfoEventDataDTO info = Info(json);

        // Act
        PrinterIdentityUpdate identity = PrusaTelemetryMapping.ToIdentity(info);

        // Assert
        TypedToolReporting.IsTyped(info).Should().BeTrue();
        identity.Tools.Should().ContainSingle()
                .Which.Should().Be(new PrinterToolUpdate(1, 0.4f, hardened, HighFlow: false, material));
        identity.NozzleDiameter.Should().Be(0.4f);
        identity.HasMmu.Should().BeFalse("both builds can carry an MMU and neither has one on");
    }

    [Fact]
    public void AToolchangersHeadsAreNumberedFromOneAndItsEmptyPositionsSkipped()
    {
        // Arrange - a two-head XL: firmware renders all five positions
        InfoEventDataDTO info = Info(
            """
            {"tool_count":5,"tools":{
              "0":{@HEAD04@,"material_package_instance":@PLA@},
              "1":{@HEAD06@,"material_package_instance":@PETG@},
              "2":null,"3":null,"4":null}}
            """);

        // Act
        PrinterIdentityUpdate identity = PrusaTelemetryMapping.ToIdentity(info);

        // Assert
        identity.Tools.Should().Equal(new PrinterToolUpdate(1, 0.4f, Hardened: false, HighFlow: false, "PLA"),
                                      new PrinterToolUpdate(2, 0.6f, Hardened: true, HighFlow: true, "PETG"));
        identity.NozzleDiameter.Should().Be(0.4f, "the printer-wide figure is the first head's");
    }

    [Fact]
    public void IdsOutsideTheTwoFormsAreSkippedAndTheFirstSpellingWins()
    {
        // Arrange
        InfoEventDataDTO info = Info(
            """
            {"tool_count":1,"tools":{
              "0":{@HEAD04@,"material_package_instance":@PLA@},
              "00":{@HEAD06@,"material_package_instance":@PETG@},
              "8":{@HEAD04@},"+1":{@HEAD04@}," 2":{@HEAD04@},"x":{@HEAD04@},
              "1.0":{"type":"FFF_FEEDER_SLOT"},"0.":{"type":"FFF_FEEDER_SLOT"},"0.0.0":{"type":"FFF_FEEDER_SLOT"}}}
            """);

        // Act
        PrinterIdentityUpdate identity = PrusaTelemetryMapping.ToIdentity(info);

        // Assert
        identity.Tools.Should().ContainSingle().Which.Material.Should().Be("PLA");
    }

    [Fact]
    public void AFlatInfoIsReadAsItAlwaysWas()
    {
        // Arrange
        InfoEventDataDTO info = Info(
            """{"nozzle_diameter":0.4,"mmu":{"enabled":true,"version":"3.0.3"},"tools":{"1":{"nozzle_diameter":0.4,"high_flow":false,"hardened":false,"material":"PLA"}},"slots":1}""");

        // Act
        PrinterIdentityUpdate identity = PrusaTelemetryMapping.ToIdentity(info);

        // Assert
        TypedToolReporting.IsTyped(info).Should().BeFalse();
        identity.HasMmu.Should().BeTrue();
        identity.Tools.Should().ContainSingle().Which.Material.Should().Be("PLA");
    }

    [Fact]
    public void ASingleHeadsTelemetryFillsTheFlatFieldsAndSendsNoSlotBlock()
    {
        // Arrange
        TelemetryDTO telemetry = Telemetry(
            """{"0":{"type":"FFF_PRINT_HEAD","active":true,"nozzle_temp":215.3,"nozzle_target_temp":215,"heatbreak_fan_rpm":5000,"print_fan_rpm":3000}}""");

        // Act
        TypedToolReporting.FillFlatFields(telemetry, Materials((1, "PETG")));

        // Assert
        telemetry.NozzleTemperature.Should().Be(215.3f);
        telemetry.TargetNozzleTemperature.Should().Be(215f);
        telemetry.ExtruderFan.Should().Be(5000);
        telemetry.PrintFan.Should().Be(3000);
        telemetry.Material.Should().Be("PETG");
        telemetry.Slot.Should().BeNull("one tool is said by sending no slot block");
    }

    [Fact]
    public void ANullNozzleTargetIsAHeaterSwitchedOff()
    {
        // Arrange
        TelemetryDTO telemetry = Telemetry("""{"0":{"type":"FFF_PRINT_HEAD","active":true,"nozzle_temp":24.1,"nozzle_target_temp":null}}""");

        // Act
        TypedToolReporting.FillFlatFields(telemetry, null);

        // Assert
        telemetry.TargetNozzleTemperature.Should().Be(0f);
        PrusaTelemetryMapping.ToUpdate(telemetry).TargetNozzleTemperature.Value.Should().Be(0f);
    }

    [Fact]
    public void AnEmptyHeadIsReportedWithTheNoFilamentSentinelSoItReadsAsEmpty()
    {
        // Arrange
        TelemetryDTO telemetry = Telemetry("""{"0":{"type":"FFF_PRINT_HEAD","active":true,"nozzle_temp":24.1}}""");

        // Act
        TypedToolReporting.FillFlatFields(telemetry, Materials((1, null)));
        TelemetryUpdate update = PrusaTelemetryMapping.ToUpdate(telemetry);

        // Assert
        update.Material.IsPresent.Should().BeTrue("an empty head is a statement, not a silence");
        update.Material.Value.Should().BeNull();
    }

    [Fact]
    public void WithNoInfoYetTheMaterialAndTheSlotBlockAreLeftUnsaid()
    {
        // Arrange - a two-head XL
        TelemetryDTO telemetry = Telemetry(
            """{"0":{"type":"FFF_PRINT_HEAD","active":true,"nozzle_temp":215.0},"1":{"type":"FFF_PRINT_HEAD","active":false,"nozzle_temp":30.0}}""");

        // Act
        TypedToolReporting.FillFlatFields(telemetry, null);
        TelemetryUpdate update = PrusaTelemetryMapping.ToUpdate(telemetry);

        // Assert
        telemetry.NozzleTemperature.Should().Be(215f);
        update.Material.IsPresent.Should().BeFalse();
        update.Slots.Should().BeEmpty("a slot block would overwrite every slot's material with nothing");
        update.ActiveSlot.IsPresent.Should().BeFalse();
    }

    [Fact]
    public void AToolchangersHeadsBecomeTheSlotBlockAndThePickedOneTheFlatFields()
    {
        // Arrange - a two-head XL with the second head picked, three positions empty
        TelemetryDTO telemetry = Telemetry(
            """
            {"0":{"type":"FFF_PRINT_HEAD","active":false,"nozzle_temp":30.0,"nozzle_target_temp":null,"heatbreak_fan_rpm":0,"print_fan_rpm":0},
             "1":{"type":"FFF_PRINT_HEAD","active":true,"nozzle_temp":240.5,"nozzle_target_temp":240,"heatbreak_fan_rpm":6000,"print_fan_rpm":4000},
             "2":null,"3":null,"4":null}
            """);

        // Act
        TypedToolReporting.FillFlatFields(telemetry, Materials((1, "PLA"), (2, "PETG")));
        TelemetryUpdate update = PrusaTelemetryMapping.ToUpdate(telemetry);

        // Assert
        update.NozzleTemperature.Value.Should().Be(240.5f);
        update.TargetNozzleTemperature.Value.Should().Be(240f);
        update.Material.Value.Should().Be("PETG");
        update.ActiveSlot.Value.Should().Be(2);
        update.MmuState.IsPresent.Should().BeFalse("a toolchanger has no MMU");
        update.Slots.Should().Equal(new SlotUpdate(1, "PLA", 30f, 0f, 0f),
                                    new SlotUpdate(2, "PETG", 240.5f, 6000f, 4000f));
    }

    [Fact]
    public void WithNoHeadPickedTheFirstIsPreferredAndTheActiveSlotIsZero()
    {
        // Arrange - an INDX resting with every tool docked
        TelemetryDTO telemetry = Telemetry(
            """{"0":{"type":"FFF_PRINT_HEAD","active":false,"nozzle_temp":26.0},"1":{"type":"FFF_PRINT_HEAD","active":false,"nozzle_temp":27.0}}""");

        // Act
        TypedToolReporting.FillFlatFields(telemetry, Materials((1, "PLA"), (2, null)));
        TelemetryUpdate update = PrusaTelemetryMapping.ToUpdate(telemetry);

        // Assert
        update.NozzleTemperature.Value.Should().Be(26f);
        update.Material.Value.Should().Be("PLA");
        update.ActiveSlot.Value.Should().Be(0);
    }

    [Fact]
    public void WithTheMmuOnTheSlotsShareTheHeadsReadingsAndTheLoadedOneIsActive()
    {
        // Arrange
        TelemetryDTO telemetry = Telemetry(
            """
            {"0":{"type":"FFF_PRINT_HEAD","active":true,"nozzle_temp":220.0,"nozzle_target_temp":220,"heatbreak_fan_rpm":5500,"print_fan_rpm":2000,
                  "feeder":{"mmu_progress_code":12,"mmu_command_in_progress":"L"}},
             "0.0":{"type":"FFF_FEEDER_SLOT","active":false},
             "0.1":{"type":"FFF_FEEDER_SLOT","active":false},
             "0.2":{"type":"FFF_FEEDER_SLOT","active":true},
             "0.3":{"type":"FFF_FEEDER_SLOT","active":false},
             "0.4":{"type":"FFF_FEEDER_SLOT","active":false}}
            """);

        // Act
        TypedToolReporting.FillFlatFields(telemetry, Materials((1, "PLA"), (2, null), (3, "PETG"), (4, null), (5, "ASA")));
        TelemetryUpdate update = PrusaTelemetryMapping.ToUpdate(telemetry);

        // Assert
        update.Material.Value.Should().Be("PETG");
        update.ActiveSlot.Value.Should().Be(3);
        update.MmuState.Value.Should().Be(12);
        update.MmuCommand.Value.Should().Be("L");
        update.Slots.Select(slot => (slot.SlotNumber, slot.Material, slot.Temperature))
              .Should().Equal((1, "PLA", 220f), (2, null, 220f), (3, "PETG", 220f), (4, null, 220f), (5, "ASA", 220f));
    }

    [Fact]
    public void ASlotThatDoesNotSayItIsActiveIsNot()
    {
        // Arrange
        TelemetryDTO telemetry = Telemetry(
            """
            {"0":{"type":"FFF_PRINT_HEAD","active":true,"nozzle_temp":220.0,"feeder":{"mmu_progress_code":0}},
             "0.0":{"type":"FFF_FEEDER_SLOT"},
             "0.1":{"type":"FFF_FEEDER_SLOT","active":true}}
            """);

        // Act
        TypedToolReporting.FillFlatFields(telemetry, Materials((1, "PLA"), (2, "PETG")));
        TelemetryUpdate update = PrusaTelemetryMapping.ToUpdate(telemetry);

        // Assert
        update.ActiveSlot.Value.Should().Be(2);
        update.Material.Value.Should().Be("PETG");
    }

    [Fact]
    public void AFieldTheMessageSetItselfIsNotOverwrittenAndAMessageWithoutToolsIsLeftAlone()
    {
        // Arrange
        TelemetryDTO typed = Telemetry("""{"0":{"type":"FFF_PRINT_HEAD","active":true,"nozzle_temp":215.0}}""");
        typed.NozzleTemperature = 99f;

        TelemetryDTO flat = new() { Status = "IDLE", NozzleTemperature = 25f };

        // Act
        TypedToolReporting.FillFlatFields(typed, Materials((1, "PLA")));
        TypedToolReporting.FillFlatFields(flat, Materials((1, "PLA")));

        // Assert
        typed.NozzleTemperature.Should().Be(99f);
        flat.NozzleTemperature.Should().Be(25f);
        flat.Material.Should().BeNull();
    }

    /// <summary>An <c>INFO</c>'s data, with the constants above put in for their placeholders.</summary>
    private static InfoEventDataDTO Info(string json)
    {
        string expanded = json.Replace("@HEAD04@", Head04, StringComparison.Ordinal)
                              .Replace("@HEAD06@", Head06Hardened, StringComparison.Ordinal)
                              .Replace("@PETG@", Petg, StringComparison.Ordinal)
                              .Replace("@PLA@", Pla, StringComparison.Ordinal);

        return JsonSerializer.Deserialize<InfoEventDataDTO>(expanded)!;
    }

    private static TelemetryDTO Telemetry(string toolsJson)
    {
        return JsonSerializer.Deserialize<TelemetryDTO>("{\"tools\":" + toolsJson + ",\"state\":\"PRINTING\"}")!;
    }

    private static Dictionary<int, string?> Materials(params (int slot, string? material)[] slots)
    {
        return slots.ToDictionary(entry => entry.slot, entry => entry.material);
    }
}
