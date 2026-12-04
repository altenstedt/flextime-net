using System.Globalization;
using Flextime;

namespace Test.Flextime;

// Which files a window needs, chosen by name, without opening them.
public class MeasurementFilesTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), $"flextime-measurement-files-tests-{Guid.NewGuid():N}");

    public MeasurementFilesTests()
    {
        Directory.CreateDirectory(folder);
    }

    public void Dispose()
    {
        Directory.Delete(folder, recursive: true);
    }

    private string Touch(string name)
    {
        var path = Path.Combine(folder, name);

        File.WriteAllBytes(path, []);

        return path;
    }

    private static readonly DateTime From = new(2026, 11, 26, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void A_window_has_its_files_and_the_last_one_before_oldest_first()
    {
        Touch("2026-11-24T080000.bin");
        var before = Touch("2026-11-25T230000.bin");
        var first = Touch("2026-11-26T000000.bin");
        var second = Touch("2026-12-04T091500.bin");

        Assert.Equal(new[] { before, first, second }, MeasurementFiles.From(folder, From));
    }

    [Fact]
    public void A_file_named_otherwise_is_always_in_and_other_files_never()
    {
        Touch("2026-11-25T230000.bin");
        var odd = Touch("notes.bin");
        var invalid = Touch("2026-02-30T000000.bin");
        Touch("2026-12-04T091500.bin.tmp");
        Touch("readme.txt");
        Directory.CreateDirectory(Path.Combine(folder, "2026-12-01T000000.bin"));

        var files = MeasurementFiles.From(folder, From);

        Assert.Contains(odd, files);
        Assert.Contains(invalid, files);
        Assert.Equal(3, files.Count);
    }

    [Fact]
    public void A_missing_folder_has_no_files()
    {
        Assert.Empty(MeasurementFiles.From(Path.Combine(folder, "missing"), From));
    }

    [Fact]
    public void Without_a_window_every_file_sorted()
    {
        var names = new[] { "2026-12-04T091500.bin", "2025-01-01T000000.bin", "x.bin", "2026-11-25T230000.bin" };

        foreach (var name in names)
        {
            Touch(name);
        }

        Assert.Equal(
            names.Order(StringComparer.Ordinal).Select(name => Path.Combine(folder, name)),
            MeasurementFiles.From(folder, null));
    }

    // The choice as it was made before the folder was filtered while
    // listed: everything sorted, every name parsed.
    private static List<string> FromAsBefore(string folder, DateTime from)
    {
        var files = Directory.EnumerateFiles(folder, "*.bin").Order(StringComparer.Ordinal).ToList();
        var result = new List<string>();
        string? before = null;

        foreach (var file in files)
        {
            if (!DateTime.TryParseExact(Path.GetFileNameWithoutExtension(file), "yyyy-MM-ddTHHmmss",
                    CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                    out var started)
                || started >= from)
            {
                result.Add(file);
            }
            else
            {
                before = file;
            }
        }

        if (before != null)
        {
            result.Insert(0, before);
        }

        return result;
    }

    [Fact]
    public void The_choice_is_what_it_was()
    {
        var random = new Random(20261204);
        var start = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);

        for (var i = 0; i < 400; i++)
        {
            Touch(start.AddSeconds(random.Next(0, 90 * 24 * 3600))
                .ToString("yyyy-MM-ddTHHmmss", CultureInfo.InvariantCulture) + ".bin");
        }

        foreach (var name in (string[])["+early.bin", "zz.bin", "2026-13-01T000000.bin", "2026-11-26T240000.bin", " 2026-11-27T000000.bin"])
        {
            Touch(name);
        }

        foreach (var days in (int[])[-1, 0, 30, 60, 89, 200])
        {
            var from = start.AddDays(days);

            Assert.Equal(FromAsBefore(folder, from), MeasurementFiles.From(folder, from));
        }
    }
}
