using System;

namespace Buckminster;

/// <summary>A dependency the engine called (a driver, a graphics provider, the OS windowing layer) broke its contract during the call. Report it against that dependency. It leaves the engine usable. Fault attribution says whose bug to report; it is not a taxonomy to branch on to recover domain behavior.</summary>
public sealed class EngineExternalException : Exception
{
    // Internal so only the engine raises it: a fault the engine didn't attribute would mislead the bug report.
    internal EngineExternalException(string message)
        : base(message)
    {
    }

    internal EngineExternalException(string message, Exception? inner)
        : base(message, inner)
    {
    }
}
