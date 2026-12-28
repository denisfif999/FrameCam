using System;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Threading;

// Windows 11 Media Foundation Virtual Camera publisher ("FrameCam").
// Direct single-copy writer into C:\ProgramData\FrameCam\framebuf.bin (shared RAM page cache).
// Signals Global\FrameCamMF_FrameReady immediately on each frame for zero-jitter wake-up.
sealed unsafe class MfVirtualCam : IDisposable
{
    public const string Clsid = "{7B3E4A12-8F29-4C6D-9E15-2A7C8B4D1E90}";
    public const string InstalledDllPath = @"C:\ProgramData\FrameCam\driver\FrameCamMF.dll";
    const string SharedFilePath = @"C:\ProgramData\FrameCam\framebuf.bin";
    const string FrameReadyEventName = @"Global\FrameCamMF_FrameReady";
    const uint EVENT_MODIFY_STATE = 0x0002u;
    const uint Magic = 0x46434D46; // 'FCMF'

    readonly int width, height, fps, frameBytes;
    readonly uint[] offsets = new uint[3];
    readonly object writeGate = new object();

    FileStream fileStream;
    MemoryMappedFile map;
    MemoryMappedViewAccessor view;
    byte* basePtr;
    bool pointerAcquired;

    IntPtr dllHandle;
    IntPtr vcamHandle;
    IntPtr frameEventHandle;
    StopCamDelegate stopCamFn;
    bool mfStarted;
    volatile bool stopping;
    int sequence;
    public int Published;
    public Exception Error = null;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr OpenEventW(uint dwDesiredAccess, bool bInheritHandle, string lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetEvent(IntPtr hEvent);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr hObject);

    [DllImport("mfplat.dll", ExactSpelling = true, PreserveSig = true)]
    static extern int MFStartup(uint version, uint dwFlags);

    [DllImport("mfplat.dll", ExactSpelling = true, PreserveSig = true)]
    static extern int MFShutdown();

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    delegate int StartCamDelegate([MarshalAs(UnmanagedType.LPWStr)] string friendlyName, out IntPtr handle);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    delegate int StopCamDelegate(IntPtr handle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr LoadLibraryW(string path);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    static extern IntPtr GetProcAddress(IntPtr module, string procName);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool FreeLibrary(IntPtr module);

    static uint Align64(uint n) { return (n + 63u) & ~63u; }

    public static bool IsInstalled()
    {
        try
        {
            if (!File.Exists(InstalledDllPath)) return false;
            if (!File.Exists(Path.Combine(Environment.SystemDirectory, "mfsensorgroup.dll"))) return false;
            using (var key = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(@"CLSID\" + Clsid + @"\InprocServer32"))
            {
                return key != null;
            }
        }
        catch { return false; }
    }

    public static bool NeedsUpdate(string sourceDllPath)
    {
        try
        {
            if (string.IsNullOrEmpty(sourceDllPath) || !File.Exists(sourceDllPath)) return false;
            if (!File.Exists(InstalledDllPath)) return true;
            var srcInfo = new FileInfo(sourceDllPath);
            var dstInfo = new FileInfo(InstalledDllPath);
            if (srcInfo.Length != dstInfo.Length) return true;
            using (var sha = System.Security.Cryptography.SHA256.Create())
            using (var fsSrc = File.OpenRead(sourceDllPath))
            using (var fsDst = File.OpenRead(InstalledDllPath))
            {
                byte[] h1 = sha.ComputeHash(fsSrc);
                byte[] h2 = sha.ComputeHash(fsDst);
                if (h1.Length != h2.Length) return true;
                for (int i = 0; i < h1.Length; i++)
                    if (h1[i] != h2[i]) return true;
                return false;
            }
        }
        catch { return true; }
    }

    public static bool TrySilentCopyUpdate(string sourceDllPath)
    {
        try
        {
            if (string.IsNullOrEmpty(sourceDllPath) || !File.Exists(sourceDllPath)) return false;
            string dir = Path.GetDirectoryName(InstalledDllPath);
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            File.Copy(sourceDllPath, InstalledDllPath, true);
            return !NeedsUpdate(sourceDllPath);
        }
        catch { return false; }
    }

    public MfVirtualCam(int w, int h, int f)
    {
        width = w;
        height = h;
        fps = Math.Max(1, f);
        frameBytes = checked(w * h * 3 / 2);

        uint total = 64;
        for (int i = 0; i < 3; i++)
        {
            offsets[i] = total;
            total = Align64(total + 64u + (uint)frameBytes);
        }

        string dir = Path.GetDirectoryName(SharedFilePath);
        if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

        fileStream = new FileStream(SharedFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        fileStream.SetLength(total);

        try
        {
            map = MemoryMappedFile.CreateFromFile(fileStream, null, total, MemoryMappedFileAccess.ReadWrite, null, HandleInheritability.None, true);
            view = map.CreateViewAccessor(0, total, MemoryMappedFileAccess.ReadWrite);
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref basePtr);
            pointerAcquired = true;

            *(uint*)(basePtr + 0) = Magic;
            *(uint*)(basePtr + 4) = 1;
            *(uint*)(basePtr + 8) = (uint)w;
            *(uint*)(basePtr + 12) = (uint)h;
            *(uint*)(basePtr + 16) = (uint)fps;
            *(uint*)(basePtr + 20) = 0;
            *(uint*)(basePtr + 24) = 0;
            *(uint*)(basePtr + 28) = 1; // state: starting
            *(uint*)(basePtr + 32) = offsets[0];
            *(uint*)(basePtr + 36) = offsets[1];
            *(uint*)(basePtr + 40) = offsets[2];
            Thread.MemoryBarrier();

            dllHandle = LoadLibraryW(InstalledDllPath);
            if (dllHandle == IntPtr.Zero)
                throw new Exception("Не удалось загрузить " + InstalledDllPath + " (err=" + Marshal.GetLastWin32Error() + ")");

            IntPtr startPtr = GetProcAddress(dllHandle, "FrameCamMF_StartCamera");
            IntPtr stopPtr = GetProcAddress(dllHandle, "FrameCamMF_StopCamera");
            if (startPtr == IntPtr.Zero || stopPtr == IntPtr.Zero)
                throw new Exception("Неверная версия FrameCamMF.dll");

            var startFn = (StartCamDelegate)Marshal.GetDelegateForFunctionPointer(startPtr, typeof(StartCamDelegate));
            stopCamFn = (StopCamDelegate)Marshal.GetDelegateForFunctionPointer(stopPtr, typeof(StopCamDelegate));

            int mfHr = MFStartup(0x00020070u, 0u);
            if (mfHr < 0)
                throw new Exception("MFStartup ошибка 0x" + mfHr.ToString("X8"));
            mfStarted = true;

            int hr = startFn("FrameCam", out vcamHandle);
            if (hr < 0)
                throw new Exception("MFCreateVirtualCamera ошибка 0x" + hr.ToString("X8"));
        }
        catch
        {
            ReleaseResources();
            throw;
        }
    }

    public void Start()
    {
        // Direct-push mode: no background pacing thread needed
    }

    public void Submit(byte[] nv12)
    {
        if (stopping || !pointerAcquired || nv12 == null || nv12.Length != frameBytes) return;
        lock (writeGate)
        {
            if (stopping || !pointerAcquired) return;
            int inc = unchecked(++sequence);
            uint off = offsets[(uint)inc % 3];
            long ts100ns = (long)(Stopwatch.GetTimestamp() * (10000000.0 / Stopwatch.Frequency));

            *(uint*)(basePtr + 20) = (uint)inc;
            *(long*)(basePtr + off) = ts100ns;
            Marshal.Copy(nv12, 0, new IntPtr(basePtr + off + 64), frameBytes);
            Thread.MemoryBarrier();
            *(uint*)(basePtr + 24) = (uint)inc;
            *(uint*)(basePtr + 28) = 2; // state: active
            if (frameEventHandle == IntPtr.Zero)
            {
                frameEventHandle = OpenEventW(EVENT_MODIFY_STATE, false, FrameReadyEventName);
            }
            if (frameEventHandle != IntPtr.Zero && !SetEvent(frameEventHandle))
            {
                CloseHandle(frameEventHandle);
                frameEventHandle = IntPtr.Zero;
            }
            Interlocked.Increment(ref Published);
        }
    }

    public void Blank()
    {
        if (stopping || !pointerAcquired) return;
        byte[] blank = new byte[frameBytes];
        int y = width * height;
        for (int i = 0; i < y; i++) blank[i] = 16;
        for (int i = y; i < blank.Length; i++) blank[i] = 128;
        Submit(blank);
    }

    void ReleaseResources()
    {
        if (vcamHandle != IntPtr.Zero && stopCamFn != null)
        {
            try { stopCamFn(vcamHandle); } catch { }
            vcamHandle = IntPtr.Zero;
        }
        if (mfStarted)
        {
            try { MFShutdown(); } catch { }
            mfStarted = false;
        }
        lock (writeGate)
        {
            if (frameEventHandle != IntPtr.Zero)
            {
                try { CloseHandle(frameEventHandle); } catch { }
                frameEventHandle = IntPtr.Zero;
            }
            if (pointerAcquired && view != null)
            {
                try { *(uint*)(basePtr + 28) = 3; Thread.MemoryBarrier(); } catch { }
                try { view.SafeMemoryMappedViewHandle.ReleasePointer(); } catch { }
                pointerAcquired = false;
                basePtr = null;
            }
        }
        if (view != null) { try { view.Dispose(); } catch { } view = null; }
        if (map != null) { try { map.Dispose(); } catch { } map = null; }
        if (fileStream != null) { try { fileStream.Dispose(); } catch { } fileStream = null; }
        if (dllHandle != IntPtr.Zero) { try { FreeLibrary(dllHandle); } catch { } dllHandle = IntPtr.Zero; }
    }

    public void Dispose()
    {
        stopping = true;
        ReleaseResources();
    }
}
