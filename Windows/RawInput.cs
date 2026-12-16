using System.Diagnostics;
using System.Runtime.InteropServices;

/// Which WM_INPUT is the user's, and as which NACK activity. macOS counts every input event without
/// `RealtimeInput.marker` (OpenSkydiveApp.swift `registerShortcuts`): pointer motion, the trackpad's too,
/// is `pointer`; buttons, trackpad clicks and taps, drags and scrolling (a trackpad's two-finger scroll is
/// `.scrollWheel`) are `click` (RealtimeNack.swift `Activity`, scope=all). Pinch, rotate and swipe gestures
/// are not monitored there.
///
/// Windows tells physical input by the device handle: the model's SendInput has none. A precision touchpad
/// reaches apps without one as well (its scrolls through DirectManipulation or as synthesized wheels, its
/// taps as synthesized clicks), so its own HID digitizer reports (page 0x0D, usage 0x05) are what counts:
/// they count only when they change something, as a trackpad sends macOS events only then: a finger moving
/// at least `Touch.Step` device units is `pointer`; two or more fingers moving (scrolling), a finger added
/// or lifted while another touches, the lift that ends a multi-finger scroll, the pad's button going down or
/// up, or a tap are `click`. Fingers resting still, a touch-down and the lift of a one-finger move do not
/// count, nor do palms (no Confidence), which macOS rejects.
sealed class RawInput(RawInput.IDevices devices)
{
    public const uint Mouse = 0, Keyboard = 1, Hid = 2;

    /// One confident touching finger: its contact id and position in device units.
    public readonly record struct Contact(int Id, int X, int Y);

    /// What one touchpad report says: the touching fingers it is confident about, its button, and the
    /// smallest move that counts (device units, about half a millimetre).
    public readonly record struct Touch(Contact[] Contacts, bool Button, int Step);

    public interface IDevices
    {
        bool IsTouchpad(nint device);
        /// The touch in one HID report of `device`, or null when the report is not a touch report.
        Touch? Read(nint device, byte[] report);
    }

    /// A touch that lifts within this time without moving or the button is a tap (`click`).
    public static readonly TimeSpan TapTime = TimeSpan.FromMilliseconds(300);

    /// One device's touch so far: where each finger last counted, when the touch began, whether it moved,
    /// the most fingers and whether the button went down during it.
    sealed class State
    {
        public readonly Dictionary<int, (int X, int Y)> Anchors = [];
        public int Fingers, Most;
        public bool Button, Moved, Pressed;
        public long DownAt;
    }

    readonly Dictionary<nint, State> touches = [];

    /// The activity of the WM_INPUT in `raw` (RAWINPUT: the header of `headerSize` bytes, then the
    /// device's data) received at Stopwatch `timestamp`; null when it is not physical user input.
    public RealtimeNack.Activity? Classify(ReadOnlySpan<byte> raw, int headerSize, long timestamp)
    {
        if (raw.Length < headerSize) return null;
        uint type = BitConverter.ToUInt32(raw);
        nint device = IntPtr.Size == 8 ? (nint)BitConverter.ToInt64(raw[8..]) : BitConverter.ToInt32(raw[8..]);
        if (device == 0) return null;
        var body = raw[headerSize..];
        switch (type)
        {
            case Keyboard:
                return RealtimeNack.Activity.Keyboard;
            // usButtonFlags: buttons and wheels are clicks; anything else moved the pointer.
            case Mouse when body.Length >= 6:
                return BitConverter.ToUInt16(body[4..]) != 0 ? RealtimeNack.Activity.Click : RealtimeNack.Activity.Pointer;
            // RAWHID: dwSizeHid, dwCount, then dwCount reports.
            case Hid when body.Length >= 8 && devices.IsTouchpad(device):
                int size = BitConverter.ToInt32(body), count = BitConverter.ToInt32(body[4..]);
                if (size <= 0 || count <= 0 || (long)size * count > body.Length - 8) return null;
                RealtimeNack.Activity? strongest = null;
                for (int i = 0; i < count; i++)
                    if (Touched(device, body.Slice(8 + i * size, size).ToArray(), timestamp) is { } activity &&
                        (strongest == null || activity == RealtimeNack.Activity.Click)) strongest = activity;
                return strongest;
            default:
                return null;
        }
    }

    RealtimeNack.Activity? Touched(nint device, byte[] report, long timestamp)
    {
        if (devices.Read(device, report) is not { } touch) return null;
        if (!touches.TryGetValue(device, out var state)) touches[device] = state = new State();
        RealtimeNack.Activity? counted = null;
        void Count(RealtimeNack.Activity activity)
        {
            if (counted != RealtimeNack.Activity.Click) counted = activity;
        }
        int fingers = touch.Contacts.Length;
        if (touch.Button != state.Button)
        {
            state.Pressed = true;
            Count(RealtimeNack.Activity.Click);
        }
        if (fingers > 0)
        {
            if (state.Fingers == 0)
            {
                state.Anchors.Clear();
                state.DownAt = timestamp;
                state.Most = 0;
                state.Moved = false;
                state.Pressed = touch.Button;
            }
            else if (fingers != state.Fingers) Count(RealtimeNack.Activity.Click);
            state.Most = Math.Max(state.Most, fingers);
            foreach (var contact in touch.Contacts)
            {
                if (!state.Anchors.TryGetValue(contact.Id, out var anchor))
                    state.Anchors[contact.Id] = (contact.X, contact.Y);
                else if (Math.Abs(contact.X - anchor.X) >= touch.Step || Math.Abs(contact.Y - anchor.Y) >= touch.Step)
                {
                    state.Anchors[contact.Id] = (contact.X, contact.Y);
                    state.Moved = true;
                    Count(fingers > 1 ? RealtimeNack.Activity.Click : RealtimeNack.Activity.Pointer);
                }
            }
            foreach (int id in state.Anchors.Keys.Where(id => !touch.Contacts.Any(contact => contact.Id == id)).ToList())
                state.Anchors.Remove(id);
        }
        else if (state.Fingers > 0)
        {
            // A tap (one finger: a click, two: a right click), or the end of a multi-finger scroll.
            bool tap = !state.Moved && !state.Pressed && Stopwatch.GetElapsedTime(state.DownAt, timestamp) <= TapTime;
            if (tap || state.Most > 1 && state.Moved) Count(RealtimeNack.Activity.Click);
        }
        state.Fingers = fingers;
        state.Button = touch.Button;
        return counted;
    }

    [DllImport("user32.dll", EntryPoint = "GetRawInputDeviceInfoW", CharSet = CharSet.Unicode)]
    static extern uint GetRawInputDeviceInfo(nint device, uint command, byte[]? data, ref uint size);

    /// The HID usage page and usage of a raw input HID device.
    internal static (ushort Page, ushort Usage)? HidUsage(nint device)
    {
        var info = new byte[32];
        BitConverter.TryWriteBytes(info, 32u);
        uint size = 32;
        if (GetRawInputDeviceInfo(device, 0x2000000b, info, ref size) is 0 or uint.MaxValue || BitConverter.ToUInt32(info, 4) != 2)
            return null;
        return (BitConverter.ToUInt16(info, 20), BitConverter.ToUInt16(info, 22));
    }

    /// The device's interface path (local, with vendor and product ids).
    internal static string? DeviceName(nint device)
    {
        uint chars = 0;
        if (GetRawInputDeviceInfo(device, 0x20000007, null, ref chars) != 0 || chars is 0 or >= 1024) return null;
        var text = new byte[chars * 2];
        return GetRawInputDeviceInfo(device, 0x20000007, text, ref chars) is 0 or uint.MaxValue ? null
            : System.Text.Encoding.Unicode.GetString(text).TrimEnd('\0');
    }

    /// The attached devices, read through the HID parser (hid.dll): a precision touchpad's finger
    /// collections (0x0D/0x22) with Tip Switch (0x42) and Confidence (0x47), and its button (page 9).
    public sealed class SystemDevices : IDevices
    {
        sealed record Pad(byte[] Preparsed, ushort[] Fingers, bool Confidence, int Step);

        readonly Dictionary<nint, Pad?> pads = [];

        public bool IsTouchpad(nint device) => Find(device) != null;

        public Touch? Read(nint device, byte[] report)
        {
            if (Find(device) is not { } pad) return null;
            var usages = new ushort[16];
            var contacts = new List<Contact>();
            bool any = false;
            uint Value(ushort page, ushort link, ushort usage) =>
                HidP_GetUsageValue(0, page, link, usage, out uint value, pad.Preparsed, report, (uint)report.Length) == Success ? value : 0;
            foreach (ushort link in pad.Fingers)
            {
                uint length = (uint)usages.Length;
                if (HidP_GetUsages(0, 0x0D, link, usages, ref length, pad.Preparsed, report, (uint)report.Length) != Success) continue;
                any = true;
                var on = usages.AsSpan(0, (int)length);
                // Tip Switch, and Confidence (not a palm); Contact Identifier, X and Y.
                if (on.Contains((ushort)0x42) && (!pad.Confidence || on.Contains((ushort)0x47)))
                    contacts.Add(new((int)Value(0x0D, link, 0x51), (int)Value(0x01, link, 0x30), (int)Value(0x01, link, 0x31)));
            }
            if (!any) return null;
            uint buttons = (uint)usages.Length;
            bool button = HidP_GetUsages(0, 0x09, 0, usages, ref buttons, pad.Preparsed, report, (uint)report.Length) == Success &&
                          buttons > 0;
            return new Touch([.. contacts], button, pad.Step);
        }

        Pad? Find(nint device)
        {
            if (pads.TryGetValue(device, out var known)) return known;
            return pads[device] = HidUsage(device) is (0x0D, 0x05) ? Load(device) : null;
        }

        static Pad? Load(nint device)
        {
            uint size = 0;
            if (GetRawInputDeviceInfo(device, 0x20000005, null, ref size) != 0 || size is 0 or > 1 << 20) return null;
            var preparsed = new byte[size];
            if (GetRawInputDeviceInfo(device, 0x20000005, preparsed, ref size) is 0 or uint.MaxValue) return null;
            var caps = new byte[64];
            if (HidP_GetCaps(preparsed, caps) != Success) return null;
            uint count = BitConverter.ToUInt16(caps, 44);
            var nodes = new LinkNode[count];
            if (count == 0 || HidP_GetLinkCollectionNodes(nodes, ref count, preparsed) != Success) return null;
            var fingers = Enumerable.Range(0, (int)count).Where(i => nodes[i].UsagePage == 0x0D && nodes[i].Usage == 0x22)
                .Select(i => (ushort)i).ToArray();
            if (fingers.Length == 0) return null;
            var buttonCaps = new byte[72 * 4];
            ushort found = 4;
            bool confidence = HidP_GetSpecificButtonCaps(0, 0x0D, fingers[0], 0x47, buttonCaps, ref found, preparsed) == Success &&
                              found > 0;
            // About half a millimetre: 1/200 of the X range (a precision touchpad is at least 300 dpi).
            var valueCaps = new byte[72];
            ushort values = 1;
            int step = HidP_GetSpecificValueCaps(0, 0x01, fingers[0], 0x30, valueCaps, ref values, preparsed) == Success && values > 0
                ? Math.Max(1, (BitConverter.ToInt32(valueCaps, 44) - BitConverter.ToInt32(valueCaps, 40)) / 200) : 8;
            return new Pad(preparsed, fingers, confidence, step);
        }

        const int Success = 0x00110000;

        [StructLayout(LayoutKind.Sequential)]
        struct LinkNode
        {
            public ushort Usage, UsagePage, Parent, NumberOfChildren, NextSibling, FirstChild;
            public uint Bits;
            public nint UserContext;
        }

        [DllImport("hid.dll")]
        static extern int HidP_GetCaps(byte[] preparsed, [Out] byte[] caps);

        [DllImport("hid.dll")]
        static extern int HidP_GetLinkCollectionNodes([Out] LinkNode[] nodes, ref uint length, byte[] preparsed);

        [DllImport("hid.dll")]
        static extern int HidP_GetSpecificButtonCaps(int reportType, ushort page, ushort link, ushort usage, [Out] byte[] caps,
            ref ushort length, byte[] preparsed);

        [DllImport("hid.dll")]
        static extern int HidP_GetSpecificValueCaps(int reportType, ushort page, ushort link, ushort usage, [Out] byte[] caps,
            ref ushort length, byte[] preparsed);

        [DllImport("hid.dll")]
        static extern int HidP_GetUsageValue(int reportType, ushort page, ushort link, ushort usage, out uint value,
            byte[] preparsed, byte[] report, uint reportLength);

        [DllImport("hid.dll")]
        static extern int HidP_GetUsages(int reportType, ushort page, ushort link, [Out] ushort[] usages, ref uint length,
            byte[] preparsed, byte[] report, uint reportLength);
    }
}
