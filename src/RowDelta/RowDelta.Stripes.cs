using System;
using System.Buffers;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace RowDeltaCodec;

public static unsafe partial class RowDelta
{
    #region 私有函数

    private static int EncodeStripe(byte* image, int stride, byte* start, Layout layout, int index,
        byte threshold, int capacity, StripeTail[]? tails = null)
    {
        int first = index * StripeRows;
        int rows = Math.Min(StripeRows, layout.Height - first);
        byte* src = image + (long)first * stride;
        if (capacity < layout.RowBytes + Padding)
            ThrowBufferTooSmall();
        byte* p = start + layout.RowBytes;
        byte* end = start + capacity - Padding;
        Buffer.MemoryCopy(src, start, layout.RowBytes, layout.RowBytes);

        // Only bounded-error prediction needs a reconstructed row. Lossless prediction reads the source directly.
        // 微损预测只保存一行。无损路径直接取原图上一行。
        byte[]? rented = threshold == 0 || rows == 1 ? null : ArrayPool<byte>.Shared.Rent(layout.RowBytes);
        try
        {
            fixed (byte* state = rented)
            {
                if (state != null)
                    Buffer.MemoryCopy(src, state, layout.RowBytes, layout.RowBytes);
                for (int y = 1; y < rows; y++)
                {
                    byte* prev = state == null ? src : state;
                    src += stride;
                    // One check per row keeps bounds checks out of the SIMD block loops.
                    // 每行检查一次余量，避免在 SIMD 块循环内反复判断容量。
                    if (end - p >= layout.MaxRow)
                        p = EncodeRow(src, prev, p, layout.RowBytes, threshold);
                    else if (tails == null)
                        p = EncodeBoundedRow(src, prev, p, end, layout.RowBytes, threshold);
                    else
                        return EncodeTail(src, stride, state, layout, rows - y, threshold, (int)(p - start), ref tails[index]);
                }
            }
        }
        finally
        {
            if (rented != null)
                ArrayPool<byte>.Shared.Return(rented);
        }

        // Reserve eight bytes for the final unaligned 64-bit access and include them in the stripe length.
        // 位打包内核按 64 位读写，余量属于当前条带且计入长度。
        new Span<byte>(p, Padding).Clear();
        return (int)(p - start) + Padding;
    }

    private static void DecodeStripe(byte* image, int stride, byte* buffer, Layout layout, int index, byte threshold)
    {
        int first = index * StripeRows;
        int rows = Math.Min(StripeRows, layout.Height - first);
        byte* dst = image + (long)first * stride;
        byte* entry = buffer + HeaderSize + index * 4;
        byte* p = buffer + (index == 0 ? layout.Start : ReadInt(entry - 4));
        byte* end = buffer + ReadInt(entry) - Padding;
        Buffer.MemoryCopy(p, dst, layout.RowBytes, layout.RowBytes);
        p += layout.RowBytes;
        for (int y = 1; y < rows; y++)
        {
            p = DecodeRow(p, end, dst + stride, dst, layout.RowBytes, threshold);
            dst += stride;
        }
        if (p != end || Unsafe.ReadUnaligned<ulong>(end) != 0)
            throw new InvalidDataException("Unexpected stripe data.");
    }

    private static byte* EncodeRow(byte* src, byte* prev, byte* p, int length, byte threshold)
    {
        int i = 0;
        if (Avx2.IsSupported && Bmi2.X64.IsSupported)
        {
            // Predict two blocks together, then encode them separately to preserve the RDL1 layout.
            // 512 位预测覆盖两个原有块，分别编码以保持 RDL1 帧格式不变。
            if (Avx512BW.IsSupported)
            {
                for (; i <= length - 2 * BlockSize; i += 2 * BlockSize)
                {
                    var pair = Predict512(src + i, prev + i, threshold);
                    p = WriteVector(p, pair.GetLower(), threshold != 0);
                    p = WriteVector(p, pair.GetUpper(), threshold != 0);
                }
            }
            for (; i <= length - BlockSize; i += BlockSize)
            {
                var z = Predict(src + i, prev + i, threshold);
                p = WriteVector(p, z, threshold != 0);
            }
        }

        // Zero-pad the final block logically without reading beyond the row.
        // 行尾仅处理有效字节，逻辑上将最后一个块补零到 32 字节。
        while (i < length)
        {
            int count = Math.Min(BlockSize, length - i);
            p = WriteScalar(src + i, prev + i, p, count, threshold);
            i += count;
        }
        return p;
    }

    private static byte* DecodeRow(byte* p, byte* end, byte* dst, byte* prev, int length, byte threshold)
    {
        int i = 0;
        if (Avx2.IsSupported && Bmi2.X64.IsSupported)
        {
            // Adjacent blocks can use different widths and bitmaps. Validate and unpack both before reconstruction.
            // 相邻两块的位宽和位图可以不同，先独立校验和解包，再一起还原。
            if (Avx512BW.IsSupported)
            {
                for (; i <= length - 2 * BlockSize; i += 2 * BlockSize)
                {
                    var low = ReadVectorBlock(ref p, end, threshold);
                    var high = ReadVectorBlock(ref p, end, threshold);
                    Restore512(Vector512.Create(low, high), prev + i, dst + i, threshold);
                }
            }
            for (; i <= length - BlockSize; i += BlockSize)
            {
                var z = ReadVectorBlock(ref p, end, threshold);
                Restore(z, prev + i, dst + i, threshold);
            }
        }

        while (i < length)
        {
            int count = Math.Min(BlockSize, length - i);
            p = ReadBlock(p, end, threshold, out int bits, out uint flags, out byte* payload);
            ReadScalar(payload, bits, flags, prev + i, dst + i, count, threshold);
            i += count;
        }
        return p;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> ReadVectorBlock(ref byte* p, byte* end, byte threshold)
    {
        p = ReadBlock(p, end, threshold, out int bits, out uint flags, out byte* payload);
        return ReadVector(payload, bits, flags);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte* ReadBlock(byte* p, byte* end, byte threshold, out int bits, out uint flags, out byte* payload)
    {
        if (p >= end)
            throw new InvalidDataException("Missing block.");
        // The low nibble gives the bit width. Bit 4 marks a 32-bit presence bitmap.
        // 低四位表示位宽，第 4 位标记是否带有 32 位非零位置表。
        int code = *p++;
        bits = code & 15;
        flags = uint.MaxValue;
        int length = bits * 4;
        if (code > 8)
        {
            if (threshold == 0 || code < 18 || code > 24 || end - p < 4)
                throw new InvalidDataException("Invalid block header.");
            flags = unchecked((uint)ReadInt(p));
            p += 4;
            length = (System.Numerics.BitOperations.PopCount(flags) * bits + 7) / 8;
        }
        if (end - p < length)
            throw new InvalidDataException("Truncated block.");
        payload = p;
        return p + length;
    }

    #endregion
}
