using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices.JavaScript;
using System.Threading.Tasks;
using Buckminster.Host.Web.Ffi;

namespace Buckminster.Host.Web;

/// <summary>The web host's bootstrap: what a project's generated web executable calls. Each window is a canvas the host appends to the page, and the engine iterates once per animation frame.</summary>
public static partial class HostWeb
{
    /// <summary>Starts a project in the page and returns once the engine is running; the browser's animation frames drive it from then on, and it shuts down when a module queues exit. A null usergame is a project with no code, which runs on its package modules alone (the stage package's canvas). The package modules are those of the project's closure, constructed by its generated executable (HostBoot.Start).</summary>
    public static async Task Start(string projectName, IUsergame? usergame, IReadOnlyList<IModule> packageModules)
    {
        await ImportHostScript();
        HostBoot.Start(projectName, usergame, packageModules, new HostWebPlatform());
        StartFrames(Frame);
    }

    // Calls frame once per animation frame, on this thread, until it returns false or throws. Internal for the frame-loop tests.
    internal static void StartFrames(Func<bool> frame)
    {
        // In this order, so a start that is refused leaves nothing registered.
        Native.WebFramesStart();
        HostFrames.Register(frame);
    }

    // One engine iteration per animation frame, rendering included, so a frame's canvas is presented when the frame returns (RenderSurface.Present). False stops the frames.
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

    // The host's page module, shipped inside this assembly (notice.js, then host.js, as one script) and imported from a data URL, so no page has to serve or name it. Internal for the canvas tests, which build the platform without Start.
    internal static async Task ImportHostScript()
    {
        await JSHost.ImportAsync(ModulePlatformWeb.JsModule, HostScriptUrl());
    }

    private static string HostScriptUrl()
    {
        using MemoryStream bytes = new MemoryStream();
        foreach (string script in new[] { "buckminster-notice.js", "buckminster-host.js" })
        {
            using Stream stream = typeof(HostWeb).Assembly.GetManifestResourceStream(script) ?? throw new InvalidOperationException($"Buckminster.Host.Web was built without its embedded {script}");
            stream.CopyTo(bytes);
        }
        return "data:text/javascript;base64," + Convert.ToBase64String(bytes.ToArray());
    }
}
