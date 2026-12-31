namespace RowDeltaCodec;

/// <summary>
/// Identifies the pixel layout of an image. The numeric value is stored in the RDL1 header.
/// </summary>
public enum ImageType : byte
{
    /// <summary>RGB24: three interleaved bytes per pixel in red, green, blue order.</summary>
    Color = 0,

    /// <summary>Gray8: one luminance byte per pixel.</summary>
    Mono = 1
}
