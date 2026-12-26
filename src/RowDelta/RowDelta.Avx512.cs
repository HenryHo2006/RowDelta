using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace RowDeltaCodec;

public static unsafe partial class RowDelta
{
    #region 私有函数

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector512<byte> Predict512(byte* src, byte* prev, byte threshold)
    {
        var x = Vector512.Load(src);
        var prior = Vector512.Load(prev);
        var delta = x - prior;
        if (threshold != 0)
        {
            // Unsigned saturation keeps a transition between 0 and 255 from looking like a one-step change.
            // 先按无符号字节做饱和减法，避免跨越 0 和 255 时误判阈值。
            var limit = Vector512.Create(threshold);
            var up = Vector512.SubtractSaturate(Vector512.SubtractSaturate(x, prior), limit);
            var down = Vector512.SubtractSaturate(Vector512.SubtractSaturate(prior, x), limit);
            delta = up - down;
            var same = Vector512.Equals(delta, Vector512<byte>.Zero);
            Vector512.ConditionalSelect(same, prior, x).Store(prev);
        }
        var sign = Vector512.LessThan(delta.AsSByte(), Vector512<sbyte>.Zero);
        return (delta + delta) ^ sign.AsByte();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Restore512(Vector512<byte> z, byte* prev, byte* dst, byte threshold)
    {
        var prior = Vector512.Load(prev);
        // Clear bits shifted across byte boundaries before reversing ZigZag.
        // 按 16 位移位后清掉跨字节移入的高位，再反解 ZigZag。
        var half = (z.AsUInt16() >> 1).AsByte() & Vector512.Create((byte)127);
        var sign = Vector512<byte>.Zero - (z & Vector512.Create((byte)1));
        var mid = prior + (half ^ sign);
        if (threshold != 0)
        {
            var limit = Vector512.Create(threshold);
            var up = Vector512.GreaterThan(mid, prior) & limit;
            var down = Vector512.LessThan(mid, prior) & limit;
            mid = mid + up - down;
        }
        mid.Store(dst);
    }

    #endregion
}
