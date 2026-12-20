using System.Runtime.Versioning;
using Dilim.Platform.Windows;

namespace Dilim.Platform.Tests;

[SupportedOSPlatform("windows")]
public sealed class PreviewKeysTests
{
    [Theory]
    [InlineData(0, true, 100u, 100u, false)]    // no caret handle
    [InlineData(123, false, 100u, 100u, false)] // hidden or destroyed/stale caret (Win11 26H2 console caret)
    [InlineData(123, true, 200u, 100u, false)]  // visible caret owned by another process
    [InlineData(123, true, 100u, 100u, true)]   // genuine caret inside active process (e.g. F2 rename)
    [InlineData(123, true, 100u, 0u, true)]     // active PID unknown, visible caret still blocks
    public void Only_a_visible_caret_in_the_active_process_blocks_space(nint caret, bool visible, uint caretPid, uint activePid, bool expected) =>
        Assert.Equal(expected, PreviewKeys.IsActiveCaret(caret, visible, caretPid, activePid));

    [Theory]
    [InlineData("DirectUIHWND", true)]
    [InlineData("SysListView32", true)]
    [InlineData("SHELLDLL_DefView", true)]
    [InlineData("DUIViewWndClassName", true)]
    [InlineData("ShellTabWindowClass", true)]
    [InlineData("UIItemsView", true)]
    [InlineData("Edit", false)]
    [InlineData("RichEditD2DPT", false)]
    [InlineData("SysTreeView32", false)]
    [InlineData("Windows.UI.Input.InputSite.WindowClass", false)]
    [InlineData(null, false)]
    public void Explorer_and_desktop_list_classes_are_recognized(string? className, bool expected) =>
        Assert.Equal(expected, PreviewKeys.IsFileListClass(className));

    [Theory]
    [InlineData(new[] { "explorer", "QuickLook" }, "QuickLook")]
    [InlineData(new[] { "explorer", "quicklook" }, "QuickLook")]
    [InlineData(new[] { "rustyfiles", "directlook" }, "RustyFiles DirectLook")]
    [InlineData(new[] { "explorer", "DirectLook" }, "RustyFiles DirectLook")]
    [InlineData(new[] { "explorer", "PowerToys.Peek.UI" }, "PowerToys Peek")]
    [InlineData(new[] { "explorer", "powertoys.peek.ui" }, "PowerToys Peek")]
    [InlineData(new[] { "explorer", "chrome" }, null)]
    [InlineData(new string[0], null)]
    public void Competing_space_previewers_are_identified(string[] processes, string? expected) =>
        Assert.Equal(expected, PreviewKeys.OtherSpacePreviewName(processes));
}
