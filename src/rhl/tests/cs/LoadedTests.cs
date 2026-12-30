using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Buckminster.Rhl;
using Buckminster.Rll;
using NUnit.Framework;

namespace Buckminster.Tests;

// What a renderer lists as loaded, and two such lists compared. On a renderer with no GPU, which keeps the same list.
[TestFixture]
public class LoadedTests
{
    private static readonly VertexLayout Layout = new VertexLayout(8, [new VertexElement("POSITION", 0, RenderVertexFormat.Float32x2, 0)]);

    private static Texture Small(Renderer renderer, string? name)
    {
        return renderer.CreateTexture<byte>(4, 2, RenderTextureFormat.Rgba8UnormSrgb, new byte[32], TextureContents.ColorPremultiplied, name);
    }

    private static int Line([CallerLineNumber] int line = 0)
    {
        return line;
    }

    [Test]
    public void EachKind_IsListedOldestFirst_WithItsNameOwnerSizeAndCall()
    {
        using Renderer renderer = Renderer.WithoutGpu();
        // Held, or the collector could take them off the list first.
        List<object> made = new List<object>();
        int line = Line();
        made.Add(renderer.CreateTexture<byte>(4, 2, RenderTextureFormat.Rgba8UnormSrgb, new byte[32], TextureContents.ColorPremultiplied, "bytes"));
        made.Add(renderer.CreateTexture(new Image<Rgba8>(3, 2, new Rgba8[6]), TextureContents.Data, "image", "TestOwner"));
        made.Add(renderer.CreateSampler(RenderFilterMode.Linear, RenderAddressMode.ClampToEdge));
        made.Add(renderer.CreateDepthTarget(4, 5));
        made.Add(renderer.CreateMesh<Vector2>(new Vector2[3], Layout, new ushort[] { 0, 1, 2 }));
        made.Add(renderer.CreateMesh<Vector2>(new Vector2[3], Layout, new uint[] { 0, 1, 2 }));
        ShaderSetQuad.Material material = new ShaderSetQuad.Material(renderer, "typed");
        made.Add(material.Untyped.ShaderSet.CreateMaterial("untyped"));
        made.Add(renderer.CreateTexture([new Image<Rgba8>(4, 2), new Image<Rgba8>(2, 1), new Image<Rgba8>(1, 1)], TextureContents.Data, "levels"));
        made.Add(renderer.CreateSampler(RenderFilterMode.Nearest, RenderFilterMode.Linear, RenderMipmapFilterMode.Linear, RenderAddressMode.Repeat, "filters"));

        LoadedSnapshot loaded = renderer.Loaded();
        GC.KeepAlive(made);
        GC.KeepAlive(material);
        IReadOnlyList<LoadedItem> items = loaded.Items;
        Assert.That(items.Select(item => (item.Type, item.Name, item.Owner, item.Line - line)), Is.EqualTo(new (Type, string?, string?, int)[]
        {
            (typeof(Texture), "bytes", null, 1),
            (typeof(Texture), "image", "TestOwner", 2),
            (typeof(Sampler), null, null, 3),
            (typeof(DepthTarget), null, null, 4),
            (typeof(Mesh), null, null, 5),
            (typeof(Mesh), null, null, 6),
            (typeof(ShaderSet), material.Untyped.ShaderSet.Document.Name, null, 7),
            (typeof(Material), "typed", null, 7),
            (typeof(Material), "untyped", null, 8),
            (typeof(Texture), "levels", null, 9),
            (typeof(Sampler), "filters", null, 10),
        }));
        Assert.That(items.Select(item => Path.GetFileName(item.File)), Is.All.EqualTo("LoadedTests.cs"));
        Assert.That(items.Where(item => item.Type != typeof(ShaderSet)).Select(item => item.Bytes), Is.EqualTo(new ulong[] { 32, 24, 0, 80, 30, 36, 16, 16, 44, 0 }), "a tint is one float4, and a texture counts all its levels");
        Assert.That(items.Single(item => item.Type == typeof(ShaderSet)).Bytes, Is.GreaterThan(0));
        Assert.That(loaded.Bytes, Is.EqualTo(items.Aggregate(0ul, (sum, item) => sum + item.Bytes)));
        Assert.That(items.Select(item => item.Id), Is.Ordered.And.Unique);
    }

    [Test]
    public void Since_GivesWhatCameAndWent()
    {
        using Renderer renderer = Renderer.WithoutGpu();
        Texture kept = Small(renderer, "kept");
        Texture gone = Small(renderer, "gone");
        LoadedSnapshot before = renderer.Loaded();
        gone.Dispose();
        Small(renderer, "brief").Dispose();
        Texture added = Small(renderer, "new");
        LoadedSnapshot after = renderer.Loaded();
        LoadedDiff diff = after.Since(before);
        Assert.That(diff.Added.Select(item => item.Name), Is.EqualTo(new[] { "new" }));
        Assert.That(diff.Removed.Select(item => item.Name), Is.EqualTo(new[] { "gone" }));
        Assert.That(diff.Added[0].Id, Is.GreaterThan(before.Items[^1].Id + 1), "the brief one's id isn't used again");
        LoadedDiff none = after.Since(after);
        Assert.That((none.Added.Count, none.Removed.Count), Is.EqualTo((0, 0)));
        GC.KeepAlive(kept);
        GC.KeepAlive(added);
    }

    [Test]
    public void Since_RefusesAnotherRenderersSnapshot()
    {
        using Renderer renderer = Renderer.WithoutGpu();
        using Renderer other = Renderer.WithoutGpu();
        Assert.Throws<ArgumentException>(() => renderer.Loaded().Since(other.Loaded()));
    }

    // In the engine's own tests, engine code that doesn't say it made something is refused; a game's file isn't engine code.
    [Test]
    public void EngineCode_ThatDoesntNameItself_IsRefused()
    {
        using Renderer renderer = Renderer.WithoutGpu();
        Assert.Throws<InvalidOperationException>(() => renderer.CreateDepthTarget(1, 1, file: "./src/ui/cs/UiRenderer.cs"));
        Assert.Throws<InvalidOperationException>(() => renderer.CreateDepthTarget(1, 1, file: "./src\\ui\\cs\\UiRenderer.cs"));
        Assert.DoesNotThrow(() => renderer.CreateDepthTarget(1, 1, owner: "UiRenderer", file: "./src/ui/cs/UiRenderer.cs"));
        Assert.DoesNotThrow(() => renderer.CreateDepthTarget(1, 1, file: "./Game.cs"));
    }

    [Test]
    public void Loaded_IsRefusedToSimCode()
    {
        using Renderer renderer = Renderer.WithoutGpu();
        using (SimLockout.Enter())
        {
            Assert.Throws<InvalidOperationException>(() => renderer.Loaded());
        }
    }

    // Being listed, and being in a snapshot, keep nothing alive: what's dropped is collected, leaves the list and is counted. Something that goes with another isn't counted, being nobody's to dispose.
    [Test]
    public async Task ADroppedObject_IsCollected_LeavesTheList_AndIsCounted()
    {
        using Renderer renderer = Renderer.WithoutGpu();
        LoadedSnapshot held = MakeAndDrop(renderer);
        Assert.That(held.Items, Has.Count.EqualTo(3));
        for (int turn = 0; turn < 500 && renderer.Loaded().Items.Count > 1; ++turn)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            await TestTurn.Next();
        }
        LoadedSnapshot after = renderer.Loaded();
        Assert.That(after.Items.Select(item => item.Type), Is.EqualTo(new[] { typeof(ShaderSet) }));
        Assert.That((held.Collected, after.Collected), Is.EqualTo((0ul, 1ul)));
    }

    // Its own frame, so no local of the test's keeps them from being collected.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static LoadedSnapshot MakeAndDrop(Renderer renderer)
    {
        Texture texture = Small(renderer, "dropped");
        ShaderSetQuad.Material material = new ShaderSetQuad.Material(renderer);
        material.Untyped.DisposeWith(texture);
        LoadedSnapshot loaded = renderer.Loaded();
        GC.KeepAlive(texture);
        GC.KeepAlive(material);
        return loaded;
    }

    // Every public call that makes something the renderer lists says where it was made from, or the list couldn't. A shader set names itself.
    [Test]
    public void EveryCallThatMakesOne_TakesANameAnOwnerAndTheCallersLine()
    {
        Type[] listed = [typeof(Texture), typeof(Material), typeof(Mesh), typeof(Sampler), typeof(DepthTarget), typeof(ShaderSet)];
        MethodInfo[] makers = typeof(Renderer).Assembly.GetExportedTypes()
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Where(method => !method.IsSpecialName && listed.Contains(method.ReturnType) && method.Name != nameof(Pass.CreateMeshTransient))
            .ToArray();
        Assert.That(makers.Select(method => method.ReturnType).Distinct(), Is.EquivalentTo(listed));
        foreach (MethodInfo maker in makers)
        {
            string[] names = maker.GetParameters().Select(parameter => parameter.Name!).ToArray();
            string[] expected = maker.ReturnType == typeof(ShaderSet) ? ["owner", "file", "line"] : ["name", "owner", "file", "line"];
            Assert.That(names.TakeLast(expected.Length), Is.EqualTo(expected), maker.ToString());
            Assert.That(maker.GetParameters()[^2].IsDefined(typeof(CallerFilePathAttribute)) && maker.GetParameters()[^1].IsDefined(typeof(CallerLineNumberAttribute)), Is.True, maker.ToString());
        }
    }
}
