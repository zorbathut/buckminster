namespace Buckminster.Scene;

/// <summary>The plain holder: a non-spatial node that does nothing but hold any number of non-spatial children, in order.</summary>
public class Group : Node
{
    protected override void DeclareSlots(SlotDeclarations<Node> slots)
    {
        base.DeclareSlots(slots);
        slots.Declare<Node>(Slot.Children);
    }
}
