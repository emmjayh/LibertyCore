namespace LibertyCore.Shared.Packets;

/// <summary>
/// Stateful, length-preserving stream cipher for post-handshake port 11000 <c>[C2S]</c> payloads.
/// Every non-empty inbound frame after <c>0x12347F78</c> must advance <see cref="DecryptInPlace"/>
/// in exact wire order so the keystream stays synchronized across all opcodes.
/// </summary>
/// <remarks>
/// TODO: Unverified wire field — live <c>TL.exe</c> derives the symmetric RX keystream from the
/// <c>0x12347F78</c>/<c>0x12347F6F</c> 128-byte key exchange via an unrecovered KDF. Until that
/// KDF is captured from <c>TL.exe</c>, live sessions leave <c>RxCipher = null</c> and fall back
/// to length heuristics when a frame is not valid plaintext protobuf.
/// </remarks>
public interface IWorldStreamCipher
{
    /// <summary>
    /// Decrypts <paramref name="payload"/> in place and advances the internal keystream state.
    /// Receives the wire <paramref name="opcode"/> and 1-based post-handshake <paramref name="packetSequence"/>
    /// so both continuous stream ciphers and per-packet/opcode-keyed ciphers are supported.
    /// </summary>
    void DecryptInPlace(uint opcode, uint packetSequence, Span<byte> payload);
}

/// <summary>
/// Deterministic RC4-style / ARCFOUR stream cipher implementation for testing synchronized
/// multi-frame RX decryption and plugging in symmetric keystreams once derived.
/// </summary>
public sealed class Arc4WorldStreamCipher : IWorldStreamCipher
{
    private readonly byte[] _s = new byte[256];
    private int _i;
    private int _j;

    public Arc4WorldStreamCipher(ReadOnlySpan<byte> key)
    {
        if (key.IsEmpty)
        {
            throw new ArgumentException("Stream cipher key must not be empty.", nameof(key));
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
    }

    public void DecryptInPlace(uint opcode, uint packetSequence, Span<byte> payload)
    {
        _ = opcode;
        _ = packetSequence;
        for (int k = 0; k < payload.Length; k++)
        {
            _i = (_i + 1) & 0xFF;
            _j = (_j + _s[_i]) & 0xFF;
            (_s[_i], _s[_j]) = (_s[_j], _s[_i]);
            byte ks = _s[(_s[_i] + _s[_j]) & 0xFF];
            payload[k] ^= ks;
        }
    }
}
