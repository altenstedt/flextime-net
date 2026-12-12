using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Flextime;

public static partial class PrivateFile
{
    // Set once a rename with POSIX semantics is refused as unsupported (a
    // file system other than NTFS, or Windows before 10 1709), so every
    // later replace goes straight to File.Move.
    private static volatile bool posixUnsupported;

    /// <summary>
    /// Whether the last replace on this thread renamed with POSIX
    /// semantics, for tests to see that the fallback was not taken.
    /// </summary>
    [ThreadStatic]
    internal static bool LastRenameWasPosix;

    /// <summary>
    /// Replaces as on Windows but with File.Move, as when the file system
    /// refuses a rename with POSIX semantics.
    /// </summary>
    internal static void ReplaceWithMove(string path, Action<Stream> write)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException();
        }

        ReplaceOnWindows(path, $"{path}.{Guid.NewGuid():N}.tmp", write, posix: false);
    }

    /// <summary>
    /// Writes the temporary file through a handle opened with delete
    /// access and renames it over <paramref name="path"/> through that
    /// same handle, with POSIX semantics: the rename replaces a file that
    /// a reader holds open, as long as the reader shares delete, and the
    /// reader goes on with the file it opened.  File.Move cannot: it
    /// refuses any target another handle has open.
    /// </summary>
    /// <remarks>
    /// A reader that does not share delete, such as a virus scanner,
    /// still blocks the rename, which then throws.  Where the file
    /// system does not take the rename (error 1, 50 or 87), it falls
    /// back to File.Move, from then on.
    /// </remarks>
    [SupportedOSPlatform("windows")]
    private static void ReplaceOnWindows(string path, string temporary, Action<Stream> write, bool posix)
    {
        LastRenameWasPosix = false;

        var handle = CreateFile(LongPath(temporary), GenericWrite | Delete | Synchronize,
            FileShareRead | FileShareDelete, IntPtr.Zero, CreateNew, FileAttributeNormal, IntPtr.Zero);

        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();

            handle.Dispose();

            // Nothing was created; whatever is at the name is not ours.
            throw ExceptionFor(error, temporary);
        }

        var renamed = false;

        try
        {
            using (var stream = new FileStream(handle, FileAccess.Write, bufferSize: 0))
            {
                write(stream);
                stream.Flush();

                if (posix)
                {
                    var error = RenamePosix(handle, path);

                    if (error == 0)
                    {
                        renamed = true;
                        LastRenameWasPosix = true;
                    }
                    else if (error is ErrorInvalidFunction or ErrorNotSupported or ErrorInvalidParameter)
                    {
                        posixUnsupported = true;
                    }
                    else
                    {
                        throw ExceptionFor(error, path);
                    }
                }
            }

            if (!renamed)
            {
                File.Move(temporary, path, overwrite: true);
            }
        }
        catch
        {
            handle.Dispose();

            if (!renamed)
            {
                TryDelete(temporary);
            }

            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    private static int RenamePosix(SafeFileHandle handle, string path)
    {
        var name = Encoding.Unicode.GetBytes(LongPath(path));

        // FILE_RENAME_INFO as FileRenameInfoEx reads it: Flags in place of
        // the ReplaceIfExists of FileRenameInfo, then the root handle, the
        // name's length in bytes and the name.  Offsets from the struct,
        // so they hold on 32 and 64 bits alike.
        var nameOffset = RenameInfoNameOffset;
        var size = Math.Max(RenameInfoSize, nameOffset + name.Length + sizeof(char));
        var buffer = new byte[size];

        BinaryPrimitives.WriteUInt32LittleEndian(
            buffer.AsSpan((int)Marshal.OffsetOf<RenameInfoHeader>(nameof(RenameInfoHeader.Flags))),
            RenameFlagReplaceIfExists | RenameFlagPosixSemantics);
        BinaryPrimitives.WriteUInt32LittleEndian(
            buffer.AsSpan((int)Marshal.OffsetOf<RenameInfoHeader>(nameof(RenameInfoHeader.FileNameLength))),
            (uint)name.Length);
        name.CopyTo(buffer, nameOffset);

        return SetFileInformationByHandle(handle, FileRenameInfoEx, buffer, (uint)buffer.Length)
            ? 0
            : Marshal.GetLastPInvokeError();
    }

    /// <summary>The offset of FileName in FILE_RENAME_INFO, for tests.</summary>
    internal static int RenameInfoNameOffset =>
        (int)Marshal.OffsetOf<RenameInfoHeader>(nameof(RenameInfoHeader.FileNameLength)) + sizeof(uint);

    /// <summary>The size of FILE_RENAME_INFO, for tests.</summary>
    internal static int RenameInfoSize => Marshal.SizeOf<RenameInfoHeader>();

    // The full path, with the \\?\ prefix that lets the calls below take
    // one of MAX_PATH characters or more when long paths are not enabled.
    private static string LongPath(string path)
    {
        var full = Path.GetFullPath(path);

        if (full.Length < MaxPath || full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            return full;
        }

        return full.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + full[2..]
            : @"\\?\" + full;
    }

    // As .NET reports these, but never a COMException that a caller's
    // catch of IOException would miss.
    private static Exception ExceptionFor(int error, string path)
    {
        var message = $"{Marshal.GetPInvokeErrorMessage(error)} : '{path}'";
        var result = unchecked((int)0x80070000 | (error & 0xFFFF));

        return error switch
        {
            ErrorAccessDenied => new UnauthorizedAccessException(message) { HResult = result },
            ErrorFileNotFound => new FileNotFoundException(message, path) { HResult = result },
            ErrorPathNotFound => new DirectoryNotFoundException(message) { HResult = result },
            _ => new IOException(message, result)
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RenameInfoHeader
    {
        public uint Flags;
        public nint RootDirectory;
        public uint FileNameLength;
    }

    private const uint GenericWrite = 0x40000000;
    private const uint Delete = 0x00010000;
    private const uint Synchronize = 0x00100000;
    private const uint FileShareRead = 0x1;
    private const uint FileShareDelete = 0x4;
    private const uint CreateNew = 1;
    private const uint FileAttributeNormal = 0x80;

    private const int FileRenameInfoEx = 22;
    private const uint RenameFlagReplaceIfExists = 0x1;
    private const uint RenameFlagPosixSemantics = 0x2;

    private const int ErrorInvalidFunction = 1;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorAccessDenied = 5;
    private const int ErrorNotSupported = 50;
    private const int ErrorInvalidParameter = 87;

    private const int MaxPath = 260;

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int fileInformationClass,
        byte[] fileInformation, uint bufferSize);
}
