using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace PinDock;

/// <summary>
/// 通过 Windows Raw Input (WM_INPUT) 读取鼠标原始相对位移，
/// 在光标已贴紧屏幕物理边缘时检测继续向外推的压力。
/// </summary>
public sealed class RawMousePushMonitor : IDisposable
{
    private const int WmInput = 0x00FF;
    private const uint RidInput = 0x10000003;
    private const uint RimTypeMouse = 0;
    private const ushort MouseMoveAbsolute = 0x0001;
    private const ushort UsagePageGeneric = 0x01;
    private const ushort UsageGenericMouse = 0x02;
    private const uint RidevRemove = 0x00000001;
    private const uint RidevInputSink = 0x00000100;

    private HwndSource? source;
    private bool registered;
    private bool armed;
    private int pendingDx;
    private int pendingDy;

    public bool Armed
    {
        get => armed;
        set
        {
            if (armed == value) return;
            armed = value;
            pendingDx = 0;
            pendingDy = 0;
        }
    }

    public void SetActive(bool active)
    {
        if (active)
        {
            EnsureRegistered();
            return;
        }

        armed = false;
        pendingDx = 0;
        pendingDy = 0;
        Unregister();
    }

    public (int Dx, int Dy) ConsumeDelta()
    {
        int dx = pendingDx;
        int dy = pendingDy;
        pendingDx = 0;
        pendingDy = 0;
        return (dx, dy);
    }

    public void Dispose()
    {
        SetActive(false);
        if (source is not null)
        {
            source.RemoveHook(WndProc);
            source.Dispose();
            source = null;
        }
    }

    private void EnsureRegistered()
    {
        if (registered) return;
        if (source is null)
        {
            var parameters = new HwndSourceParameters("PinDockRawMouseMonitor")
            {
                Width = 0,
                Height = 0,
                WindowStyle = 0,
                ParentWindow = new IntPtr(-3) // HWND_MESSAGE
            };
            source = new HwndSource(parameters);
            source.AddHook(WndProc);
        }

        var device = new RawInputDevice
        {
            UsagePage = UsagePageGeneric,
            Usage = UsageGenericMouse,
            Flags = RidevInputSink,
            Target = source.Handle
        };
        registered = RegisterRawInputDevices([device], 1, (uint)Marshal.SizeOf<RawInputDevice>());
    }

    private void Unregister()
    {
        if (!registered) return;
        var device = new RawInputDevice
        {
            UsagePage = UsagePageGeneric,
            Usage = UsageGenericMouse,
            Flags = RidevRemove,
            Target = IntPtr.Zero
        };
        RegisterRawInputDevices([device], 1, (uint)Marshal.SizeOf<RawInputDevice>());
        registered = false;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmInput && armed)
        {
            uint size = (uint)Marshal.SizeOf<RawInputMouse>();
            uint headerSize = (uint)Marshal.SizeOf<RawInputHeader>();
            if (GetRawInputData(lParam, RidInput, out RawInputMouse raw, ref size, headerSize) != unchecked((uint)-1) &&
                raw.Header.Type == RimTypeMouse &&
                (raw.Mouse.Flags & MouseMoveAbsolute) == 0)
            {
                pendingDx += raw.Mouse.LastX;
                pendingDy += raw.Mouse.LastY;
            }
        }
        return IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputDevice
    {
        public ushort UsagePage;
        public ushort Usage;
        public uint Flags;
        public IntPtr Target;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputHeader
    {
        public uint Type;
        public uint Size;
        public IntPtr Device;
        public IntPtr WParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawMouse
    {
        public ushort Flags;
        public ushort Padding;
        public uint Buttons;
        public uint RawButtons;
        public int LastX;
        public int LastY;
        public uint ExtraInformation;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputMouse
    {
        public RawInputHeader Header;
        public RawMouse Mouse;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterRawInputDevices(RawInputDevice[] pRawInputDevices, uint uiNumDevices, uint cbSize);

    [DllImport("user32.dll")]
    private static extern uint GetRawInputData(
        IntPtr hRawInput,
        uint uiCommand,
        out RawInputMouse pData,
        ref uint pcbSize,
        uint cbSizeHeader);
}
