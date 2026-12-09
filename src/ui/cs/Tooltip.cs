using System;

namespace Buckminster.Ui;

/// <summary>What a node shows when a pointer rests on it (<see cref="Node.Tooltip"/>): text, or content built when it shows. It sits in the theme's tooltip look (<see cref="Theme.Tooltip"/>) in the topmost layer, below the node, takes no pointer and no focus, and goes when the pointer leaves, presses or Escape is pressed. A text tooltip is also the node's description to assistive tech, unless its <see cref="Node.Semantics"/> gives one.</summary>
public sealed record class Tooltip
{
    /// <summary>A tooltip showing <paramref name="text"/>, wrapped at the theme's tooltip width.</summary>
    public Tooltip(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        Text = text;
    }

    /// <summary>A tooltip showing what <paramref name="content"/> builds, a detached node of the root it's given, each time it shows.</summary>
    public Tooltip(Func<UiRoot, Node> content)
    {
        ArgumentNullException.ThrowIfNull(content);
        Content = content;
    }

    /// <summary>The text shown, or null for built content.</summary>
    public string? Text { get; }

    /// <summary>What builds the content, or null for text.</summary>
    public Func<UiRoot, Node>? Content { get; }
}
