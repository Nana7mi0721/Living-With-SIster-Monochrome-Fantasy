using System;
using System.Runtime.InteropServices;
using System.Threading;
using Godot;

namespace Lwsmf.Presentation;

[GlobalClass]
public partial class WindowIcons : RefCounted
{
    private const uint WmSetIcon = 0x0080;
    private const int IconSmall = 0;
    private const int IconBig = 1;
    private const int IconSmall2 = 2;
    private const int SmCxSmIcon = 49;
    private const int SmCySmIcon = 50;
    private const int GclpHicon = -14;
    private const int GclpHmodule = -16;
    private const int GclpHiconSm = -34;
    private const int GcwAtom = -32;
    private const uint GaRoot = 2;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private const uint RdwInvalidate = 0x0001;
    private const uint RdwErase = 0x0004;
    private const uint RdwFrame = 0x0400;
    private const uint IconResourceVersion = 0x00030000;

    private readonly struct SavedWindowHandles
    {
        public IntPtr Hwnd { get; init; }
        public IntPtr OrigMsgSmall { get; init; }
        public IntPtr OrigMsgSmall2 { get; init; }
        public IntPtr OrigMsgBig { get; init; }
        public bool Captured { get; init; }
    }

    // Stored separately from per-window message handles so a shared WNDCLASS can still be
    // restored via the surviving HWND when either target or root is destroyed first.
    private readonly struct SavedClassHandles
    {
        public IntPtr PrimaryHwnd { get; init; }
        public IntPtr FallbackHwnd { get; init; }
        public IntPtr OrigClassBig { get; init; }
        public IntPtr OrigClassSmall { get; init; }
        public bool Captured { get; init; }
    }

    // Owns Win32 HICON lifetime independently of GodotObject's native finalizer so explicit
    // Release() suppresses handle finalization without suppressing RefCounted cleanup.
    private sealed class IconHandleSet
    {
        private IntPtr _smallIcon;
        private IntPtr _taskbarIcon;
        private IntPtr _bigIcon;
        private int _restored;

        public SavedWindowHandles Target { get; }
        public SavedWindowHandles Root { get; }
        public SavedClassHandles TargetClass { get; }
        public SavedClassHandles RootClass { get; }
        public IntPtr ExpectedRoot { get; }

        public IconHandleSet(
            IntPtr small,
            IntPtr taskbar,
            IntPtr big,
            SavedWindowHandles target,
            SavedWindowHandles root,
            SavedClassHandles targetClass,
            SavedClassHandles rootClass,
            IntPtr expectedRoot)
        {
            _smallIcon = small;
            _taskbarIcon = taskbar;
            _bigIcon = big;
            Target = target;
            Root = root;
            TargetClass = targetClass;
            RootClass = rootClass;
            ExpectedRoot = expectedRoot;
        }

        public IntPtr SmallIcon => Volatile.Read(ref _smallIcon);
        public IntPtr TaskbarIcon => Volatile.Read(ref _taskbarIcon);
        public IntPtr BigIcon => Volatile.Read(ref _bigIcon);

        private static readonly object DeferredGate = new();
        private static readonly System.Collections.Generic.List<IconHandleSet> DeferredSets = new();

        static IconHandleSet()
        {
            AppDomain.CurrentDomain.ProcessExit += (_, _) => FlushDeferred(forceDestroy: true);
        }

        private static void RegisterDeferred(IconHandleSet set)
        {
            lock (DeferredGate)
            {
                FlushDeferredLocked(forceDestroy: false);
                if (!DeferredSets.Contains(set))
                    DeferredSets.Add(set);
            }
        }

        private static void FlushDeferred(bool forceDestroy)
        {
            lock (DeferredGate)
            {
                FlushDeferredLocked(forceDestroy);
            }
        }

        private static void FlushDeferredLocked(bool forceDestroy)
        {
            for (int i = DeferredSets.Count - 1; i >= 0; i--)
            {
                IconHandleSet item = DeferredSets[i];
                if (forceDestroy || !item.IsAnyTrackedWindowAlive())
                {
                    item.DestroyIcons();
                    GC.SuppressFinalize(item);
                    DeferredSets.RemoveAt(i);
                }
            }
        }

        public void Release(bool restoreWindow)
        {
            IntPtr small = Volatile.Read(ref _smallIcon);
            IntPtr taskbar = Volatile.Read(ref _taskbarIcon);
            IntPtr big = Volatile.Read(ref _bigIcon);

            if (restoreWindow)
            {
                if (OperatingSystem.IsWindows() && Interlocked.Exchange(ref _restored, 1) == 0)
                {
                    bool targetAlive = RestoreWindowMessageHandles(Target, small, taskbar, big);
                    bool rootAlive = Root.Captured
                        && Root.Hwnd != Target.Hwnd
                        && RestoreWindowMessageHandles(Root, small, taskbar, big);

                    RestoreClassHandles(TargetClass, small, taskbar, big, out IntPtr targetClassHwnd);
                    RestoreClassHandles(RootClass, small, taskbar, big, out IntPtr rootClassHwnd);

                    if (targetAlive)
                        RefreshWindow(Target.Hwnd);
                    if (rootAlive)
                        RefreshWindow(Root.Hwnd);
                    if (targetClassHwnd != IntPtr.Zero
                        && (!targetAlive || targetClassHwnd != Target.Hwnd)
                        && (!rootAlive || targetClassHwnd != Root.Hwnd))
                    {
                        RefreshWindow(targetClassHwnd);
                    }
                    if (rootClassHwnd != IntPtr.Zero
                        && (!targetAlive || rootClassHwnd != Target.Hwnd)
                        && (!rootAlive || rootClassHwnd != Root.Hwnd)
                        && rootClassHwnd != targetClassHwnd)
                    {
                        RefreshWindow(rootClassHwnd);
                    }
                }
                DestroyIcons();
                GC.SuppressFinalize(this);
            }
            else if (!IsAnyTrackedWindowAlive())
            {
                DestroyIcons();
                GC.SuppressFinalize(this);
            }
            else
            {
                RegisterDeferred(this);
            }
        }

        public void DestroyWithoutRestore()
        {
            Interlocked.Exchange(ref _restored, 1);
            DestroyIcons();
            GC.SuppressFinalize(this);
        }

        ~IconHandleSet()
        {
            // Never dispatch SendMessage/SetClassLongPtr from the GC finalizer thread, and never
            // destroy HICONs while a tracked HWND is still alive.
            if (!IsAnyTrackedWindowAlive())
                DestroyIcons();
        }

        private bool IsAnyTrackedWindowAlive()
        {
            if (!OperatingSystem.IsWindows())
                return false;
            if (Target.Captured && Target.Hwnd != IntPtr.Zero && IsWindow(Target.Hwnd))
                return true;
            if (Root.Captured && Root.Hwnd != IntPtr.Zero && IsWindow(Root.Hwnd))
                return true;
            return false;
        }

        private void DestroyIcons()
        {
            IntPtr small = Interlocked.Exchange(ref _smallIcon, IntPtr.Zero);
            IntPtr taskbar = Interlocked.Exchange(ref _taskbarIcon, IntPtr.Zero);
            IntPtr big = Interlocked.Exchange(ref _bigIcon, IntPtr.Zero);
            if (!OperatingSystem.IsWindows())
                return;
            if (small != IntPtr.Zero)
                DestroyIcon(small);
            if (taskbar != IntPtr.Zero)
                DestroyIcon(taskbar);
            if (big != IntPtr.Zero)
                DestroyIcon(big);
        }
    }

    private readonly object _gate = new();
    private IconHandleSet? _handles;

    public bool Apply(long windowHandle, byte[] dockbarIco, byte[] cornerIco)
    {
        if (!OperatingSystem.IsWindows()
            || windowHandle == 0
            || dockbarIco == null
            || cornerIco == null
            || dockbarIco.Length == 0
            || cornerIco.Length == 0)
        {
            return false;
        }

        lock (_gate)
        {
            IntPtr hwnd = new(windowHandle);
            if (!IsWindow(hwnd))
                return false;

            int smallWidth = Math.Max(16, GetSystemMetrics(SmCxSmIcon));
            int smallHeight = Math.Max(16, GetSystemMetrics(SmCySmIcon));
            IntPtr small = CreateIcon(cornerIco, smallWidth, smallHeight);
            IntPtr taskbar = CreateIcon(dockbarIco, smallWidth, smallHeight);
            IntPtr big = CreateIcon(dockbarIco, 0, 0);
            if (small == IntPtr.Zero || taskbar == IntPtr.Zero || big == IntPtr.Zero)
            {
                if (small != IntPtr.Zero)
                    DestroyIcon(small);
                if (taskbar != IntPtr.Zero)
                    DestroyIcon(taskbar);
                if (big != IntPtr.Zero)
                    DestroyIcon(big);
                return false;
            }

            IntPtr root = RootWindow(hwnd);
            IconHandleSet? previous = _handles;
            if (previous != null
                && previous.Target.Captured
                && previous.Target.Hwnd == hwnd
                && previous.ExpectedRoot == root)
            {
                // Keep the original pre-override window/class handles when replacing icons on the same HWND/Root pair.
                ApplyIconsWithoutCapture(hwnd, small, taskbar, big);
                _handles = new IconHandleSet(
                    small,
                    taskbar,
                    big,
                    previous.Target,
                    previous.Root,
                    previous.TargetClass,
                    previous.RootClass,
                    root);
                previous.DestroyWithoutRestore();
                return true;
            }

            _handles = null;
            previous?.Release(restoreWindow: true);
            ApplyIconsAndCapture(
                hwnd,
                small,
                taskbar,
                big,
                out SavedWindowHandles targetSaved,
                out SavedWindowHandles rootSaved,
                out SavedClassHandles targetClassSaved,
                out SavedClassHandles rootClassSaved);
            _handles = new IconHandleSet(
                small,
                taskbar,
                big,
                targetSaved,
                rootSaved,
                targetClassSaved,
                rootClassSaved,
                root);
            return true;
        }
    }

    public bool Refresh(long windowHandle)
    {
        if (!OperatingSystem.IsWindows() || windowHandle == 0)
            return false;

        lock (_gate)
        {
            IconHandleSet? handles = _handles;
            if (handles == null || !handles.Target.Captured)
                return false;

            IntPtr hwnd = new(windowHandle);
            if (hwnd != handles.Target.Hwnd || !IsWindow(hwnd))
                return false;

            IntPtr root = RootWindow(hwnd);
            if (root != handles.ExpectedRoot)
                return false;

            IntPtr small = handles.SmallIcon;
            IntPtr taskbar = handles.TaskbarIcon;
            IntPtr big = handles.BigIcon;
            if (small == IntPtr.Zero || taskbar == IntPtr.Zero || big == IntPtr.Zero)
                return false;

            ApplyIconsWithoutCapture(hwnd, small, taskbar, big);
            return true;
        }
    }

    private static void ApplyIconsAndCapture(
        IntPtr hwnd,
        IntPtr small,
        IntPtr taskbar,
        IntPtr big,
        out SavedWindowHandles targetSaved,
        out SavedWindowHandles rootSaved,
        out SavedClassHandles targetClassSaved,
        out SavedClassHandles rootClassSaved)
    {
        IntPtr root = RootWindow(hwnd);
        bool sameClass = root != hwnd && SameWindowClass(hwnd, root);
        ApplyOneAndCapture(
            hwnd,
            small,
            taskbar,
            big,
            captureClass: true,
            fallbackClassHwnd: sameClass ? root : IntPtr.Zero,
            out targetSaved,
            out targetClassSaved);
        if (root != hwnd)
        {
            ApplyOneAndCapture(
                root,
                small,
                taskbar,
                big,
                captureClass: !sameClass,
                fallbackClassHwnd: IntPtr.Zero,
                out rootSaved,
                out rootClassSaved);
        }
        else
        {
            rootSaved = default;
            rootClassSaved = default;
        }

        RefreshWindow(root);
        if (root != hwnd)
            RefreshWindow(hwnd);
    }

    private static void ApplyOneAndCapture(
        IntPtr hwnd,
        IntPtr small,
        IntPtr taskbar,
        IntPtr big,
        bool captureClass,
        IntPtr fallbackClassHwnd,
        out SavedWindowHandles windowSaved,
        out SavedClassHandles classSaved)
    {
        IntPtr origClassBig = IntPtr.Zero;
        IntPtr origClassSmall = IntPtr.Zero;
        if (captureClass)
        {
            origClassBig = SetClassLongPtrCompat(hwnd, GclpHicon, big);
            origClassSmall = SetClassLongPtrCompat(hwnd, GclpHiconSm, taskbar);
        }

        // Send IconSmall2 before IconSmall so IconSmall2 cannot overwrite or self-capture small on procs that alias them.
        IntPtr origMsgSmall2 = SendMessage(hwnd, WmSetIcon, new IntPtr(IconSmall2), taskbar);
        IntPtr origMsgSmall = SendMessage(hwnd, WmSetIcon, new IntPtr(IconSmall), small);
        IntPtr origMsgBig = SendMessage(hwnd, WmSetIcon, new IntPtr(IconBig), big);

        if (origMsgSmall == taskbar || origMsgSmall == small)
            origMsgSmall = origMsgSmall2;
        if (origMsgSmall2 == taskbar || origMsgSmall2 == small || origMsgSmall2 == big)
            origMsgSmall2 = IntPtr.Zero;
        if (origMsgSmall == taskbar || origMsgSmall == small || origMsgSmall == big)
            origMsgSmall = IntPtr.Zero;
        if (origMsgBig == taskbar || origMsgBig == small || origMsgBig == big)
            origMsgBig = IntPtr.Zero;
        if (origClassBig == taskbar || origClassBig == small || origClassBig == big)
            origClassBig = IntPtr.Zero;
        if (origClassSmall == taskbar || origClassSmall == small || origClassSmall == big)
            origClassSmall = IntPtr.Zero;

        windowSaved = new SavedWindowHandles
        {
            Hwnd = hwnd,
            OrigMsgSmall = origMsgSmall,
            OrigMsgSmall2 = origMsgSmall2,
            OrigMsgBig = origMsgBig,
            Captured = true,
        };
        classSaved = captureClass
            ? new SavedClassHandles
            {
                PrimaryHwnd = hwnd,
                FallbackHwnd = fallbackClassHwnd,
                OrigClassBig = origClassBig,
                OrigClassSmall = origClassSmall,
                Captured = true,
            }
            : default;
    }

    private static void ApplyIconsWithoutCapture(IntPtr hwnd, IntPtr small, IntPtr taskbar, IntPtr big)
    {
        IntPtr root = RootWindow(hwnd);
        SetClassIcon(hwnd, big, taskbar);
        if (root != hwnd && !SameWindowClass(hwnd, root))
            SetClassIcon(root, big, taskbar);

        SendIcons(hwnd, small, taskbar, big);
        if (root != hwnd)
            SendIcons(root, small, taskbar, big);

        RefreshWindow(root);
        if (root != hwnd)
            RefreshWindow(hwnd);
    }

    private static bool RestoreWindowMessageHandles(
        SavedWindowHandles saved,
        IntPtr appliedSmall,
        IntPtr appliedTaskbar,
        IntPtr appliedBig)
    {
        if (!saved.Captured || saved.Hwnd == IntPtr.Zero || !IsWindow(saved.Hwnd))
            return false;

        if (!IsAppliedHandle(saved.OrigMsgSmall2, appliedSmall, appliedTaskbar, appliedBig))
            SendMessage(saved.Hwnd, WmSetIcon, new IntPtr(IconSmall2), saved.OrigMsgSmall2);
        if (!IsAppliedHandle(saved.OrigMsgSmall, appliedSmall, appliedTaskbar, appliedBig))
            SendMessage(saved.Hwnd, WmSetIcon, new IntPtr(IconSmall), saved.OrigMsgSmall);
        if (!IsAppliedHandle(saved.OrigMsgBig, appliedSmall, appliedTaskbar, appliedBig))
            SendMessage(saved.Hwnd, WmSetIcon, new IntPtr(IconBig), saved.OrigMsgBig);
        return true;
    }

    private static void RestoreClassHandles(
        SavedClassHandles saved,
        IntPtr appliedSmall,
        IntPtr appliedTaskbar,
        IntPtr appliedBig,
        out IntPtr restoredHwnd)
    {
        restoredHwnd = IntPtr.Zero;
        if (!saved.Captured)
            return;

        IntPtr hwnd = FindAliveWindow(saved.PrimaryHwnd, saved.FallbackHwnd);
        if (hwnd == IntPtr.Zero)
            return;

        if (!IsAppliedHandle(saved.OrigClassBig, appliedSmall, appliedTaskbar, appliedBig))
            SetClassLongPtrCompat(hwnd, GclpHicon, saved.OrigClassBig);
        if (!IsAppliedHandle(saved.OrigClassSmall, appliedSmall, appliedTaskbar, appliedBig))
            SetClassLongPtrCompat(hwnd, GclpHiconSm, saved.OrigClassSmall);
        restoredHwnd = hwnd;
    }

    private static IntPtr FindAliveWindow(IntPtr primary, IntPtr fallback)
    {
        if (primary != IntPtr.Zero && IsWindow(primary))
            return primary;
        if (fallback != IntPtr.Zero && IsWindow(fallback))
            return fallback;
        return IntPtr.Zero;
    }

    private static bool IsAppliedHandle(IntPtr handle, IntPtr small, IntPtr taskbar, IntPtr big) =>
        handle != IntPtr.Zero && (handle == small || handle == taskbar || handle == big);

    private static IntPtr RootWindow(IntPtr hwnd)
    {
        IntPtr root = GetAncestor(hwnd, GaRoot);
        return root == IntPtr.Zero ? hwnd : root;
    }

    private static bool SameWindowClass(IntPtr a, IntPtr b)
    {
        if (a == b)
            return true;

        ushort atomA = GetClassWord(a, GcwAtom);
        ushort atomB = GetClassWord(b, GcwAtom);
        if (atomA != 0 && atomB != 0)
        {
            if (atomA != atomB)
                return false;
            return GetClassLongPtrCompat(a, GclpHmodule) == GetClassLongPtrCompat(b, GclpHmodule);
        }

        string nameA = GetWindowClassName(a);
        string nameB = GetWindowClassName(b);
        return nameA.Length > 0 && string.Equals(nameA, nameB, StringComparison.OrdinalIgnoreCase);
    }

    private static string GetWindowClassName(IntPtr hwnd)
    {
        ushort[] buffer = new ushort[256];
        int len = GetClassNameW(hwnd, buffer, buffer.Length);
        if (len <= 0)
            return "";
        return new string(MemoryMarshal.Cast<ushort, char>(buffer.AsSpan(0, Math.Min(len, buffer.Length))));
    }

    private static void SetClassIcon(IntPtr hwnd, IntPtr big, IntPtr small)
    {
        SetClassLongPtrCompat(hwnd, GclpHicon, big);
        SetClassLongPtrCompat(hwnd, GclpHiconSm, small);
    }

    private static void SendIcons(IntPtr hwnd, IntPtr small, IntPtr taskbar, IntPtr big)
    {
        SendMessage(hwnd, WmSetIcon, new IntPtr(IconSmall2), taskbar);
        SendMessage(hwnd, WmSetIcon, new IntPtr(IconSmall), small);
        SendMessage(hwnd, WmSetIcon, new IntPtr(IconBig), big);
    }

    private static void RefreshWindow(IntPtr hwnd)
    {
        SetWindowPos(
            hwnd,
            IntPtr.Zero,
            0,
            0,
            0,
            0,
            SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
        RedrawWindow(hwnd, IntPtr.Zero, IntPtr.Zero, RdwInvalidate | RdwErase | RdwFrame);
    }

    public void Release()
    {
        lock (_gate)
        {
            IconHandleSet? handles = Interlocked.Exchange(ref _handles, null);
            handles?.Release(restoreWindow: true);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Release();
        }
        else
        {
            IconHandleSet? handles = Interlocked.Exchange(ref _handles, null);
            handles?.Release(restoreWindow: false);
        }
        base.Dispose(disposing);
    }

    private static IntPtr CreateIcon(byte[] ico, int preferredWidth, int preferredHeight)
    {
        if (!TrySelectEntry(ico, preferredWidth, preferredHeight, out int offset, out int size))
            return IntPtr.Zero;
        byte[] image = new byte[size];
        Buffer.BlockCopy(ico, offset, image, 0, size);
        int desiredWidth = Math.Max(0, preferredWidth);
        int desiredHeight = Math.Max(0, preferredHeight);
        IntPtr icon = CreateIconFromResourceEx(
            image,
            (uint)image.Length,
            true,
            IconResourceVersion,
            desiredWidth,
            desiredHeight,
            0);
        if (icon == IntPtr.Zero && (desiredWidth > 0 || desiredHeight > 0))
        {
            icon = CreateIconFromResourceEx(image, (uint)image.Length, true, IconResourceVersion, 0, 0, 0);
        }
        return icon;
    }

    private static bool TrySelectEntry(byte[] ico, int preferredWidth, int preferredHeight, out int offset, out int size)
    {
        offset = 0;
        size = 0;
        if (ico.Length < 6 || ReadUInt16(ico, 0) != 0 || ReadUInt16(ico, 2) != 1)
            return false;

        ushort count = ReadUInt16(ico, 4);
        if (count == 0 || ico.Length < 6 + count * 16)
            return false;

        int bestDimScore = int.MaxValue;
        int bestBpp = -1;
        for (int i = 0; i < count; i++)
        {
            int entry = 6 + i * 16;
            int width = ico[entry] == 0 ? 256 : ico[entry];
            int height = ico[entry + 1] == 0 ? 256 : ico[entry + 1];
            uint rawBytes = ReadUInt32(ico, entry + 8);
            uint rawOffset = ReadUInt32(ico, entry + 12);
            if (rawBytes == 0 || rawBytes > (uint)ico.Length || rawOffset > (uint)(ico.Length - rawBytes))
                continue;
            int bytes = (int)rawBytes;
            int dataOffset = (int)rawOffset;
            int bpp = DetectEntryBitDepth(ico, entry, dataOffset, bytes);

            int dimScore = preferredWidth > 0 || preferredHeight > 0
                ? Math.Abs(width - preferredWidth) + Math.Abs(height - preferredHeight)
                : -width * height;
            bool betterDim = dimScore < bestDimScore;
            bool sameDimBetterBpp = dimScore == bestDimScore && IsBetterBitDepth(bpp, bestBpp);
            if (betterDim || sameDimBetterBpp)
            {
                bestDimScore = dimScore;
                bestBpp = bpp;
                size = bytes;
                offset = dataOffset;
            }
        }
        return size > 0;
    }

    private static int DetectEntryBitDepth(byte[] ico, int entryOffset, int dataOffset, int bytes)
    {
        if (bytes >= 8
            && ico[dataOffset] == 0x89
            && ico[dataOffset + 1] == 0x50
            && ico[dataOffset + 2] == 0x4E
            && ico[dataOffset + 3] == 0x47)
        {
            return 32;
        }
        ushort dirBpp = ReadUInt16(ico, entryOffset + 6);
        if (dirBpp > 0)
            return dirBpp;
        if (bytes >= 40 && ReadUInt32(ico, dataOffset) >= 40)
            return ReadUInt16(ico, dataOffset + 14);
        return 0;
    }

    private static bool IsBetterBitDepth(int candidate, int currentBest)
    {
        if (candidate == 32 && currentBest != 32)
            return true;
        if (currentBest == 32 && candidate != 32)
            return false;
        return candidate > currentBest;
    }

    private static ushort ReadUInt16(byte[] data, int offset) =>
        (ushort)(data[offset] | (data[offset + 1] << 8));

    private static uint ReadUInt32(byte[] data, int offset) =>
        (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24));

    private static IntPtr GetClassLongPtrCompat(IntPtr window, int index)
    {
        if (IntPtr.Size == 8)
            return GetClassLongPtr64(window, index);
        return new IntPtr(GetClassLong32(window, index));
    }

    private static IntPtr SetClassLongPtrCompat(IntPtr window, int index, IntPtr newValue)
    {
        if (IntPtr.Size == 8)
            return SetClassLongPtr64(window, index, newValue);
        return new IntPtr(SetClassLong32(window, index, newValue.ToInt32()));
    }

    [DllImport("user32.dll", EntryPoint = "CreateIconFromResourceEx", SetLastError = true)]
    private static extern IntPtr CreateIconFromResourceEx(
        byte[] resourceBits,
        uint resourceSize,
        [MarshalAs(UnmanagedType.Bool)] bool isIcon,
        uint version,
        int desiredWidth,
        int desiredHeight,
        uint flags);

    private static IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam)
    {
        SendMessageTimeoutW(window, message, wParam, lParam, SmtoAbortIfHung, SendMessageTimeoutMs, out IntPtr result);
        return result;
    }

    private const uint SmtoAbortIfHung = 0x0002;
    private const uint SendMessageTimeoutMs = 200;

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", SetLastError = true)]
    private static extern IntPtr SendMessageTimeoutW(
        IntPtr window,
        uint message,
        IntPtr wParam,
        IntPtr lParam,
        uint fuFlags,
        uint uTimeout,
        out IntPtr lpdwResult);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetClassWord", SetLastError = true)]
    private static extern ushort GetClassWord(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "GetClassNameW", SetLastError = true)]
    private static extern int GetClassNameW(IntPtr window, ushort[] className, int maxCount);

    [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW", SetLastError = true)]
    private static extern IntPtr GetClassLongPtr64(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "GetClassLongW", SetLastError = true)]
    private static extern int GetClassLong32(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "SetClassLongPtrW", SetLastError = true)]
    private static extern IntPtr SetClassLongPtr64(IntPtr window, int index, IntPtr newValue);

    [DllImport("user32.dll", EntryPoint = "SetClassLongW", SetLastError = true)]
    private static extern int SetClassLong32(IntPtr window, int index, int newValue);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        IntPtr window,
        IntPtr insertAfter,
        int x,
        int y,
        int width,
        int height,
        uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RedrawWindow(IntPtr window, IntPtr updateRect, IntPtr updateRegion, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}
