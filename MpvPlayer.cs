using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace DriftWall;

/// <summary>
/// An optional, stronger video player: mpv (https://mpv.io).
/// It loops with no hiccup, plays more kinds of files (WebM, MKV, MOV...), plays GIFs without
/// keeping every frame in memory, and uses the graphics chip to decode video.
///
/// DriftWall does not ship mpv. To use it, put "libmpv-2.dll" next to DriftWall.exe
/// (or in DriftWall's data folder). If it is not there, DriftWall uses the Windows player instead.
/// We don't ship mpv, so its license depends on the build you download (some are LGPL, some GPL).
/// </summary>
internal sealed class MpvPlayer : HwndHost
{
    private const string LibraryName = "libmpv-2.dll";
    private static string? _libraryPath;
    private static bool? _available;

    private IntPtr _mpv;
    private IntPtr _hwnd;
    private Thread? _eventThread;
    private volatile bool _stopping;
    private readonly string _path;
    private FitMode _fit;
    private bool _paused;

    /// <summary>Where we found libmpv-2.dll, or null.</summary>
    public static string? LibraryPath { get { _ = IsAvailable; return _libraryPath; } }

    /// <summary>True if libmpv-2.dll is there and loads.</summary>
    public static bool IsAvailable
    {
        get
        {
            if (_available is bool known) return known;
            foreach (var folder in new[] { AppContext.BaseDirectory, SettingsStore.DataFolder })
            {
                var candidate = Path.Combine(folder, LibraryName);
                if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out _))
                {
                    _libraryPath = candidate;
                    // When our code asks for "libmpv-2.dll", hand it the copy we just found.
                    NativeLibrary.SetDllImportResolver(typeof(MpvPlayer).Assembly, (name, _, _) =>
                        name == LibraryName && _libraryPath is not null ? NativeLibrary.Load(_libraryPath) : IntPtr.Zero);
                    return (_available = true).Value;
                }
            }
            return (_available = false).Value;
        }
    }

    /// <summary>Happens if mpv could not start. Then the window should use the Windows player.</summary>
    public event Action? Failed;

    public MpvPlayer(string path, FitMode fit, bool paused)
    {
        _path = path;
        _fit = fit;
        _paused = paused;
    }

    protected override HandleRef BuildWindowCore(HandleRef parent)
    {
        // Make a plain little window for mpv to draw in.
        _hwnd = CreateWindowEx(0, "static", "", WsChild | WsVisible | WsClipChildren, 0, 0, 1, 1, parent.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

        try { StartMpv(); }
        catch (Exception ex)
        {
            Log.Error("Starting mpv", ex);
            // Tell the window a moment later (not right now, while WPF is busy building us).
            if (_mpv != IntPtr.Zero) { mpv_terminate_destroy(_mpv); _mpv = IntPtr.Zero; }
            Dispatcher.BeginInvoke(() => Failed?.Invoke());
        }
        return new HandleRef(this, _hwnd);
    }

    private void StartMpv()
    {
        _mpv = mpv_create();
        if (_mpv == IntPtr.Zero) throw new InvalidOperationException("mpv could not start.");
        Set("config", "no");                    // ignore any mpv settings files on this PC
        Set("wid", _hwnd.ToInt64().ToString()); // draw inside our little window
        Set("hwdec", "auto-safe");              // let the graphics chip do the hard work
        Set("d3d11-flip", "no");                // a drawing mode that works behind the desktop icons
        Set("loop-file", "inf");                // loop forever, with no hiccup
        Set("image-display-duration", "inf");   // still pictures stay up
        Set("aid", "no");                       // no sound at all
        Set("mute", "yes");
        Set("osc", "no");                       // no on-screen buttons
        Set("input-default-bindings", "no");
        Set("input-vo-keyboard", "no");
        Set("pause", _paused ? "yes" : "no");
        ApplyFit(beforeStart: true);
        if (mpv_initialize(_mpv) < 0) throw new InvalidOperationException("mpv could not start.");
        if (Command("loadfile", _path) < 0) throw new InvalidOperationException("mpv could not open the file.");

        // mpv can start fine and still fail to open the file a moment later (for example, a broken video).
        // It tells us through its "event" list, so a helper thread keeps reading that list.
        _eventThread = new Thread(ReadEvents) { IsBackground = true, Name = "DriftWall mpv events" };
        _eventThread.Start();
    }

    // Who closes mpv at the end. mpv must never be closed while the event reader is still talking to it,
    // or the app could crash. So: if the reader is done, we close mpv. If it is still busy, it closes mpv itself when it finishes.
    private readonly object _lifetime = new();
    private bool _readerDone;   // the event reader has stopped talking to mpv
    private bool _closeWhenDone; // the reader should close mpv when it stops

    private void ReadEvents()
    {
        var mpv = _mpv;
        try
        {
            while (!_stopping)
            {
                // Waits until mpv has something to say (or until we wake it up to stop).
                var eventPointer = mpv_wait_event(mpv, -1);
                if (eventPointer == IntPtr.Zero) continue;
                var e = Marshal.PtrToStructure<MpvEvent>(eventPointer);
                if (e.EventId == MPV_EVENT_SHUTDOWN) return;
                if (e.EventId == MPV_EVENT_END_FILE && e.Data != IntPtr.Zero)
                {
                    var end = Marshal.PtrToStructure<MpvEndFile>(e.Data);
                    if (end.Reason == MPV_END_FILE_REASON_ERROR)
                    {
                        // The file could not play. Ask the window to use the Windows player instead.
                        Log.Info("mpv could not play " + _path + ". Using the Windows player instead.");
                        Dispatcher.BeginInvoke(() => { if (!_stopping) Failed?.Invoke(); });
                        return;
                    }
                }
            }
        }
        finally
        {
            lock (_lifetime)
            {
                _readerDone = true;
                if (_closeWhenDone) mpv_terminate_destroy(mpv); // the window already left; we were asked to close mpv
            }
        }
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        if (_mpv != IntPtr.Zero)
        {
            // Stop the event reader first: wake it up, and wait a little for it to finish.
            _stopping = true;
            mpv_wakeup(_mpv);
            _eventThread?.Join(TimeSpan.FromSeconds(2));
            lock (_lifetime)
            {
                if (_eventThread is null || _readerDone) mpv_terminate_destroy(_mpv); // safe: nobody else is using it
                else
                {
                    // Still busy after 2 seconds. Don't pull mpv away from under it: let it close mpv when it's done.
                    _closeWhenDone = true;
                    Log.Info("mpv's event reader was slow to stop; it will close mpv by itself.");
                }
            }
            _mpv = IntPtr.Zero;
        }
        DestroyWindow(hwnd.Handle);
    }

    public void SetPaused(bool paused)
    {
        _paused = paused;
        if (_mpv != IntPtr.Zero) mpv_set_property_string(_mpv, "pause", paused ? "yes" : "no");
    }

    public void SetFit(FitMode fit)
    {
        _fit = fit;
        if (_mpv != IntPtr.Zero) ApplyFit(beforeStart: false);
    }

    /// <summary>Saves the picture on screen right now to a file.</summary>
    public bool SaveFrame(string file) => _mpv != IntPtr.Zero && Command("screenshot-to-file", file, "video") >= 0;

    private void ApplyFit(bool beforeStart)
    {
        var (keepAspect, panscan, unscaled) = _fit switch
        {
            FitMode.Fill => ("yes", "1.0", "no"),   // zoom in until there are no black bars
            FitMode.Fit => ("yes", "0.0", "no"),    // show everything, black bars if needed
            FitMode.Stretch => ("no", "0.0", "no"), // squish to fit
            _ => ("yes", "0.0", "yes"),            // Center: real size
        };
        Action<string, string> set = beforeStart ? Set : (n, v) => mpv_set_property_string(_mpv, n, v);
        set("keepaspect", keepAspect);
        set("panscan", panscan);
        set("video-unscaled", unscaled);
    }

    private void Set(string name, string value) => mpv_set_option_string(_mpv, name, value);

    private int Command(params string[] args)
    {
        // mpv wants a list of text pointers that ends with an empty one.
        var pointers = new IntPtr[args.Length + 1];
        try
        {
            for (int i = 0; i < args.Length; i++) pointers[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
            return mpv_command(_mpv, pointers);
        }
        finally
        {
            foreach (var p in pointers) if (p != IntPtr.Zero) Marshal.FreeCoTaskMem(p);
        }
    }

    private const int WsChild = 0x40000000, WsVisible = 0x10000000, WsClipChildren = 0x02000000;
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowEx(int exStyle, string className, string windowName, int style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport(LibraryName)] private static extern IntPtr mpv_create();
    [DllImport(LibraryName)] private static extern int mpv_initialize(IntPtr ctx);
    [DllImport(LibraryName)] private static extern void mpv_terminate_destroy(IntPtr ctx);
    [DllImport(LibraryName)] private static extern int mpv_set_option_string(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string data);
    [DllImport(LibraryName)] private static extern int mpv_set_property_string(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string data);
    [DllImport(LibraryName)] private static extern int mpv_command(IntPtr ctx, IntPtr[] args);
    [DllImport(LibraryName)] private static extern IntPtr mpv_wait_event(IntPtr ctx, double timeout);
    [DllImport(LibraryName)] private static extern void mpv_wakeup(IntPtr ctx);

    // Numbers and shapes from mpv's client.h.
    private const int MPV_EVENT_SHUTDOWN = 1;
    private const int MPV_EVENT_END_FILE = 7;
    private const int MPV_END_FILE_REASON_ERROR = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct MpvEvent // mpv_event
    {
        public int EventId;
        public int Error;
        public ulong ReplyUserdata;
        public IntPtr Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MpvEndFile // mpv_event_end_file (we only need the first two fields)
    {
        public int Reason;
        public int Error;
    }
}
