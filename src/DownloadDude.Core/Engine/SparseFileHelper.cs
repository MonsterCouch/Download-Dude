using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DownloadDude.Core.Engine;

/// <summary>
/// Windows NTFS/ReFS sparse-file control so pre-allocating multi-GB files and writing
/// high byte offsets never triggers synchronous multi-GB kernel zero-fills.
/// </summary>
internal static partial class SparseFileHelper
{
    private const uint FsctlSetSparse = 0x000900C4;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        ref byte lpInBuffer,
        uint nInBufferSize,
        nint lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        nint lpOverlapped);

    public static bool TrySetSparse(SafeFileHandle handle, bool enable)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        byte flag = enable ? (byte)1 : (byte)0;
        return DeviceIoControl(
            handle,
            FsctlSetSparse,
            ref flag,
            1,
            nint.Zero,
            0,
            out _,
            nint.Zero);
    }

    public static void EnsureSufficientDiskSpace(string directoryPath, long requiredBytes)
    {
        if (requiredBytes <= 0)
            return;

        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(directoryPath));
            if (string.IsNullOrEmpty(root))
                return;

            var drive = new DriveInfo(root);
            if (!drive.IsReady)
                return;

            // Leave at least 256 MB headroom so Windows OS / pagefile / Explorer never starve
            const long safetyMarginBytes = 256L * 1024 * 1024;
            if (drive.AvailableFreeSpace < requiredBytes + safetyMarginBytes)
            {
                throw new IOException(
                    $"Insufficient disk space on {drive.Name}: need {requiredBytes / (1024.0 * 1024 * 1024):0.##} GB, " +
                    $"available {drive.AvailableFreeSpace / (1024.0 * 1024 * 1024):0.##} GB.");
            }
        }
        catch (IOException)
        {
            throw;
        }
        catch
        {
            // Ignore UNC paths or virtual drives where DriveInfo is unsupported
        }
    }
}
