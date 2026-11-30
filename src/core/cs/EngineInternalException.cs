using System;

namespace Buckminster;

/// <summary>The engine reached a state that should be impossible: a Rust panic, a poisoned engine scope, or malformed data from the engine's own producers. Report it as an engine bug. Escaping Engine.PumpEvents, Tick or Render, it latches the engine until Shutdown and a fresh Initialize. Fault attribution says whose bug to report; it is not a taxonomy to branch on to recover domain behavior.</summary>
public sealed class EngineInternalException : Exception
{
    // Internal so only the engine raises it: a fault the engine didn't attribute would mislead the bug report.
    internal EngineInternalException(string message)
        : base(message)
    {
    }

    internal EngineInternalException(string message, Exception? inner)
        : base(message, inner)
    {
    }
}
