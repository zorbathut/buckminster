namespace Buckminster.Input;

/// <summary>Assistive tech asked a node of a window's semantics tree to do something: <see cref="Node"/> is its id in the last update the window was pushed, which may have left the tree since. <see cref="Number"/> and <see cref="Text"/> carry a SetValue's new value, a range's or a text field's.</summary>
public readonly record struct SemanticActionEventData(ulong Node, SemanticAction Action, double Number, string Text);
