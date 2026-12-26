using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;

namespace RowDeltaCodec;

public static unsafe partial class RowDelta
{
    #region 常量和内部类型

    // Each parallel worker owns one slice. Only rows that might cross its end need temporary space.
    // 条带先写各自的区间，只有可能跨越区间边界的尾部行才需要暂存。
    private struct StripeTail
    {
        internal byte[]? Data;
        internal int Prefix;
        internal int Length;
        internal int Offset;
    }

    #endregion

    #region 私有函数

    [DoesNotReturn]
    private static void ThrowBufferTooSmall()
    {
        throw new ArgumentException("The encoded frame exceeds the destination capacity.", "buf_length");
    }

    // Stage small groups of whole blocks. Include space for the last unaligned store.
    // 整块分组暂存，为最后一次非对齐写入保留余量，复制时只取实际编码字节。
    private static byte* EncodeBoundedRow(byte* src, byte* prev, byte* p, byte* end, int length, byte threshold)
    {
        const int blocks = 32;
        byte* scratch = stackalloc byte[blocks * 33 + Padding];
        for (int i = 0; i < length;)
        {
            int bytes = Math.Min(length - i, blocks * BlockSize);
            int used = (int)(EncodeRow(src + i, prev + i, scratch, bytes, threshold) - scratch);
            if (used > end - p)
                ThrowBufferTooSmall();
            Buffer.MemoryCopy(scratch, p, used, used);
            p += used;
            i += bytes;
        }
        return p;
    }

    private static int EncodeTail(byte* src, int stride, byte* state, Layout layout, int rows,
        byte threshold, int prefix, ref StripeTail tail)
    {
        tail.Data = ArrayPool<byte>.Shared.Rent(rows * layout.MaxRow + Padding);
        tail.Prefix = prefix;
        fixed (byte* start = tail.Data)
        {
            byte* p = start;
            for (int i = 0; i < rows; i++)
            {
                byte* prev = state == null ? src - stride : state;
                p = EncodeRow(src, prev, p, layout.RowBytes, threshold);
                src += stride;
            }
            new Span<byte>(p, Padding).Clear();
            return prefix + (int)(p - start) + Padding;
        }
    }

    private static int EncodeBoundedParallel(byte* image, int stride, byte* buffer, int capacity,
        Layout layout, byte threshold, int threads)
    {
        // Reserve raw rows and padding, then share the remaining space by predicted row count.
        // 先预留各条带的原始首行和填充，再按差分行数分配剩余空间。
        int fixedSize = layout.RowBytes + Padding;
        int budget = (capacity - layout.Start - layout.Count * fixedSize) / (layout.Height - layout.Count);
        int step = fixedSize + (StripeRows - 1) * budget;
        var tails = new StripeTail[layout.Count];
        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Min(threads, layout.Count) };
        try
        {
            Parallel.For(0, layout.Count, options, i =>
            {
                int start = layout.Start + i * step;
                int available = i == layout.Count - 1 ? capacity - start : step;
                int length = EncodeStripe(image, stride, buffer + start, layout, i, threshold, available, tails);
                tails[i].Length = length;
                if (tails[i].Data == null)
                    tails[i].Prefix = length;
            });
            return MergeStripes(buffer, capacity, layout, step, tails);
        }
        finally
        {
            foreach (var tail in tails)
                if (tail.Data != null)
                    ArrayPool<byte>.Shared.Return(tail.Data);
        }
    }

    private static int MergeStripes(byte* buffer, int capacity, Layout layout, int step, StripeTail[] tails)
    {
        int end = layout.Start;
        for (int i = 0; i < tails.Length; i++)
        {
            tails[i].Offset = end;
            end += tails[i].Length;
            if (end > capacity)
                ThrowBufferTooSmall();
            WriteInt(buffer + HeaderSize + i * 4, end);
        }

        // Both source and destination ranges are ordered. Move left in ascending order and right
        // in descending order so no copy destroys an unread prefix. Fill gaps only afterwards.
        // 源区间和目标区间均按条带顺序排列。先正序左移，再逆序右移，最后填入暂存的尾部。
        for (int i = 0; i < tails.Length; i++)
        {
            int start = layout.Start + i * step;
            if (tails[i].Offset < start)
                MovePrefix(buffer, start, tails[i]);
        }
        for (int i = tails.Length - 1; i >= 0; i--)
        {
            int start = layout.Start + i * step;
            if (tails[i].Offset > start)
                MovePrefix(buffer, start, tails[i]);
        }
        foreach (var tail in tails)
        {
            if (tail.Data == null)
                continue;
            int bytes = tail.Length - tail.Prefix;
            tail.Data.AsSpan(0, bytes).CopyTo(new Span<byte>(buffer + tail.Offset + tail.Prefix, bytes));
        }
        return end;
    }

    private static void MovePrefix(byte* buffer, int start, in StripeTail tail)
    {
        var source = new ReadOnlySpan<byte>(buffer + start, tail.Prefix);
        source.CopyTo(new Span<byte>(buffer + tail.Offset, tail.Prefix));
    }

    #endregion
}
