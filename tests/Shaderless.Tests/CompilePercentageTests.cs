using Shaderless.Core.Pipelines;

namespace Shaderless.Tests;

[TestClass]
public class CompilePercentageTests
{
    [TestMethod]
    public void Percentage_MapsOnto5To99_AndNeverGoesBack()
    {
        double pct = 5;
        double Next(int done, int total) => pct = ShaderCompilerCoordinator.CompilePercentage(pct, done, total);

        Assert.AreEqual(5.0, Next(0, 1000));
        Assert.AreEqual(7.2, Next(23, 1000));
        Assert.AreEqual(52.0, Next(500, 1000));
        Assert.AreEqual(52.0, Next(500, 2000), "a larger total doesn't take it back");
        Assert.AreEqual(52.0, Next(10, 1000), "nor a count that starts again");
        Assert.AreEqual(52.0, Next(10, 0));
        Assert.AreEqual(99.0, Next(1200, 1000));
    }
}
