using System.Runtime.CompilerServices;
using STools.Features.Search;
using Xunit;
[assembly: CollectionBehavior(DisableTestParallelization = true)]
namespace STools.Rebuild.Tests;
internal static class TestEnvironment
{
    [ModuleInitializer]
    internal static void Initialize() => Environment.SetEnvironmentVariable("STOOLS_DATA_DIR",Path.Combine(Path.GetTempPath(),"STools.Rebuild.Tests",Guid.NewGuid().ToString("N")));

    internal static string SearchFixturePath(string suite)
    {
        string root = Path.GetTempPath();
        if (SearchPolicy.IsNoiseDirectoryPath(root))
            root = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        return Path.Combine(root, "STools.Rebuild.Tests", suite, Guid.NewGuid().ToString("N"));
    }
}
