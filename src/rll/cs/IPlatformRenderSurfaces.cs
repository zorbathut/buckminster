using Buckminster.Ffi;
using Buckminster.Rll.Ffi;
using Buckminster.Windowing.Ffi;

namespace Buckminster;

// An optional capability of a platform module: making a render surface for one of its native windows. RenderContext.CreateSurface discovers it by testing the window's platform with `is`, so a platform that can't present simply doesn't implement it. Internal for the same reason as IPlatformWindowing: platform providers are IVT'd host assemblies.
internal interface IPlatformRenderSurfaces
{
    // A null RidSurface, already logged by the provider, when the window's handles can't be presented to.
    RidSurface CreateRenderSurface(RidWindow window, RidDemesne demesne);
}
