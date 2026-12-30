using System;
using Buckminster.Os;

namespace Buckminster.Stage;

/// <summary>What the stage does when its main window's close is requested.</summary>
public enum StageClose
{
    /// <summary>Destroy the main window, which quits.</summary>
    Quit,

    /// <summary>Nothing: the game handles <see cref="Window.CloseRequested"/> itself, and destroying the main window quits.</summary>
    None,
}

/// <summary>The stage's main window, as a game sets it up before boot (in its usergame's Compose, through <see cref="ModuleStage.From"/>). Writes are refused once the stage has initialized.</summary>
public sealed class StageSettings
{
    private string? title;
    private uint width = 1280;
    private uint height = 720;
    private WindowSizeUnit unit = WindowSizeUnit.Logical;
    private StageClose close = StageClose.Quit;
    private Func<Image<Rgba8>>? loadingPicture;
    private Color loadingBackground = Color.Linear(0f, 0f, 0f, 1f);
    private bool frozen;

    internal StageSettings()
    {
    }

    /// <summary>The main window's title; null, the default, for the project's name.</summary>
    public string? Title
    {
        get { return title; }
        set { Write(); title = value; }
    }

    /// <summary>The main window's width in <see cref="Unit"/>; 1280 by default.</summary>
    public uint Width
    {
        get { return width; }
        set { Write(); width = value; }
    }

    /// <summary>The main window's height in <see cref="Unit"/>; 720 by default.</summary>
    public uint Height
    {
        get { return height; }
        set { Write(); height = value; }
    }

    /// <summary>The unit of <see cref="Width"/> and <see cref="Height"/>; logical by default.</summary>
    public WindowSizeUnit Unit
    {
        get { return unit; }
        set { Write(); unit = value; }
    }

    /// <summary>What a close request on the main window does; <see cref="StageClose.Quit"/> by default.</summary>
    public StageClose Close
    {
        get { return close; }
        set { Write(); close = value; }
    }

    /// <summary>What the main window shows from its GPU's start until the game's first frame, whatever its size becomes, though not while the usergame's Started keeps the thread: a function returning straight-alpha sRGB pixels, such as a decoded file's, shown whole, centered and as large as fits, over <see cref="LoadingBackground"/>. It's called once, when the window is open and the GPU has started, so the time it takes delays the picture and the load but not the window, and not at all on a run that shows nothing. A throw stops the engine, as one from the usergame's Started does. The scene trees don't hear of what is clicked or pressed on it; what subscribes to the window's own events, the UI included, does, so a click on the picture can reach a button made in Started. Null, the default, shows the background alone.</summary>
    public Func<Image<Rgba8>>? LoadingPicture
    {
        get { return loadingPicture; }
        set { Write(); loadingPicture = value; }
    }

    /// <summary>What fills the main window around <see cref="LoadingPicture"/> and behind it; black by default. The window is opaque, so its alpha shows nothing.</summary>
    public Color LoadingBackground
    {
        get { return loadingBackground; }
        set { Write(); loadingBackground = value; }
    }

    internal void Freeze()
    {
        frozen = true;
    }

    private void Write()
    {
        if (frozen)
        {
            throw new InvalidOperationException("the stage's settings are set before boot (in a usergame's Compose); the stage has already initialized");
        }
    }
}
