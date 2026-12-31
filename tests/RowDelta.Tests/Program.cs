using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;
using RowDeltaCodec;

internal static unsafe class Program
{
    #region 私有函数

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static int BytesPerRow(int width, ImageType type)
    {
        return type == ImageType.Mono ? width : width * 3;
    }

    private static void CheckImage(byte* src, byte* dst, int stride, int width, int height, ImageType type, byte threshold)
    {
        int bytes = BytesPerRow(width, type);
        // Check each channel against the prediction rule as well as the absolute error limit.
        // 独立计算预测值，同时确认每个通道的绝对误差不超过阈值。
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < bytes; x++)
            {
                int value = src[x];
                int prior = y % 256 == 0 ? value : (dst - stride)[x];
                int expected = Math.Abs(prior - value) <= threshold ? prior : value;
                if (dst[x] != expected || Math.Abs(value - dst[x]) > threshold)
                    throw new InvalidDataException($"Mismatch at row {y}, byte {x}, threshold {threshold}.");
            }
            for (int x = bytes; x < Math.Abs(stride); x++)
                Check(dst[x] == 173, "Stride padding overwritten.");
            src += stride;
            dst += stride;
        }
    }

    private static void RoundTrip(int width, int height, int stride, ImageType type, byte threshold, IncrementalHash hash)
    {
        int size = Math.Abs(stride) * height;
        int max = RowDelta.GetMaxEncodedSize(width, height, type);
        byte[] src = new byte[size], dst = new byte[size], frame = new byte[max + 2], other = new byte[max];
        var rng = new Random(101 + width);
        rng.NextBytes(src);
        Array.Fill(dst, (byte)173);
        frame[0] = frame[max + 1] = 99;
        // Mix gradients, sparse noise, constant blocks and random texture.
        // 混合渐变、稀疏噪声、整块相等和随机纹理。
        for (int i = Math.Abs(stride); i < size; i++)
        {
            if (i % 173 < 128)
                src[i] = unchecked((byte)(src[i - Math.Abs(stride)] + rng.Next(-3, 4)));
            if (i % 173 < 80)
                src[i] = 20;
        }

        int offset = stride < 0 ? size + stride : 0;
        fixed (byte* a = &src[offset], b = &dst[offset], p = &frame[1], q = other)
        {
            int n = RowDelta.Encode(a, stride, p, max, width, height, type, threshold);
            int m = RowDelta.Encode(a, stride, q, max, width, height, type, threshold, 4);
            CheckHeader(new ReadOnlySpan<byte>(p, n), width, height, type, threshold);
            Check(n == m && n <= max && frame[0] == 99 && frame[max + 1] == 99, "Frame boundary.");
            Check(new Span<byte>(p, n).SequenceEqual(new Span<byte>(q, n)), "Thread-dependent encoding.");
            hash.AppendData(frame, 1, n);
            RowDelta.Decode(p, n, b, stride, width, height, type, 3);
            CheckImage(a, b, stride, width, height, type, threshold);
        }
    }

    // Compare the header with literal bytes so the documented layout cannot drift.
    // 直接按字节核对文件头，确保与 README 中的结构体定义一致。
    private static void CheckHeader(ReadOnlySpan<byte> frame, int width, int height, ImageType type, byte threshold)
    {
        byte[] expected =
        {
            0x52, 0x44, 0x4C, 0x31,
            (byte)width, (byte)(width >> 8), (byte)(width >> 16), (byte)(width >> 24),
            (byte)height, (byte)(height >> 8), (byte)(height >> 16), (byte)(height >> 24),
            threshold, (byte)(type == ImageType.Mono ? 1 : 0), 0, 0
        };
        Check(frame[..16].SequenceEqual(expected), "Unexpected header bytes.");
    }

    // The codec predicts bytes, so a mono row and a color row with equal bytes share one payload.
    // 编码按字节预测，字节数相同的灰度行和彩色行应产生相同的数据区。
    private static void MonoMatchesColor()
    {
        const int width = 67, height = 513, stride = width * 3;
        byte[] src = new byte[stride * height];
        new Random(7).NextBytes(src);
        for (int i = stride; i < src.Length; i++)
            if (i % 97 < 70)
                src[i] = src[i - stride];
        byte[] color = new byte[RowDelta.GetMaxEncodedSize(width, height, ImageType.Color)];
        byte[] mono = new byte[RowDelta.GetMaxEncodedSize(stride, height, ImageType.Mono)];
        Check(color.Length == mono.Length, "Capacity differs for equal row bytes.");
        fixed (byte* a = src, p = color, q = mono)
        {
            for (byte t = 0; t <= 8; t++)
            {
                int n = RowDelta.Encode(a, stride, p, color.Length, width, height, ImageType.Color, t);
                int m = RowDelta.Encode(a, stride, q, mono.Length, stride, height, ImageType.Mono, t);
                Check(color.AsSpan(16, n - 16).SequenceEqual(mono.AsSpan(16, m - 16)), "Mono payload differs.");
            }
        }
    }

    private static void ExpectInvalid(byte[] frame, int length, int width, int height, ImageType type, string field)
    {
        // Provide enough room for either type so only the header check can reject the call.
        // 按两种类型中较大的尺寸分配，确保错误来自文件头校验。
        int stride = width * 3;
        byte[] image = new byte[stride * height];
        fixed (byte* p = frame, a = image)
        {
            try
            {
                RowDelta.Decode(p, length, a, stride, width, height, type);
            }
            catch (InvalidDataException e) when (e.Message.Contains(field))
            {
                Check(!image.AsSpan().ContainsAnyExcept((byte)0), "Output written before header validation.");
                return;
            }
        }
        throw new InvalidOperationException("Header mismatch accepted: " + field);
    }

    private static void BadHeaders()
    {
        const int w = 40, h = 300;
        foreach (var type in new[] { ImageType.Color, ImageType.Mono })
        {
            var other = type == ImageType.Mono ? ImageType.Color : ImageType.Mono;
            int stride = BytesPerRow(w, type);
            byte[] src = new byte[stride * h], frame = new byte[RowDelta.GetMaxEncodedSize(w, h, type)];
            new Random(5).NextBytes(src);
            int n;
            fixed (byte* a = src, p = frame)
                n = RowDelta.Encode(a, stride, p, frame.Length, w, h, type);

            ExpectInvalid(frame, 15, w, h, type, "Truncated");
            ExpectInvalid(frame, n - 1, w, h, type, "length");
            ExpectInvalid(frame, n, w + 1, h, type, "Width");
            ExpectInvalid(frame, n, w, h + 1, type, "Height");
            ExpectInvalid(frame, n, w, h, other, "Image type");
            foreach (var (index, value, field) in new[]
            {
                (0, 0, "signature"), (12, 9, "error limit"), (13, 2, "Image type"),
                (14, 1, "Reserved"), (15, 1, "Reserved")
            })
            {
                byte[] bad = (byte[])frame.Clone();
                bad[index] = (byte)value;
                ExpectInvalid(bad, n, w, h, type, field);
            }
        }
    }

    private static void AllPairs()
    {
        // Two rows cover all 65,536 byte pairs, including jumps between 0 and 255.
        // 两行覆盖全部 65536 对输入，包括 0 和 255 之间的跳变。
        const int width = 21846, stride = width * 3;
        byte[] src = new byte[stride * 2], dst = new byte[src.Length];
        byte[] frame = new byte[RowDelta.GetMaxEncodedSize(width, 2, ImageType.Color)];
        for (int i = 0; i < 65536; i++)
        {
            src[i] = (byte)(i >> 8);
            src[i + stride] = (byte)i;
        }
        fixed (byte* a = src, b = dst, p = frame)
        {
            for (byte t = 0; t <= 8; t++)
            {
                int n = RowDelta.Encode(a, stride, p, frame.Length, width, 2, ImageType.Color, t);
                RowDelta.Decode(p, n, b, stride, width, 2, ImageType.Color);
                CheckImage(a, b, stride, width, 2, ImageType.Color, t);
            }
        }
    }

    // Exercise both halves of the 512-bit vector even when the runtime emulates the operations.
    // 即使当前 CPU 不支持 AVX-512，也通过 Vector512 的软件实现验证两个半块的运算。
    private static void CheckVector512()
    {
        byte* src = stackalloc byte[64];
        byte* state = stackalloc byte[64];
        byte* prev = stackalloc byte[64];
        byte* dst = stackalloc byte[64];
        for (byte t = 0; t <= 8; t++)
        {
            for (int pair = 0; pair < 65536; pair += 64)
            {
                for (int i = 0; i < 64; i++)
                {
                    prev[i] = state[i] = (byte)((pair + i) >> 8);
                    src[i] = (byte)(pair + i);
                }
                var z = RowDelta.Predict512(src, state, t);
                RowDelta.Restore512(z, prev, dst, t);
                for (int i = 0; i < 64; i++)
                {
                    int expected = Math.Abs(src[i] - prev[i]) <= t ? prev[i] : src[i];
                    Check(dst[i] == expected, "Vector512 reconstruction mismatch.");
                    Check(state[i] == (t == 0 ? prev[i] : expected), "Vector512 predictor state mismatch.");
                }
            }
        }
    }

    // Give the encoder a slice between sentinels and check both sides even after a failed call.
    // 在缓冲区两端放置哨兵，容量不足抛异常后也要检查边界。
    private static void CheckCapacity(byte[] src, int width, int height, int stride, ImageType type, byte t, int threads,
        ReadOnlySpan<byte> expected, int capacity)
    {
        const int guard = 64;
        byte[] storage = new byte[Math.Max(expected.Length, capacity) + 2 * guard];
        Array.Fill(storage, (byte)0xA5);
        fixed (byte* a = &src[stride < 0 ? (height - 1) * -stride : 0], p = &storage[guard])
        {
            try
            {
                int used = RowDelta.Encode(a, stride, p, capacity, width, height, type, t, threads);
                Check(used <= capacity && used == expected.Length, "Incorrect frame length.");
                Check(new ReadOnlySpan<byte>(p, used).SequenceEqual(expected), "Capacity changed encoded bytes.");
            }
            catch (ArgumentException e) when (e.ParamName == "buf_length" && capacity < expected.Length)
            {
                // A failed call may leave partial data within the supplied slice.
                // 失败时允许缓冲区内保留部分编码数据。
            }
        }
        Check(!storage.AsSpan(0, guard).ContainsAnyExcept((byte)0xA5), "Write before destination.");
        Check(!storage.AsSpan(guard + capacity).ContainsAnyExcept((byte)0xA5), "Write past buf_length.");
    }

    private static void CheckSizes(int width, int height, int stride, ImageType type, byte t, bool uniform = false)
    {
        int capacity = RowDelta.GetMaxEncodedSize(width, height, type);
        byte[] src = new byte[Math.Abs(stride) * height], frame = new byte[capacity];
        if (!uniform)
        {
            // Vary entropy across stripes to force prefix moves in both directions.
            // 交替安排高低熵条带，覆盖条带前缀向左和向右移动的情况。
            var rng = new Random(width + height);
            for (int y = 0; y < height; y++)
                if ((y / 256) % 4 is 0 or 3 || y % 113 == 0)
                    rng.NextBytes(src.AsSpan(y * Math.Abs(stride), BytesPerRow(width, type)));
        }
        int used;
        fixed (byte* a = &src[stride < 0 ? (height - 1) * -stride : 0], p = frame)
            used = RowDelta.Encode(a, stride, p, capacity, width, height, type, t);

        int[] sizes = { 0, 15, 16, 19, used / 2, used - 1, used, used + 1, (used + capacity) / 2, capacity - 1, capacity };
        foreach (int threads in new[] { 1, 4 })
        {
            foreach (int size in sizes)
                CheckCapacity(src, width, height, stride, type, t, threads, frame.AsSpan(0, used), size);
        }
    }

    private static void BufferLimits()
    {
        CheckSizes(1, 1, 3, ImageType.Color, 0);
        CheckSizes(1, 1, 1, ImageType.Mono, 0);
        CheckSizes(4097, 4, 4097, ImageType.Mono, 2);
        CheckSizes(4097, 4, 12297, ImageType.Color, 2);
        CheckSizes(4097, 4, 12297, ImageType.Color, 0, true);
        CheckSizes(32, 512, 96, ImageType.Color, 0, true);
        CheckSizes(32, 512, 32, ImageType.Mono, 0, true);
        CheckSizes(67, 769, -208, ImageType.Color, 8, true);
        for (byte t = 0; t <= 8; t++)
        {
            CheckSizes(11, 2, 34, ImageType.Color, t);
            CheckSizes(35, 257, -110, ImageType.Color, t);
            CheckSizes(35, 257, -38, ImageType.Mono, t);
            CheckSizes(43, 1033, 137, ImageType.Color, t);
            CheckSizes(131, 1033, 133, ImageType.Mono, t);
        }
    }

    private static void BadInputs()
    {
        const int w = 32, h = 512, stride = w * 3;
        int max = RowDelta.GetMaxEncodedSize(w, h, ImageType.Color);
        byte[] pixels = new byte[stride * h], frame = new byte[max];
        fixed (byte* a = pixels, p = frame)
        {
            int n = RowDelta.Encode(a, stride, p, max, w, h, ImageType.Color);
            for (int i = 0; i < 11; i++)
            {
                try
                {
                    switch (i)
                    {
                        case 0: RowDelta.Encode(a, stride, p, n - 1, w, h, ImageType.Color); break;
                        case 1: RowDelta.Encode(a, stride, p, max, w, h, ImageType.Color, 9); break;
                        case 2: RowDelta.Encode(a, stride - 1, p, max, w, h, ImageType.Color); break;
                        case 3: RowDelta.Encode(a, stride, p, max, w, h, ImageType.Color, threads: 0); break;
                        case 4: RowDelta.Decode(p, n - 1, a, stride, w, h, ImageType.Color); break;
                        case 5: RowDelta.Decode(p, n, a, stride, w - 1, h, ImageType.Color); break;
                        case 6: RowDelta.Decode(p, n, p, stride, w, h, ImageType.Color); break;
                        case 7: RowDelta.GetMaxEncodedSize(int.MaxValue, h, ImageType.Color); break;
                        case 8:
                            p[24 + stride] = 255;
                            RowDelta.Decode(p, n, a, stride, w, h, ImageType.Color, 2);
                            break;
                        case 9: RowDelta.Encode(a, stride, p, max, w, h, (ImageType)2); break;
                        case 10: RowDelta.Encode(a, w - 1, p, max, w, h, ImageType.Mono); break;
                    }
                }
                catch (ArgumentException) when (i <= 3 || i == 6 || i == 7 || i >= 9) { continue; }
                catch (InvalidDataException) when (i == 4 || i == 5 || i == 8) { continue; }
                throw new Exception($"Invalid input accepted: {i}");
            }
        }
    }

    private static void Benchmark(byte[] src, byte[] dst, byte[] frame, byte t, int threads)
    {
        const int width = 16384, height = 2048, stride = width * 3;
        double[] enc = new double[7], dec = new double[7];
        long[] allocated = new long[7];
        int size = 0;
        fixed (byte* a = src, b = dst, p = frame)
        {
            for (int i = -3; i < enc.Length; i++)
            {
                long before = GC.GetTotalAllocatedBytes(true);
                long begin = Stopwatch.GetTimestamp();
                size = RowDelta.Encode(a, stride, p, frame.Length, width, height, ImageType.Color, t, threads);
                long middle = Stopwatch.GetTimestamp();
                RowDelta.Decode(p, size, b, stride, width, height, ImageType.Color, threads);
                long end = Stopwatch.GetTimestamp();
                if (i < 0)
                    continue;
                allocated[i] = GC.GetTotalAllocatedBytes(true) - before;
                enc[i] = (middle - begin) * 1000.0 / Stopwatch.Frequency;
                dec[i] = (end - middle) * 1000.0 / Stopwatch.Frequency;
            }
            CheckImage(a, b, stride, width, height, ImageType.Color, t);
        }
        Array.Sort(enc);
        Array.Sort(dec);
        Array.Sort(allocated);
        Console.WriteLine($"t={t} threads={threads} bytes={size} encode={enc[3]:F2}ms decode={dec[3]:F2}ms allocated={allocated[3]}B");
    }

    private static void SparsePatterns()
    {
        // Exercise every 16-bit mask in both lanes with distinct values across the join.
        // 两个半块分别遍历所有 16 位位图，交界处使用不同的值以检验拼接顺序。
        const int stride = 65536 * 64 + 2;
        const int width = stride / 3;
        byte[] src = new byte[stride * 2], frame = new byte[RowDelta.GetMaxEncodedSize(width, 2, ImageType.Color)];
        for (int bits = 0; bits < 65536; bits++)
        {
            int start = stride + bits * 64;
            for (int i = 0; i < 16; i++)
            {
                if ((bits & (1 << i)) == 0)
                    continue;
                src[start + i] = (byte)(3 + i);
                src[start + 48 + i] = (byte)(18 - i);
            }
            src[start + 16] = 33;
            src[start + 31] = 130;
            src[start + 32] = 65;
            src[start + 47] = 4;
        }
        fixed (byte* image = src, buffer = frame)
        {
            int size = RowDelta.Encode(image, stride, buffer, frame.Length, width, 2, ImageType.Color, 2);
            string digest = Convert.ToHexString(SHA256.HashData(frame.AsSpan(0, size)));
            // Pin the complete RDL1 frame, including unused bits, against the scalar encoder.
            // 以标量编码器生成的整帧为基准，同时检查未使用的填充位。
            const string expected = "82CA7614B062A9CF30C26415FF0DA9547F25AFBA085917A474F6B25ABD66369F";
            Check(digest == expected, "Sparse RDL1 frame changed.");
        }
    }

    private static void Main(string[] args)
    {
        Console.WriteLine($"Runtime {Environment.Version}, AVX512BW={Avx512BW.IsSupported}, AVX2={Avx2.IsSupported}, BMI2={Bmi2.X64.IsSupported}");
        CheckVector512();
        AllPairs();
        SparsePatterns();
        BadInputs();
        BadHeaders();
        MonoMatchesColor();
        BufferLimits();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (byte t = 0; t <= 8; t++)
        {
            for (int w = 1; w <= 65; w++)
                RoundTrip(w, 5, w * 3 + 1, ImageType.Color, t, hash);
            RoundTrip(101, 257, -310, ImageType.Color, t, hash);
            RoundTrip(128, 769, 384, ImageType.Color, t, hash);
            RoundTrip(1, 1, 3, ImageType.Color, t, hash);
        }
        Console.WriteLine("PASS Color " + Convert.ToHexString(hash.GetHashAndReset()));
        for (byte t = 0; t <= 8; t++)
        {
            for (int w = 1; w <= 193; w++)
                RoundTrip(w, 5, w + 1, ImageType.Mono, t, hash);
            RoundTrip(301, 257, -310, ImageType.Mono, t, hash);
            RoundTrip(384, 769, 384, ImageType.Mono, t, hash);
            RoundTrip(1, 1, 1, ImageType.Mono, t, hash);
        }
        Console.WriteLine("PASS Mono " + Convert.ToHexString(hash.GetHashAndReset()));
        if (args.Length == 0 || args[0] != "--rgb24")
            return;

        byte[] src = new byte[16384 * 2048 * 3], dst = new byte[src.Length];
        byte[] frame = new byte[RowDelta.GetMaxEncodedSize(16384, 2048, ImageType.Color)];
        Console.OpenStandardInput().ReadExactly(src);
        foreach (int threads in new[] { 1, 4, 8 })
            foreach (byte t in new byte[] { 0, 2, 8 })
                Benchmark(src, dst, frame, t, threads);
    }

    #endregion
}
