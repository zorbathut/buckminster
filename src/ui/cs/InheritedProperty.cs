namespace Buckminster.Ui;

/// <summary>A value that a node takes from its nearest ancestor that sets it, such as <see cref="UiNode.Direction"/>; popup content inherits through its owner. Changing it marks every node that inherits it with <see cref="Invalidation"/>.</summary>
public sealed class InheritedProperty<T>
{
    /// <summary>Declares an inherited value: <paramref name="name"/> appears in errors, <paramref name="defaultValue"/> applies where no ancestor sets it.</summary>
    public InheritedProperty(string name, T defaultValue, Invalidation invalidation)
    {
        Name = name;
        DefaultValue = defaultValue;
        Invalidation = invalidation;
    }

    /// <summary>The name used in errors.</summary>
    public string Name { get; }

    /// <summary>The value where no ancestor sets one.</summary>
    public T DefaultValue { get; }

    /// <summary>What a change makes stale on the nodes that inherit it. Only measure-class values can be read while measuring.</summary>
    public Invalidation Invalidation { get; }
}
