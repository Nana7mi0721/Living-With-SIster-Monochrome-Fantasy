using System;
using System.Runtime.InteropServices;
using System.Text;
using Godot;

namespace Lwsmf.Presentation;

/// <summary>
/// Managed bridge to the iOS static-library UIDocumentPickerViewController wrapper.
/// All native P/Invokes are guarded behind OperatingSystem.IsIOS().
/// </summary>
[GlobalClass]
public partial class IosFilePickerBridge : RefCounted
{
    private const int PathBufferBytes = 4096;

    [DllImport("__Internal", CallingConvention = CallingConvention.Cdecl)]
    private static extern void lwsmf_ios_present_import_picker();

    [DllImport("__Internal", CallingConvention = CallingConvention.Cdecl)]
    private static extern void lwsmf_ios_present_export_picker(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string sourcePath,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string suggestedName);

    [DllImport("__Internal", CallingConvention = CallingConvention.Cdecl)]
    private static extern int lwsmf_ios_poll_picker_result(
        byte[] outBuf,
        int bufLen,
        out int outStatus);

    public static bool IsAvailable() => OperatingSystem.IsIOS();

    public bool PickImportFile()
    {
        if (!OperatingSystem.IsIOS())
        {
            return false;
        }
        lwsmf_ios_present_import_picker();
        return true;
    }

    public bool ExportFile(string sourcePath, string suggestedName)
    {
        if (!OperatingSystem.IsIOS() || string.IsNullOrEmpty(sourcePath))
        {
            return false;
        }
        lwsmf_ios_present_export_picker(sourcePath, suggestedName ?? "");
        return true;
    }

    public Godot.Collections.Dictionary PollResult()
    {
        var result = new Godot.Collections.Dictionary();
        if (!OperatingSystem.IsIOS())
        {
            return result;
        }

        byte[] buf = new byte[PathBufferBytes];
        if (lwsmf_ios_poll_picker_result(buf, buf.Length, out int status) == 0)
        {
            return result;
        }

        int nulIndex = Array.IndexOf(buf, (byte)0);
        int byteCount = nulIndex >= 0 ? nulIndex : buf.Length;
        string path = byteCount > 0 ? Encoding.UTF8.GetString(buf, 0, byteCount) : "";
        result["status"] = status;
        result["path"] = path;
        return result;
    }
}
