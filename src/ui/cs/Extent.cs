namespace Buckminster.Ui;

/// <summary>A measured size on one axis: the smallest size at which the content isn't broken, and the size it would take given unlimited room. Always 0 &lt;= Min &lt;= Natural.</summary>
public readonly record struct Extent(float Min, float Natural);

/// <summary>A measured height at a given width: the smallest height that doesn't break the content at that width, the height it would take with unlimited room, and the distance from the top to its first baseline if it has one. For text, Min equals Natural.</summary>
public readonly record struct ExtentHeight(float Min, float Natural, float? Baseline);
