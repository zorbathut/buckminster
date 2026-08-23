namespace Buckminster;

// The opt-in per-frame render hook, deliberately NOT part of IModule (owner call): rendering is intrinsically order-critical, so a universal hook every module carries would invite render work with no ordering story. Engine.Render fans out to implementors in boot-list registration order for now; a real ordering story is a render-layer design input.
public interface IModuleRender
{
    void Render();
}
