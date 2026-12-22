using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace BetterTablet.Core
{
    /// <summary>
    /// Raw Win32 HID access. Synchronous ReadFile on a dedicated thread is the shortest path from the HID class
    /// driver to us, and a tiny input-buffer queue means we can never fall behind on stale reports.
    /// </summary>
    internal static unsafe class Hid
    {
        private const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, OPEN_EXISTING = 3;
        public const int SmallInputQueue = 2; // Windows minimum; the default is 32

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr sa, uint creation, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool ReadFile(SafeFileHandle h, byte* buffer, int toRead, out int read, IntPtr overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool WriteFile(SafeFileHandle h, byte* buffer, int toWrite, out int written, IntPtr overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CancelIoEx(SafeFileHandle h, IntPtr overlapped);

        [DllImport("hid.dll", SetLastError = true)]
        private static extern bool HidD_SetFeature(SafeFileHandle h, byte* buffer, int length);

        [DllImport("hid.dll", SetLastError = true)]
        public static extern bool HidD_SetNumInputBuffers(SafeFileHandle h, int count);

        [DllImport("hid.dll", SetLastError = true)]
        public static extern bool HidD_FlushQueue(SafeFileHandle h);

        [DllImport("hid.dll", SetLastError = true)]
        private static extern bool HidD_GetIndexedString(SafeFileHandle h, uint index, char* buffer, int bufferLength);

        /// <summary>Open read/write (needed for init reports); fall back to read-only.</summary>
        public static SafeFileHandle Open(string path, out int error)
        {
            var h = CreateFileW(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (!h.IsInvalid) { error = 0; return h; }
            error = Marshal.GetLastWin32Error();
            h.Dispose();
            h = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (!h.IsInvalid) { error = 0; return h; }
            h.Dispose();
            return null;
        }

        public static string GetIndexedString(SafeFileHandle h, int index)
        {
            const int Chars = 256;
            char* buffer = stackalloc char[Chars];
            if (!HidD_GetIndexedString(h, (uint)index, buffer, Chars * sizeof(char)))
                return null;
            var s = new string(buffer, 0, Chars);
            int end = s.IndexOf('\0');
            return end >= 0 ? s[..end] : s;
        }

        /// <summary>Send a feature report, padded to the device's feature report length if the config gives a shorter one.</summary>
        public static bool SetFeature(SafeFileHandle h, byte[] report, int featureLength)
        {
            foreach (var buffer in Padded(report, featureLength))
                fixed (byte* p = buffer)
                    if (HidD_SetFeature(h, p, buffer.Length)) return true;
            return false;
        }

        /// <summary>Send an output report (WriteFile needs exactly the device's output report length).</summary>
        public static bool WriteOutput(SafeFileHandle h, byte[] report, int outputLength)
        {
            foreach (var buffer in Padded(report, outputLength))
                fixed (byte* p = buffer)
                    if (WriteFile(h, p, buffer.Length, out _, IntPtr.Zero)) return true;
            return false;
        }

        private static byte[][] Padded(byte[] report, int length)
        {
            if (length <= report.Length) return new[] { report };
            var padded = new byte[length];
            Buffer.BlockCopy(report, 0, padded, 0, report.Length);
            return new[] { padded, report };
        }
    }
}
