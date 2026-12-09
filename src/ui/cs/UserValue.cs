using System;
using System.Collections.Generic;

namespace Buckminster.Ui;

/// <summary>Who changed a <see cref="UserValue{T}"/>.</summary>
public enum ValueOrigin
{
    /// <summary>The app wrote <see cref="UserValue{T}.Value"/>.</summary>
    App,
    /// <summary>The user changed it by interacting.</summary>
    User,
}

/// <summary>A value both the user (by interacting) and the app can change, such as a scroll offset or a slider's position. The two never trample each other:
/// <list type="bullet">
/// <item>An app write (<see cref="Value"/>) never raises <see cref="UserChanged"/>.</item>
/// <item><see cref="UserChanged"/> fires only for interaction.</item>
/// <item><see cref="Changed"/> observes both, with the origin.</item>
/// </list>
/// Uncontrolled (the default), a user change applies at once; an app that re-asserts the value every frame should make it controlled, or it overwrites the user each frame. <see cref="Controlled"/>, a user change is only proposed: the value shows the user's proposal and builds on it (several wheel notches in one frame), pending until the app writes the same value back (the echo a sim that knows nothing of the UI gives), or echoes or rejects its revision (<see cref="SetEcho"/>, <see cref="Reject"/>). A different app write while pending is held, and applies at the first app write once <see cref="PendingTimeout"/> seconds of the context's clock have passed with no echo, so a late echo never snaps the value back while a re-asserted correction still lands. App writes during an interaction (<see cref="Begin"/> to <see cref="Commit"/> or <see cref="Cancel"/>) are held, latest wins, and apply when it ends. Accepted limitation: equality can't tell a stale write from an echo once the user returns to a value shown earlier in the same pending stretch; revisions can.</summary>
public sealed class UserValue<T>
{
    private readonly Func<double?> clock;
    private readonly Func<T, T> check;
    private readonly Action<Action> commit;
    private double pendingTimeout = 1;
    // The value as the app last confirmed it, and what is shown: the user's pending proposal, or the app's value.
    private T appValue;
    private T shown;
    private bool pending;
    private double pendingSince;
    private int revision;
    private bool interacting;
    private T interactionStart;
    private bool held;
    private T heldValue;
    // Who made the shown value's latest change, for the Changed report a transaction makes at its end.
    private ValueOrigin lastOrigin;

    /// <summary>A value starting at <paramref name="initial"/>. <paramref name="clock"/> gives the owner's input clock (null when it has none, as when its root is attached to no <see cref="UiInput"/>; a held write then applies at once). <paramref name="check"/> validates every value either party writes, at the write, returning it (or a normalized form) or throwing to refuse it. <paramref name="commit"/> runs the action that shows a new value, so the owner applies it under its own invalidation and scope checks; it must run it, or throw to refuse, which leaves the value as it was.</summary>
    public UserValue(T initial, Func<double?> clock, Func<T, T> check, Action<Action> commit)
    {
        this.clock = clock;
        this.check = check;
        this.commit = commit;
        appValue = check(initial);
        shown = appValue;
        interactionStart = appValue;
        heldValue = appValue;
    }

    /// <summary>The value shown. Writing it is the app's channel.</summary>
    public T Value
    {
        get
        {
            return shown;
        }
        set
        {
            T valid = check(value);
            // The common case for an app re-asserting its value every frame, kept free of the transaction's allocation.
            if (!pending && !interacting && EqualityComparer<T>.Default.Equals(valid, shown))
            {
                return;
            }
            TransactAppWrite(valid);
        }
    }

    /// <summary>Whether user changes wait for the app to echo them. Default false.</summary>
    public bool Controlled { get; set; }

    /// <summary>How long a pending proposal waits for its echo before a different app write wins, in seconds. Default 1; finite and non-negative.</summary>
    public double PendingTimeout
    {
        get
        {
            return pendingTimeout;
        }
        set
        {
            if (!double.IsFinite(value) || value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "A pending timeout must be finite and non-negative.");
            }
            pendingTimeout = value;
        }
    }

    /// <summary>Whether a user proposal is waiting for the app's echo.</summary>
    public bool IsPending
    {
        get
        {
            return pending;
        }
    }

    /// <summary>Whether an interaction (a drag) is under way.</summary>
    public bool IsInteracting
    {
        get
        {
            return interacting;
        }
    }

    /// <summary>The user changed the value (uncontrolled), or asks for it (controlled), with the change's revision, which an app that round-trips it passes back to <see cref="SetEcho"/> or <see cref="Reject"/>. Fires for every step of a drag.</summary>
    public Action<T, int>? UserChanged { get; set; }

    /// <summary>An interaction ended with the user keeping its value (<see cref="Commit"/>): the drag's final value, for an app that acts once per drag.</summary>
    public Action<T>? Committed { get; set; }

    /// <summary>The shown value changed, by either party.</summary>
    public Action<T, ValueOrigin>? Changed { get; set; }

    /// <summary>Starts an interaction (a drag): app writes are held until it ends, and <see cref="Cancel"/> returns to the value at this point.</summary>
    public void Begin()
    {
        if (interacting)
        {
            throw new InvalidOperationException("A user value's interaction began twice; Commit or Cancel the first.");
        }
        interacting = true;
        interactionStart = shown;
    }

    /// <summary>The user changes the value to <paramref name="value"/>: for input behaviours and widgets, never the app.</summary>
    public void Propose(T value)
    {
        T valid = check(value);
        Transact(() => ProposeValid(valid));
        UserChanged?.Invoke(valid, revision);
    }

    /// <summary>Ends the interaction, keeping what the user did; a held app write then applies, unless a proposal is still waiting for its echo.</summary>
    public void Commit()
    {
        CheckInteracting();
        T kept = shown;
        Transact(() => EndInteraction());
        Committed?.Invoke(kept);
    }

    /// <summary>Ends the interaction, withdrawing the user's input: the value returns to where it began (as a user change), unless the app wrote during it, whose write then applies.</summary>
    public void Cancel()
    {
        CheckInteracting();
        T start = interactionStart;
        bool appWrote = held;
        Transact(() => EndInteraction());
        if (!appWrote && !EqualityComparer<T>.Default.Equals(shown, start))
        {
            Propose(start);
        }
    }

    /// <summary>The app's echo of the user change with <paramref name="echoed"/>'s revision: it ends the pending state at <paramref name="value"/>. An echo of an older revision is a late one, dropped.</summary>
    public void SetEcho(T value, int echoed)
    {
        T valid = check(value);
        if (echoed < revision)
        {
            // Expected: the user changed it again since; a newer echo is on its way.
            return;
        }
        Transact(() =>
        {
            pending = false;
            held = false;
            appValue = valid;
            Show(valid, ValueOrigin.App);
        });
    }

    /// <summary>The app refuses the user change with <paramref name="rejected"/>'s revision: the value returns to the app's (its latest write, if one was held).</summary>
    public void Reject(int rejected)
    {
        if (rejected < revision)
        {
            // Expected: a later proposal superseded it.
            return;
        }
        Transact(() =>
        {
            pending = false;
            T value = held ? heldValue : appValue;
            held = false;
            appValue = value;
            Show(value, ValueOrigin.App);
        });
    }

    // Apart from the setter so the closure's capture is allocated only on this path, not on every write.
    private void TransactAppWrite(T value)
    {
        Transact(() => AppWrite(value));
    }

    private void ProposeValid(T value)
    {
        revision++;
        if (Controlled)
        {
            pending = true;
            pendingSince = clock() ?? double.NegativeInfinity;
        }
        else
        {
            appValue = value;
        }
        Show(value, ValueOrigin.User);
    }

    private void AppWrite(T value)
    {
        // An interaction holds every app write, pending or not: the drag owns the value until it ends.
        if (interacting)
        {
            held = true;
            heldValue = value;
            if (pending && EqualityComparer<T>.Default.Equals(value, shown))
            {
                pending = false;
                held = false;
                appValue = value;
            }
            return;
        }
        if (pending)
        {
            if (EqualityComparer<T>.Default.Equals(value, shown))
            {
                // The echo: the app caught up with the user.
                pending = false;
                held = false;
                appValue = value;
                return;
            }
            held = true;
            heldValue = value;
            double? now = clock();
            if (now != null && now.Value - pendingSince < pendingTimeout)
            {
                return;
            }
            // No echo came in time: the app means it.
            pending = false;
            held = false;
        }
        appValue = value;
        Show(value, ValueOrigin.App);
    }

    private void EndInteraction()
    {
        interacting = false;
        if (held && !pending)
        {
            held = false;
            appValue = heldValue;
            Show(heldValue, ValueOrigin.App);
        }
    }

    private void CheckInteracting()
    {
        if (!interacting)
        {
            throw new InvalidOperationException("A user value's interaction ended without beginning.");
        }
    }

    // Runs a change all or nothing: if the owner refuses the shown value (or never applies it), every field is as it was.
    private void Transact(Action change)
    {
        (T, T, bool, double, int, bool, T, bool, T) saved = (appValue, shown, pending, pendingSince, revision, interacting, interactionStart, held, heldValue);
        T before = shown;
        try
        {
            change();
        }
        catch
        {
            (appValue, shown, pending, pendingSince, revision, interacting, interactionStart, held, heldValue) = saved;
            throw;
        }
        if (!EqualityComparer<T>.Default.Equals(before, shown))
        {
            Changed?.Invoke(shown, lastOrigin);
        }
    }

    private void Show(T value, ValueOrigin origin)
    {
        if (EqualityComparer<T>.Default.Equals(shown, value))
        {
            return;
        }
        bool applied = false;
        commit(() =>
        {
            shown = value;
            applied = true;
        });
        if (!applied)
        {
            throw new InvalidOperationException("A user value's owner didn't apply a new value; its commit must run the action it is given, or throw to refuse.");
        }
        lastOrigin = origin;
    }
}
