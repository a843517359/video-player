internal static class TestWorkspace
{
    public static string CreateFolder()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null
            && !(File.Exists(Path.Combine(directory.FullName, "global.json"))
                && Directory.Exists(Path.Combine(directory.FullName, "src"))))
            directory = directory.Parent;
        if (directory is null)
            throw new InvalidOperationException("Cannot find the repository root for test artifacts.");

        string folder = Path.Combine(directory.FullName, "artifacts", "tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }
}
