using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Windows;
using OleDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace LocalPlayer.Controls;

// IDropTarget receives POINTL by value (two 32-bit coordinates).
[ComImport, Guid("00000122-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IOleDropTarget
{
    [PreserveSig] int DragEnter(OleDataObject data, uint keys, long point, ref DragDropEffects effect);
    [PreserveSig] int DragOver(uint keys, long point, ref DragDropEffects effect);
    [PreserveSig] int DragLeave();
    [PreserveSig] int Drop(OleDataObject data, uint keys, long point, ref DragDropEffects effect);
}

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
internal sealed class VideoDropTarget(Action<string[]> onDrop) : IOleDropTarget
{
    private bool _hasFiles;

    // Never report Move: opening a video must not remove the source file.
    internal static DragDropEffects OpenEffect(DragDropEffects allowed) =>
        (allowed & DragDropEffects.Copy) != 0 ? DragDropEffects.Copy : allowed & DragDropEffects.Link;

    private static FORMATETC FileList => new()
    {
        cfFormat = 15, // CF_HDROP
        dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = TYMED.TYMED_HGLOBAL
    };

    public int DragEnter(OleDataObject data, uint keys, long point, ref DragDropEffects effect)
    {
        var format = FileList;
        try { _hasFiles = data.QueryGetData(ref format) == 0; }
        catch (COMException) { _hasFiles = false; }
        return DragOver(keys, point, ref effect);
    }

    public int DragOver(uint keys, long point, ref DragDropEffects effect)
    {
        effect = _hasFiles ? OpenEffect(effect) : DragDropEffects.None;
        return 0;
    }

    public int DragLeave()
    {
        _hasFiles = false;
        return 0;
    }

    public int Drop(OleDataObject data, uint keys, long point, ref DragDropEffects effect)
    {
        var accepted = _hasFiles ? OpenEffect(effect) : DragDropEffects.None;
        _hasFiles = false;
        effect = DragDropEffects.None;
        if (accepted == DragDropEffects.None) return 0;
        var format = FileList;
        try
        {
            data.GetData(ref format, out var medium);
            string[] paths;
            try
            {
                if (medium.tymed != TYMED.TYMED_HGLOBAL || medium.unionmember == 0) return 0;
                paths = ReadFiles(medium.unionmember);
            }
            finally { ReleaseStgMedium(ref medium); }
            if (paths.Length > 0)
            {
                onDrop(paths);
                effect = accepted;
            }
        }
        catch (COMException) { }
        return 0;
    }

    private static string[] ReadFiles(nint drop)
    {
        var count = DragQueryFile(drop, uint.MaxValue, null, 0);
        List<string> files = [];
        for (uint i = 0; i < count; i++)
        {
            var length = DragQueryFile(drop, i, null, 0);
            if (length is 0 or > 32767) continue;
            var path = new StringBuilder((int)length + 1);
            if (DragQueryFile(drop, i, path, length + 1) == length) files.Add(path.ToString());
        }
        return files.ToArray();
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint DragQueryFile(nint drop, uint index, StringBuilder? path, uint capacity);
    [DllImport("ole32.dll")]
    private static extern void ReleaseStgMedium(ref STGMEDIUM medium);
}
