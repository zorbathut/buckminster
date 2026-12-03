using System;
using System.IO;
using System.Runtime.InteropServices.JavaScript;
using System.Threading.Tasks;
using Buckminster.Host.Web;

namespace Buckminster;

/// <summary>The web host's bootstrap: what a project's generated web executable calls. Each window is a canvas the host appends to the page, and the engine iterates once per animation frame.</summary>
public static partial class HostWeb
{
    /// <summary>Starts a project in the page and returns once the engine is running; the browser's animation frames drive it from then on, and it shuts down when a module queues exit. A null usergame is a project with no code: a canvas titled projectName, cleared to black.</summary>
    public static async Task Start(string projectName, IUsergame? usergame)
    {
        await ImportHostScript();
        ModulePlatformWeb platform = new ModulePlatformWeb();
        ModuleEvents events = new ModuleEvents(platform);
        ModuleWindow moduleWindow = new ModuleWindow(events, platform);
        HostBootstrap.Initialize(projectName, usergame, [platform, events, moduleWindow], () => new ModuleWindowDefault(moduleWindow, projectName));
        RequestFrames(Frame);
    }

    // One engine iteration per animation frame, rendering included, so a frame's canvas is presented when the callback returns (RenderSurface.Present). False stops the frames.
    private static bool Frame()
    {
        MainLoop.Iterate();
        if (!Engine.ExitQueued)
        {
            return true;
        }
        Console.WriteLine($"finished after {Engine.TickCount} ticks, shutting down clean");
        Engine.Shutdown();
        return false;
    }

    // The host's page module, shipped inside this assembly (host.js) and imported from a data URL, so no page has to serve or name it. Internal for the canvas tests, which build the platform without Start.
    internal static async Task ImportHostScript()
    {
        await JSHost.ImportAsync(ModulePlatformWeb.JsModule, HostScriptUrl());
    }

    private static string HostScriptUrl()
    {
        using Stream stream = typeof(HostWeb).Assembly.GetManifestResourceStream("buckminster-host.js") ?? throw new InvalidOperationException("Buckminster.Host.Web was built without its embedded buckminster-host.js");
        using MemoryStream bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return "data:text/javascript;base64," + Convert.ToBase64String(bytes.ToArray());
    }

    [JSImport("requestFrames", ModulePlatformWeb.JsModule)]
    private static partial void RequestFrames([JSMarshalAs<JSType.Function<JSType.Boolean>>] Func<bool> frame);
}
