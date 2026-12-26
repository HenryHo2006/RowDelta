using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace RowDeltaCodec;

public static unsafe partial class RowDelta
{
    #region 常量和内部类型

    private const ulong Ones = 0x0101010101010101UL;

    // Initialize once on the first sparse SIMD block, without allocating per frame.
    // 首次处理稀疏 SIMD 块时初始化，两张表跨帧共享。
    private static class SparseTables
    {
        #region 成员变量和属性

        internal static readonly Vector128<byte>[] Gather = BuildGather();
        internal static readonly Vector256<byte>[] Shift = BuildShift();

        #endregion

        #region 私有函数

        private static Vector128<byte>[] BuildGather()
        {
            var table = new Vector128<byte>[1 << 16];
            byte* indices = stackalloc byte[16];
            for (int flags = 0; flags < table.Length; flags++)
            {
                // Visit set bits in source order. A high selector bit makes PSHUFB emit zero.
                // 按原始顺序收集非零位置，选择器最高位置一时输出零。
                int count = 0;
                for (uint bits = (uint)flags; bits != 0; bits &= bits - 1)
                    indices[count++] = (byte)BitOperations.TrailingZeroCount(bits);
                while (count < 16)
                    indices[count++] = 0x80;
                table[flags] = Vector128.Load(indices);
            }
            return table;
        }

        private static Vector256<byte>[] BuildShift()
        {
            var table = new Vector256<byte>[17];
            byte* indices = stackalloc byte[32];
            for (int count = 0; count <= 16; count++)
            {
                // Both lanes contain the upper half. Select its bytes starting after the lower half.
                // 两个通道都放高半块的副本，从低半块有效数据末尾开始选取。
                for (int i = 0; i < 32; i++)
                    indices[i] = (byte)(i >= count && i < count + 16 ? i - count : 0x80);
                table[count] = Vector256.Load(indices);
            }
            return table;
        }

        #endregion
    }

    #endregion

    #region 私有函数

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Predict(byte* src, byte* prev, byte threshold)
    {
        var x = Avx.LoadVector256(src);
        var prior = Avx.LoadVector256(prev);
        var d = Avx2.Subtract(x, prior);
        if (threshold != 0)
        {
            // Compare unsigned magnitudes, then close the gap left by discarded differences.
            // 在无符号域判断阈值。非零差值向零平移，跳过不会出现的幅值。
            var limit = Vector256.Create(threshold);
            var up = Avx2.SubtractSaturate(Avx2.SubtractSaturate(x, prior), limit);
            var down = Avx2.SubtractSaturate(Avx2.SubtractSaturate(prior, x), limit);
            d = Avx2.Subtract(up, down);
            var same = Avx2.CompareEqual(d, Vector256<byte>.Zero);
            Avx.Store(prev, Avx2.BlendVariable(x, prior, same));
        }
        var sign = Avx2.CompareGreaterThan(Vector256<sbyte>.Zero, d.AsSByte());
        return Avx2.Xor(Avx2.Add(d, d), sign.AsByte());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Restore(Vector256<byte> z, byte* prev, byte* dst, byte threshold)
    {
        var prior = Avx.LoadVector256(prev);
        var half = Avx2.And(Avx2.ShiftRightLogical(z.AsUInt16(), 1).AsByte(), Vector256.Create((byte)127));
        var sign = Avx2.Subtract(Vector256<byte>.Zero, Avx2.And(z, Vector256.Create((byte)1)));
        var mid = Avx2.Add(prior, Avx2.Xor(half, sign));
        if (threshold != 0)
        {
            // The intermediate value lies between the prediction and the original, so it reveals the direction.
            // 中间值位于预测值与原值之间，按大小关系确定还原方向。
            var limit = Vector256.Create(threshold);
            var positive = Avx2.CompareEqual(Avx2.Max(mid, prior), mid);
            var offset = Avx2.BlendVariable(Avx2.Subtract(Vector256<byte>.Zero, limit), limit, positive);
            var zero = Avx2.CompareEqual(z, Vector256<byte>.Zero);
            mid = Avx2.Add(mid, Avx2.AndNot(zero, offset));
        }
        Avx.Store(dst, mid);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Width(Vector256<byte> z)
    {
        var v = Sse2.Or(z.GetLower(), z.GetUpper());
        v = Sse2.Or(v, Sse2.ShiftRightLogical128BitLane(v, 8));
        v = Sse2.Or(v, Sse2.ShiftRightLogical128BitLane(v, 4));
        uint word = v.AsUInt32().ToScalar();
        word |= word >> 16;
        word |= word >> 8;
        return 32 - BitOperations.LeadingZeroCount(word & 255);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte* WriteVector(byte* p, Vector256<byte> z, bool allowSparse)
    {
        int n = Width(z);
        *p++ = (byte)n;
        if (n == 0)
            return p;
        ulong mask = ((1UL << n) - 1) * Ones;
        if (allowSparse)
        {
            var zero = Avx2.CompareEqual(z, Vector256<byte>.Zero);
            uint flags = unchecked((uint)~Avx2.MoveMask(zero));
            if (UseBitmap(n, flags))
            {
                p[-1] |= 16;
                WriteInt(p, unchecked((int)flags));
                var packed = CompactSparse(z, flags);
                PackWords(p + 4, packed.AsUInt64(), n, mask);
                return p + 4 + ((BitOperations.PopCount(flags) * n + 7) >> 3);
            }
        }

        PackWords(p, z.AsUInt64(), n, mask);
        return p + 4 * n;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> CompactSparse(Vector256<byte> z, uint flags)
    {
        // Preserve the RDL1 order across the lane boundary, with zeros after the last value.
        // 高低两半分别去零再拼接，保持 RDL1 顺序并将尾部补零。
        int low = (int)(flags & 0xFFFF);
        int high = (int)(flags >> 16);
        var first = Ssse3.Shuffle(z.GetLower(), SparseTables.Gather[low]);
        var second = Ssse3.Shuffle(z.GetUpper(), SparseTables.Gather[high]);
        var shift = SparseTables.Shift[BitOperations.PopCount((uint)low)];
        var tail = Avx2.Shuffle(Vector256.Create(second, second), shift);
        return Avx2.Or(first.ToVector256(), tail);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PackWords(byte* p, Vector256<ulong> words, int n, ulong mask)
    {
        // Even with a bitmap the last store ends at most 37 bytes from the block start.
        // 含位图最多写入 1 + 4 + 3×8 + 8 = 37 字节，行缓冲区已按每块 33 字节加行尾 8 字节预留。
        // Only the actual payload advances the cursor. Later blocks overwrite surplus zeros.
        // 仅按有效长度推进指针，后续块会覆盖多写的零。
        Unsafe.WriteUnaligned(p, Bmi2.X64.ParallelBitExtract(words.GetElement(0), mask));
        Unsafe.WriteUnaligned(p + n, Bmi2.X64.ParallelBitExtract(words.GetElement(1), mask));
        Unsafe.WriteUnaligned(p + 2 * n, Bmi2.X64.ParallelBitExtract(words.GetElement(2), mask));
        Unsafe.WriteUnaligned(p + 3 * n, Bmi2.X64.ParallelBitExtract(words.GetElement(3), mask));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> ReadVector(byte* p, int n, uint flags)
    {
        if (n == 0)
            return Vector256<byte>.Zero;
        ulong mask = ((1UL << n) - 1) * Ones;
        if (flags != uint.MaxValue)
            return UnpackSparse(p, flags, mask);

        return Vector256.Create(
            Bmi2.X64.ParallelBitDeposit(Unsafe.ReadUnaligned<ulong>(p), mask),
            Bmi2.X64.ParallelBitDeposit(Unsafe.ReadUnaligned<ulong>(p + n), mask),
            Bmi2.X64.ParallelBitDeposit(Unsafe.ReadUnaligned<ulong>(p + 2 * n), mask),
            Bmi2.X64.ParallelBitDeposit(Unsafe.ReadUnaligned<ulong>(p + 3 * n), mask)).AsByte();
    }

    private static Vector256<byte> UnpackSparse(byte* p, uint flags, ulong mask)
    {
        // Expand the four bitmap bytes into one PDEP mask per group of eight channels.
        // 将四个位置字节扩展为 32 个通道的 PDEP 掩码。
        var order = Vector256.Create(0UL, Ones, Ones * 2, Ones * 3).AsByte();
        var map = Avx2.Shuffle(Vector256.Create(flags).AsByte(), order);
        var selected = Avx2.And(map, Vector256.Create(0x8040201008040201UL).AsByte());
        var empty = Avx2.CompareEqual(selected, Vector256<byte>.Zero);
        var masks = Avx2.AndNot(empty, Vector256.Create(mask).AsByte()).AsUInt64();
        int offset = 0;
        ulong* result = stackalloc ulong[4];
        for (int j = 0; j < 4; j++)
        {
            ulong m = masks.GetElement(j);
            ulong value = Unsafe.ReadUnaligned<ulong>(p + (offset >> 3));
            result[j] = Bmi2.X64.ParallelBitDeposit(value >> (offset & 7), m);
            offset += BitOperations.PopCount(m);
        }
        return Avx.LoadVector256((byte*)result);
    }

    #endregion
}
