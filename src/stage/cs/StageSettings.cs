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
