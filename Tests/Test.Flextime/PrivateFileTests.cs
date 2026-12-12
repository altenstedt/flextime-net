using System.Text;
using Flextime;

namespace Test.Flextime;

public class PrivateFileTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), $"flextime-private-file-tests-{Guid.NewGuid():N}");

    public PrivateFileTests()
    {
        Directory.CreateDirectory(folder);
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(folder, recursive: true);
    }

    private string FilePath => Path.Combine(folder, "state.txt");

    private static void Write(string path, string text) =>
        PrivateFile.Replace(path, stream => stream.Write(Encoding.UTF8.GetBytes(text)));

    [Fact]
    public void Replaces_with_posix_semantics_on_ntfs()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The rename with POSIX semantics is Windows only.");
        Assert.SkipUnless(IsNtfs(folder), "Not on NTFS.");

        Write(FilePath, "first");
        Write(FilePath, "second");

        // The fallback to File.Move also gives the right file, so only
        // this tells that the struct the rename reads was right.
        Assert.True(PrivateFile.LastRenameWasPosix);
        Assert.Equal("second", File.ReadAllText(FilePath));
        Assert.Equal(new[] { FilePath }, Directory.GetFiles(folder));
    }

    [Fact]
    public void The_rename_info_is_laid_out_as_windows_reads_it()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "FILE_RENAME_INFO is Windows only.");

        // Flags, padding to the handle on 64 bits, the handle, the length.
        Assert.Equal(Environment.Is64BitProcess ? 20 : 12, PrivateFile.RenameInfoNameOffset);
        Assert.Equal(Environment.Is64BitProcess ? 24 : 12, PrivateFile.RenameInfoSize);
    }

    [Fact]
    public void The_fallback_replaces_a_file_nobody_reads()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The fallback is Windows only.");

        Write(FilePath, "first");
        PrivateFile.ReplaceWithMove(FilePath, stream => stream.Write("second"u8));

        Assert.False(PrivateFile.LastRenameWasPosix);
        Assert.Equal("second", File.ReadAllText(FilePath));
        Assert.Equal(new[] { FilePath }, Directory.GetFiles(folder));
    }

    [Fact]
    public void The_fallback_cannot_replace_a_file_being_read()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The fallback is Windows only.");

        Write(FilePath, "first");

        using (new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            // Why the rename with POSIX semantics: File.Move refuses any
            // target that is open.
            var exception = Record.Exception(() => PrivateFile.ReplaceWithMove(FilePath, stream => stream.Write("second"u8)));

            Assert.True(exception is IOException or UnauthorizedAccessException, exception?.ToString());
        }

        Assert.Equal("first", File.ReadAllText(FilePath));
        Assert.Equal(new[] { FilePath }, Directory.GetFiles(folder));
    }

    [Fact]
    public void A_reader_that_does_not_share_delete_blocks_the_replace()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows lets a reader block a rename.");

        Write(FilePath, "first");

        using (new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var exception = Record.Exception(() => Write(FilePath, "second"));

            Assert.True(exception is IOException or UnauthorizedAccessException, exception?.ToString());
        }

        Assert.Equal("first", File.ReadAllText(FilePath));
        Assert.Equal(new[] { FilePath }, Directory.GetFiles(folder));
    }

    [Fact]
    public void A_read_only_file_is_not_replaced()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The read-only attribute is Windows only.");

        Write(FilePath, "first");
        File.SetAttributes(FilePath, FileAttributes.ReadOnly);

        Assert.Throws<UnauthorizedAccessException>(() => Write(FilePath, "second"));

        Assert.Equal("first", File.ReadAllText(FilePath));
        Assert.Equal(new[] { FilePath }, Directory.GetFiles(folder));
    }

    [Fact]
    public void A_path_longer_than_max_path_is_replaced()
    {
        var deep = folder;

        while (deep.Length < 300)
        {
            deep = Path.Combine(deep, new string('d', 40));
        }

        Directory.CreateDirectory(deep);

        var path = Path.Combine(deep, "state.txt");

        Write(path, "first");
        Write(path, "second");

        Assert.Equal("second", File.ReadAllText(path));
        Assert.Equal(new[] { path }, Directory.GetFiles(deep));

        if (OperatingSystem.IsWindows() && IsNtfs(folder))
        {
            Assert.True(PrivateFile.LastRenameWasPosix);
        }
    }

    [Fact]
    public void A_failed_write_leaves_no_temporary_file()
    {
        Write(FilePath, "first");

        Assert.Throws<InvalidOperationException>(() =>
            PrivateFile.Replace(FilePath, stream =>
            {
                stream.Write("half"u8);

                throw new InvalidOperationException();
            }));

        Assert.Equal("first", File.ReadAllText(FilePath));
        Assert.Equal(new[] { FilePath }, Directory.GetFiles(folder));
    }

    [Fact]
    public void A_missing_folder_throws_directory_not_found()
    {
        Assert.Throws<DirectoryNotFoundException>(() => Write(Path.Combine(folder, "missing", "state.txt"), "first"));
    }

    private static bool IsNtfs(string path) =>
        string.Equals(new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase);
}
