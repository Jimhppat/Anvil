using System.Reflection;
using System.Runtime.InteropServices;

namespace Anvil.Kernel.Tests;

public class DependencyTests
{
    // 核心不依赖外部：除 .NET 自带程序集外，只允许轻量的日志抽象。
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
