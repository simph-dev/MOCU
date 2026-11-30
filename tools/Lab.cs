// The lab's platform for the analysis tools: config/rig-setup.json and the
// calibrations it names, the same files the probe and the daemon read. The
// repository is found by walking up from the executable, which the build puts
// under build/ inside it.
using Simph.Moog;

static class Lab
{
    public static readonly string Repository = FindRepository();

    public static readonly RigSetup Setup = RigSetup.Load(Path.Combine(Repository, "config", "rig-setup.json"));

    private static string FindRepository()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder != null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "Simph.sln")))
                return folder.FullName;
        }

        throw new DirectoryNotFoundException($"No Simph.sln above {AppContext.BaseDirectory}.");
    }
}
