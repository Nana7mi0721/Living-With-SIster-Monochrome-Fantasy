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

    private readonly byte[] _pollBuf = new byte[PathBufferBytes];
    private readonly Godot.Collections.Dictionary _emptyResult = new();

    [DllImport("__Internal", CallingConvention = CallingConvention.Cdecl)]
    private static extern int lwsmf_ios_present_import_picker();

    [DllImport("__Internal", CallingConvention = CallingConvention.Cdecl)]
    private static extern int lwsmf_ios_present_export_picker(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string sourcePath,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string suggestedName);

    [DllImport("__Internal", CallingConvention = CallingConvention.Cdecl)]
    private static extern int lwsmf_ios_poll_picker_result(
        byte[] outBuf,
        int bufLen,
        out int outStatus);

    public bool IsAvailable() => OperatingSystem.IsIOS();

    public bool PickImportFile()
    {
        if (!OperatingSystem.IsIOS())
        {
            return false;
        }
        return lwsmf_ios_present_import_picker() != 0;
    }

    public bool ExportFile(string sourcePath, string suggestedName)
    {
        if (!OperatingSystem.IsIOS() || string.IsNullOrEmpty(sourcePath))
        {
            return false;
        }
        return lwsmf_ios_present_export_picker(sourcePath, suggestedName ?? "") != 0;
    }

    public Godot.Collections.Dictionary PollResult()
    {
        if (!OperatingSystem.IsIOS())
        {
            return EmptyResult();
        }

        if (lwsmf_ios_poll_picker_result(_pollBuf, _pollBuf.Length, out int status) == 0)
        {
            return EmptyResult();
        }

        int nulIndex = Array.IndexOf(_pollBuf, (byte)0);
        int byteCount = nulIndex >= 0 ? nulIndex : _pollBuf.Length;
        string path = byteCount > 0 ? Encoding.UTF8.GetString(_pollBuf, 0, byteCount) : "";
        return new Godot.Collections.Dictionary
        {
            ["status"] = status,
            ["path"] = path,
        };
    }

    private Godot.Collections.Dictionary EmptyResult()
    {
        if (_emptyResult.Count > 0)
        {
            _emptyResult.Clear();
        }
        return _emptyResult;
    }
}
