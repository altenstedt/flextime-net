namespace Test.Flextime;

/// <summary>
/// Symbolic links for tests that replace one.  Windows lets only an
/// administrator, or anyone in Developer Mode, create one: CI's Windows
/// runner can, so the test runs there and skips on a plain desktop.
/// </summary>
public static class SymbolicLinks
{
    public static void CreateOrSkip(string path, string target)
    {
        try
        {
            File.CreateSymbolicLink(path, target);
        }
        catch (IOException exception) when (OperatingSystem.IsWindows())
        {
            Assert.Skip($"Cannot create a symbolic link here: {exception.Message}");
        }
    }
}
