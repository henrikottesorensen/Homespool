using System;
using System.Formats.Cbor;
using System.Numerics;

namespace Homespool.Host.Authentication;

/// <summary>
/// What kind of key a passkey turned out to have: the algorithm it names, and the curve or the RSA
/// length it really is. Read from the COSE_Key the framework stores as the passkey's public key.
/// </summary>
/// <remarks>
/// <para>
/// <b>The algorithm alone does not say how strong the key is.</b> COSE's ES384 is ECDSA under SHA-384
/// on whatever curve the key is on, and RS384 is RSA under SHA-384 at whatever length. The framework
/// checks a new passkey's algorithm against the ones allowed and looks no further: a P-256 key calling
/// itself ES512 registers and signs in, and so does an RSA key of 1024 bits. <see cref="Refusal"/> is
/// the rest of the rule.
/// </para>
/// <para>
/// <b>It is a rule about registering only</b>, as the list of algorithms is, so nobody's existing
/// passkey stops working because of it.
/// </para>
/// </remarks>
public sealed record PasskeyPublicKey
{
    /// <summary>
    /// The shortest RSA key a new passkey may have. Not the 3072 the certificates are made with: an
    /// authenticator chooses its own length, 2048 is what they commonly choose, and RSA is asked for
    /// before P-256 - so one refused here for its length would be refused on every attempt and never
    /// get as far as P-256.
    /// </summary>
    public const int MinimumRsaBits = 2048;

    // COSE_Key labels. -1 is the curve on an elliptic-curve key and the modulus on an RSA one.
    private const int KeyTypeLabel = 1;
    private const int AlgorithmLabel = 3;
    private const int CurveOrModulusLabel = -1;

    private const int KeyTypeEc2 = 2;
    private const int KeyTypeRsa = 3;

    private PasskeyPublicKey(int algorithm, int? curve, int? rsaBits)
    {
        Algorithm = algorithm;
        Curve = curve;
        RsaBits = rsaBits;
    }

    /// <summary>The COSE algorithm the key names, for example -35 for ES384.</summary>
    public int Algorithm { get; }

    /// <summary>The COSE curve an elliptic-curve key is on: 1 is P-256, 2 is P-384, 3 is P-521. Null for RSA.</summary>
    public int? Curve { get; }

    /// <summary>The length of an RSA key's modulus in bits. Null for an elliptic-curve key.</summary>
    public int? RsaBits { get; }

    /// <summary>
    /// Why a new passkey with this key is not accepted, for the log, or null when it is. An algorithm
    /// not named here is refused, so one added to the allowed list has to be given its rule as well.
    /// </summary>
    public string? Refusal => (Algorithm, Curve, RsaBits) switch
    {
        (-7, 1, null) or (-35, 2, null) or (-36, 3, null) => null,
        (-38 or -257 or -258, null, >= MinimumRsaBits) => null,
        (-38 or -257 or -258, null, not null) => $"{this} is shorter than {MinimumRsaBits} bits",
        _ => $"{this} is not a key this algorithm may have",
    };

    /// <summary>
    /// Reads the key out of <paramref name="coseKey"/>, or returns null for something that is not one
    /// elliptic-curve or RSA key and nothing more.
    /// </summary>
    public static PasskeyPublicKey? Read(ReadOnlyMemory<byte> coseKey)
    {
        int? keyType = null;
        int? algorithm = null;
        int? curve = null;
        int? rsaBits = null;

        try
        {
            CborReader reader = new(coseKey, CborConformanceMode.Ctap2Canonical);
            reader.ReadStartMap();

            while (reader.PeekState() != CborReaderState.EndMap)
            {
                switch (reader.ReadInt32())
                {
                    case KeyTypeLabel:
                        keyType = reader.ReadInt32();
                        break;
                    case AlgorithmLabel:
                        algorithm = reader.ReadInt32();
                        break;
                    case CurveOrModulusLabel when reader.PeekState() == CborReaderState.ByteString:
                        rsaBits = checked((int)new BigInteger(reader.ReadByteString(), isUnsigned: true, isBigEndian: true).GetBitLength());
                        break;
                    case CurveOrModulusLabel:
                        curve = reader.ReadInt32();
                        break;
                    default:
                        reader.SkipValue();
                        break;
                }
            }

            reader.ReadEndMap();

            if (reader.BytesRemaining != 0)
            {
                return null;
            }
        }
        catch (Exception malformed) when (malformed is CborContentException or InvalidOperationException or OverflowException)
        {
            return null;
        }

        return (keyType, algorithm, curve, rsaBits) switch
        {
            (KeyTypeEc2, int named, int on, null) => new PasskeyPublicKey(named, on, rsaBits: null),
            (KeyTypeRsa, int named, null, int bits) => new PasskeyPublicKey(named, curve: null, bits),
            _ => null,
        };
    }

    /// <summary>The key as the log names it, for example <c>ES384 on P-384</c> or <c>RS256 with RSA 2048</c>.</summary>
    public override string ToString()
    {
        string algorithm = Algorithm switch
        {
            -7 => "ES256",
            -35 => "ES384",
            -36 => "ES512",
            -38 => "PS384",
            -257 => "RS256",
            -258 => "RS384",
            _ => $"COSE algorithm {Algorithm}",
        };

        string key = Curve switch
        {
            null => $"with RSA {RsaBits}",
            1 => "on P-256",
            2 => "on P-384",
            3 => "on P-521",
            _ => $"on COSE curve {Curve}",
        };

        return $"{algorithm} {key}";
    }
}
