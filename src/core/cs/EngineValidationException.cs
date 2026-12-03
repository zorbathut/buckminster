using System;

namespace Buckminster;

/// <summary>A provider (the graphics API's validation layer) rejected an operation the caller issued: the caller's bug, like the InvalidOperationException a stale handle raises. The call's handles were valid, so any object it consumed is gone, and its wrapper is retired. Desktop only: on web the provider answers on a later turn, so the call succeeds (a create returns an invalid object) and the next RenderContext.Pump logs the error instead; never rely on catching this.</summary>
public sealed class EngineValidationException : InvalidOperationException
{
    // Internal so only the engine raises it: the binding retires consumed wrappers on exactly this type.
    internal EngineValidationException(string message, Exception? inner)
        : base(message, inner)
    {
    }
}
