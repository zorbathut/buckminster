using System;

namespace Buckminster.Ui;

public sealed partial class UiInput
{
    // A tooltip that went away less than this long ago lets the next show after TooltipReshowDelay, so moving along a toolbar shows each at once.
    private const double TooltipReshowWindow = 0.5;
    private double tooltipHiddenAt = double.NegativeInfinity;
    private double tooltipDelay = 0.5;
    private double tooltipReshowDelay = 0.05;

    /// <summary>How long, in seconds of the context's clock (<see cref="Update"/>), a pointer must rest on a node before its tooltip shows. Default 0.5.</summary>
    public double TooltipDelay
    {
        get
        {
            return tooltipDelay;
        }
        set
        {
            tooltipDelay = CheckDelay(value, nameof(TooltipDelay));
        }
    }

    /// <summary>The delay instead of <see cref="TooltipDelay"/> when another tooltip went away just before, so moving from one node to the next shows each at once. Default 0.05.</summary>
    public double TooltipReshowDelay
    {
        get
        {
            return tooltipReshowDelay;
        }
        set
        {
            tooltipReshowDelay = CheckDelay(value, nameof(TooltipReshowDelay));
        }
    }

    private static double CheckDelay(double value, string name)
    {
        if (!double.IsFinite(value) || value < 0)
        {
            throw new ArgumentOutOfRangeException(name, value, "UI input: a delay must be finite and non-negative.");
        }
        return value;
    }

    // Back (Escape, by default) puts away the tooltips of the user's pointers.
    private void DismissTooltips(UiUser user)
    {
        foreach (Pointer pointer in pointerOrder)
        {
            if (pointer.User == user)
            {
                pointers[pointer].TooltipDismissed = true;
            }
        }
    }

    // The invariant on tooltips, settled at the end of every call: each pointer's is shown exactly while it has rested on a node with a tooltip for the delay with no press under way, and no press or Escape put it away since it arrived there.
    private void EnsureTooltips()
    {
        foreach (Pointer pointer in pointerOrder)
        {
            PointerState state = pointers[pointer];
            // A press under way leaves hover on the pressed node, so it doesn't count as moving on; the press itself put the tooltip away.
            UiNode? resting = state.Surface != null && pointer.Kind != PointerKind.Touch ? Resting(state) : null;
            if (resting != state.TooltipNode || (resting != null && resting.Tooltip!.Text != state.TooltipText))
            {
                HideTooltip(state);
                state.TooltipNode = resting;
                state.TooltipText = resting?.Tooltip!.Text;
                state.TooltipSince = now;
                state.TooltipDismissed = false;
            }
            if (state.TooltipDismissed)
            {
                HideTooltip(state);
                continue;
            }
            if (state.TooltipPopup != null && !IsOpen(state.TooltipPopup))
            {
                // Closed by someone else (its layer's owner), so it waits for the pointer to move on.
                state.TooltipPopup = null;
                state.TooltipDismissed = true;
                continue;
            }
            if (resting != null && state.TooltipPopup == null && state.Sequence == null)
            {
                double delay = state.TooltipSince - tooltipHiddenAt <= TooltipReshowWindow ? tooltipReshowDelay : tooltipDelay;
                if (now - state.TooltipSince >= delay)
                {
                    state.TooltipPopup = ShowTooltip(resting, resting.Tooltip!);
                    // Content that failed to build is reported once, and waits for the pointer to move on.
                    state.TooltipDismissed = state.TooltipPopup == null;
                }
            }
        }
    }

    // The deepest hovered node with a tooltip, if it can still hear input.
    private UiNode? Resting(PointerState state)
    {
        foreach (UiNode node in state.Hovered)
        {
            if (node.Tooltip != null)
            {
                return Reachable(node) ? node : null;
            }
        }
        return null;
    }

    private Popup? ShowTooltip(UiNode target, Tooltip tooltip)
    {
        UiRoot root = target.Root!;
        StyleTooltip look = root.Theme.Tooltip;
        UiNode box = new UiNode();
        box.StyleSlot = StyleSlot.Tooltip;
        box.Hit = HitMode.None;
        if (tooltip.Text != null)
        {
            box.Layout = new LayoutText(tooltip.Text) { WrapWidth = look.WrapWidth };
        }
        else
        {
            UiNode? content = null;
            bool built = Call(target, "tooltip content", () =>
            {
                content = tooltip.Content!();
                if (content != null && content.Root == null && content.Parent == null)
                {
                    // Within the call, so content this root can't show is reported as the app's failure.
                    root.Join(content);
                }
            });
            if (!built)
            {
                return null;
            }
            if (content == null || content.Root != root || content.Parent != null || content.RootInfo != null)
            {
                Log.Error($"UI input: node {target.Id}'s tooltip built {(content == null ? "nothing" : $"node {content.Id}, which isn't a detached node of its root")}; it shows nothing until the pointer moves on.", "ui");
                return null;
            }
            box.Layout = new LayoutStack(Axis.Vertical);
            box.Add(content);
        }
        Layer top = root.Layers[^1];
        return top.OpenTransient(box, target, new Placement(target, PlacementSide.Bottom, Align.Start, look.Offset, Flip: true, Clamp: true));
    }

    private void HideTooltip(PointerState state)
    {
        if (state.TooltipPopup is Popup popup)
        {
            if (IsOpen(popup))
            {
                popup.Layer.Close(popup);
            }
            state.TooltipPopup = null;
            tooltipHiddenAt = now;
        }
    }

    private static bool IsOpen(Popup popup)
    {
        return popup.Layer.PopupList.Contains(popup);
    }
}
