// COM interfaces of Explorer's shell browser, shared by the de-elevated restart (Elevation) and the selection lookup
// (ExplorerTabs). Only the methods Dilim calls are typed; the slots before them keep the vtable order and are never
// called.

using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Dilim.Platform.Windows;

internal static class ShellInterop
{
    public static readonly Guid CLSID_ShellWindows = new("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
    public static readonly Guid IID_IDispatch = new("00020400-0000-0000-C000-000000000046");
    public const int CSIDL_DESKTOP = 0;
    public const int SWC_DESKTOP = 8;
    public const int SWFO_NEEDDISPATCH = 1;
    public const uint SVGIO_BACKGROUND = 0;

    /// <summary>Service id of the browser that hosts a shell view: the Explorer window, or with tabs the tab.</summary>
    public static readonly Guid SID_STopLevelBrowser = new("4C96BE40-915C-11CF-99D3-00AA004AE837");

    /// <summary>
    /// Calls <paramref name="read"/> with the desktop's <c>IShellFolderViewDual</c> COM object and releases all
    /// distinct intermediate COM wrappers in a <c>finally</c> block. Must be called on an STA thread.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static T? WithDesktopFolderView<T>(Func<dynamic, T?> read) where T : class
    {
        var shellWindowsType = Type.GetTypeFromCLSID(CLSID_ShellWindows, throwOnError: true)!;
        object? shellWindows = null, desktop = null, browser = null, view = null, background = null;
        try
        {
            shellWindows = Activator.CreateInstance(shellWindowsType)
                           ?? throw new InvalidOperationException("ShellWindows is not available.");
            object location = CSIDL_DESKTOP;
            object? empty = null; // VT_EMPTY
            desktop = ((IShellWindows)shellWindows).FindWindowSW(ref location, ref empty, SWC_DESKTOP, out _, SWFO_NEEDDISPATCH)
                      ?? throw new InvalidOperationException("Explorer's desktop window was not found.");
            var topLevelBrowser = SID_STopLevelBrowser;
            var shellBrowserId = typeof(IShellBrowser).GUID;
            browser = ((IServiceProvider)desktop).QueryService(ref topLevelBrowser, ref shellBrowserId);
            view = ((IShellBrowser)browser).QueryActiveShellView();
            var dispatchId = IID_IDispatch;
            background = ((IShellView)view).GetItemObject(SVGIO_BACKGROUND, ref dispatchId);
            return read(background);
        }
        finally
        {
            // Released here, on their apartment's thread. Two of them may be one object.
            foreach (var item in new[] { background, view, browser, desktop, shellWindows }
                         .OfType<object>().Where(Marshal.IsComObject).Distinct(ReferenceEqualityComparer.Instance))
                Marshal.FinalReleaseComObject(item);
        }
    }

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IServiceProvider
    {
        [return: MarshalAs(UnmanagedType.IUnknown)]
        object QueryService(ref Guid service, ref Guid riid);
    }

    [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IShellBrowser
    {
        /// <summary>IOleWindow::GetWindow: with Explorer tabs, the tab's own ShellTabWindowClass window.</summary>
        [PreserveSig]
        int GetWindow(out nint hwnd);

        void ContextSensitiveHelp();
        void InsertMenusSB();
        void SetMenuSB();
        void RemoveMenusSB();
        void SetStatusTextSB();
        void EnableModelessSB();
        void TranslateAcceleratorSB();
        void BrowseObject();
        void GetViewStateStream();
        void GetControlWindow();
        void SendControlMsg();

        [return: MarshalAs(UnmanagedType.IUnknown)]
        object QueryActiveShellView();
    }

    // Only the methods Dilim calls are typed; the slots before them keep the vtable order and are never called.

    [ComImport, Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    public interface IShellWindows
    {
        void get_Count();
        void Item();
        void _NewEnum();
        void Register();
        void RegisterPending();
        void Revoke();
        void OnNavigate();
        void OnActivated();

        [return: MarshalAs(UnmanagedType.IDispatch)]
        object? FindWindowSW(ref object location, ref object? locationRoot, int windowClass, out int hwnd, int options);
    }

    [ComImport, Guid("000214E3-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IShellView
    {
        void GetWindow();
        void ContextSensitiveHelp();
        void TranslateAccelerator();
        void EnableModeless();
        void UIActivate();
        void Refresh();
        void CreateViewWindow();
        void DestroyViewWindow();
        void GetCurrentInfo();
        void AddPropertySheetPages();
        void SaveViewState();
        void SelectItem();

        [return: MarshalAs(UnmanagedType.IUnknown)]
        object GetItemObject(uint item, ref Guid riid);
    }
}
