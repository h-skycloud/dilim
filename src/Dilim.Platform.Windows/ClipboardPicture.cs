// Reads a picture from the Windows clipboard (a screenshot from Win + Shift + S, a picture copied in a browser or an
// editor) as file bytes, for the selection shortcut when nothing is selected. Only read when the shortcut is pressed;
// the clipboard is opened for as short a time as possible and never changed.

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Dilim.Platform.Windows;

/// <summary>A picture's file bytes and the extension they are written with (".png", ".bmp").</summary>
public sealed record ClipboardPictureData(byte[] Bytes, string Extension);

[SupportedOSPlatform("windows")]
public static partial class ClipboardPicture
{
    private const uint CF_DIB = 8, CF_DIBV5 = 17;
    private const uint BI_BITFIELDS = 3, BI_ALPHABITFIELDS = 6;

    /// <summary>Largest picture taken (a 16K screenshot is about 500 MB as a bitmap; nobody means that).</summary>
    private const long MaximumBytes = 256L * 1024 * 1024;

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenClipboard(nint owner);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseClipboard();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsClipboardFormatAvailable(uint format);

    [LibraryImport("user32.dll")]
    private static partial nint GetClipboardData(uint format);

    [LibraryImport("user32.dll", EntryPoint = "RegisterClipboardFormatW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterClipboardFormat(string name);

    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalLock(nint memory);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalUnlock(nint memory);

    [LibraryImport("kernel32.dll")]
    private static partial nuint GlobalSize(nint memory);

    /// <summary>
    /// True when the clipboard holds a picture. Asks without opening the clipboard, so it can't get in another
    /// program's way.
    /// </summary>
    public static bool IsAvailable() =>
        IsClipboardFormatAvailable(RegisterClipboardFormat("PNG")) || IsClipboardFormatAvailable(CF_DIB) || IsClipboardFormatAvailable(CF_DIBV5);

    /// <summary>
    /// The clipboard's picture: its PNG as the copying program gave it (keeps transparency), else its bitmap as a .bmp
    /// file. Null when there is none, or the clipboard stayed busy (another program had it open) for half a second.
    /// </summary>
    public static async Task<ClipboardPictureData?> ReadAsync()
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (attempt > 0)
                await Task.Delay(50).ConfigureAwait(false);
            if (!OpenClipboard(0))
                continue;
            try
            {
                return Read();
            }
            finally
            {
                CloseClipboard();
            }
        }
        return null;
    }

    /// <summary>Reads the open clipboard.</summary>
    private static ClipboardPictureData? Read()
    {
        var png = RegisterClipboardFormat("PNG");
        if (png != 0 && IsClipboardFormatAvailable(png) && Copy(GetClipboardData(png)) is { Length: > 8 } pngBytes)
            return new ClipboardPictureData(pngBytes, ".png");
        foreach (var format in new[] { CF_DIB, CF_DIBV5 })
        {
            if (IsClipboardFormatAvailable(format) && Copy(GetClipboardData(format)) is { } dib && BitmapFile(dib) is { } bmp)
                return new ClipboardPictureData(bmp, ".bmp");
        }
        return null;
    }

    /// <summary>The bytes of a clipboard memory block, or null.</summary>
    private static byte[]? Copy(nint memory)
    {
        if (memory == 0)
            return null;
        var size = (long)GlobalSize(memory);
        if (size <= 0 || size > MaximumBytes)
            return null;
        var pointer = GlobalLock(memory);
        if (pointer == 0)
            return null;
        try
        {
            var bytes = new byte[size];
            Marshal.Copy(pointer, bytes, 0, bytes.Length);
            return bytes;
        }
        finally
        {
            GlobalUnlock(memory);
        }
    }

    /// <summary>
    /// A .bmp file made of a clipboard bitmap (a DIB: a BITMAPINFOHEADER or a later header, then colors, then pixels):
    /// the 14-byte file header in front, pointing at where the pixels start. Null when it isn't a bitmap.
    /// </summary>
    internal static byte[]? BitmapFile(ReadOnlySpan<byte> dib)
    {
        if (dib.Length < 40)
            return null;
        var headerSize = BinaryPrimitives.ReadUInt32LittleEndian(dib);
        if (headerSize is not (40 or 52 or 56 or 108 or 124) || headerSize >= (uint)dib.Length)
            return null;
        var bitCount = BinaryPrimitives.ReadUInt16LittleEndian(dib[14..]);
        var compression = BinaryPrimitives.ReadUInt32LittleEndian(dib[16..]);
        var colorsUsed = BinaryPrimitives.ReadUInt32LittleEndian(dib[32..]);
        if (bitCount is not (1 or 4 or 8 or 16 or 24 or 32) || colorsUsed > 256)
            return null;
        // A plain BITMAPINFOHEADER keeps its color masks after itself; the later headers hold them.
        var masks = headerSize == 40 ? compression switch { BI_BITFIELDS => 12u, BI_ALPHABITFIELDS => 16u, _ => 0u } : 0u;
        var colors = colorsUsed != 0 ? colorsUsed * 4 : bitCount <= 8 ? (1u << bitCount) * 4 : 0u;
        var pixels = 14 + headerSize + masks + colors;
        if (pixels >= 14 + (uint)dib.Length)
            return null;

        var file = new byte[14 + dib.Length];
        file[0] = (byte)'B';
        file[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(2), (uint)file.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(10), pixels);
        dib.CopyTo(file.AsSpan(14));
        return file;
    }
}
