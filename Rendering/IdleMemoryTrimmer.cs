using System;
using System.Runtime;
using System.Runtime.InteropServices;

namespace MicroWinUI.Rendering
{
    /// <summary>
    /// 应用进入纯托盘待机时的内存回收工具：
    /// 1) 可选 Trim 共享 Win2D / DXGI 设备；
    /// 2) 执行 LOH 压缩全量 GC 释放截图/编辑留下的大对象数组；
    /// 3) 修剪进程工作集将空闲物理页归还操作系统。
    /// </summary>
    public static class IdleMemoryTrimmer
    {
        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetProcessWorkingSetSizeEx(
            IntPtr hProcess,
            IntPtr dwMinimumWorkingSetSize,
            IntPtr dwMaximumWorkingSetSize,
            uint flags);

        /// <summary>
        /// 仅压缩托管 LOH 回收已废弃的大数组（不 Trim GPU 设备也不强缩活跃工作集），适用于刚结束截图但仍有贴图或编辑器活跃时。
        /// </summary>
        public static void CompactManagedLohOnly()
        {
            try
            {
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            }
            catch { }
        }

        public static void TrimForIdle(
            bool trimGpuDevice = true,
            bool compactLoh = true,
            bool trimWorkingSet = true)
        {
            if (trimGpuDevice)
            {
                Win2DImageRenderer.TrimSharedDeviceIfCreated();
            }

            if (compactLoh)
            {
                try
                {
                    GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                    GC.WaitForPendingFinalizers();
                    GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                }
                catch { }
            }

            if (trimWorkingSet)
            {
                try
                {
                    SetProcessWorkingSetSizeEx(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1), 0);
                }
                catch { }
            }
        }
    }
}
