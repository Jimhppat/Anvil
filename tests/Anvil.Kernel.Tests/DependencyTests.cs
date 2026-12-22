using System.Reflection;
using System.Runtime.InteropServices;

namespace Anvil.Kernel.Tests;

public class DependencyTests
{
    [Fact]
    public void Kernel_only_references_the_runtime_and_logging_abstractions()
    {
        var runtimeDirectory = RuntimeEnvironment.GetRuntimeDirectory();

        var external = Assembly.Load("Anvil.Kernel")
            .GetReferencedAssemblies()
            .Select(reference => reference.Name)
            .Where(name => name != "Microsoft.Extensions.Logging.Abstractions"
                && !File.Exists(Path.Combine(runtimeDirectory, $"{name}.dll")));

        Assert.Empty(external);
    }
}
