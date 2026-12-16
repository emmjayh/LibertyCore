using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace LibertyCore.World.Networking;

/// <summary>
/// Standard RC4 stream cipher state matching the client's 256-dword state layout.
/// The client encrypts only the payload bytes of C2S frames (the 8-byte frame header is not passed
/// through RC4). The stream is continuous across all post-key-exchange C2S frames.
/// </summary>
public sealed class Rc4State
{
    private readonly byte[] _s = new byte[256];
    private int _i;
    private int _j;

    public Rc4State(ReadOnlySpan<byte> key)
    {
        if (key.IsEmpty)
        {
            throw new ArgumentException("RC4 key must not be empty.", nameof(key));
        }

        for (int i = 0; i < 256; i++)
        {
            _s[i] = (byte)i;
        }

        int j = 0;
        for (int i = 0; i < 256; i++)
        {
            j = (j + _s[i] + key[i % key.Length]) & 0xFF;
            (_s[i], _s[j]) = (_s[j], _s[i]);
        }

        _i = 0;
        _j = 0;
    }

    public void Process(Span<byte> data)
    {
        int i = _i;
        int j = _j;
        byte[] s = _s;
        for (int k = 0; k < data.Length; k++)
        {
            i = (i + 1) & 0xFF;
            j = (j + s[i]) & 0xFF;
            (s[i], s[j]) = (s[j], s[i]);
            data[k] ^= s[(s[i] + s[j]) & 0xFF];
        }

        _i = i;
        _j = j;
    }
}

/// <summary>
/// Client SRP-6a (1024-bit RFC 5054 group, g=2), SHA-256 based KDF and RC4 transport key derivation,
/// reconstructed from the retail client's key-exchange routines.
/// </summary>
public static class ClientTransportCrypto
{
    public const string NHex =
        "EEAF0AB9ADB38DD69C33F80AFA8FC5E86072618775FF3C0B9EA2314C9C256576" +
        "D674DF7496EA81D3383B4813D692C6E0E0D5D8E250B98BE48E495C1D6089DAD1" +
        "5DC7D7B46154D6B6CE8EF4AD69B15D4982559B297BCF1885C529F566660E57EC68" +
        "EDBC3C05726CC02FD4CBF4976EAA9AFD5138FE8376435B9FC61D2FC0EB06E3";

    public static readonly BigInteger N = ParseBigEndian(Convert.FromHexString(NHex));
    public static readonly BigInteger G = new(2);
    public static readonly BigInteger K = ComputeK();

    public sealed record HandshakeResult(
        byte[] ServerKeyBlob,
        byte[] SessionKey);

    private static BigInteger ComputeK()
    {
        byte[] n = ToFixedBigEndian(N, 128);
        byte[] g = new byte[128];
        g[127] = 2;
        byte[] hash = SHA1.HashData([.. n, .. g]);
        return ParseBigEndian(hash);
    }

    public static BigInteger ComputeX(string secret)
    {
        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(secret));
        byte[] swapped = SwapEachDword(digest);
        return ParseBigEndian(swapped);
    }

    public static BigInteger ComputeU(ReadOnlySpan<byte> serA, ReadOnlySpan<byte> serB)
    {
        byte[] input = new byte[serA.Length + serB.Length];
        serA.CopyTo(input);
        serB.CopyTo(input.AsSpan(serA.Length));
        byte[] digest = SHA256.HashData(input);
        byte[] swapped = SwapEachDword(digest);
        return ParseBigEndian(swapped);
    }

    /// <summary>
    /// Parses the client's EnterWorldServerReq key blob:
    /// ASCII base64 of [uint32 LE padded length][LE bytes of A padded to a multiple of 4].
    /// </summary>
    public static BigInteger ParseClientPublic(ReadOnlySpan<byte> base64Blob, out byte[] publicPayload)
    {
        string b64 = Encoding.ASCII.GetString(base64Blob).Trim();
        byte[] decoded = Convert.FromBase64String(b64);
        if (decoded.Length < 4)
        {
            throw new CryptographicException($"Client key blob too short ({decoded.Length} bytes).");
        }

        uint declaredLength = BinaryPrimitives.ReadUInt32LittleEndian(decoded);
        if (declaredLength == 0 || declaredLength > decoded.Length - 4 || declaredLength > 512)
        {
            throw new CryptographicException($"Client key blob length prefix is invalid ({declaredLength}).");
        }

        publicPayload = decoded.AsSpan(4, (int)declaredLength).ToArray();
        byte[] be = publicPayload.AsSpan().ToArray();
        Array.Reverse(be);
        return ParseBigEndian(be);
    }

    public static HandshakeResult ServerHandshake(ReadOnlySpan<byte> clientBase64Blob, string secret)
    {
        BigInteger a = ParseClientPublic(clientBase64Blob, out byte[] serA);
        BigInteger aMod = BigInteger.Remainder(a, N);
        if (aMod.IsZero)
        {
            throw new CryptographicException("Client SRP public value A is zero modulo N.");
        }

        BigInteger x = ComputeX(secret);
        BigInteger v = BigInteger.ModPow(G, x, N);

        byte[] privateBytes = RandomNumberGenerator.GetBytes(32);
        BigInteger b = ParseBigEndian(privateBytes) + BigInteger.One;
        if (b >= N)
        {
            b %= N - BigInteger.One;
            b += BigInteger.One;
        }

        BigInteger gb = BigInteger.ModPow(G, b, N);
        BigInteger bPub = (BigInteger.Remainder(K * v, N) + gb) % N;
        if (bPub.IsZero)
        {
            throw new CryptographicException("Derived server SRP public value B is zero.");
        }

        byte[] serB = SerializeLittlePadded4(bPub);
        BigInteger u = ComputeU(serA, serB);
        BigInteger shared = BigInteger.ModPow(BigInteger.Remainder(aMod * BigInteger.ModPow(v, u, N), N), b, N);
        if (shared.IsZero)
        {
            throw new CryptographicException("Derived SRP shared secret is zero.");
        }

        byte[] key = DeriveKey(shared);
        byte[] serverBlob = BuildServerBlob(bPub);
        return new HandshakeResult(serverBlob, key);
    }

    public static byte[] BuildServerBlob(BigInteger bPub)
    {
        // blob = base64(LE32(128) || LE(B) padded with zeros to exactly 128 bytes)
        byte[] be = ToFixedBigEndian(bPub, 128);
        byte[] envelope = new byte[4 + 128];
        BinaryPrimitives.WriteUInt32LittleEndian(envelope, 128u);
        for (int i = 0; i < 128; i++)
        {
            envelope[4 + i] = be[127 - i];
        }

        return Encoding.ASCII.GetBytes(Convert.ToBase64String(envelope));
    }

    public static byte[] DeriveKey(BigInteger shared)
    {
        // Client KDF: BN_bn2bin(S) -> reverse to LE -> pad to multiple of 4 ->
        // strip leading zero bytes while length > 4 -> parity split from end into two
        // SHA-256 hashes H1/H2 -> key[2i] = H1[i], key[2i+1] = H2[i].
        byte[] beMinimal = ToBigEndianMinimal(shared);
        byte[] le = beMinimal.AsSpan().ToArray();
        Array.Reverse(le);

        int paddedLength = (le.Length + 3) & ~3;
        byte[] buffer = new byte[paddedLength];
        le.CopyTo(buffer, 0);

        // Client loop (0x3f6b0c0): compares *ptr with 0 and exits when equal, so it advances
        // past non-zero bytes until it finds a zero byte or only 4 bytes remain.
        int start = 0;
        int m = paddedLength;
        while (m > 4 && buffer[start] != 0)
        {
            start++;
            m--;
        }

        int count = m / 2;
        byte[] h1Input = new byte[count];
        byte[] h2Input = new byte[count];
        for (int k = 0; k < count; k++)
        {
            h1Input[k] = buffer[start + m - 1 - (2 * k)];
            h2Input[k] = buffer[start + m - 2 - (2 * k)];
        }

        byte[] h1 = SHA256.HashData(h1Input);
        byte[] h2 = SHA256.HashData(h2Input);
        byte[] key = new byte[64];
        for (int i = 0; i < 32; i++)
        {
            key[2 * i] = h1[i];
            key[2 * i + 1] = h2[i];
        }

        return key;
    }

    private static byte[] SerializeLittlePadded4(BigInteger value)
    {
        byte[] be = ToBigEndianMinimal(value);
        byte[] le = be.AsSpan().ToArray();
        Array.Reverse(le);
        int padded = (le.Length + 3) & ~3;
        if (padded == le.Length)
        {
            return le;
        }

        byte[] result = new byte[padded];
        le.CopyTo(result, 0);
        return result;
    }

    private static byte[] SwapEachDword(ReadOnlySpan<byte> input)
    {
        byte[] output = input.ToArray();
        for (int i = 0; i + 3 < output.Length; i += 4)
        {
            (output[i], output[i + 3]) = (output[i + 3], output[i]);
            (output[i + 1], output[i + 2]) = (output[i + 2], output[i + 1]);
        }

        return output;
    }

    private static byte[] ToBigEndianMinimal(BigInteger value)
    {
        if (value.IsZero)
        {
            return [];
        }

        return value.ToByteArray(isUnsigned: true, isBigEndian: true);
    }

    private static byte[] ToFixedBigEndian(BigInteger value, int length)
    {
        byte[] minimal = ToBigEndianMinimal(value);
        if (minimal.Length > length)
        {
            throw new CryptographicException($"Integer is too large for {length} bytes.");
        }

        if (minimal.Length == length)
        {
            return minimal;
        }

        byte[] result = new byte[length];
        minimal.CopyTo(result, length - minimal.Length);
        return result;
    }

    private static BigInteger ParseBigEndian(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            return BigInteger.Zero;
        }

        return new BigInteger(bytes, isUnsigned: true, isBigEndian: true);
    }
}
