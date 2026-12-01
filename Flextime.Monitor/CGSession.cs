using System.Runtime.InteropServices;

namespace Flextime.Monitor;

internal static partial class CGSession
{
    [LibraryImport("/System/Library/Frameworks/ApplicationServices.framework/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGSessionCopyCurrentDictionary")]
    internal static partial IntPtr CGSessionCopyCurrentDictionary();
    
    [LibraryImport("/System/Library/Frameworks/Foundation.framework/Foundation", EntryPoint = "CFDictionaryGetValue")]
    internal static partial IntPtr CFDictionaryGetValue(IntPtr windowListRef, IntPtr key);
    
    [LibraryImport("/System/Library/Frameworks/Foundation.framework/Foundation", EntryPoint = "CFStringCreateWithCharacters")]
    internal static partial IntPtr CFStringCreateWithCharacters(IntPtr allocator, IntPtr str, nint count);

    [LibraryImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", EntryPoint = "CFRelease")]
    internal static partial void CFRelease(IntPtr reference);

    // kCFNumberSInt64Type.
    internal const int SInt64Type = 4;

    [LibraryImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", EntryPoint = "CFNumberGetValue")]
    [return: MarshalAs(UnmanagedType.U1)]
    internal static partial bool CFNumberGetValue(IntPtr number, int type, out long value);
}

