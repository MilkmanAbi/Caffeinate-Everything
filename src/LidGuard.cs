// While holding with the lid closed, ignore the built-in inputs. In a bag the lid flexes and the screen presses
// on the keyboard and touchpad, and a touchscreen that is still on taps whatever is under it.
//
// Nothing is disabled and no setting is changed, so there is nothing to put back if caffeinate dies:
//  * Touchscreen, pen and touchpad: an invisible window over the built-in panel takes the taps. It steps aside
//    for an external mouse and for input sent by programs (remote control). External displays are never covered.
//  * Keyboard: Windows can't disable a built-in keyboard, and doesn't say which keyboard a key came from until
//    it is too late to block it. So keys are blocked only when the built-in panel is the only display and no
//    external keyboard is attached. (Many laptops, Surface included, already mute theirs with the lid closed.)
//
// If Windows doesn't report a lid, inputs stay on.
// Until the lid first closes this is one notification registration: no thread, no window, no polling.

using System.Runtime.InteropServices;

namespace Caffeinate;

internal static unsafe class LidGuard
{
    private const int StepAsideMs = 5000;
    private static volatile bool _closed;
    private static volatile IntPtr _hwnd;
    private static Thread? _thread;
    private static IntPtr _hook;
    private static string _state = "";
    private static bool _externalMouse;

    public static IDisposable Start()
    {
        // Test hook: behave as if the lid were closed.
        if (Environment.GetEnvironmentVariable("CAFFEINATE_LID") == "closed") { OnLid(true); return new Stopper(null); }
        return new Stopper(PowerEvents.WatchLid(OnLid));
    }

    /// Does the PC keep running with the lid closed? (--ignore-lid, or the user's own lid setting.)
    public static bool Applies()
    {
        try
        {
            var (ac, dc) = PowerPlan.Read(PlanSetting.LidAction);
            return ac == PowerPlan.LidDoNothing || dc == PowerPlan.LidDoNothing;
        }
        catch { return false; }
    }

    private sealed class Stopper(IDisposable? lid) : IDisposable
    {
        public void Dispose() { lid?.Dispose(); OnLid(false); }
    }

    private static void OnLid(bool closed)
    {
        _closed = closed;
        Interlocked.MemoryBarrier();
        if (_hwnd != IntPtr.Zero) Native.PostMessageW(_hwnd, Native.WM_APP, 0, 0);
        else if (closed && _thread is null)
        {
            _thread = new Thread(Loop, 256 * 1024) { IsBackground = true, Name = "caffeinate-lid" };
            _thread.Start();
        }
    }

    private static void Loop()
    {
        SetThreadDpiAwarenessContext(-4);   // per-monitor v2: work in physical pixels, like QueryDisplayConfig
        fixed (char* name = "CaffeinateLid")
        {
            var wc = new Native.WNDCLASSEXW
            {
                cbSize = (uint)sizeof(Native.WNDCLASSEXW), lpfnWndProc = &WndProc,
                hInstance = Native.GetModuleHandleW(null), lpszClassName = name,
            };
            Native.RegisterClassExW(ref wc);
        }
        const uint topmost = 0x8, toolWindow = 0x80, layered = 0x80000, noActivate = 0x08000000, popup = 0x80000000;
        IntPtr h = Native.CreateWindowExW(topmost | toolWindow | layered | noActivate, "CaffeinateLid", "", popup,
            0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, Native.GetModuleHandleW(null), IntPtr.Zero);
        if (h == IntPtr.Zero) { Log.Write($"lid: no window (error {Marshal.GetLastWin32Error()}); inputs stay on"); return; }
        SetLayeredWindowAttributes(h, 0, 1, 2);   // alpha 1 of 255: not visible, but still takes input
        _hwnd = h;
        Interlocked.MemoryBarrier();
        Apply();
        while (Native.GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0) Native.DispatchMessageW(ref msg);
    }

    /// Match the window and the key hook to the lid, displays and keyboards. Runs on the window's thread.
    private static void Apply()
    {
        RECT panel = default;
        bool keysToo = false;
        string why = "";
        bool show = _closed && Cover(out panel, out keysToo, out why);
        bool keys = show && keysToo && !External(1 /* keyboard */);
        _externalMouse = show && External(0 /* mouse */);

        KillTimer(_hwnd, 1);
        if (show) SetWindowPos(_hwnd, -1 /* topmost */, panel.Left, panel.Top, panel.Width, panel.Height, 0x0010 | 0x0040 /* no activate, show */);
        else ShowWindow(_hwnd, 0);

        if (keys && _hook == IntPtr.Zero) _hook = SetWindowsHookExW(13 /* WH_KEYBOARD_LL */, &OnKey, Native.GetModuleHandleW(null), 0);
        else if (!keys && _hook != IntPtr.Zero) { UnhookWindowsHookEx(_hook); _hook = IntPtr.Zero; }

        string state = !_closed ? "lid open: built-in inputs are on"
            : !show ? $"lid closed: inputs stay on ({why})"
            : $"lid closed: ignoring the built-in touchscreen and touchpad{(_hook != IntPtr.Zero ? " and keyboard" : "")}" +
              $" ({why}; {panel.Width}x{panel.Height} at {panel.Left},{panel.Top})";
        if (state != _state) Log.Write(state);
        _state = state;
    }

    [UnmanagedCallersOnly]
    private static IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case Native.WM_APP:                          // the lid moved
            case 0x007E:                                 // WM_DISPLAYCHANGE
            case 0x0219:                                 // WM_DEVICECHANGE: a keyboard came or went
                if (_hwnd != IntPtr.Zero && (_closed || msg == Native.WM_APP)) Apply();
                return 0;
            case 0x0113:                                 // WM_TIMER: the mouse had its turn
                Apply();
                return 0;
            case >= 0x0245 and <= 0x0247:                // WM_POINTERUPDATE/DOWN/UP: touch or pen; drop it
                return 0;
            case 0x024B: return 3;                       // WM_POINTERACTIVATE: PA_NOACTIVATE
            case 0x0021: return 4;                       // WM_MOUSEACTIVATE: MA_NOACTIVATEANDEAT
            case >= 0x0200 and <= 0x020E:                // mouse messages
                // A mouse or a program moved the pointer: get out of the way. Touchpads also report as a mouse, so
                // that only counts with an external one attached. Moves Windows makes up itself (when this window
                // appears under the pointer, or after a touch) have no device.
                if (GetCurrentInputMessageSource(out var src) && src.Device == 2 /* IMDT_MOUSE */
                    && (_externalMouse || src.Origin == 2 /* IMO_INJECTED */))
                {
                    ShowWindow(hwnd, 0);
                    SetTimer(hwnd, 1, StepAsideMs, IntPtr.Zero);
                }
                return 0;
        }
        return Native.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    [UnmanagedCallersOnly]
    private static IntPtr OnKey(int code, IntPtr wParam, IntPtr lParam)
    {
        // KBDLLHOOKSTRUCT.flags: 0x10 sent by a program (let it through), 0x80 key up (or a key held while the
        // lid closed would stay down).
        if (code >= 0 && (((uint*)lParam)[2] & 0x90) == 0) return 1;
        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    /// What to cover: the built-in panel. With the lid closed Windows may no longer list it as a display in use
    /// while touches still reach the desktop, so if no external display is in use either, cover the whole desktop.
    /// keysToo = it is certain that nobody can see a display.
    private static bool Cover(out RECT rect, out bool keysToo, out string why)
    {
        rect = default;
        keysToo = false;
        why = "remote session";
        if (GetSystemMetrics(0x1000) != 0) return false;
        var desktop = new RECT
        {
            Left = GetSystemMetrics(76), Top = GetSystemMetrics(77), Width = GetSystemMetrics(78), Height = GetSystemMetrics(79),
        };

        uint rc = ActivePaths(out var paths, out var modes);
        if (rc != 0)
        {
            // Seen on a Surface Laptop: with the lid closed and nothing else connected, the query fails because no
            // display is in use. Access denied says nothing either way: keep keys.
            why = $"no display in use, error {rc}";
            rect = desktop;
            keysToo = rc != 5;
            return desktop.Width > 0;
        }
        int panel = -1, external = 0;
        for (int i = 0; i < paths.Length; i++)
        {
            // LVDS, embedded DisplayPort, embedded UDI, internal
            if (paths[i].Technology is 6 or 11 or 13 or 0x80000000) panel = i;
            else if (paths[i].Technology != uint.MaxValue /* "other": Windows' stand-in when there is no display */) external++;
        }
        why = $"{paths.Length} display path(s), {external} external, built-in {(panel < 0 ? "not listed" : "listed")}";
        if (panel >= 0)
        {
            ref var src = ref paths[panel];
            for (int i = 0; i < paths.Length; i++)   // duplicated onto an external display: covering one would cover both
                if (i != panel && paths[i].SourceAdapter == src.SourceAdapter && paths[i].SourceId == src.SourceId) return false;
            if (src.SourceMode < modes.Length && modes[src.SourceMode] is { Type: 1 /* source */, Width: > 0 } mode)
            {
                rect = new RECT { Left = mode.X, Top = mode.Y, Width = (int)mode.Width, Height = (int)mode.Height };
                keysToo = external == 0;
                return true;
            }
        }
        if (external > 0) return false;
        rect = desktop;
        keysToo = true;
        return desktop.Width > 0;
    }

    /// 0, or a Win32 error code.
    private static uint ActivePaths(out PATH_INFO[] paths, out MODE_INFO[] modes)
    {
        const uint activeOnly = 2, insufficientBuffer = 122;
        uint rc = insufficientBuffer;
        for (int tries = 0; tries < 5 && rc == insufficientBuffer; tries++)   // displays can change between the two calls, as when a lid closes
        {
            paths = [];
            modes = [];
            rc = (uint)GetDisplayConfigBufferSizes(activeOnly, out uint np, out uint nm);
            if (rc != 0 || np == 0) return rc;
            paths = new PATH_INFO[np];
            modes = new MODE_INFO[Math.Max(nm, 1)];
            fixed (PATH_INFO* p = paths)
            fixed (MODE_INFO* m = modes) rc = (uint)QueryDisplayConfig(activeOnly, ref np, p, ref nm, m, IntPtr.Zero);
            if (rc == 0)
            {
                Array.Resize(ref paths, (int)np);
                Array.Resize(ref modes, (int)nm);
                return 0;
            }
        }
        paths = [];
        modes = [];
        return rc;
    }

    /// Is a mouse (0) or keyboard (1) attached that isn't part of the PC? "Can't tell" counts as yes: it keeps working.
    private static bool External(uint type)
    {
        uint n = 0;
        if (GetRawInputDeviceList(null, ref n, (uint)sizeof(RAWINPUTDEVICELIST)) != 0) return true;
        var list = new RAWINPUTDEVICELIST[n + 8];
        n = (uint)list.Length;
        uint got;
        fixed (RAWINPUTDEVICELIST* p = list) got = GetRawInputDeviceList(p, ref n, (uint)sizeof(RAWINPUTDEVICELIST));
        if (got == uint.MaxValue) return true;
        for (int i = 0; i < got; i++)
            if (list[i].Type == type && !BuiltIn(list[i].Device)) return true;
        return false;
    }

    private static bool BuiltIn(IntPtr device)
    {
        const int max = 512;
        char* buf = stackalloc char[max];
        uint len = max;
        if (GetRawInputDeviceInfoW(device, 0x20000007 /* RIDI_DEVICENAME */, buf, ref len) is 0 or uint.MaxValue) return false;
        // \\?\HID#VID_...#instance#{interface class}  ->  HID\VID_...\instance
        string name = new(buf);
        int end = name.LastIndexOf('#');
        if (!name.StartsWith(@"\\?\", StringComparison.Ordinal) || end <= 4) return false;
        if (CM_Locate_DevNodeW(out uint node, name[4..end].Replace('#', '\\'), 0) != 0) return false;
        var containerId = new DEVPROPKEY { Set = new("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c"), Id = 2 };
        Guid container = default;
        uint size = (uint)sizeof(Guid);
        // Windows puts everything that is part of the PC itself in this one container.
        return CM_Get_DevNode_PropertyW(node, ref containerId, out _, &container, ref size, 0) == 0
               && container == new Guid("00000000-0000-0000-ffff-ffffffffffff");
    }

    private struct RECT { public int Left, Top, Width, Height; }

    [StructLayout(LayoutKind.Sequential)] private struct INPUT_SOURCE { public uint Device, Origin; }
    [StructLayout(LayoutKind.Sequential)] private struct RAWINPUTDEVICELIST { public IntPtr Device; public uint Type; }
    [StructLayout(LayoutKind.Sequential)] private struct DEVPROPKEY { public Guid Set; public uint Id; }

    // DISPLAYCONFIG_PATH_INFO and DISPLAYCONFIG_MODE_INFO, with only the fields used here.
    [StructLayout(LayoutKind.Explicit, Size = 72)]
    private struct PATH_INFO
    {
        [FieldOffset(0)] public LUID SourceAdapter;
        [FieldOffset(8)] public uint SourceId;
        [FieldOffset(12)] public uint SourceMode;
        [FieldOffset(36)] public uint Technology;
    }

    private readonly record struct LUID(uint Low, int High);

    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct MODE_INFO
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(16)] public uint Width;
        [FieldOffset(20)] public uint Height;
        [FieldOffset(28)] public int X;
        [FieldOffset(32)] public int Y;
    }

    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(IntPtr h, uint key, byte alpha, uint flags);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hh, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr SetTimer(IntPtr h, IntPtr id, uint ms, IntPtr proc);
    [DllImport("user32.dll")] private static extern bool KillTimer(IntPtr h, IntPtr id);
    [DllImport("user32.dll")] private static extern bool GetCurrentInputMessageSource(out INPUT_SOURCE source);
    [DllImport("user32.dll")] private static extern IntPtr SetWindowsHookExW(int id, delegate* unmanaged<int, IntPtr, IntPtr, IntPtr> proc, IntPtr module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint GetRawInputDeviceList(RAWINPUTDEVICELIST* list, ref uint count, uint size);
    [DllImport("user32.dll")] private static extern uint GetRawInputDeviceInfoW(IntPtr device, uint command, char* data, ref uint size);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")] private static extern int QueryDisplayConfig(uint flags, ref uint nPaths, PATH_INFO* paths, ref uint nModes, MODE_INFO* modes, IntPtr topology);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern uint CM_Locate_DevNodeW(out uint node, string id, uint flags);
    [DllImport("cfgmgr32.dll")] private static extern uint CM_Get_DevNode_PropertyW(uint node, ref DEVPROPKEY key, out uint type, void* buffer, ref uint size, uint flags);
}
