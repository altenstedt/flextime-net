using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Flextime.Daemon;

/// <summary>
/// Keeps the sync agent's log on macOS from growing for ever.  launchd
/// opens StandardOutPath for each run and never rotates it; journald
/// (Linux) does its own, and on Windows the launcher moves the log aside
/// before it opens it.  A run whose
/// output goes to the log moves it aside once it is over
/// <see cref="Limit"/>, keeping one old file, and launchd opens a new one
/// for the next run.
/// </summary>
/// <remarks>
/// Only the file this process writes to is moved, told by its inode: a
/// log launchd has opened anew since another run moved the old one is
/// never moved over it.  launchd runs one sync of the agent at a time.
/// The run's own output follows the file it moved, so none is lost.  Any
/// failure leaves the log where it is; the sync goes on regardless.
/// listen.log is not rotated: listen holds it open for days, and it
/// grows by a kilobyte or so a day.
/// </remarks>
[SupportedOSPlatform("macos")]
public static unsafe partial class SyncLog
{
    public const long Limit = 1024 * 1024;

    public const string Name = "sync.log";

    /// <summary>Where the installer has launchd write the sync agent's output.</summary>
    public static string PathFor(string home) => Path.Combine(home, "Library", "Logs", "Flextime", Name);

    /// <summary>
    /// Moves <paramref name="path"/> to <c>.1</c> when standard output is
    /// that very file and it is over the limit.  True when it was moved.
    /// </summary>
    public static bool Rotate(string path, int descriptor = 1, long limit = Limit)
    {
        try
        {
            StatBuffer output;
            StatBuffer named;

            if (FileStatus(descriptor, &output) != 0
                || (output.Mode & FileTypeMask) != RegularFile
                || output.Size <= limit
                || PathStatus(path, &named) != 0
                || named.Device != output.Device
                || named.Inode != output.Inode)
            {
                return false;
            }

            // rename(2): the old .1 is replaced in one step.
            File.Move(path, path + ".1", overwrite: true);

            return true;
        }
        catch (Exception)
        {
            // Not worth a sync: the log stays as it is.
            return false;
        }
    }

    private const ushort FileTypeMask = 0xF000; // S_IFMT
    private const ushort RegularFile = 0x8000; // S_IFREG

    // struct stat with 64-bit inodes.  The only one on arm64; on x86_64
    // the plain names are the old 32-bit layout, and these the new.
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct StatBuffer
    {
        [FieldOffset(0)] public int Device;
        [FieldOffset(4)] public ushort Mode;
        [FieldOffset(8)] public ulong Inode;
        [FieldOffset(96)] public long Size;
    }

    private static bool Intel => RuntimeInformation.ProcessArchitecture == Architecture.X64;

    private static int FileStatus(int descriptor, StatBuffer* buffer) =>
        Intel ? fstat64(descriptor, buffer) : fstat(descriptor, buffer);

    private static int PathStatus(string path, StatBuffer* buffer) =>
        Intel ? stat64(path, buffer) : stat(path, buffer);

    private const string LibSystem = "/usr/lib/libSystem.B.dylib";

    [LibraryImport(LibSystem)]
    private static partial int fstat(int descriptor, StatBuffer* buffer);

    [LibraryImport(LibSystem, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int stat(string path, StatBuffer* buffer);

    [LibraryImport(LibSystem, EntryPoint = "fstat$INODE64")]
    private static partial int fstat64(int descriptor, StatBuffer* buffer);

    [LibraryImport(LibSystem, EntryPoint = "stat$INODE64", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int stat64(string path, StatBuffer* buffer);
}
