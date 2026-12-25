using System;
using System.Globalization;
using System.Runtime.InteropServices;

namespace LazyMonsters
{
    /// <summary>The process's commit (private bytes), as Task Manager's "Commit size" shows it. Windows only
    /// (kernel32 K32GetProcessMemoryInfo, PROCESS_MEMORY_COUNTERS_EX.PrivateUsage); anywhere else, or if the call
    /// fails, the answer is -1 and the text is "n/a".</summary>
    internal static class Memory
    {
        [StructLayout(LayoutKind.Sequential)]
        struct Counters
        {
            public uint cb;
            public uint PageFaultCount;
            public UIntPtr PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
                QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage;
        }

        [DllImport("kernel32.dll")]
        static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool K32GetProcessMemoryInfo(IntPtr process, out Counters counters, uint size);

        static bool broken;

        /// <summary>Private bytes of this process, or -1.</summary>
        internal static long PrivateBytes()
        {
            if (broken) return -1;
            try
            {
                var c = new Counters();
                uint size = (uint)Marshal.SizeOf(typeof(Counters));
                c.cb = size;
                if (!K32GetProcessMemoryInfo(GetCurrentProcess(), out c, size)) return -1;
                return (long)c.PrivateUsage.ToUInt64();
            }
            catch { broken = true; return -1; }     // not Windows, or the function is not there: never asked again
        }

        internal static string Mb(long bytes)
        {
            return bytes < 0 ? "n/a" : (bytes / 1048576.0).ToString("0", CultureInfo.InvariantCulture);
        }
    
        /// <summary>A texture's size in graphics memory, worked out from its size, format and mip count.
        /// <c>Profiler.GetRuntimeMemorySizeLong</c> is not used: it returns 0 in the released game (it only works in
        /// development builds). A readable texture counts twice (its second copy in system memory).</summary>
        internal static long TextureBytes(UnityEngine.Texture tex)
        {
            if (tex == null) return 0;
            long bits = 32; bool readable = false; int mips = 1;
            try { mips = tex.mipmapCount; readable = tex.isReadable; } catch { }
            if (tex is UnityEngine.Texture2D t2) bits = BitsPerPixel(t2.format);
            long bytes = (long)tex.width * tex.height * bits / 8;
            if (mips > 1) bytes = bytes * 4 / 3;
            // The game's texture quality limit (the texture cap at Half or Quarter) leaves the top mip levels off the
            // graphics card: each level dropped is a quarter of the size. Measured 2026-12-24 at Half: "94.5 MB" freed
            // by the old figure gave back 23 to 24 MB of process commit. The copy in main memory of a readable texture
            // stays full size.
            long card = bytes;
            if (mips > 1)
            {
                int drop = 0;
                try { drop = System.Math.Min(UnityEngine.QualitySettings.globalTextureMipmapLimit, mips - 1); } catch { }
                if (tex is UnityEngine.Texture2D t && t.ignoreMipmapLimit) drop = 0;
                for (int i = 0; i < drop; i++) card /= 4;
            }
            if (tex is UnityEngine.Cubemap) { bytes *= 6; card *= 6; }
            return readable ? bytes + card : card;
        }

        static long BitsPerPixel(UnityEngine.TextureFormat f)
        {
            switch (f)
            {
                case UnityEngine.TextureFormat.DXT1: case UnityEngine.TextureFormat.DXT1Crunched: case UnityEngine.TextureFormat.BC4:
                case UnityEngine.TextureFormat.ETC_RGB4: case UnityEngine.TextureFormat.ETC_RGB4Crunched: case UnityEngine.TextureFormat.ETC2_RGB:
                    return 4;
                case UnityEngine.TextureFormat.DXT5: case UnityEngine.TextureFormat.DXT5Crunched: case UnityEngine.TextureFormat.BC5:
                case UnityEngine.TextureFormat.BC7: case UnityEngine.TextureFormat.BC6H: case UnityEngine.TextureFormat.ETC2_RGBA8:
                case UnityEngine.TextureFormat.ETC2_RGBA8Crunched: case UnityEngine.TextureFormat.Alpha8: case UnityEngine.TextureFormat.R8:
                    return 8;
                case UnityEngine.TextureFormat.R16: case UnityEngine.TextureFormat.RG16: case UnityEngine.TextureFormat.RGB565:
                case UnityEngine.TextureFormat.ARGB4444: case UnityEngine.TextureFormat.RGBA4444: case UnityEngine.TextureFormat.RHalf:
                    return 16;
                case UnityEngine.TextureFormat.RGBAHalf: case UnityEngine.TextureFormat.RGBA64: return 64;
                case UnityEngine.TextureFormat.RGBAFloat: return 128;
                default: return 32;      // RGBA32, ARGB32, BGRA32, RGB24 (padded to 32 on the graphics card), RFloat, RGHalf
            }
        }
    }
}
