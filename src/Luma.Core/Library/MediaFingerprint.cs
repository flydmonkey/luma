using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Luma.Core.Library;

/// <summary>Identity and version from one open Windows handle, independent of the file name.</summary>
public sealed record MediaFingerprint(uint Volume, ulong FileId, long Bytes, long LastWriteTicks)
{
    // An unreadable file may still be listed. Do not infer its identity from a later lookup by name.
    public static MediaFingerprint? TryCapture(string path)
    {
        try { return Capture(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public static MediaFingerprint Capture(string path)
    {
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        if (!GetFileInformationByHandle(file, out var data))
            throw new IOException($"Cannot identify {Path.GetFileName(path)}.", new Win32Exception(Marshal.GetLastWin32Error()));
        return new(data.Volume, ((ulong)data.IdHigh << 32) | data.IdLow,
            ((long)data.SizeHigh << 32) | data.SizeLow,
            DateTime.FromFileTimeUtc(((long)data.WriteHigh << 32) | data.WriteLow).Ticks);
    }

    public void Verify(string path)
    {
        if (FileId == 0 || this != Capture(path))
            throw new IOException(Localization.CoreText.F("job.changed", Path.GetFileName(path)));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes, CreatedLow, CreatedHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint Volume, SizeHigh, SizeLow, Links, IdHigh, IdLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation data);
}
