namespace Buckminster.Ui;

/// <summary>A node with no content and no children: a spacer, or a box that only its <see cref="UiNode.Style"/> or <see cref="UiNode.Painter"/> shows, as big as its size rules say.</summary>
public class UiBlank : UiNode
{
    /// <inheritdoc/>
    protected override Extent MeasureWidth(MeasureContext context)
    {
        return default;
    }

    /// <inheritdoc/>
    protected override ExtentHeight MeasureHeight(MeasureContext context, float width)
    {
        return default;
    }

    /// <inheritdoc/>
    protected override void Arrange(ArrangeContext context, Vector2F size)
    {
    }
}
