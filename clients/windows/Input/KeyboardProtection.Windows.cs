using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;

static partial class KeyboardProtection
{
    const int IsPasswordProperty = 30019, ControlTypeProperty = 30003;
    const int PasswordStyle = 0x20;
    static readonly TimeSpan ReadLimit = TimeSpan.FromSeconds(1), RetryDelay = TimeSpan.FromMilliseconds(20);
    static Reader? reader;

    [ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IUIAutomation
    {
        void CompareElements();
        void CompareRuntimeIds();
        void GetRootElement();
        [PreserveSig] int ElementFromHandle(nint window, out IUIAutomationElement? element);
        void ElementFromPoint();
        [PreserveSig] int GetFocusedElement(out IUIAutomationElement? element);
    }

    [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IUIAutomationElement
    {
        void SetFocus();
        void GetRuntimeId();
        void FindFirst();
        void FindAll();
        void FindFirstBuildCache();
        void FindAllBuildCache();
        void BuildUpdatedCache();
        [PreserveSig] int GetCurrentPropertyValue(int property, [MarshalAs(UnmanagedType.Struct)] out object? value);
    }

    [DllImport("user32.dll", EntryPoint = "RealGetWindowClassW", CharSet = CharSet.Unicode)]
    static extern uint RealGetWindowClass(nint window, [Out] char[] name, uint capacity);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    static extern int GetWindowLong(nint window, int index);

    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("kernel32.dll")]
    static extern nint OpenProcess(uint access, bool inherit, uint process);
    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode)]
    static extern bool QueryFullProcessImageName(nint process, uint flags, [Out] char[] path, ref uint length);
    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(nint handle);

    internal static string? ProgramPath(nint window)
    {
        if (GetWindowThreadProcessId(window, out uint id) == 0) return null;
        nint process = OpenProcess(0x1000, false, id);
        if (process == 0) return null;
        try
        {
            var path = new char[1024];
            uint length = (uint)path.Length;
            return QueryFullProcessImageName(process, 0, path, ref length) ? new string(path, 0, (int)length) : null;
        }
        finally { CloseHandle(process); }
    }

    internal static bool StartOpensSearch(nint from, nint to) =>
        StartOpensSearch(ProgramPath(from), ProgramPath(to), Environment.GetFolderPath(Environment.SpecialFolder.Windows));

    internal static string ClassName(nint window)
    {
        var name = new char[256];
        return window == 0 ? "" : new string(name, 0, (int)RealGetWindowClass(window, name, (uint)name.Length));
    }

    internal static Focus ReadClassicEdit(nint window)
    {
        if (!IsClassicEdit(ClassName(window))) return Focus.Unavailable;
        return (GetWindowLong(window, -16) & PasswordStyle) != 0 ? Focus.Password : Focus.Ordinary;
    }

    static bool BuildsAccessibilityOnDemand(nint window) =>
        ClassName(window) is var name && (name.StartsWith("Chrome_") || name.StartsWith("Mozilla"));

    internal static Task<Focus> ReadAutomation(nint window, CancellationToken token) =>
        (reader ??= new()).Enqueue(window, Stopwatch.GetTimestamp(), false).WaitAsync(ReadLimit, token);

    internal static Task<Focus> ReadFocus(CancellationToken token) => Read(null, token);

    internal static Task<Focus> ReadWindow(nint window, CancellationToken token) => Read(window, token);

    static async Task<Focus> Read(nint? window, CancellationToken token)
    {
        long started = Stopwatch.GetTimestamp();
        var focus = Focus.Unavailable;
        var current = reader ??= new();
        try { focus = await current.Enqueue(window, started, true).WaitAsync(ReadLimit, token); }
        catch (TimeoutException)
        {
            current.Retire();
            if (reader == current) reader = null;
        }
        catch (Exception error) when (error is COMException or InvalidCastException) { }
        if (focus == Focus.Unavailable && Desktop.OnInputDesktop())
            focus = ReadClassicEdit(window ?? RealtimePointer.FocusedWindow());
        if (focus != Focus.Ordinary) RealtimeTrace.Shared?.Note("keyboard_refused", new
        {
            focus = focus.ToString(), ms = Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds, 1)
        });
        return focus;
    }

    sealed class Reader
    {
        sealed record Request(nint? Window, long Started, bool Classic, TaskCompletionSource<Focus> Result);

        readonly BlockingCollection<Request> requests = new();

        public Reader()
        {
            var thread = new Thread(Run) { IsBackground = true, Name = "Keyboard focus" };
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
        }

        public Task<Focus> Enqueue(nint? window, long started, bool classic)
        {
            var result = new TaskCompletionSource<Focus>(TaskCreationOptions.RunContinuationsAsynchronously);
            requests.Add(new(window, started, classic, result));
            return result.Task;
        }

        public void Retire() => requests.CompleteAdding();

        void Run()
        {
            IUIAutomation? automation = null;
            foreach (var request in requests.GetConsumingEnumerable())
            {
                try
                {
                    automation ??= (IUIAutomation)Activator.CreateInstance(
                        Type.GetTypeFromCLSID(new Guid("e22ad333-b25f-460c-83d0-0581107395c9"), true)!)!;
                    request.Result.TrySetResult(Read(automation, request));
                }
                catch (Exception error) { request.Result.TrySetException(error); }
            }
        }

        Focus Read(IUIAutomation automation, Request request)
        {
            while (Stopwatch.GetElapsedTime(request.Started) < ReadLimit)
            {
                if (!Desktop.OnInputDesktop()) return Focus.Unavailable;
                nint window = request.Window ?? RealtimePointer.FocusedWindow();
                if (request.Classic && ReadClassicEdit(window) == Focus.Password) return Focus.Password;
                var (focus, controlType) = Inspect(automation, request.Window);
                if (Settle(focus, controlType, BuildsAccessibilityOnDemand(window), Stopwatch.GetElapsedTime(request.Started)) is { } settled)
                    return settled;
                Thread.Sleep(RetryDelay);
            }
            return Focus.Unavailable;
        }

        static (Focus Focus, int ControlType) Inspect(IUIAutomation automation, nint? window)
        {
            IUIAutomationElement? element;
            int result = window is nint handle ? automation.ElementFromHandle(handle, out element)
                                               : automation.GetFocusedElement(out element);
            if (result < 0 || element == null) return (Focus.Unavailable, 0);
            try
            {
                if (element.GetCurrentPropertyValue(IsPasswordProperty, out var password) < 0 || password is not bool secret ||
                    element.GetCurrentPropertyValue(ControlTypeProperty, out var type) < 0)
                    return (Focus.Unavailable, 0);
                return (secret ? Focus.Password : Focus.Ordinary, type is int kind ? kind : 0);
            }
            finally { Marshal.ReleaseComObject(element); }
        }
    }
}
