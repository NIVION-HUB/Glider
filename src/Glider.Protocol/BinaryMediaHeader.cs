using System.Buffers.Binary;

namespace Glider.Protocol;

public enum MediaKind : byte
{
    ScreenFrame = 1,
    AudioIn = 2,
    VoiceOut = 3
}

/// <summary>
/// Protocol v1 13-byte big-endian binary media header (&gt;BdI):
/// byte[0] = kind (uint8), bytes[1..9] = ts (float64 BE), bytes[9..13] = seq (uint32 BE).
/// </summary>
public readonly record struct BinaryMediaHeader(MediaKind Kind, double TimestampSeconds, uint Sequence)
{
    public const int Size = 13;

    public byte[] Pack()
    {
        var buffer = new byte[Size];
        Write(buffer);
        return buffer;
    }

    public void Write(Span<byte> destination)
    {
        if (destination.Length < Size)
        {
            throw new ArgumentException($"Destination span must be at least {Size} bytes.", nameof(destination));
        }

        destination[0] = (byte)Kind;
        BinaryPrimitives.WriteDoubleBigEndian(destination.Slice(1, 8), TimestampSeconds);
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(9, 4), Sequence);
    }

    public static byte[] PackFrame(MediaKind kind, double timestampSeconds, uint sequence, ReadOnlySpan<byte> payload)
    {
        if (!double.IsFinite(timestampSeconds) || timestampSeconds < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(timestampSeconds), "Timestamp must be finite and non-negative.");
        }

        var packet = new byte[Size + payload.Length];
        new BinaryMediaHeader(kind, timestampSeconds, sequence).Write(packet.AsSpan(0, Size));
        payload.CopyTo(packet.AsSpan(Size));
        return packet;
    }

    public static bool TryParse(ReadOnlySpan<byte> source, out BinaryMediaHeader header)
    {
        if (source.Length < Size)
        {
            header = default;
            return false;
        }

        var rawKind = source[0];
        if (!Enum.IsDefined(typeof(MediaKind), rawKind))
        {
            header = default;
            return false;
        }

        var ts = BinaryPrimitives.ReadDoubleBigEndian(source.Slice(1, 8));
        if (!double.IsFinite(ts) || ts < 0)
        {
            header = default;
            return false;
        }

        var seq = BinaryPrimitives.ReadUInt32BigEndian(source.Slice(9, 4));
        header = new BinaryMediaHeader((MediaKind)rawKind, ts, seq);
        return true;
    }
}
