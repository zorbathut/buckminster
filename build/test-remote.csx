// Buckminster's remote test pipeline (build/README.md). build/test_remote.py copies this directory's pipeline files into every snapshot it pushes, under .ilmarinen-remote/, and the server compiles this script from there: the harness is always the client's, whatever commit is under test. Only the Dockerfile is the tested tree's own.
//
// The image is built from the overlay directory alone, never /workspace, which holds the persistent caches (src/target, .tools) and would all be sent to the docker daemon on every build. Its tag names the Dockerfile's content (@@IMAGE_HASH@@, filled in by the client), so jobs of different Dockerfiles on one docker daemon never retag each other's image.

// A workspace of its own: sharing one with another pipeline would rebuild whenever their jobs alternate.
Workspace("buckminster-test-remote");

var image = Step<ImageRef>("image")
    .Image("docker:cli")
    .Run(async ctx =>
    {
        return await ctx.BuildImage("/workspace/.ilmarinen-remote/Dockerfile", "buckminster-test-remote:@@IMAGE_HASH@@", "/workspace/.ilmarinen-remote");
    });

Step("test")
    .Image(() => image.Output!)
    .Run(async ctx =>
    {
        await ctx.Shell("python3 /workspace/.ilmarinen-remote/worker.py");
        // The verdict first: if the outputs fail to upload, the client still learns how the run went.
        await ctx.SaveArtifact(".ilmarinen-remote/result.json");
        await ctx.SaveArtifact(".ilmarinen-remote/out.tar.gz");
    });
