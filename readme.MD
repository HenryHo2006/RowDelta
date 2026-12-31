# RowDelta

RowDelta compresses RGB24 and Gray8 images in memory with lossless or bounded-error prediction.  
RowDelta 在内存中压缩 RGB24 和 Gray8 图像，支持无损模式和误差有上限的微损模式。

RowDelta requires .NET 10 or later and has no external package or native library dependencies.  
RowDelta 要求 .NET 10 或更高版本，无需额外的 NuGet 包或本机动态库。

In an x64 process with AVX2 and BMI2, RowDelta automatically uses AVX-512BW for 64-byte prediction and reconstruction when the runtime exposes it.  
在支持 AVX2 和 BMI2 的 x64 进程中，运行时提供 AVX-512BW 时，RowDelta 自动启用 64 字节并行预测和还原。

Each 64-byte group retains two independent 32-byte blocks in the RDL1 stream. The codec falls back to AVX2 with BMI2 or to scalar code as needed.  
每组 64 字节在 RDL1 数据流中仍保存为两个独立的 32 字节块。编解码器按需回退到 AVX2 与 BMI2 组合或标量实现。  

Sparse SIMD encoding uses a shared 1 MiB shuffle table plus 17 merge selectors, initialized once. The RDL1 byte stream is unchanged.  
微损 SIMD 编码首次处理稀疏块时创建全局共享的 1 MiB 重排表和 17 个合并选择器，RDL1 码流保持不变。

## Quick start
## 快速开始

Reference the RowDelta project or its NuGet package and set `AllowUnsafeBlocks` to `true` in your project.  
引用 RowDelta 项目或其 NuGet 包，并在调用项目中将 `AllowUnsafeBlocks` 设为 `true`。

This example allocates three buffers once. Reuse them for subsequent frames of the same size.  
示例一次性分配三个缓冲区，后续相同尺寸的帧可复用这些缓冲区。

```csharp
using System;
using RowDeltaCodec;

const int width = 640, height = 480;
const int stride = width * 3;
byte[] rgb = new byte[stride * height];
byte[] encoded = new byte[RowDelta.GetMaxEncodedSize(width, height, ImageType.Color)];
byte[] restored = new byte[rgb.Length];
new Random(42).NextBytes(rgb);

unsafe
{
    fixed (byte* src = rgb, dst = restored, buf = encoded)
    {
        int length = RowDelta.Encode(src, stride, buf, encoded.Length,
            width, height, ImageType.Color, ignore_diff: 0, threads: 4);
        RowDelta.Decode(buf, length, dst, stride, width, height, ImageType.Color, threads: 1);
        Console.WriteLine(length);
    }
}
Console.WriteLine(rgb.AsSpan().SequenceEqual(restored));
```

For Gray8, pass `ImageType.Mono` in all three calls and use one byte per pixel, so a tightly packed `stride` equals `width`.  
压缩 Gray8 图像时，三处调用均传入 `ImageType.Mono`。每像素占一个字节，紧密排列时 `stride` 等于 `width`。

## API
## 接口

```csharp
public enum ImageType : byte { Color = 0, Mono = 1 }

public static int GetMaxEncodedSize(int width, int height, ImageType image_type);

public static int Encode(byte* image, int stride, byte* buffer, int buf_length,
    int width, int height, ImageType image_type, byte ignore_diff = 0, int threads = 1);

public static void Decode(byte* buffer, int buf_length, byte* image, int stride,
    int width, int height, ImageType image_type, int threads = 1);
```

The static class is `RowDeltaCodec.RowDelta`. Width and height are positive pixel counts.  
静态类全名为 `RowDeltaCodec.RowDelta`。宽高以像素为单位，均须大于零。

`image_type` is `ImageType.Color` for RGB24 (interleaved R, G, B bytes) or `ImageType.Mono` for Gray8 (one byte per pixel).  
`image_type` 指定图像类型。`ImageType.Color` 为 RGB24，按 R、G、B 顺序交错存储。`ImageType.Mono` 为 Gray8，每像素一个字节。

`image` points to the first logical row. The signed byte distance to the next row is `stride`, with an absolute value of at least `3 * width` for color or `width` for mono.  
`image` 指向逻辑首行。`stride` 为到下一行的有符号字节距离，其绝对值对彩色图至少为 `3 * width`，对灰度图至少为 `width`。

Negative strides are supported. Row padding is neither compressed nor overwritten. Caller-owned memory must remain valid, pinned if managed, and non-overlapping until the call returns.  
支持负步长。行尾填充不参与压缩，解码也不会覆盖它。调用期间两块内存必须有效且互不重叠，托管数组须保持固定。

For encoding, set `buf_length` to the actual writable capacity in bytes. A buffer smaller than `GetMaxEncodedSize(width, height, image_type)` works whenever the complete frame fits.  
编码时，`buf_length` 填实际可写容量，单位为字节。只要能容纳完整帧，就可以使用小于 `GetMaxEncodedSize(width, height, image_type)` 的缓冲区。

An exact fit succeeds. If the frame exceeds the capacity, `Encode` throws `ArgumentException` with `ParamName` set to `buf_length`. Discard partial output and retry with the upper bound if needed.  
容量恰好等于帧长时编码成功。容量不足时，`Encode` 抛出 `ArgumentException`，其 `ParamName` 为 `buf_length`。请丢弃部分输出，如需重试可按上限分配。

Only store or transmit the number of bytes returned by `Encode`, including the header, stripe table and padding.  
只保存或传输 `Encode` 返回的有效字节数，其中已包含帧头、条带偏移表和尾部填充。

For decoding, pass the exact encoded length, the original dimensions and the image type. If the width, height or type differs from the frame header, `Decode` throws `InvalidDataException` before writing any pixels. The header supplies the error threshold.  
解码时传入压缩后的实际长度、原始宽高和图像类型。宽、高或类型与文件头不一致时，`Decode` 在写入像素前抛出 `InvalidDataException`。误差阈值从文件头读取。

An `ignore_diff` of 0 preserves every channel. Values 1 through 8 bound the absolute error of each channel independently.  
`ignore_diff` 为 0 时逐通道无损。取 1 到 8 时，该值是每个通道的最大绝对误差。

For example, with `ignore_diff: 2`, values within ±2 of the reconstructed value directly above are replaced by that value. Larger differences are preserved exactly.  
例如设置 `ignore_diff: 2`，与正上方已重建通道值相差不超过 2 时沿用该值，超过 2 时精确保留当前值。

`threads` is a positive upper bound on parallelism. Encoding and decoding may use different counts. One thread skips parallel scheduling.  
`threads` 是并行度上限，须为正数。编解码可使用不同线程数，单线程时跳过并行调度。

The codec throws argument exceptions for invalid parameters and `InvalidDataException` for detected structural errors. Discard partially decoded output on failure.  
无效参数会引发参数异常，检测到帧结构错误时抛出 `InvalidDataException`。解码失败时应丢弃部分输出。

## Format and memory
## 格式与内存

An RDL1 frame starts with a fixed 16-byte header. Multi-byte integers are little-endian, and the struct has no compiler-inserted padding.  
RDL1 帧以固定的 16 字节文件头开始。多字节整数均为小端序，结构体中没有编译器插入的填充字节。

```c
#include <stdint.h>

typedef struct RDL1_HEADER
{
    uint8_t  magic[4];     /* offset  0: 'R','D','L','1' (52 44 4C 31)       固定标识 */
    int32_t  width;        /* offset  4: width in pixels, > 0            宽度，单位为像素 */
    int32_t  height;       /* offset  8: height in rows, > 0             高度，单位为行 */
    uint8_t  ignore_diff;  /* offset 12: max error per channel, 0..8     每通道最大误差，0 为无损 */
    uint8_t  image_type;   /* offset 13: 0 = Color/RGB24, 1 = Mono/Gray8 图像类型 */
    uint8_t  reserved[2];  /* offset 14: must be 0                       保留，必须为 0 */
} RDL1_HEADER;             /* sizeof(RDL1_HEADER) == 16 */
```

The stripe table follows immediately, then the stripe data.  
文件头之后紧接条带偏移表，然后是各条带的数据。

```c
/* Each stripe covers 256 rows; the last may be shorter. 每个条带 256 行，最后一个可以不足 256 行。 */
int32_t stripe_count = 1 + (height - 1) / 256;
int32_t stripe_end[stripe_count];  /* offset 16 */
```

`stripe_end[i]` is the offset from the start of the frame to the byte after stripe `i`. Stripe 0 starts at `16 + 4 * stripe_count`, and each later stripe starts at `stripe_end[i - 1]`. The last value equals the frame length.  
`stripe_end[i]` 从帧首计算，指向第 `i` 个条带末尾的下一字节。第 0 个条带始于 `16 + 4 * stripe_count`，后续条带始于 `stripe_end[i - 1]`。最后一个值等于整帧长度。

Each stripe stores its first row verbatim. Subsequent rows use 32-byte blocks, ZigZag coding and variable bit widths. Near-lossless mode can omit zeros with a bitmap.  
每个条带的首行原样保存，后续行按 32 字节分块，使用 ZigZag 编码和可变位宽。微损模式可用位图省略零值。

Near-lossless encoding rents a prediction row per active stripe from `ArrayPool<byte>`. The caller provides the image and compressed buffers. Thread scheduling can incur small allocations.  
微损编码通过 `ArrayPool<byte>` 为每个正在处理的条带租用一行预测数据。原图和压缩缓冲区由调用者提供。线程调度可能产生少量分配。

With a smaller buffer, parallel workers can rent temporary storage for rows that exceed their stripe's share. The combined frame size determines whether encoding succeeds.  
使用较小的缓冲区时，并行任务可能从数组池租用空间，暂存超出各自预分区的条带尾部数据。容量是否足够按完整帧的实际大小判断。

No checksum is included. Verify integrity separately when storing or transmitting frames. Noisy input may expand.  
格式不包含校验和，存储或传输时请另行验证完整性。高噪声图像压缩后可能变大。

## Build, test and pack
## 构建、测试和打包

The test executable targets .NET 10. Run these commands from the repository root with the .NET 10 or newer SDK and a .NET 10 runtime.  
测试程序面向 .NET 10。安装 .NET 10 或更高版本 SDK 和 .NET 10 运行时后，在仓库根目录执行以下命令。

```sh
dotnet build RowDelta.sln -c Release
dotnet run --project tests/RowDelta.Tests -c Release --no-build
dotnet pack src/RowDelta -c Release -o artifacts
```

The tests report CPU features and exercise the 512-bit arithmetic even on machines without AVX-512BW.  
测试程序显示 CPU 指令集支持情况。即使机器不支持 AVX-512BW，也会测试 512 位向量运算的正确性。

Run again with `DOTNET_EnableHWIntrinsic=0` and compare both printed frame digests (Color and Mono) to verify that hardware acceleration preserves the encoded bytes.  
设置环境变量 `DOTNET_EnableHWIntrinsic=0` 后再次运行，对比两次打印的 Color 和 Mono 帧摘要即可检查硬件加速前后的编码结果是否一致。

For the optional benchmark, pass `--rgb24` to the test executable and pipe a single tightly packed 16384 × 2048 RGB24 frame to standard input.  
可选性能测试使用测试程序参数 `--rgb24`，从标准输入读取一帧紧密排列的 16384 × 2048 RGB24 原始数据。

## License
## 许可证

[MIT](LICENSE) © 2026 Henry Ho.  
采用 [MIT 许可证](LICENSE)，版权归 Henry Ho 所有。
