using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Dilim.Core.Settings;
using Dilim.Platform.Windows;

namespace Dilim.Platform.Tests;

/// <summary>
/// Telling when another program registered one of Dilim's keyboard shortcuts (Orbit: Ctrl + Alt + Space), and reading
/// a picture copied to the clipboard.
/// </summary>
public sealed class ShortcutProbeTests
{
    [Theory]
    [InlineData("Space", 0x20u)]
    [InlineData("T", 0x54u)]
    [InlineData("A", 0x41u)]
    [InlineData("F", 0x46u)] // the letter, not a function key
    [InlineData("7", 0x37u)]
    [InlineData("NumPad3", 0x63u)]
    [InlineData("F1", 0x70u)]
    [InlineData("F2", 0x71u)]
    [InlineData("F24", 0x87u)]
    [InlineData("PageDown", 0x22u)]
    [InlineData("F13", 0x7Cu)]
    [InlineData("ScrollLock", 0x91u)]
    public void Key_names_become_windows_key_codes(string key, uint expected) =>
        Assert.Equal(expected, ShortcutProbe.VirtualKey(key));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("F25")]
    [InlineData("Comma")] // where it is depends on the keyboard layout
    [InlineData("Quote")]
    [InlineData("NumPad")]
    public void Keys_it_cant_be_sure_of_are_not_checked(string? key) => Assert.Null(ShortcutProbe.VirtualKey(key));

    [Fact]
    public void Modifiers_become_windows_flags()
    {
        Assert.Equal(0x2u | 0x1u, ShortcutProbe.Modifiers(ModifierKeys.Ctrl | ModifierKeys.Alt));
        Assert.Equal(0x4u | 0x8u, ShortcutProbe.Modifiers(ModifierKeys.Shift | ModifierKeys.Meta));
        Assert.Equal(0u, ShortcutProbe.Modifiers(ModifierKeys.None));
    }

    // DllImport: the test project doesn't allow the unsafe code LibraryImport generates.
#pragma warning disable SYSLIB1054
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(nint hwnd, int id);
#pragma warning restore SYSLIB1054

    [Fact]
    public void A_shortcut_another_registration_holds_is_reported_taken_and_free_again_after()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Shortcut registrations are a Windows feature.");
            return;
        }
        // An unlikely shortcut: Ctrl + Alt + Shift + F23.
        const ModifierKeys modifiers = ModifierKeys.Ctrl | ModifierKeys.Alt | ModifierKeys.Shift;
        if (ShortcutProbe.IsTaken(modifiers, "F23") != false)
        {
            Assert.Skip("Something on this computer holds Ctrl + Alt + Shift + F23.");
            return;
        }
        Assert.True(RegisterHotKey(0, 0x77, 0x2 | 0x1 | 0x4, 0x86));
        try
        {
            Assert.True(ShortcutProbe.IsTaken(modifiers, "F23"));
            Assert.True(new WindowsPlatformServices().IsShortcutTakenElsewhere(modifiers, "F23"));
        }
        finally
        {
            UnregisterHotKey(0, 0x77);
        }
        Assert.False(ShortcutProbe.IsTaken(modifiers, "F23"));
        Assert.Null(ShortcutProbe.IsTaken(modifiers, "Comma"));
    }

    /// <summary>A clipboard bitmap: a 40-byte header, <paramref name="extra"/> bytes of masks or colors, then pixels.</summary>
    private static byte[] Dib(ushort bitCount, uint compression, uint colorsUsed, int extra, int pixels)
    {
        var dib = new byte[40 + extra + pixels];
        BinaryPrimitives.WriteUInt32LittleEndian(dib, 40);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4), 2);  // width
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8), 1);  // height
        BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(12), 1); // planes
        BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(14), bitCount);
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(16), compression);
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(32), colorsUsed);
        return dib;
    }

    [Theory]
    [InlineData(24, 0u, 0u, 0, 8, 54u)]        // plain 24-bit: pixels right after the header
    [InlineData(32, 3u, 0u, 12, 8, 66u)]       // 32-bit with three color masks after the header (screenshots)
    [InlineData(8, 0u, 0u, 1024, 4, 1078u)]    // 256 colors
    [InlineData(8, 0u, 16u, 64, 4, 118u)]      // 16 of them used
    public void A_clipboard_bitmap_becomes_a_bmp_file_pointing_at_its_pixels(ushort bitCount, uint compression, uint colorsUsed,
        int extra, int pixels, uint expectedOffset)
    {
        var dib = Dib(bitCount, compression, colorsUsed, extra, pixels);

        var file = ClipboardPicture.BitmapFile(dib)!;

        Assert.Equal("BM"u8.ToArray(), file[..2]);
        Assert.Equal((uint)file.Length, BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(2)));
        Assert.Equal(expectedOffset, BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(10)));
        Assert.Equal(dib, file[14..]);
    }

    [Fact]
    public void What_isnt_a_bitmap_is_refused()
    {
        Assert.Null(ClipboardPicture.BitmapFile(new byte[10]));
        Assert.Null(ClipboardPicture.BitmapFile(Dib(13, 0, 0, 0, 8)));        // no such bit count
        Assert.Null(ClipboardPicture.BitmapFile(Dib(8, 0, 0, 0, 4)));         // its colors are missing
        var wrongHeader = Dib(24, 0, 0, 0, 8);
        BinaryPrimitives.WriteUInt32LittleEndian(wrongHeader, 41);
        Assert.Null(ClipboardPicture.BitmapFile(wrongHeader));
    }
}
