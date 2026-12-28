using System;
using System.IO;
using Buckminster.Ffi;

namespace Buckminster.Host;

/// <summary>The console of a host whose platform's .NET writes it somewhere else than the process's own output streams, as a phone's writes the system log.</summary>
[ApiAudience(ApiAudiences.Host)]
public static class HostConsole
{
    /// <summary>Points Console's output at the process's own standard output and standard error, for the game's writes as much as the host's, so whoever reads those gets the two apart and what Rust writes there in its place. Those streams must lead somewhere: a host whose platform discards an app's sends them on first.</summary>
    public static void UseProcessStreams()
    {
        Console.SetOut(Writer(false));
        Console.SetError(Writer(true));
    }

    private static TextWriter Writer(bool error)
    {
        return TextWriter.Synchronized(new StreamWriter(new ProcessStream(error)) { AutoFlush = true });
    }

    // One of the process's output streams.
    private sealed class ProcessStream : Stream
    {
        private readonly bool error;

        internal ProcessStream(bool error)
        {
            this.error = error;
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
            Native.ConsoleWrite(error, buffer);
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
}
