using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Buckminster.Format.Png.Read.Ffi;

namespace Buckminster.Format.Png.Read;

/// <summary>Reads PNG files. Needs no engine and may be called from any thread, concurrently.</summary>
public static class PngRead
{
    private const int MessageCapacity = 256;

    /// <summary>Decodes a PNG file into 8-bit RGBA pixels with straight alpha, the bytes the file encodes: grey, palette and low bit depths are widened exactly, transparency chunks become alpha, and colour-space chunks (gAMA, sRGB, iCCP, cHRM) are not applied, so what the colours mean is the caller's call. Throws <see cref="InvalidDataException"/> with the reason for a file it can't decode: not a PNG, damaged, 16-bit, animated, or more than 16384 pixels on a side.</summary>
    public static Image<Rgba8> Decode(ReadOnlySpan<byte> file)
    {
        // Room for any reason the decoder gives today. A longer one is fetched by making the failing call again with room for it, which the stateless decoder answers the same way.
        Span<byte> message = stackalloc byte[MessageCapacity];
        (bool sized, uint width, uint height, uint length) = Native.PngReadSize(file, message);
        if (!sized)
        {
            if (length > message.Length)
            {
                byte[] room = new byte[length];
                throw Refused(room, length, Native.PngReadSize(file, room).MessageLength);
            }
            throw Refused(message, length, length);
        }
        Image<Rgba8> image = new Image<Rgba8>(width, height);
        Span<byte> pixels = MemoryMarshal.AsBytes(image.Pixels);
        (bool decoded, length) = Native.PngReadDecode(file, pixels, message);
        if (!decoded)
        {
            if (length > message.Length)
            {
                byte[] room = new byte[length];
                throw Refused(room, length, Native.PngReadDecode(file, pixels, room).MessageLength);
            }
            throw Refused(message, length, length);
        }
        return image;
    }

    private static InvalidDataException Refused(ReadOnlySpan<byte> message, uint length, uint repeated)
    {
        if (repeated != length)
        {
            throw new InvalidOperationException($"the PNG decoder gave a {length}-byte reason, then a {repeated}-byte one for the same file");
        }
        return new InvalidDataException($"not a readable PNG file: {Encoding.UTF8.GetString(message[..(int)length])}");
    }
}
