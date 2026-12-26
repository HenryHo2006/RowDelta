using System;
using System.Numerics;

namespace RowDeltaCodec;

public static unsafe partial class RowDelta
{
    #region 私有函数

    // Use a bitmap only when omitting zeros saves more than the 32 bits it costs.
    // 仅当略去零值省下的位数超过位图本身时才写位图。
    private static bool UseBitmap(int width, uint flags)
    {
        int zeros = BlockSize - BitOperations.PopCount(flags);
        return zeros * width > 32;
    }

    private static byte* WriteScalar(byte* src, byte* prev, byte* p, int count, byte threshold)
    {
        byte* values = stackalloc byte[BlockSize];
        uint flags = 0;
        uint combined = 0;
        for (int i = 0; i < count; i++)
        {
            int delta = src[i] - prev[i];
            if (threshold != 0)
            {
                if (Math.Abs(delta) <= threshold)
                    delta = 0;
                else
                {
                    prev[i] = src[i];
                    delta += delta > 0 ? -threshold : threshold;
                }
            }
            // Wrap the difference to a signed byte before applying ZigZag.
            // 先按模 256 表示差值，再做 ZigZag 映射。
            int signed = unchecked((sbyte)delta);
            byte z = (byte)((signed << 1) ^ (signed >> 31));
            values[i] = z;
            combined |= z;
            if (z != 0)
                flags |= 1u << i;
        }

        int width = 32 - BitOperations.LeadingZeroCount(combined);
        bool sparse = threshold != 0 && UseBitmap(width, flags);
        *p++ = (byte)(width | (sparse ? 16 : 0));
        if (sparse)
        {
            WriteInt(p, unchecked((int)flags));
            p += 4;
        }
        return PackScalar(values, count, p, width, sparse);
    }

    private static byte* PackScalar(byte* values, int count, byte* p, int width, bool sparse)
    {
        int bits = 0;
        int accumulator = 0;
        byte* start = p;
        for (int i = 0; i < count; i++)
        {
            if (sparse && values[i] == 0)
                continue;
            accumulator |= values[i] << bits;
            bits += width;
            if (bits >= 8)
            {
                *p++ = unchecked((byte)accumulator);
                accumulator >>= 8;
                bits -= 8;
            }
        }
        if (bits != 0)
            *p++ = (byte)accumulator;
        if (!sparse)
        {
            byte* end = start + width * 4;
            new Span<byte>(p, (int)(end - p)).Clear();
            p = end;
        }
        return p;
    }

    private static void ReadScalar(byte* p, int width, uint flags, byte* prev, byte* dst, int count, byte threshold)
    {
        int offset = 0;
        int mask = (1 << width) - 1;
        for (int i = 0; i < count; i++)
        {
            int z = 0;
            if ((flags & (1u << i)) != 0)
            {
                byte* pos = p + (offset >> 3);
                z = ((pos[0] | (pos[1] << 8)) >> (offset & 7)) & mask;
                offset += width;
            }
            int delta = (z >> 1) ^ -(z & 1);
            int mid = (prev[i] + delta) & 255;
            if (mid != prev[i])
                mid += mid > prev[i] ? threshold : -threshold;
            dst[i] = unchecked((byte)mid);
        }
    }

    #endregion
}
