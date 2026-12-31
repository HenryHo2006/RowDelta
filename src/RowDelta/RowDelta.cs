using System;
using System.Linq;
using System.Buffers.Binary;
using System.IO;
using System.Threading.Tasks;

namespace RowDeltaCodec;

/// <summary>
/// Compresses and decompresses RGB24 and Gray8 images in the RowDelta RDL1 format.
/// </summary>
/// <remarks>
/// A frame contains the image dimensions, the image type and the per-channel error limit. The codec
/// selects the available SIMD or scalar implementation at run time. All implementations
/// use the same frame format.
/// </remarks>
public static unsafe partial class RowDelta
{
    #region 常量和内部类型

    // Each stripe resets the predictor, so scheduling cannot affect the encoded bytes.
    // 每个条带独立预测，调度线程数不会改变文件内容。
    private const int StripeRows = 256;
    private const int HeaderSize = 16;
    private const int BlockSize = 32;
    private const int Padding = 8;
    private const int Magic = 0x314C4452;

    private readonly struct Layout
    {
        #region 成员变量和属性

        internal readonly int Width;
        internal readonly int Height;
        internal readonly ImageType Type;
        internal readonly int RowBytes;
        internal readonly int Count;
        internal readonly int Start;
        internal readonly int Step;
        internal readonly int Capacity;
        internal readonly int MaxRow;
        internal readonly int Minimum;

        #endregion

        #region 构造函数

        internal Layout(int width, int height, ImageType image_type)
        {
            int channels = image_type switch
            {
                ImageType.Color => 3,
                ImageType.Mono => 1,
                _ => throw new ArgumentOutOfRangeException(nameof(image_type))
            };
            if (width <= 0 || width > int.MaxValue / channels)
                throw new ArgumentOutOfRangeException(nameof(width));
            if (height <= 0)
                throw new ArgumentOutOfRangeException(nameof(height));

            Width = width;
            Height = height;
            Type = image_type;
            RowBytes = width * channels;
            Count = 1 + (height - 1) / StripeRows;
            Start = HeaderSize + Count * 4;
            // A full-width block needs one control byte and up to 32 payload bytes.
            // 每块最多占用一个控制字节和 32 个数据字节。
            long blocks = (RowBytes + (long)BlockSize - 1) / BlockSize;
            long worst = blocks * (BlockSize + 1);
            long fixedBytes = Start + Count * (RowBytes + (long)Padding);
            long total = fixedBytes + (height - Count) * worst;
            if (total > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(height), "Frame size exceeds Int32.MaxValue.");

            Capacity = (int)total;
            MaxRow = height == 1 ? 0 : (int)worst;
            // Even a zero block needs a control byte. Every stripe has a raw row and padding.
            // 全零块仍需一个控制字节，每个条带还要保留原始首行和尾部填充。
            Minimum = (int)(fixedBytes + (height - Count) * blocks);
            Step = Count == 1 ? Capacity - Start : (int)(RowBytes + (StripeRows - 1) * worst + Padding);
        }

        #endregion
    }

    #endregion

    #region 私有函数

    private static void Validate(byte* image, int stride, byte* buffer, int buf_length, Layout layout, int threads)
    {
        if (image == null)
            throw new ArgumentNullException(nameof(image));
        if (buffer == null)
            throw new ArgumentNullException(nameof(buffer));
        if (threads < 1)
            throw new ArgumentOutOfRangeException(nameof(threads));
        if (Math.Abs((long)stride) < layout.RowBytes)
            throw new ArgumentOutOfRangeException(nameof(stride));
        if (buf_length < 0)
            throw new ArgumentOutOfRangeException(nameof(buf_length));

        // With a negative stride, the last logical row has the lowest address.
        // 图像指针指向逻辑首行。负步长时最后一行的内存地址最低。
        long last = (long)(layout.Height - 1) * stride;
        ulong origin = (ulong)image;
        ulong data = (ulong)buffer;
        ulong high = IntPtr.Size == 4 ? uint.MaxValue : ulong.MaxValue;
        if ((last < 0 && origin < (ulong)-last) ||
            origin > high - (ulong)Math.Max(0L, last) - (uint)layout.RowBytes ||
            data > high - (uint)buf_length || (IntPtr.Size == 4 && Math.Abs(last) + layout.RowBytes > int.MaxValue))
            throw new ArgumentOutOfRangeException(nameof(stride));
        ulong lowImage = last < 0 ? origin - (ulong)-last : origin;
        ulong endImage = origin + (ulong)Math.Max(0L, last) + (uint)layout.RowBytes;
        if (data < endImage && lowImage < data + (uint)buf_length)
            throw new ArgumentException("Image and buffer overlap.", nameof(buffer));
    }

    private static int ReadInt(byte* p)
    {
        var bytes = new ReadOnlySpan<byte>(p, 4);
        return BinaryPrimitives.ReadInt32LittleEndian(bytes);
    }

    private static void WriteInt(byte* p, int value)
    {
        var bytes = new Span<byte>(p, 4);
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
    }

    // Move independently encoded stripes into place and replace their lengths with absolute end offsets.
    // 各任务先写入互不重叠的最大空间，完成后按顺序向低地址收紧。
    private static int Compact(byte* buffer, Layout layout)
    {
        int offset = layout.Start;
        for (int i = 0; i < layout.Count; i++)
        {
            byte* entry = buffer + HeaderSize + i * 4;
            int length = ReadInt(entry);
            byte* src = buffer + layout.Start + i * layout.Step;
            if (src != buffer + offset)
                new ReadOnlySpan<byte>(src, length).CopyTo(new Span<byte>(buffer + offset, length));
            offset += length;
            WriteInt(entry, offset);
        }
        return offset;
    }

    private static byte ValidateHeader(byte* buffer, int length, Layout layout)
    {
        // Check the fixed header first so a mismatch is reported by field, not as a wrong length.
        // 先校验固定文件头，参数不符时指明具体字段，而不是笼统地报告长度错误。
        if (length < HeaderSize)
            throw new InvalidDataException("Truncated RowDelta header.");
        if (ReadInt(buffer) != Magic)
            throw new InvalidDataException("Missing RDL1 signature.");
        int width = ReadInt(buffer + 4);
        if (width != layout.Width)
            throw new InvalidDataException($"Width mismatch: header {width}, expected {layout.Width}.");
        int height = ReadInt(buffer + 8);
        if (height != layout.Height)
            throw new InvalidDataException($"Height mismatch: header {height}, expected {layout.Height}.");
        if (buffer[12] > 8)
            throw new InvalidDataException($"Invalid error limit in header: {buffer[12]}.");
        var type = (ImageType)buffer[13];
        if (type != layout.Type)
            throw new InvalidDataException($"Image type mismatch: header {type}, expected {layout.Type}.");
        if (buffer[14] != 0 || buffer[15] != 0)
            throw new InvalidDataException("Reserved header bytes must be zero.");
        if (length < layout.Start || length > layout.Capacity)
            throw new InvalidDataException("Invalid frame length.");

        int start = layout.Start;
        for (int i = 0; i < layout.Count; i++)
        {
            int end = ReadInt(buffer + HeaderSize + i * 4);
            if (end > length || end < start || end - start < layout.RowBytes + Padding)
                throw new InvalidDataException("Invalid stripe length.");
            start = end;
        }
        if (start != length)
            throw new InvalidDataException("Expected the exact encoded length.");
        return buffer[12];
    }

    // Keep the parallel closure here so the single-threaded path allocates no delegate.
    // 将并行闭包留在独立函数中，单线程路径不分配委托。
    private static void ParallelStripes(byte* image, int stride, byte* buffer, Layout layout,
        byte threshold, int threads, bool encode)
    {
        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Min(threads, layout.Count) };
        try
        {
            Parallel.For(0, layout.Count, options, i =>
            {
                if (encode)
                {
                    int start = layout.Start + i * layout.Step;
                    int available = Math.Min(layout.Step, layout.Capacity - start);
                    int length = EncodeStripe(image, stride, buffer + start, layout, i, threshold, available);
                    WriteInt(buffer + HeaderSize + i * 4, length);
                }
                else
                    DecodeStripe(image, stride, buffer, layout, i, threshold);
            });
        }
        catch (AggregateException error) when (error.Flatten().InnerExceptions.All(e => e is InvalidDataException))
        {
            throw new InvalidDataException("Invalid RowDelta stripe.", error);
        }
    }

    #endregion

    #region 公共函数

    /// <summary>
    /// Returns a capacity guaranteed to hold any frame of the given dimensions and image type.
    /// </summary>
    /// <param name="width">The image width in pixels. Must be positive.</param>
    /// <param name="height">The number of image rows. Must be positive.</param>
    /// <param name="image_type">The pixel layout: <see cref="ImageType.Color"/> or <see cref="ImageType.Mono"/>.</param>
    /// <returns>
    /// The worst-case frame size in bytes, including the header, stripe table and padding.
    /// This capacity works for every supported error limit, stride and thread count.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Either dimension is nonpositive, <paramref name="image_type"/> is undefined, or the row size or maximum frame size exceeds
    /// <see cref="int.MaxValue"/> bytes.
    /// </exception>
    /// <remarks>
    /// Smaller buffers are accepted when the actual frame fits. Use the length returned by
    /// <see cref="Encode"/> when storing or decoding the resulting frame.
    /// </remarks>
    public static int GetMaxEncodedSize(int width, int height, ImageType image_type)
    {
        var layout = new Layout(width, height, image_type);
        return layout.Capacity;
    }

    /// <summary>
    /// Encodes an RGB24 or Gray8 image into a single lossless or bounded-error RDL1 frame.
    /// </summary>
    /// <param name="image">
    /// Pointer to the first logical input row. A color pixel occupies three consecutive
    /// bytes in red, green, blue order. A mono pixel occupies one byte. The encoder skips row padding.
    /// </param>
    /// <param name="stride">
    /// Signed byte offset from one input row to the next. Its absolute value must be
    /// at least <c>3 * width</c> for color or <c>width</c> for mono. A negative value places later rows at lower addresses.
    /// </param>
    /// <param name="buffer">Pointer to the start of the writable frame buffer.</param>
    /// <param name="buf_length">
    /// Writable capacity of <paramref name="buffer"/> in bytes. The complete frame must fit,
    /// including its header, stripe table and padding. <see cref="GetMaxEncodedSize"/> gives
    /// a sufficient upper bound. A smaller buffer is valid if the actual frame fits.
    /// </param>
    /// <param name="width">The image width in pixels. Must be positive.</param>
    /// <param name="height">The number of image rows. Must be positive.</param>
    /// <param name="image_type">The input pixel layout, recorded in the frame header.</param>
    /// <param name="ignore_diff">
    /// Maximum absolute error per channel, from 0 to 8 inclusive. The default (0) is
    /// lossless. For a positive limit, the encoder reuses the reconstructed channel value
    /// directly above when the difference is within the limit, including both endpoints.
    /// Otherwise it preserves the input value exactly. Each stripe starts with an exact row.
    /// </param>
    /// <param name="threads">
    /// Positive upper bound on parallel workers. The default (1) runs synchronously on
    /// the calling thread. Changing this limit does not change the encoded bytes.
    /// </param>
    /// <returns>
    /// The number of bytes in the encoded frame. Store only these bytes and pass this
    /// length to <see cref="Decode"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="image"/> or <paramref name="buffer"/> is null.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The dimensions, image type, stride or address range are invalid, <paramref name="buf_length"/>
    /// is negative, <paramref name="ignore_diff"/> exceeds 8, or <paramref name="threads"/>
    /// is less than 1.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// The memory ranges overlap, or the actual frame exceeds <paramref name="buf_length"/>.
    /// For insufficient capacity, the exception's parameter name is <c>buf_length</c>.
    /// </exception>
    /// <remarks>
    /// The caller owns both memory ranges. Keep them valid and pin any managed backing
    /// arrays until the call returns. The encoder may use the full capacity as scratch
    /// space even when the final frame is smaller. Discard partial output on failure.
    /// </remarks>
    public static int Encode(byte* image, int stride, byte* buffer, int buf_length,
        int width, int height, ImageType image_type, byte ignore_diff = 0, int threads = 1)
    {
        var layout = new Layout(width, height, image_type);
        Validate(image, stride, buffer, buf_length, layout, threads);
        if (ignore_diff > 8)
            throw new ArgumentOutOfRangeException(nameof(ignore_diff));
        if (buf_length < layout.Minimum)
            ThrowBufferTooSmall();

        WriteInt(buffer, Magic);
        WriteInt(buffer + 4, width);
        WriteInt(buffer + 8, height);
        buffer[12] = ignore_diff;
        buffer[13] = (byte)image_type;
        buffer[14] = 0;
        buffer[15] = 0;
        if (threads > 1 && layout.Count > 1)
        {
            if (buf_length < layout.Capacity)
                return EncodeBoundedParallel(image, stride, buffer, buf_length, layout, ignore_diff, threads);

            ParallelStripes(image, stride, buffer, layout, ignore_diff, threads, true);
            return Compact(buffer, layout);
        }

        // Sequential encoding can write each stripe directly after the previous one.
        // 单线程已知上一条带的实际长度，可直接连续写入。
        int offset = layout.Start;
        for (int i = 0; i < layout.Count; i++)
        {
            offset += EncodeStripe(image, stride, buffer + offset, layout, i, ignore_diff, buf_length - offset);
            WriteInt(buffer + HeaderSize + i * 4, offset);
        }
        return offset;
    }

    /// <summary>
    /// Decodes one RDL1 frame into an RGB24 or Gray8 image using the error limit
    /// recorded by <see cref="Encode"/>.
    /// </summary>
    /// <param name="buffer">Pointer to the first byte of the encoded frame, including its header.</param>
    /// <param name="buf_length">
    /// Exact frame length in bytes as returned by <see cref="Encode"/>. Exclude any
    /// unused capacity after the frame.
    /// </param>
    /// <param name="image">
    /// Pointer to the first logical output row. The decoder writes three bytes per
    /// color pixel in red, green, blue order, or one byte per mono pixel, and leaves row
    /// padding untouched.
    /// </param>
    /// <param name="stride">
    /// Signed byte offset from one output row to the next. Its absolute value must be
    /// at least <c>3 * width</c> for color or <c>width</c> for mono. The output stride may differ from the input stride used
    /// for encoding.
    /// </param>
    /// <param name="width">Expected width in pixels. Must be positive and match the frame header.</param>
    /// <param name="height">Expected row count. Must be positive and match the frame header.</param>
    /// <param name="image_type">Expected pixel layout. Must match the frame header.</param>
    /// <param name="threads">
    /// Positive upper bound on parallel workers. Defaults to 1 and may differ from
    /// the value used for encoding.
    /// </param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="buffer"/> or <paramref name="image"/> is null.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The dimensions, image type, stride or address range are invalid, <paramref name="buf_length"/>
    /// is negative, or <paramref name="threads"/> is less than 1.
    /// </exception>
    /// <exception cref="ArgumentException">The input and output memory ranges overlap.</exception>
    /// <exception cref="InvalidDataException">
    /// The frame length, dimensions or image type do not match the header, or the decoder detects
    /// an invalid header, stripe or block.
    /// </exception>
    /// <remarks>
    /// Keep both memory ranges valid and pin any managed backing arrays until the call
    /// returns. Discard the output if decoding fails because some rows may already have
    /// been written. RDL1 has no checksum, so structural checks cannot detect all corruption.
    /// </remarks>
    public static void Decode(byte* buffer, int buf_length, byte* image, int stride,
        int width, int height, ImageType image_type, int threads = 1)
    {
        var layout = new Layout(width, height, image_type);
        Validate(image, stride, buffer, buf_length, layout, threads);
        byte threshold = ValidateHeader(buffer, buf_length, layout);
        if (threads > 1 && layout.Count > 1)
            ParallelStripes(image, stride, buffer, layout, threshold, threads, false);
        else
        {
            for (int i = 0; i < layout.Count; i++)
                DecodeStripe(image, stride, buffer, layout, i, threshold);
        }
    }

    #endregion
}
