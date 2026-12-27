using System;
using System.Formats.Cbor;

using AwesomeAssertions;

using Homespool.Host.Authentication;

namespace Homespool.Host.Test;

/// <summary>
/// The shapes <see cref="PasskeyPublicKey"/> meets that no authenticator here produces. What it makes
/// of real keys is covered where a passkey is registered, in <see cref="PasskeysPageTests"/>.
/// </summary>
public sealed class PasskeyPublicKeyTests
{
    [Theory]
    [InlineData("")]
    [InlineData("010203")]
    [InlineData("A0")]
    [InlineData("A1616101")]
    [InlineData("A201020326")]
    public void SomethingThatIsNotAKeyIsNotRead(string hex)
    {
        // Act
        PasskeyPublicKey? key = PasskeyPublicKey.Read(Convert.FromHexString(hex));

        // Assert
        key.Should().BeNull();
    }

    /// <summary>
    /// An algorithm with no rule of its own is refused, so adding one to the allowed list without
    /// saying what key it needs fails at the first registration rather than accepting any key.
    /// </summary>
    [Fact]
    public void AnAlgorithmWithoutARuleIsRefused()
    {
        // Arrange - PS512 on a key long enough for any of the RSA algorithms that have one.
        CborWriter writer = new(CborConformanceMode.Ctap2Canonical);
        byte[] modulus = new byte[384];
        modulus[0] = 0x80;

        writer.WriteStartMap(3);
        writer.WriteInt32(1);
        writer.WriteInt32(3);
        writer.WriteInt32(3);
        writer.WriteInt32(-39);
        writer.WriteInt32(-1);
        writer.WriteByteString(modulus);
        writer.WriteEndMap();

        // Act
        PasskeyPublicKey? key = PasskeyPublicKey.Read(writer.Encode());

        // Assert
        key!.RsaBits.Should().Be(3072);
        key.Refusal.Should().Be("COSE algorithm -39 with RSA 3072 is not a key this algorithm may have");
    }

    /// <summary>Leading zero bytes are not length: a short key padded out to 2048 bits is still short.</summary>
    [Fact]
    public void AModulusPaddedWithZeroesIsMeasuredWithoutThem()
    {
        // Arrange
        CborWriter writer = new(CborConformanceMode.Ctap2Canonical);
        byte[] modulus = new byte[256];
        modulus[128] = 0x80;

        writer.WriteStartMap(3);
        writer.WriteInt32(1);
        writer.WriteInt32(3);
        writer.WriteInt32(3);
        writer.WriteInt32(-257);
        writer.WriteInt32(-1);
        writer.WriteByteString(modulus);
        writer.WriteEndMap();

        // Act
        PasskeyPublicKey? key = PasskeyPublicKey.Read(writer.Encode());

        // Assert
        key!.RsaBits.Should().Be(1024);
        key.Refusal.Should().NotBeNull();
    }
}
