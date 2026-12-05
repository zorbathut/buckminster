using Buckminster.Os;
using Buckminster.Rll;

namespace Buckminster.Host;

/// <summary>What a project with no code runs, for IHostPlatform.NoCodeModule to hand out. A stand-in until project.xml's runtime sections configure it.</summary>
public static class NoCode
{
    /// <summary>For a windowed platform: one window titled with the project's name, cleared to black, quitting on close. Needs the boot list's ModuleWindow.</summary>
    public static IModule Window(string projectName)
    {
        return new ModuleWindowDefault(projectName);
    }
}
