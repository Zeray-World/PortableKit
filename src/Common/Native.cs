using System;
using System.Runtime.InteropServices;

namespace PortableKit.Common
{
    /// <summary>
    /// Win32 原生调用集中处。所有 P/Invoke 只在这里暴露，便于统一审查。
    /// </summary>
    public static class Native
    {
        public const int KEY_ALL_ACCESS = 0xF003F;
        public static readonly IntPtr HKEY_CURRENT_USER = new IntPtr(unchecked((int)0x80000001));
        public static readonly IntPtr HKEY_LOCAL_MACHINE = new IntPtr(unchecked((int)0x80000002));

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern int RegLoadAppKey(string file, out IntPtr hKey, int samDesired, int options, int reserved);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern int RegOverridePredefKey(IntPtr hKey, IntPtr hNewHKey);

        [DllImport("advapi32.dll")]
        public static extern int RegCloseKey(IntPtr hKey);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenProcess(int access, bool inherit, int pid);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr h);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool QueryFullProcessImageName(IntPtr hProcess, int flags, System.Text.StringBuilder name, ref int size);

        [DllImport("kernel32.dll")]
        public static extern bool IsWow64Process(IntPtr hProcess, out bool wow64);

        [DllImport("kernel32.dll")]
        public static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetDllDirectory(string path);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool MoveFileEx(string existing, string target, int flags);

        public const int MOVEFILE_DELAY_UNTIL_REBOOT = 0x4;

        [StructLayout(LayoutKind.Sequential)]
        public struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX buffer);

        [DllImport("kernel32.dll")]
        public static extern uint GetActiveProcessorCount(ushort groupNumber);

        /// <summary>判断当前进程是否 64 位。</summary>
        public static bool IsCurrentProcess64Bit()
        {
            return IntPtr.Size == 8;
        }

        /// <summary>查询本机物理内存（MB）。</summary>
        public static ulong GetTotalPhysicalMemoryMB()
        {
            var st = new MEMORYSTATUSEX();
            st.dwLength = (uint)Marshal.SizeOf(st);
            if (!GlobalMemoryStatusEx(ref st)) return 0;
            return st.ullTotalPhys / (1024UL * 1024UL);
        }

        /// <summary>取进程的完整映像路径，失败返回 null。</summary>
        public static string GetProcessImagePath(int pid)
        {
            // 0x1000 = PROCESS_QUERY_LIMITED_INFORMATION
            IntPtr h = OpenProcess(0x1000, false, pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                var sb = new System.Text.StringBuilder(1024);
                int size = sb.Capacity;
                if (!QueryFullProcessImageName(h, 0, sb, ref size)) return null;
                return sb.ToString(0, size);
            }
            finally { CloseHandle(h); }
        }
    }
}
