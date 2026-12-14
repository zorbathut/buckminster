using System;

namespace Buckminster.Scene;

/// <summary>A signal carrying no argument, which a kind declares as a static field and its nodes emit (<see cref="Node.Emit(Signal)"/>). Signals are the same signal when their names are, ordinally.</summary>
public sealed class Signal
{
    /// <summary>A signal named <paramref name="name"/>.</summary>
    public Signal(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        Name = name;
    }

    /// <summary>The signal's name, which connections record.</summary>
    public string Name { get; }

    public override string ToString()
    {
        return Name;
    }
}

/// <summary>A signal carrying an argument of type <typeparamref name="T"/>, which must be recordable when the signal is queued across a clone or save.</summary>
public sealed class Signal<T>
{
    /// <summary>A signal named <paramref name="name"/>.</summary>
    public Signal(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        Name = name;
    }

    /// <summary>The signal's name, which connections record.</summary>
    public string Name { get; }

    public override string ToString()
    {
        return Name;
    }
}
