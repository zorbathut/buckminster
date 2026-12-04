using Buckminster.Ffi;
using Buckminster.Rll.Ffi;
using Buckminster.Windowing.Ffi;

namespace Buckminster.Hosting;

// RenderContext.CreateSurface discovers it by testing the window's platform with `is`, so a platform that can't present simply doesn't implement it.
/// <summary>An optional capability of a platform module that implements IPlatformWindowing: making a render surface for one of its native windows.</summary>
public interface IPlatformRenderSurfaces
{
    /// <summary>A surface for `window` in `demesne`; a null RidSurface, with the reason logged by the provider, when the window's handles can't be presented to.</summary>
    RidSurface CreateRenderSurface(RidWindow window, RidDemesne demesne);
}
