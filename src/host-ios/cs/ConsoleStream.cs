using System;
using System.IO;
using Buckminster.Host.Ios.Ffi;

namespace Buckminster.Host.Ios;

// The process's standard output, or its standard error, as a stream: .NET's console on iOS writes to the system log, where whoever launched the app can't read it.
internal sealed class ConsoleStream : Stream
{
    private readonly bool error;

    private ConsoleStream(bool error)
    {
        this.error = error;
    }

    // Points Console at the process's own streams, for the game's writes as much as the host's.
    internal static void Install()
    {
        Console.SetOut(Writer(false));
        Console.SetError(Writer(true));
    }

    private static TextWriter Writer(bool error)
    {
        return TextWriter.Synchronized(new StreamWriter(new ConsoleStream(error)) { AutoFlush = true });
    }

    public override bool CanRead
    {
        get { return false; }
    }

    public override bool CanSeek
    {
        get { return false; }
    }

    public override bool CanWrite
    {
        get { return true; }
    }

    public override long Length
    {
        get { throw new NotSupportedException(); }
    }

    public override long Position
    {
        get { throw new NotSupportedException(); }
        set { throw new NotSupportedException(); }
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        Write(buffer.AsSpan(offset, count));
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        Native.IosConsoleWrite(error, buffer);
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        throw new NotSupportedException();
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        throw new NotSupportedException();
    }

    public override void SetLength(long value)
    {
        throw new NotSupportedException();
    }
}
