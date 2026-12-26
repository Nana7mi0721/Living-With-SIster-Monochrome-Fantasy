using System;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Godot;
using Lwsmf.Core;

namespace Lwsmf.Presentation;

/// <summary>
/// Managed bridge to the iOS static-library UIDocumentPickerViewController and URL-staging wrapper.
/// Resolves "__Internal" explicitly via NativeLibrary.GetMainProgramHandle() without DirectPInvoke.
/// </summary>
[GlobalClass]
public partial class IosFilePickerBridge : RefCounted
{
    private const int PathBufferBytes = 4096;
    private const int MaxPathBufferBytes = 65536;
    private const int PendingBatchBufferBytes = 65536;
    private const int MaxPendingBatchBufferBytes = 4 * 1024 * 1024;
    private const int LanIpBufferBytes = 1024;
    private const int MaxLanIpBufferBytes = 65536;

    private static readonly nint MainProgramHandle;
    private static readonly string StaticInitError = "";
    private static readonly bool PickerExportsAvailable;
    private static readonly string PickerProbeError = "";
    private static readonly bool ModPickerExportAvailable;
    private static readonly bool LastErrorExportAvailable;
    private static readonly bool PendingBatchExportsAvailable;
    private static readonly string PendingBatchProbeError = "";
    private static readonly bool LocalNetworkTriggerExportAvailable;
    private static readonly string LocalNetworkTriggerProbeError = "";
    private static readonly bool LanIpQueryExportAvailable;
    private static readonly string LanIpQueryProbeError = "";
    private static readonly bool MaxRefreshRateExportAvailable;

    private readonly object _syncLock = new();
    private readonly byte[] _pollBuf = new byte[PathBufferBytes];
    private readonly byte[] _errBuf = new byte[1024];
    private readonly byte[] _batchBuf = new byte[PendingBatchBufferBytes];
    private readonly byte[] _lanIpBuf = new byte[LanIpBufferBytes];
    private string _lastError = "";

    /// <summary>Last native interop or presentation error message, empty when the last operation succeeded.</summary>
    public string LastError
    {
        get
        {
            lock (_syncLock)
            {
                return _lastError;
            }
        }
        private set
        {
            lock (_syncLock)
            {
                _lastError = value;
            }
        }
    }

    static IosFilePickerBridge()
    {
        if (!OperatingSystem.IsIOS())
        {
            return;
        }

        try
        {
            MainProgramHandle = NativeLibrary.GetMainProgramHandle();
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or DllNotFoundException or InvalidOperationException)
        {
            MainProgramHandle = IntPtr.Zero;
            StaticInitError = ex.Message;
        }

        // NativeAOT on iOS does not treat "__Internal" as a built-in keyword without DirectPInvoke;
        // map it once to the main executable handle so statically linked symbols resolve at runtime.
        if (MainProgramHandle != IntPtr.Zero)
        {
            if (!TryRegisterDllImportResolver(
                    () => NativeLibrary.SetDllImportResolver(typeof(IosFilePickerBridge).Assembly, ResolveNativeLibrary),
                    out _,
                    out string resolverErr))
            {
                MainProgramHandle = IntPtr.Zero;
                StaticInitError = resolverErr;
            }
        }

        if (MainProgramHandle == IntPtr.Zero)
        {
            string reason = string.IsNullOrEmpty(StaticInitError)
                ? "NativeLibrary.GetMainProgramHandle returned null handle."
                : $"Failed to obtain main program handle: {StaticInitError}";
            PickerExportsAvailable = false;
            PickerProbeError = reason;
            PendingBatchExportsAvailable = false;
            PendingBatchProbeError = reason;
            LocalNetworkTriggerExportAvailable = false;
            LocalNetworkTriggerProbeError = reason;
            LanIpQueryExportAvailable = false;
            LanIpQueryProbeError = reason;
            return;
        }

        PickerExportsAvailable = TryProbeExports(
            MainProgramHandle,
            out PickerProbeError,
            "lwsmf_ios_present_import_picker",
            "lwsmf_ios_present_export_picker",
            "lwsmf_ios_poll_picker_result");

        ModPickerExportAvailable = TryProbeExports(
            MainProgramHandle,
            out _,
            "lwsmf_ios_present_mod_import_picker");

        LastErrorExportAvailable = TryProbeExports(
            MainProgramHandle,
            out _,
            "lwsmf_ios_get_last_picker_error");

        PendingBatchExportsAvailable = TryProbeExports(
            MainProgramHandle,
            out PendingBatchProbeError,
            "lwsmf_ios_poll_pending_batch",
            "lwsmf_ios_ack_pending_batch");

        LocalNetworkTriggerExportAvailable = TryProbeExports(
            MainProgramHandle,
            out LocalNetworkTriggerProbeError,
            "lwsmf_ios_trigger_local_network_privacy_alert");

        LanIpQueryExportAvailable = TryProbeExports(
            MainProgramHandle,
            out LanIpQueryProbeError,
            "lwsmf_ios_get_classified_lan_ips");

        MaxRefreshRateExportAvailable = TryProbeExports(
            MainProgramHandle,
            out _,
            "lwsmf_ios_get_max_refresh_rate_hz");
    }

    internal static bool TryRegisterDllImportResolver(
        Action registerResolver,
        out bool alreadyRegistered,
        out string error)
    {
        alreadyRegistered = false;
        error = "";
        try
        {
            registerResolver();
            return true;
        }
        catch (InvalidOperationException)
        {
            alreadyRegistered = true;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or PlatformNotSupportedException or NotSupportedException)
        {
            error = ex.Message;
            return false;
        }
    }

    private static nint ResolveNativeLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (string.Equals(libraryName, "__Internal", StringComparison.Ordinal) && MainProgramHandle != IntPtr.Zero)
        {
            return MainProgramHandle;
        }
        return IntPtr.Zero;
    }

    private static bool TryProbeExports(nint handle, out string error, params string[] symbolNames)
    {
        for (int i = 0; i < symbolNames.Length; i++)
        {
            if (!NativeLibrary.TryGetExport(handle, symbolNames[i], out _))
            {
                error = $"Missing native export symbol: {symbolNames[i]}";
                return false;
            }
        }
        error = "";
        return true;
    }

    [DllImport("__Internal", CallingConvention = CallingConvention.Cdecl)]
    private static extern int lwsmf_ios_present_import_picker();

    [DllImport("__Internal", CallingConvention = CallingConvention.Cdecl)]
    private static extern int lwsmf_ios_present_mod_import_picker();

    [DllImport("__Internal", CallingConvention = CallingConvention.Cdecl)]
    private static extern int lwsmf_ios_get_last_picker_error(
        byte[] outBuf,
        int bufLen);

    [DllImport("__Internal", CallingConvention = CallingConvention.Cdecl)]
    private static extern int lwsmf_ios_present_export_picker(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string sourcePath,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string suggestedName);

    [DllImport("__Internal", CallingConvention = CallingConvention.Cdecl)]
    private static extern int lwsmf_ios_poll_picker_result(
        byte[] outBuf,
        int bufLen,
        out int outStatus);

    [DllImport("__Internal", CallingConvention = CallingConvention.Cdecl)]
    private static extern int lwsmf_ios_poll_pending_batch(
        byte[] outBuf,
        int bufLen);

    [DllImport("__Internal", CallingConvention = CallingConvention.Cdecl)]
    private static extern int lwsmf_ios_ack_pending_batch(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string batchId);

    [DllImport("__Internal", CallingConvention = CallingConvention.Cdecl)]
    private static extern int lwsmf_ios_trigger_local_network_privacy_alert();

    [DllImport("__Internal", CallingConvention = CallingConvention.Cdecl)]
    private static extern int lwsmf_ios_get_classified_lan_ips(
        byte[] outBuf,
        int bufLen);

    [DllImport("__Internal", CallingConvention = CallingConvention.Cdecl)]
    private static extern int lwsmf_ios_get_max_refresh_rate_hz();

    /// <summary>Returns true when running on iOS and all picker native exports are resolved.</summary>
    public bool IsAvailable()
    {
        lock (_syncLock)
        {
            return IsAvailableLocked();
        }
    }

    private bool IsAvailableLocked()
    {
        if (!OperatingSystem.IsIOS())
        {
            return false;
        }
        if (!PickerExportsAvailable)
        {
            _lastError = PickerProbeError;
            return false;
        }
        return true;
    }

    /// <summary>Presents the iOS UIDocumentPickerViewController for importing a save file.</summary>
    public bool PickImportFile()
    {
        lock (_syncLock)
        {
            if (!IsAvailableLocked())
            {
                if (string.IsNullOrEmpty(_lastError))
                {
                    _lastError = "iOS native file picker is unavailable on this platform.";
                }
                return false;
            }

            try
            {
                int ok = lwsmf_ios_present_import_picker();
                if (ok == 0)
                {
                    _lastError = "Native picker is busy or could not be presented.";
                    return false;
                }
                _lastError = "";
                return true;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                _lastError = ex.Message;
                return false;
            }
        }
    }

    /// <summary>Presents the iOS UIDocumentPickerViewController for importing a Mod .zip (up to 512 MiB).</summary>
    public bool PickModImportFile()
    {
        lock (_syncLock)
        {
            if (!IsAvailableLocked())
            {
                if (string.IsNullOrEmpty(_lastError))
                {
                    _lastError = "iOS native file picker is unavailable on this platform.";
                }
                return false;
            }

            try
            {
                int ok = ModPickerExportAvailable
                    ? lwsmf_ios_present_mod_import_picker()
                    : lwsmf_ios_present_import_picker();
                if (ok == 0)
                {
                    _lastError = "Native picker is busy or could not be presented.";
                    return false;
                }
                _lastError = "";
                return true;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                _lastError = ex.Message;
                return false;
            }
        }
    }

    /// <summary>Presents the iOS UIDocumentPickerViewController for exporting a staged save file.</summary>
    public bool ExportFile(string sourcePath, string suggestedName)
    {
        lock (_syncLock)
        {
            if (!IsAvailableLocked())
            {
                if (string.IsNullOrEmpty(_lastError))
                {
                    _lastError = "iOS native file picker is unavailable on this platform.";
                }
                return false;
            }
            if (string.IsNullOrEmpty(sourcePath))
            {
                _lastError = "Export source path is empty.";
                return false;
            }

            try
            {
                int ok = lwsmf_ios_present_export_picker(sourcePath, suggestedName ?? "");
                if (ok == 0)
                {
                    _lastError = "Native picker is busy or export source could not be prepared.";
                    return false;
                }
                _lastError = "";
                return true;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                _lastError = ex.Message;
                return false;
            }
        }
    }

    /// <summary>Polls the active picker state; returns a fresh read-only empty dictionary when idle.</summary>
    public Godot.Collections.Dictionary PollResult()
    {
        lock (_syncLock)
        {
            if (!IsAvailableLocked())
            {
                return EmptyResult();
            }

            try
            {
                _pollBuf[0] = 0;
                byte[] activeBuf = _pollBuf;
                int rc = lwsmf_ios_poll_picker_result(activeBuf, activeBuf.Length, out int status);
                if (rc == 0)
                {
                    return EmptyResult();
                }

                if (rc < 0)
                {
                    long needed = -(long)rc;
                    if (needed <= 0 || needed > MaxPathBufferBytes)
                    {
                        _lastError = $"Picker result path exceeds buffer limit ({needed} bytes).";
                        return new Godot.Collections.Dictionary
                        {
                            ["status"] = 2,
                            ["path"] = "",
                            ["error"] = _lastError,
                        };
                    }
                    activeBuf = new byte[(int)needed];
                    activeBuf[0] = 0;
                    rc = lwsmf_ios_poll_picker_result(activeBuf, activeBuf.Length, out status);
                    if (rc <= 0)
                    {
                        return EmptyResult();
                    }
                }

                int nulIndex = Array.IndexOf(activeBuf, (byte)0);
                int byteCount = nulIndex >= 0 ? nulIndex : activeBuf.Length;
                string path = byteCount > 0 ? Encoding.UTF8.GetString(activeBuf, 0, byteCount) : "";
                string errText = "";
                if (status == 2 && LastErrorExportAvailable)
                {
                    _errBuf[0] = 0;
                    if (lwsmf_ios_get_last_picker_error(_errBuf, _errBuf.Length) != 0)
                    {
                        int errNul = Array.IndexOf(_errBuf, (byte)0);
                        int errLen = errNul >= 0 ? errNul : _errBuf.Length;
                        if (errLen > 0)
                        {
                            errText = PathRedactor.Redact(Encoding.UTF8.GetString(_errBuf, 0, errLen));
                        }
                    }
                }
                _lastError = errText;
                return new Godot.Collections.Dictionary
                {
                    ["status"] = status,
                    ["path"] = path,
                    ["error"] = errText,
                };
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                _lastError = ex.Message;
                return EmptyResult();
            }
        }
    }

    /// <summary>Returns the oldest pending iOS Open-In batch JSON payload, or empty string when none exists.</summary>
    public string PollPendingBatchJson()
    {
        if (!OperatingSystem.IsIOS() || !PendingBatchExportsAvailable)
        {
            return "";
        }

        lock (_syncLock)
        {
            try
            {
                _batchBuf[0] = 0;
                int rc = lwsmf_ios_poll_pending_batch(_batchBuf, _batchBuf.Length);
                if (rc == 0)
                {
                    return "";
                }

                byte[] activeBuf = _batchBuf;
                if (rc < 0)
                {
                    int needed = -rc;
                    if (needed <= 0 || needed > MaxPendingBatchBufferBytes)
                    {
                        _lastError = $"Pending iOS import batch exceeds buffer limit ({needed} bytes).";
                        return "";
                    }
                    activeBuf = new byte[needed];
                    rc = lwsmf_ios_poll_pending_batch(activeBuf, activeBuf.Length);
                    if (rc <= 0)
                    {
                        return "";
                    }
                }

                int nulIndex = Array.IndexOf(activeBuf, (byte)0);
                int byteCount = nulIndex >= 0 ? nulIndex : activeBuf.Length;
                _lastError = "";
                return byteCount > 0 ? Encoding.UTF8.GetString(activeBuf, 0, byteCount) : "";
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                _lastError = ex.Message;
                return "";
            }
        }
    }

    /// <summary>Acknowledges and deletes a staged iOS Open-In batch by its batch_id.</summary>
    public bool AckPendingBatch(string batchId)
    {
        lock (_syncLock)
        {
            if (!OperatingSystem.IsIOS())
            {
                return false;
            }
            if (!PendingBatchExportsAvailable)
            {
                _lastError = PendingBatchProbeError;
                return false;
            }
            if (string.IsNullOrWhiteSpace(batchId))
            {
                _lastError = "Batch id is empty.";
                return false;
            }

            try
            {
                int ok = lwsmf_ios_ack_pending_batch(batchId);
                if (ok != 0)
                {
                    _lastError = "";
                    return true;
                }
                return false;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                _lastError = ex.Message;
                return false;
            }
        }
    }

    /// <summary>Triggers the iOS local network privacy authorization prompt without sending packets.</summary>
    public bool TriggerLocalNetworkPrivacyAlert()
    {
        lock (_syncLock)
        {
            if (!OperatingSystem.IsIOS())
            {
                return false;
            }
            if (!LocalNetworkTriggerExportAvailable)
            {
                _lastError = LocalNetworkTriggerProbeError;
                return false;
            }

            try
            {
                int ok = lwsmf_ios_trigger_local_network_privacy_alert();
                if (ok != 0)
                {
                    _lastError = "";
                    return true;
                }
                return false;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                _lastError = ex.Message;
                return false;
            }
        }
    }

    /// <summary>Returns classified iOS LAN IPv4 JSON (wifi and hotspot) or empty string when unavailable.</summary>
    public string GetClassifiedLanIpsJson()
    {
        if (!OperatingSystem.IsIOS() || !LanIpQueryExportAvailable)
        {
            return "";
        }

        lock (_syncLock)
        {
            try
            {
                _lanIpBuf[0] = 0;
                int rc = lwsmf_ios_get_classified_lan_ips(_lanIpBuf, _lanIpBuf.Length);
                if (rc == 0)
                {
                    return "";
                }

                byte[] activeBuf = _lanIpBuf;
                if (rc < 0)
                {
                    int needed = -rc;
                    if (needed <= 0 || needed > MaxLanIpBufferBytes)
                    {
                        _lastError = $"Classified LAN IP payload exceeds buffer limit ({needed} bytes).";
                        return "";
                    }
                    activeBuf = new byte[needed];
                    rc = lwsmf_ios_get_classified_lan_ips(activeBuf, activeBuf.Length);
                    if (rc <= 0)
                    {
                        return "";
                    }
                }

                int nulIndex = Array.IndexOf(activeBuf, (byte)0);
                int byteCount = nulIndex >= 0 ? nulIndex : activeBuf.Length;
                _lastError = "";
                return byteCount > 0 ? Encoding.UTF8.GetString(activeBuf, 0, byteCount) : "";
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                _lastError = ex.Message;
                return "";
            }
        }
    }

    /// <summary>Returns the hardware maximum refresh rate in Hz on iOS, or 0 when unavailable.</summary>
    public int GetMaxSupportedRefreshRateHz()
    {
        if (!OperatingSystem.IsIOS() || !MaxRefreshRateExportAvailable)
        {
            return 0;
        }
        try
        {
            int hz = lwsmf_ios_get_max_refresh_rate_hz();
            return hz > 0 ? hz : 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return 0;
        }
    }

    private static Godot.Collections.Dictionary EmptyResult()
    {
        var dict = new Godot.Collections.Dictionary();
        dict.MakeReadOnly();
        return dict;
    }
}
