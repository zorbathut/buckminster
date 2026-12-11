using System.Runtime.InteropServices;

namespace Buckminster;

/// <summary>A pixel of four 8-bit channels, red, green, blue and alpha, as stored: it implies no colour space and no alpha convention, so two pixels are equal exactly when their bytes are. What the bytes mean is up to whoever reads them (an image decoded from a file holds what the file encodes).</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct Rgba8(byte R, byte G, byte B, byte A);
