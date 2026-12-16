using System.Runtime.InteropServices;

namespace iPhoneLink.App;

/// <summary>The window's button on the taskbar, and news about the taskbar itself.</summary>
internal sealed partial class TaskbarButton
{
    private readonly nint _window;
    private readonly uint _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private readonly uint _buttonCreated = RegisterWindowMessage("TaskbarButtonCreated");
    private readonly WindowHook _hook; // must live as long as the window
    private ITaskbarList3? _taskbar;

    /// <summary>Windows has made a new button (each time the window is shown) or a new taskbar. Both start without our pictures.</summary>
    public event Action? Created;

    public TaskbarButton(nint window)
    {
        _window = window;
        _hook = OnMessage;
        SetWindowSubclass(window, _hook, 1, 0);
    }

    /// <summary>Places a small picture on the button, or removes it. Does nothing while the window has no button.</summary>
    public void SetOverlay(nint icon, string description)
    {
        try
        {
            _taskbar ??= (ITaskbarList3)new TaskbarList();
            _taskbar.SetOverlayIcon(_window, icon, description);
        }
        catch (COMException) { } // no taskbar right now; Created follows when it is back
    }

    private nint OnMessage(nint window, uint message, nint wParam, nint lParam, nuint id, nuint data)
    {
        if (message == _taskbarCreated || message == _buttonCreated) Created?.Invoke();
        return DefSubclassProc(window, message, wParam, lParam);
    }

    private delegate nint WindowHook(nint window, uint message, nint wParam, nint lParam, nuint id, nuint data);

    [LibraryImport("user32.dll", EntryPoint = "RegisterWindowMessageW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterWindowMessage(string name);

    [LibraryImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowSubclass(nint window, WindowHook hook, nuint id, nuint data);

    [LibraryImport("comctl32.dll")]
    private static partial nint DefSubclassProc(nint window, uint message, nint wParam, nint lParam);

    [ComImport, Guid("56fdf344-fd6d-11d0-958a-006097c9a090")]
    private class TaskbarList;

    // The order is fixed by Windows. Only the last method is used.
    [ComImport, Guid("ea1afb91-9e28-4b86-90e9-9e9f8a5eefaf"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList3
    {
        void HrInit();
        void AddTab();
        void DeleteTab();
        void ActivateTab();
        void SetActiveAlt();
        void MarkFullscreenWindow();
        void SetProgressValue();
        void SetProgressState();
        void RegisterTab();
        void UnregisterTab();
        void SetTabOrder();
        void SetTabActive();
        void ThumbBarAddButtons();
        void ThumbBarUpdateButtons();
        void ThumbBarSetImageList();
        [PreserveSig] int SetOverlayIcon(nint window, nint icon, [MarshalAs(UnmanagedType.LPWStr)] string description);
    }
}
