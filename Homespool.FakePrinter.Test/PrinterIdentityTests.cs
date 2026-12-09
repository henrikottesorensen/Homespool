using System.Linq;

using AwesomeAssertions;

namespace Homespool.FakePrinter.Test;

/// <summary>
/// The identity's shape rules: <c>printerHash()</c>'s 50-symbol output alphabet, and the
/// 16-character header truncation that once broke real enrolment.
/// </summary>
public class PrinterIdentityTests
{
    /// <summary>Random fingerprints are 50 characters of the firmware's 0-9A-V alphabet.</summary>
    [Fact]
    public void ARandomFingerprintHasTheFirmwareShape()
    {
        PrinterIdentity identity = PrinterIdentity.CreateRandom();

        identity.Fingerprint.Should().HaveLength(50);
        identity.Fingerprint.Should().MatchRegex("^[0-9A-V]{50}$");
    }

    /// <summary>The header form is exactly the first 16 characters - a prefix, not a hash.</summary>
    [Fact]
    public void TheHeaderFingerprintIsTheFirst16Characters()
    {
        PrinterIdentity identity = PrinterIdentity.CreateRandom();

        identity.HeaderFingerprint.Should().HaveLength(16);
        identity.Fingerprint.Should().StartWith(identity.HeaderFingerprint);
    }

    /// <summary>Two identities never collide - the property that lets tests run fakes in parallel.</summary>
    [Fact]
    public void TwoRandomIdentitiesDiffer()
    {
        PrinterIdentity[] identities = Enumerable.Range(0, 20).Select(_ => PrinterIdentity.CreateRandom()).ToArray();

        identities.Select(i => i.Fingerprint).Distinct().Should().HaveCount(20);
        identities.Select(i => i.SerialNumber).Distinct().Should().HaveCount(20);
    }

    /// <summary>
    /// Typed tools are read off the firmware's major version: every model got them at once in 8.0.
    /// </summary>
    [Theory]
    [InlineData("6.4.0+11974", false)]
    [InlineData("7.9.9", false)]
    [InlineData("8.0.0", true)]
    [InlineData("8.0.3+12345", true)]
    [InlineData("10.1.0", true)]
    [InlineData("8", true)]
    [InlineData("custom", false)]
    [InlineData("", false)]
    public void TypedToolsComeWithFirmwareEight(string firmware, bool typed)
    {
        PrinterIdentity identity = OnFirmware(firmware);

        identity.ReportsTypedTools.Should().Be(typed);
    }

    private static PrinterIdentity OnFirmware(string firmware)
    {
        PrinterIdentity random = PrinterIdentity.CreateRandom();

        return new PrinterIdentity { Fingerprint = random.Fingerprint, SerialNumber = random.SerialNumber, Firmware = firmware };
    }
}
