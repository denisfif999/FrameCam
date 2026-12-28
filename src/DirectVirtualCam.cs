using System;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

// Ultra-low-latency writer for the OBS Virtual Camera shared-memory protocol. No OBS process is needed.
// Protocol layout: OBS Studio 33.0.3, plugins/win-dshow/shared-memory-queue.c (GPL-2.0-or-later).
sealed unsafe class DirectVirtualCam : IDisposable
{
    const string MapName = "OBSVirtualCamVideo";

    readonly int width, height, fps, frameBytes;
    readonly long[] offsets = new long[3];
    readonly object gate = new object();
    readonly AutoResetEvent frameReady = new AutoResetEvent(false);

    // Triple-buffer swap: Submit() writes into writeBuf, swaps with pendingBuf under lock;
    // PublishLoop() swaps pendingBuf with readBuf under lock and copies readBuf to MMF outside lock.
    byte[] writeBuf;
    byte[] pendingBuf;
    byte[] readBuf;
    bool hasPending;
    bool hasAnyFrame;

    MemoryMappedFile map;
    MemoryMappedViewAccessor view;
    byte* basePtr;
    bool pointerAcquired;

    Task worker;
    volatile bool stopping;
    int sequence;
    public int Published;
    public Exception Error;

    [DllImport("winmm.dll")]
    static extern uint timeBeginPeriod(uint period);

    [DllImport("winmm.dll")]
    static extern uint timeEndPeriod(uint period);

    static long Align(long n) { return (n + 31) & ~31L; }

    public DirectVirtualCam(int w, int h, int f)
    {
        width = w;
        height = h;
        fps = Math.Max(1, f);
        frameBytes = checked(w * h * 3 / 2);

        writeBuf = new byte[frameBytes];
        pendingBuf = new byte[frameBytes];
        readBuf = new byte[frameBytes];

        long total = 96;
        for (int i = 0; i < 3; i++)
        {
            offsets[i] = total;
            total = Align(total + 32 + frameBytes);
        }

        var sec = new MemoryMappedFileSecurity();
        sec.AddAccessRule(new AccessRule<MemoryMappedFileRights>(
            new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            MemoryMappedFileRights.Read,
            AccessControlType.Allow));
        try
        {
            sec.AddAccessRule(new AccessRule<MemoryMappedFileRights>(
                new SecurityIdentifier("S-1-15-2-1"), // ALL APPLICATION PACKAGES (Discord/Chrome/UWP sandbox)
                MemoryMappedFileRights.Read,
                AccessControlType.Allow));
        }
        catch { }
        sec.AddAccessRule(new AccessRule<MemoryMappedFileRights>(
            WindowsIdentity.GetCurrent().User,
            MemoryMappedFileRights.FullControl,
            AccessControlType.Allow));

        map = MemoryMappedFile.CreateNew(MapName, total, MemoryMappedFileAccess.ReadWrite, MemoryMappedFileOptions.None, sec, HandleInheritability.None);
        try
        {
            view = map.CreateViewAccessor(0, total, MemoryMappedFileAccess.ReadWrite);
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref basePtr);
            pointerAcquired = true;

            *(int*)(basePtr + 0) = 0;
            *(int*)(basePtr + 4) = 0;
            *(int*)(basePtr + 8) = 1; // state: starting
            for (int i = 0; i < 3; i++)
                *(int*)(basePtr + 12 + i * 4) = (int)offsets[i];
            *(int*)(basePtr + 24) = 0; // type: video
            *(int*)(basePtr + 28) = w;
            *(int*)(basePtr + 32) = h;
            *(long*)(basePtr + 40) = 10000000L / fps;
            Thread.MemoryBarrier();
        }
        catch
        {
            ReleaseResources();
            throw;
        }
    }

    public void Submit(byte[] nv12)
    {
        if (stopping || nv12 == null || nv12.Length != frameBytes) return;

        // Copy outside lock so PublishLoop is never blocked
        Buffer.BlockCopy(nv12, 0, writeBuf, 0, frameBytes);

        lock (gate)
        {
            var tmp = pendingBuf;
            pendingBuf = writeBuf;
            writeBuf = tmp;
            hasPending = true;
            hasAnyFrame = true;
        }

        // Wake publisher immediately for near-zero latency
        frameReady.Set();
    }

    public void Blank()
    {
        if (stopping) return;

        int y = width * height;
        for (int i = 0; i < y; i++) writeBuf[i] = 16;
        for (int i = y; i < writeBuf.Length; i++) writeBuf[i] = 128;

        lock (gate)
        {
            var tmp = pendingBuf;
            pendingBuf = writeBuf;
            writeBuf = tmp;
            hasPending = true;
            hasAnyFrame = true;
        }

        frameReady.Set();
    }

    public void Start()
    {
        if (worker != null) return;
        worker = Task.Factory.StartNew(PublishLoop, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    void PublishFrame(byte[] frame)
    {
        int inc = unchecked(++sequence);
        long off = offsets[(int)((uint)inc % 3)];
        long tsNs = (long)(Stopwatch.GetTimestamp() * (1000000000.0 / Stopwatch.Frequency));

        *(int*)(basePtr + 0) = inc;
        *(long*)(basePtr + off) = tsNs;
        Marshal.Copy(frame, 0, new IntPtr(basePtr + off + 32), frameBytes);
        Thread.MemoryBarrier();
        *(int*)(basePtr + 4) = inc;
        *(int*)(basePtr + 8) = 2; // state: ready
        Interlocked.Increment(ref Published);
    }

    void PublishLoop()
    {
        try
        {
            timeBeginPeriod(1);
            long periodTicks = Stopwatch.Frequency / fps;
            long nextKeepalive = Stopwatch.GetTimestamp() + periodTicks;

            while (!stopping)
            {
                bool gotNew = false;
                bool canPublish = false;

                lock (gate)
                {
                    if (hasPending)
                    {
                        var tmp = readBuf;
                        readBuf = pendingBuf;
                        pendingBuf = tmp;
                        hasPending = false;
                        gotNew = true;
                        canPublish = true;
                    }
                    else if (hasAnyFrame)
                    {
                        canPublish = true;
                    }
                }

                long now = Stopwatch.GetTimestamp();
                if (gotNew)
                {
                    // Fresh frame arrived: publish immediately without waiting for timer tick
                    PublishFrame(readBuf);
                    nextKeepalive = Stopwatch.GetTimestamp() + periodTicks;
                }
                else if (canPublish && now >= nextKeepalive)
                {
                    // Keepalive repeat to maintain target output FPS when source FPS < output FPS
                    PublishFrame(readBuf);
                    nextKeepalive = now + periodTicks;
                }

                long remaining = nextKeepalive - Stopwatch.GetTimestamp();
                int waitMs = remaining <= 0 ? 1 : (int)(remaining * 1000 / Stopwatch.Frequency);
                if (waitMs < 1) waitMs = 1;
                if (waitMs > 50) waitMs = 50;

                frameReady.WaitOne(waitMs);
            }
        }
        catch (Exception e)
        {
            Error = e;
        }
        finally
        {
            timeEndPeriod(1);
        }
    }

    void ReleaseResources()
    {
        if (pointerAcquired && view != null)
        {
            try
            {
                *(int*)(basePtr + 8) = 3; // state: stopping
                Thread.MemoryBarrier();
            }
            catch { }
            try { view.SafeMemoryMappedViewHandle.ReleasePointer(); } catch { }
            pointerAcquired = false;
            basePtr = null;
        }
        if (view != null)
        {
            try { view.Dispose(); } catch { }
            view = null;
        }
        if (map != null)
        {
            try { map.Dispose(); } catch { }
            map = null;
        }
    }

    public void Dispose()
    {
        stopping = true;
        try { frameReady.Set(); } catch { }
        if (worker != null)
        {
            try { worker.Wait(1500); } catch { }
            worker = null;
        }
        ReleaseResources();
        try { frameReady.Dispose(); } catch { }
    }
}
