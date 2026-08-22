using System;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Buckminster.Tests;

// Minimal PNG codec for the golden-test infrastructure: 8-bit RGBA, non-interlaced, one filter-None IDAT, zlib via the BCL's ZLibStream. The decoder accepts exactly what the encoder writes (plus CRC-valid ancillary chunks, which it skips) -- golden references are only ever produced by the bless workflow, so any other PNG flavor arriving here is corruption or a hand-edited file, and strict rejection turns that into a loud InvalidDataException instead of a wrong comparison. Every decode failure is InvalidDataException -- the one exception type the golden layer's corrupt-reference branch relies on -- and the messages describe the PNG problem only; workflow advice (re-blessing) is the golden layer's job.
internal static class Png
{
    internal static readonly byte[] Signature = { 137, 80, 78, 71, 13, 10, 26, 10 };

    internal static byte[] Encode(byte[] rgba, int width, int height)
    {
        if (rgba.Length != width * height * 4)
        {
            throw new ArgumentException($"pixel buffer is {rgba.Length} bytes; {width}x{height} RGBA needs {width * height * 4}");
        }
        using MemoryStream file = new MemoryStream();
        file.Write(Signature, 0, Signature.Length);
        byte[] header = new byte[13];
        WriteBigEndian(header, 0, (uint)width);
        WriteBigEndian(header, 4, (uint)height);
        header[8] = 8;
        header[9] = 6;
        // Bytes 10..12 stay 0: compression method, filter method, interlace.
        WriteChunk(file, "IHDR", header);
        // One filter byte (0 = None) leads each scanline; the pixel row follows verbatim.
        int stride = width * 4;
        byte[] scanlines = new byte[(stride + 1) * height];
        for (int y = 0; y < height; y++)
        {
            Array.Copy(rgba, y * stride, scanlines, y * (stride + 1) + 1, stride);
        }
        using MemoryStream compressed = new MemoryStream();
        using (ZLibStream deflate = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            deflate.Write(scanlines, 0, scanlines.Length);
        }
        WriteChunk(file, "IDAT", compressed.ToArray());
        WriteChunk(file, "IEND", Array.Empty<byte>());
        return file.ToArray();
    }

    internal static (byte[] Rgba, int Width, int Height) Decode(byte[] file)
    {
        if (file.Length < Signature.Length)
        {
            throw new InvalidDataException("truncated: shorter than the PNG signature");
        }
        for (int i = 0; i < Signature.Length; i++)
        {
            if (file[i] != Signature[i])
            {
                throw new InvalidDataException("not a PNG: signature mismatch");
            }
        }
        int width = 0;
        int height = 0;
        bool sawHeader = false;
        bool sawEnd = false;
        using MemoryStream idat = new MemoryStream();
        int offset = Signature.Length;
        while (!sawEnd)
        {
            if (offset + 8 > file.Length)
            {
                throw new InvalidDataException("truncated: chunk header runs past the end of the file");
            }
            uint declaredLength = ReadBigEndian(file, offset);
            string type = Encoding.ASCII.GetString(file, offset + 4, 4);
            if (offset + 8 + (long)declaredLength + 4 > file.Length)
            {
                throw new InvalidDataException($"truncated: chunk {type} runs past the end of the file");
            }
            // Within int range now: the declared length fits inside the file, whose own length is an int.
            int length = (int)declaredLength;
            uint recorded = ReadBigEndian(file, offset + 8 + length);
            uint computed = Crc32(file, offset + 4, length + 4);
            if (recorded != computed)
            {
                throw new InvalidDataException($"chunk {type} fails its CRC check");
            }
            if (!sawHeader && type != "IHDR")
            {
                throw new InvalidDataException($"first chunk is {type}, not IHDR");
            }
            switch (type)
            {
                case "IHDR":
                    if (sawHeader)
                    {
                        throw new InvalidDataException("duplicate IHDR chunk");
                    }
                    if (length != 13)
                    {
                        throw new InvalidDataException($"IHDR chunk is {length} bytes, not 13");
                    }
                    uint declaredWidth = ReadBigEndian(file, offset + 8);
                    uint declaredHeight = ReadBigEndian(file, offset + 12);
                    if (declaredWidth == 0 || declaredHeight == 0 || (declaredWidth * 4L + 1) * declaredHeight > int.MaxValue)
                    {
                        throw new InvalidDataException($"invalid or oversized dimensions {declaredWidth}x{declaredHeight}");
                    }
                    width = (int)declaredWidth;
                    height = (int)declaredHeight;
                    if (file[offset + 16] != 8 || file[offset + 17] != 6 || file[offset + 18] != 0 || file[offset + 19] != 0 || file[offset + 20] != 0)
                    {
                        throw new InvalidDataException("only 8-bit non-interlaced RGBA is supported (the encoder's own output)");
                    }
                    sawHeader = true;
                    break;
                case "IDAT":
                    idat.Write(file, offset + 8, length);
                    break;
                case "IEND":
                    sawEnd = true;
                    break;
                default:
                    // Ancillary chunks (already CRC-verified) carry nothing the comparison needs; skip them.
                    break;
            }
            offset += 8 + length + 4;
        }
        if (offset != file.Length)
        {
            throw new InvalidDataException("trailing data after IEND");
        }
        int stride = width * 4;
        byte[] scanlines = new byte[(stride + 1) * height];
        idat.Position = 0;
        using (ZLibStream inflate = new ZLibStream(idat, CompressionMode.Decompress))
        {
            int read = 0;
            while (read < scanlines.Length)
            {
                int got = inflate.Read(scanlines, read, scanlines.Length - read);
                if (got == 0)
                {
                    break;
                }
                read += got;
            }
            if (read != scanlines.Length)
            {
                throw new InvalidDataException($"pixel data decompressed to {read} bytes; {width}x{height} needs {scanlines.Length}");
            }
            if (inflate.ReadByte() != -1)
            {
                throw new InvalidDataException("pixel data decompresses to more bytes than the image holds");
            }
        }
        byte[] rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            byte filter = scanlines[y * (stride + 1)];
            if (filter != 0)
            {
                throw new InvalidDataException($"row {y} uses filter {filter}; only filter-None rows are supported (the encoder's own output)");
            }
            Array.Copy(scanlines, y * (stride + 1) + 1, rgba, y * stride, stride);
        }
        return (rgba, width, height);
    }

    internal static void WriteChunk(Stream file, string type, byte[] data)
    {
        byte[] chunk = new byte[8 + data.Length + 4];
        WriteBigEndian(chunk, 0, (uint)data.Length);
        for (int i = 0; i < 4; i++)
        {
            chunk[4 + i] = (byte)type[i];
        }
        Array.Copy(data, 0, chunk, 8, data.Length);
        WriteBigEndian(chunk, 8 + data.Length, Crc32(chunk, 4, data.Length + 4));
        file.Write(chunk, 0, chunk.Length);
    }

    private static void WriteBigEndian(byte[] buffer, int offset, uint value)
    {
        buffer[offset + 0] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }

    private static uint ReadBigEndian(byte[] buffer, int offset)
    {
        return ((uint)buffer[offset + 0] << 24) | ((uint)buffer[offset + 1] << 16) | ((uint)buffer[offset + 2] << 8) | buffer[offset + 3];
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        uint[] table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            }
            table[n] = c;
        }
        return table;
    }

    private static uint Crc32(byte[] data, int offset, int count)
    {
        uint crc = 0xFFFFFFFF;
        for (int i = 0; i < count; i++)
        {
            crc = CrcTable[(crc ^ data[offset + i]) & 0xFF] ^ (crc >> 8);
        }
        return crc ^ 0xFFFFFFFF;
    }
}
