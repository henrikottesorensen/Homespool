using System;
using System.Formats.Cbor;

using AwesomeAssertions;

using Homespool.Host.Authentication;

namespace Homespool.Host.Test;

/// <summary>
/// The keys <see cref="PasskeyPublicKey"/> meets that no authenticator here produces, or that the
/// framework refuses before the page gets to ask. What it makes of real keys is covered where a passkey
/// is registered, in <see cref="PasskeysPageTests"/>.
/// </summary>
public sealed class PasskeyPublicKeyTests
{
    private const int KeyTypeEc2 = 2;
    private const int KeyTypeRsa = 3;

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

    [Fact]
    public void AKeyWithSomethingAfterItIsNotRead()
    {
        // Arrange
        byte[] key = CurveKey(algorithm: -7, curve: 1);

        // Act
        PasskeyPublicKey? alone = PasskeyPublicKey.Read(key);
        PasskeyPublicKey? followed = PasskeyPublicKey.Read((byte[])[.. key, 0x00]);

        // Assert
        alone!.Refusal.Should().BeNull();
        followed.Should().BeNull();
    }

    /// <summary>
    /// An algorithm with no rule of its own is refused, so adding one to the allowed list without
    /// saying what key it needs fails at the first registration rather than accepting any key.
    /// </summary>
    [Fact]
    public void AnAlgorithmWithoutARuleIsRefused()
    {
        // Act - PS512 on a key long enough for any of the RSA algorithms that have one.
        PasskeyPublicKey? key = PasskeyPublicKey.Read(RsaKey(algorithm: -39, modulusBytes: 384));

        // Assert
        key!.RsaBits.Should().Be(3072);
        key.Refusal.Should().Be("COSE algorithm -39 with RSA 3072 is not a key this algorithm may have");
    }

    /// <summary>An RSA algorithm needs an RSA key.</summary>
    [Theory]
    [InlineData(-38)]
    [InlineData(-257)]
    [InlineData(-258)]
    public void ACurveKeyUnderAnRsaAlgorithmIsRefused(int algorithm)
    {
        // Act
        PasskeyPublicKey? key = PasskeyPublicKey.Read(CurveKey(algorithm, curve: 1));

        // Assert
        key!.Refusal.Should().EndWith("on P-256 is not a key this algorithm may have");
    }

    /// <summary>An elliptic-curve algorithm needs a curve.</summary>
    [Theory]
    [InlineData(-7)]
    [InlineData(-35)]
    [InlineData(-36)]
    public void AnRsaKeyUnderACurveAlgorithmIsRefused(int algorithm)
    {
        // Act
        PasskeyPublicKey? key = PasskeyPublicKey.Read(RsaKey(algorithm, modulusBytes: 256));

        // Assert
        key!.Refusal.Should().EndWith("with RSA 2048 is not a key this algorithm may have");
    }

    /// <summary>The length is the modulus's in bits, not its bytes times eight.</summary>
    [Theory]
    [InlineData(0x80, 2048, true)]
    [InlineData(0x7F, 2047, false)]
    public void TheMinimumRsaLengthIsCountedInBits(byte leadingByte, int bits, bool accepted)
    {
        // Act
        PasskeyPublicKey? key = PasskeyPublicKey.Read(RsaKey(algorithm: -257, modulusBytes: 256, leadingByte));

        // Assert
        key!.RsaBits.Should().Be(bits);
        (key.Refusal is null).Should().Be(accepted);
    }

    /// <summary>Leading zero bytes are not length: a short key padded out to 2048 bits is still short.</summary>
    [Fact]
    public void AModulusPaddedWithZeroesIsMeasuredWithoutThem()
    {
        // Act
        PasskeyPublicKey? key = PasskeyPublicKey.Read(RsaKey(algorithm: -257, modulusBytes: 128, padding: 128));

        // Assert
        key!.RsaBits.Should().Be(1024);
        key.Refusal.Should().NotBeNull();
    }

    /// <summary>An elliptic-curve COSE_Key, without the point, which is the framework's to check.</summary>
    private static byte[] CurveKey(int algorithm, int curve)
    {
        CborWriter writer = new(CborConformanceMode.Ctap2Canonical);

        writer.WriteStartMap(3);
        writer.WriteInt32(1);
        writer.WriteInt32(KeyTypeEc2);
        writer.WriteInt32(3);
        writer.WriteInt32(algorithm);
        writer.WriteInt32(-1);
        writer.WriteInt32(curve);
        writer.WriteEndMap();

        return writer.Encode();
    }

    /// <summary>An RSA COSE_Key, without the exponent, whose modulus begins with <paramref name="leadingByte"/>.</summary>
    /// <param name="algorithm">The COSE algorithm the key names.</param>
    /// <param name="modulusBytes">The length of the modulus, its padding aside.</param>
    /// <param name="leadingByte">The modulus's first byte, after any padding.</param>
    /// <param name="padding">How many zero bytes go in front of the modulus.</param>
    private static byte[] RsaKey(int algorithm, int modulusBytes, byte leadingByte = 0x80, int padding = 0)
    {
        byte[] modulus = new byte[padding + modulusBytes];
        modulus[padding] = leadingByte;

        CborWriter writer = new(CborConformanceMode.Ctap2Canonical);

        writer.WriteStartMap(3);
        writer.WriteInt32(1);
        writer.WriteInt32(KeyTypeRsa);
        writer.WriteInt32(3);
        writer.WriteInt32(algorithm);
        writer.WriteInt32(-1);
        writer.WriteByteString(modulus);
        writer.WriteEndMap();

        return writer.Encode();
    }
}
