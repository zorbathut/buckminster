namespace Buckminster;

// Opt-in per-frame render hook, deliberately not on IModule: rendering is order-critical, and a hook on every module would invite render work with no ordering story. Engine.Render uses boot-list order until the render layer designs one.
public interface IModuleRender
{
    void Render();
}
