using System;
using System.Collections.Generic;

namespace Buckminster.Ui;

/// <summary>A value the UI itself owns (a panel's expanded flag, a window's position), made by <see cref="UiBuilder.State{T}"/> and kept as long as the call that made it keeps happening. Writing a different value asks for a run.</summary>
public sealed class UiState<T>
{
    private readonly UiReactive reactive;
    private T value;

    internal UiState(UiReactive reactive, T initial)
    {
        this.reactive = reactive;
        value = initial;
    }

    /// <summary>The value. Writing it is refused during a run (build code reads state, never writes it) and from another thread; an equal write does nothing.</summary>
    public T Value
    {
        get
        {
            return value;
        }
        set
        {
            reactive.CheckThread();
            if (reactive.IsRunning)
            {
                throw new InvalidOperationException("UI reactive: a state cell was written during a run; build code must only read state. Write it from a handler or an observer.");
            }
            if (EqualityComparer<T>.Default.Equals(this.value, value))
            {
                return;
            }
            this.value = value;
            reactive.Request();
        }
    }
}
