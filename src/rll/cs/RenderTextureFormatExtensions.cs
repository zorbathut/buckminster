using Buckminster.Rll.Ffi;

namespace Buckminster.Rll;

/// <summary>Facts about texture formats.</summary>
public static class RenderTextureFormatExtensions
{
    /// <summary>Bytes per texel of an uncompressed color format; null for a depth, stencil or block-compressed one. Any thread may ask, with no engine running.</summary>
    public static uint? TexelBytes(this RenderTextureFormat format)
    {
        uint bytes = Native.RenderTextureFormatTexelBytes(format);
        return bytes == 0 ? null : bytes;
    }
}
