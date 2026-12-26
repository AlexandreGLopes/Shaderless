using Shaderless.Engine.App;

namespace Shaderless.Tests;

/// <summary>Tests that scan installed games load Oodle: into a cache owned by the build, never the app's data folder.</summary>
[TestClass]
public static class CodecsTestCache
{
    [AssemblyInitialize]
    public static void Init(TestContext _) => Codecs.DirOverride = Path.Combine(AppContext.BaseDirectory, "codecs");
}
