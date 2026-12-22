using System.Reflection;
using System.Runtime.InteropServices;

namespace Anvil.Application.Tests;

public class ApplicationDependencyTests
{
    // 应用门面层只依赖核心层，隔离数据库与硬件依赖。
    [Fact]
    public void Application_only_references_kernel_and_runtime()
    {
        var runtimeDir = RuntimeEnvironment.GetRuntimeDirectory();

        var external = Assembly.Load("Anvil.Application")
            .GetReferencedAssemblies()
            .Select(r => r.Name)
            .Where(name => name is not ("Anvil.Kernel" or "Microsoft.Extensions.Logging.Abstractions")
                && !File.Exists(Path.Combine(runtimeDir, $"{name}.dll")));

        Assert.Empty(external);
    }
}
