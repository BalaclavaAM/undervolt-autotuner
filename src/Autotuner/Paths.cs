namespace Autotuner
{
    public static class Paths
    {
        // Walks up from the binary location and the current directory looking for
        // the repo root (marked by CLAUDE.md or .git). Needed because the tool runs
        // from bin/Debug/... but tools/ and logs/ live at the repo root.
        public static string? FindRepoRoot()
        {
            foreach (var start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
            {
                var dir = new DirectoryInfo(start);
                while (dir != null)
                {
                    if (File.Exists(Path.Combine(dir.FullName, "CLAUDE.md")) ||
                        Directory.Exists(Path.Combine(dir.FullName, ".git")))
                        return dir.FullName;
                    dir = dir.Parent;
                }
            }
            return null;
        }

        public static string? FindYCruncher()
        {
            var root = FindRepoRoot();
            if (root == null) return null;
            string exe = Path.Combine(root, "tools", "y-cruncher", "y-cruncher.exe");
            return File.Exists(exe) ? exe : null;
        }

        public static string LogsDir()
        {
            var root = FindRepoRoot() ?? Environment.CurrentDirectory;
            return Path.Combine(root, "logs");
        }
    }
}
