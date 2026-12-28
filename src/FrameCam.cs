using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

sealed class DetectedCamera
{
    public string Id;        // "0", "1", ... or "" for auto facing
    public string Facing;    // "back", "front", "external"
    public int MaxFps = 30;
    public bool Has4K;
    public bool Has1080p = true;
    public string DisplayName;
}

sealed class CameraSettings
{
    public string Serial;
    public string CaptureSize; // Size requested from camera sensor (e.g. 3840x2160 for 4K->1080p)
    public string CameraId;    // "0", "1", "2", "3" or "" for auto facing / display mode
    public string CameraFacing;// "back" or "front" fallback when CameraId is empty
    public string Codec;       // "h265" or "h264"
    public string Rotation;
    public int Fps, SourceFps, Bitrate;
    public bool Mirror, Mic, Torch;
    public bool UseGpuDecode;
    public bool DisplayMode;   // True 60 FPS bypass via display capture
    public bool Supersample4K; // Capture 4K on sensor, downscale cleanly to 1080p
    public decimal Zoom;
    public int W, H;           // Final output resolution to virtual camera
    public int PreviewW, PreviewH;
}

sealed unsafe class PreviewView : Control
{
    readonly object slotGate = new object();
    readonly Bitmap[] slots = new Bitmap[3];
    int slotW, slotH;
    int displaySlot = -1;
    int readySlot = -1;
    int writingSlot = -1;
    bool invokePending;
    bool hasImage;

    public string HudBadge = "";
    public string HudSubBadge = "";
    public bool HudLive;
    public string EmptyTitle = "Подключите телефон по USB";
    public string EmptyHint = "Нажмите «Запустить камеру» для начала трансляции";

    public event Action<float> ZoomWheelDelta;
    public event Action<float, float> PanDragDelta;
    public event Action ResetZoomRequested;

    bool dragging;
    Point lastDrag;

    public PreviewView()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.Opaque | ControlStyles.OptimizedDoubleBuffer, true);
        UpdateStyles();
        BackColor = Color.FromArgb(8, 9, 13);
    }

    public void SetHud(string badge, string sub, bool isLive)
    {
        if (HudBadge == badge && HudSubBadge == sub && HudLive == isLive) return;
        HudBadge = badge;
        HudSubBadge = sub;
        HudLive = isLive;
        Invalidate();
    }

    public void SetEmptyMessage(string title, string hint)
    {
        EmptyTitle = title;
        EmptyHint = hint;
        Invalidate();
    }

    public void ResetSlots(int pw, int ph)
    {
        lock (slotGate)
        {
            if (slotW != pw || slotH != ph || slots[0] == null)
            {
                for (int i = 0; i < 3; i++)
                {
                    if (slots[i] != null) { slots[i].Dispose(); slots[i] = null; }
                }
                for (int i = 0; i < 3; i++)
                    slots[i] = new Bitmap(pw, ph, PixelFormat.Format32bppPArgb);
                slotW = pw;
                slotH = ph;
            }
            displaySlot = -1;
            readySlot = -1;
            writingSlot = -1;
            hasImage = false;
        }
        Invalidate();
    }

    public void ClearImage()
    {
        lock (slotGate)
        {
            displaySlot = -1;
            readySlot = -1;
            hasImage = false;
        }
        Invalidate();
    }

    public Bitmap BeginWrite(out int idx)
    {
        lock (slotGate)
        {
            idx = -1;
            if (slots[0] == null) return null;
            for (int i = 0; i < 3; i++)
            {
                if (i != displaySlot && i != readySlot && i != writingSlot)
                {
                    writingSlot = i;
                    idx = i;
                    return slots[i];
                }
            }
            return null;
        }
    }

    public void EndWrite(int idx, Action onFirstUiFrame)
    {
        bool needInvoke = false;
        lock (slotGate)
        {
            if (writingSlot == idx) writingSlot = -1;
            readySlot = idx;
            if (!invokePending)
            {
                invokePending = true;
                needInvoke = true;
            }
        }
        if (needInvoke && IsHandleCreated && !IsDisposed)
        {
            try
            {
                BeginInvoke(new Action(() =>
                {
                    bool first = false;
                    lock (slotGate)
                    {
                        if (readySlot >= 0)
                        {
                            first = !hasImage;
                            displaySlot = readySlot;
                            readySlot = -1;
                            hasImage = true;
                        }
                        invokePending = false;
                    }
                    if (first && onFirstUiFrame != null) onFirstUiFrame();
                    Invalidate();
                }));
            }
            catch
            {
                lock (slotGate) { invokePending = false; }
            }
        }
        else if (needInvoke)
        {
            lock (slotGate) { invokePending = false; }
        }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if (ZoomWheelDelta != null && e.Delta != 0)
            ZoomWheelDelta(e.Delta > 0 ? 0.15f : -0.15f);
        base.OnMouseWheel(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
        {
            if (e.Clicks == 2)
            {
                if (ResetZoomRequested != null) ResetZoomRequested();
                return;
            }
            dragging = true;
            lastDrag = e.Location;
            Capture = true;
        }
        base.OnMouseDown(e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (dragging && PanDragDelta != null)
        {
            float dx = (e.X - lastDrag.X) / (float)Math.Max(1, Width);
            float dy = (e.Y - lastDrag.Y) / (float)Math.Max(1, Height);
            lastDrag = e.Location;
            PanDragDelta(-dx * 2.2f, -dy * 2.2f);
        }
        base.OnMouseMove(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (dragging) { dragging = false; Capture = false; }
        base.OnMouseUp(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        int cw = ClientRectangle.Width;
        int ch = ClientRectangle.Height;
        Bitmap bmp = null;
        lock (slotGate)
        {
            if (hasImage && displaySlot >= 0 && displaySlot < 3)
                bmp = slots[displaySlot];
        }
        if (cw <= 0 || ch <= 0) return;

        if (bmp == null)
        {
            using (var bg = new LinearGradientBrush(ClientRectangle, Color.FromArgb(12, 14, 20), Color.FromArgb(5, 6, 9), LinearGradientMode.Vertical))
                g.FillRectangle(bg, ClientRectangle);

            g.SmoothingMode = SmoothingMode.AntiAlias;
            // Subtle liquid chrome emblem in center
            int iconSz = 56;
            var iconRect = new RectangleF((cw - iconSz) / 2f, ch / 2f - 62f, iconSz, iconSz);
            GlassTheme.DrawChromeLogo(g, iconRect);

            using (var fTitle = new Font("Segoe UI Semibold", 13.5f))
                TextRenderer.DrawText(g, EmptyTitle, fTitle, new Rectangle(24, ch / 2 + 8, cw - 48, 28), GlassTheme.Ink, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            using (var fHint = new Font("Segoe UI", 9.5f))
                TextRenderer.DrawText(g, EmptyHint, fHint, new Rectangle(24, ch / 2 + 38, cw - 48, 24), GlassTheme.InkMuted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
        else
        {
            int bw = bmp.Width, bh = bmp.Height;
            float scale = Math.Min((float)cw / bw, (float)ch / bh);
            int dw = Math.Max(1, (int)Math.Round(bw * scale));
            int dh = Math.Max(1, (int)Math.Round(bh * scale));
            int dx = (cw - dw) / 2;
            int dy = (ch - dh) / 2;

            if (dx > 0 || dy > 0 || dw < cw || dh < ch)
            {
                using (var br = new SolidBrush(BackColor))
                {
                    if (dy > 0) g.FillRectangle(br, 0, 0, cw, dy);
                    if (dy + dh < ch) g.FillRectangle(br, 0, dy + dh, cw, ch - (dy + dh));
                    if (dx > 0) g.FillRectangle(br, 0, dy, dx, dh);
                    if (dx + dw < cw) g.FillRectangle(br, dx + dw, dy, cw - (dx + dw), dh);
                }
            }

            g.CompositingMode = CompositingMode.SourceCopy;
            g.CompositingQuality = CompositingQuality.HighSpeed;
            g.InterpolationMode = InterpolationMode.Bilinear;
            g.DrawImage(bmp, new Rectangle(dx, dy, dw, dh), 0, 0, bw, bh, GraphicsUnit.Pixel);
            g.CompositingMode = CompositingMode.SourceOver;
        }

        // Floating glass HUD pills over video
        g.SmoothingMode = SmoothingMode.AntiAlias;
        if (!string.IsNullOrEmpty(HudBadge))
        {
            using (var fHud = new Font("Segoe UI Semibold", 8.8f))
            {
                var sz = TextRenderer.MeasureText(HudBadge, fHud);
                int pw = sz.Width + 28;
                int ph = 28;
                var pr = new RectangleF(14, 14, pw, ph);
                using (var pp = GlassTheme.RoundedRect(pr, 14))
                using (var bg = new SolidBrush(Color.FromArgb(165, 8, 10, 15)))
                    g.FillPath(bg, pp);
                GlassTheme.DrawGlassBox(g, pr, 14, 24, 6, 95, 25);
                using (var dot = new SolidBrush(HudLive ? GlassTheme.LiveGreen : GlassTheme.InkMuted))
                    g.FillEllipse(dot, pr.X + 10, pr.Y + 10, 8, 8);
                TextRenderer.DrawText(g, HudBadge, fHud, new Rectangle((int)pr.X + 22, (int)pr.Y, pw - 26, ph), Color.White, TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
            }
        }

        if (!string.IsNullOrEmpty(HudSubBadge))
        {
            using (var fSub = new Font("Consolas", 8.5f))
            {
                var sz = TextRenderer.MeasureText(HudSubBadge, fSub);
                int pw = sz.Width + 20;
                int ph = 26;
                var pr = new RectangleF(cw - pw - 14, 14, pw, ph);
                using (var pp = GlassTheme.RoundedRect(pr, 13))
                using (var bg = new SolidBrush(Color.FromArgb(165, 8, 10, 15)))
                    g.FillPath(bg, pp);
                GlassTheme.DrawGlassBox(g, pr, 13, 22, 6, 85, 22);
                TextRenderer.DrawText(g, HudSubBadge, fSub, new Rectangle((int)pr.X + 8, (int)pr.Y, pw - 16, ph), GlassTheme.InkSoft, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (slotGate)
            {
                for (int i = 0; i < 3; i++)
                {
                    if (slots[i] != null) { slots[i].Dispose(); slots[i] = null; }
                }
                displaySlot = -1;
                readySlot = -1;
                writingSlot = -1;
                hasImage = false;
            }
        }
        base.Dispose(disposing);
    }
}

sealed unsafe class CameraSession : IDisposable
{
    public readonly CameraSettings S;
    public long LastFrameTicks;
    public volatile bool IsStopping;
    public int Frames;
    public int PreviewFrames;
    public int SampleMax;
    public int SampleMin;
    public int BlackFrames;
    public double MeasuredFps;

    public TaskCompletionSource<bool> FirstFrame = new TaskCompletionSource<bool>();
    public Action<string> Log;
    public VideoProcessor Processor;
    public PreviewView TargetPreview;
    public Action OnFirstPreviewUiFrame;
    public Action<Bitmap> Frame;
    public Action<byte[]> RawFrame;
    public Action<string> Failure;

    readonly object latestGate = new object();
    byte[] latestFrame;

    public volatile bool PausePreview;
    readonly object previewGate = new object();
    readonly AutoResetEvent previewSignal = new AutoResetEvent(false);
    byte[] previewBuf;
    bool previewReady;

    Process adbServer, ffmpeg;
    TcpListener listener;
    TcpClient tcpClient;
    string adbExe;
    string activeScid;
    int failed;

    public CameraSession(CameraSettings s)
    {
        S = s;
        LastFrameTicks = DateTime.UtcNow.Ticks;
    }

    public byte[] CopyLatest()
    {
        lock (latestGate)
        {
            return latestFrame == null ? null : (byte[])latestFrame.Clone();
        }
    }

    static string Q(string s) { return "\"" + s.Replace("\"", "\\\"") + "\""; }

    string AdbPrefix()
    {
        return string.IsNullOrEmpty(S.Serial) ? "-d" : "-s " + Q(S.Serial);
    }

    void RunAdbSync(string args, int timeoutMs = 6000)
    {
        using (var p = new Process
        {
            StartInfo = new ProcessStartInfo(adbExe, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(adbExe),
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        })
        {
            p.Start();
            string so = p.StandardOutput.ReadToEnd();
            string se = p.StandardError.ReadToEnd();
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(); } catch { }
                throw new Exception("ADB не ответил вовремя: " + args);
            }
            if (p.ExitCode != 0)
            {
                string msg = (se + " " + so).Trim();
                throw new Exception("ADB ошибка (" + p.ExitCode + "): " + msg);
            }
        }
    }

    Process Launch(string exe, string args, bool input, bool output, bool logOutput)
    {
        var si = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(exe),
            RedirectStandardInput = input,
            RedirectStandardOutput = output,
            RedirectStandardError = true
        };
        var p = new Process { StartInfo = si, EnableRaisingEvents = true };
        p.ErrorDataReceived += (o, e) =>
        {
            if (e.Data != null && Log != null && !IsStopping) Log(e.Data);
        };
        if (logOutput && output)
        {
            p.OutputDataReceived += (o, e) =>
            {
                if (e.Data != null && Log != null && !IsStopping) Log(e.Data);
            };
        }
        p.Exited += (o, e) =>
        {
            if (!IsStopping) Fail(Path.GetFileName(exe) + " завершился (" + p.ExitCode + ")");
        };
        p.Start();
        p.BeginErrorReadLine();
        if (logOutput && output) p.BeginOutputReadLine();
        return p;
    }

    void Fail(string message)
    {
        if (IsStopping || Interlocked.Exchange(ref failed, 1) != 0) return;
        FirstFrame.TrySetResult(false);
        if (Failure != null) Failure(message);
    }

    public void Start(string adb, string scrcpyServer, string ff)
    {
        adbExe = Path.GetFullPath(adb);
        string serverPath = Path.GetFullPath(scrcpyServer);
        string ffPath = Path.GetFullPath(ff);

        if (!File.Exists(adbExe)) throw new Exception("Не найден adb.exe");
        if (!File.Exists(serverPath)) throw new Exception("Не найден scrcpy-server");
        if (!File.Exists(ffPath)) throw new Exception("Не найден ffmpeg.exe");

        RunAdbSync(AdbPrefix() + " push " + Q(serverPath) + " /data/local/tmp/scrcpy-server.jar");

        listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(1);
        int localPort = ((IPEndPoint)listener.LocalEndpoint).Port;

        int scidInt = Math.Abs(Guid.NewGuid().GetHashCode()) & 0x7FFFFFFF;
        if (scidInt == 0) scidInt = 0x12345678;
        activeScid = scidInt.ToString("x8");

        RunAdbSync(AdbPrefix() + " reverse localabstract:scrcpy_" + activeScid + " tcp:" + localPort);

        bool isHevc = S.Codec == "h265";
        string ffDemuxer = isHevc ? "hevc" : "h264";
        int probeSize = (S.Supersample4K || S.W >= 3840) ? 131072 : (isHevc ? 65536 : 32768);
        string decodeOpts = S.UseGpuDecode
            ? "-hwaccel d3d11va"
            : "-threads 4 -thread_type slice";

        string vf = "";
        if (S.DisplayMode)
            vf = " -vf " + Q("scale=" + S.W + ":" + S.H + ":force_original_aspect_ratio=increase:flags=bilinear,crop=" + S.W + ":" + S.H);
        else if (S.Supersample4K)
            vf = " -vf " + Q("scale=" + S.W + ":" + S.H + ":flags=bilinear");

        string ffArgs =
            "-hide_banner -loglevel warning -nostats " +
            "-flags low_delay -probesize " + probeSize + " -analyzeduration 0 -fpsprobesize 0 " +
            "-framerate " + S.SourceFps + " " + decodeOpts + " " +
            "-f " + ffDemuxer + " -i pipe:0 -an" + vf + " " +
            "-fps_mode passthrough -flush_packets 1 -pix_fmt nv12 -f rawvideo pipe:1";
        ffmpeg = Launch(ffPath, ffArgs, true, true, false);

        string orient = (S.Mirror ? "flip" : "") + S.Rotation;
        var sb = new StringBuilder();
        sb.Append(AdbPrefix());
        sb.Append(" shell CLASSPATH=/data/local/tmp/scrcpy-server.jar app_process / com.genymobile.scrcpy.Server 5.2");
        sb.Append(" scid=").Append(activeScid);
        sb.Append(" audio=false control=false raw_stream=true");
        sb.Append(" video_bit_rate=").Append((long)S.Bitrate * 1000000L);
        sb.Append(" video_codec=").Append(S.Codec);

        if (S.DisplayMode)
        {
            sb.Append(" video_codec_options=i-frame-interval=2,repeat-previous-frame-after:long=16666");
            sb.Append(" video_source=display");
            sb.Append(" max_size=1920");
        }
        else
        {
            sb.Append(" video_codec_options=i-frame-interval=2");
            sb.Append(" video_source=camera");
            if (!string.IsNullOrEmpty(S.CameraId))
                sb.Append(" camera_id=").Append(S.CameraId);
            else if (!string.IsNullOrEmpty(S.CameraFacing))
                sb.Append(" camera_facing=").Append(S.CameraFacing);
            sb.Append(" camera_size=").Append(S.CaptureSize);
            sb.Append(" camera_fps=").Append(S.SourceFps);
            if (S.Torch) sb.Append(" camera_torch=true");
            if (S.Zoom != 1) sb.Append(" camera_zoom=").Append(S.Zoom.ToString(CultureInfo.InvariantCulture));
        }

        if (!string.IsNullOrEmpty(orient) && orient != "0")
            sb.Append(" capture_orientation=").Append(orient);

        adbServer = Launch(adbExe, sb.ToString(), false, true, true);

        Task.Factory.StartNew(() =>
        {
            try
            {
                var acceptTask = listener.AcceptTcpClientAsync();
                while (!acceptTask.Wait(100)) { if (IsStopping) return; }
                if (IsStopping) return;

                tcpClient = acceptTask.Result;
                tcpClient.NoDelay = true;
                tcpClient.ReceiveBufferSize = 262144;

                var ns = tcpClient.GetStream();
                var fs = ffmpeg.StandardInput.BaseStream;
                byte[] buf = new byte[32768];
                int n;
                while (!IsStopping && (n = ns.Read(buf, 0, buf.Length)) > 0)
                {
                    fs.Write(buf, 0, n);
                    fs.Flush();
                }
                if (!IsStopping) Fail("USB-поток закончился");
            }
            catch (Exception e) { if (!IsStopping) Fail("USB: " + e.Message); }
            finally { try { if (ffmpeg != null && !ffmpeg.HasExited) ffmpeg.StandardInput.Close(); } catch { } }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        int ySize = S.W * S.H;
        int frameSize = ySize * 3 / 2;
        previewBuf = new byte[frameSize];

        Task.Factory.StartNew(() =>
        {
            byte[] localCopy = new byte[frameSize];
            int pw = S.PreviewW, ph = S.PreviewH;
            int[] xMap = new int[pw];
            for (int dx = 0; dx < pw; dx++) xMap[dx] = dx * S.W / pw;

            try
            {
                while (!IsStopping)
                {
                    previewSignal.WaitOne(200);
                    if (IsStopping) break;

                    bool has = false;
                    lock (previewGate)
                    {
                        if (previewReady)
                        {
                            var tmp = localCopy;
                            localCopy = previewBuf;
                            previewBuf = tmp;
                            previewReady = false;
                            has = true;
                        }
                    }
                    if (!has) continue;

                    var view = TargetPreview;
                    if (view != null)
                    {
                        int slotIdx;
                        var slotBmp = view.BeginWrite(out slotIdx);
                        if (slotBmp != null)
                        {
                            RenderPreview32(localCopy, S.W, S.H, pw, ph, xMap, slotBmp);
                            Interlocked.Increment(ref PreviewFrames);
                            view.EndWrite(slotIdx, OnFirstPreviewUiFrame);
                        }
                    }
                    else
                    {
                        var cb = Frame;
                        if (cb != null && !IsStopping)
                        {
                            var bmp = new Bitmap(pw, ph, PixelFormat.Format32bppPArgb);
                            RenderPreview32(localCopy, S.W, S.H, pw, ph, xMap, bmp);
                            Interlocked.Increment(ref PreviewFrames);
                            cb(bmp);
                        }
                    }
                }
            }
            catch { }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        Task.Factory.StartNew(() =>
        {
            try
            {
                byte[] readBuf = new byte[frameSize];
                byte[] savedBuf = new byte[frameSize];
                Stream rs = ffmpeg.StandardOutput.BaseStream;
                var fpsSw = Stopwatch.StartNew();
                int fpsFrames = 0;

                while (!IsStopping)
                {
                    int at = 0;
                    while (at < frameSize)
                    {
                        int n = rs.Read(readBuf, at, frameSize - at);
                        if (n <= 0) break;
                        at += n;
                    }
                    if (at != frameSize)
                    {
                        if (!IsStopping) Fail("Декодер перестал отдавать кадры");
                        break;
                    }

                    // Apply live Zoom, ISO/Exposure, Color Grading & 3D LUT filters in-place (~1.5-2.5ms @ 1080p, 0ms when neutral)
                    var proc = Processor;
                    if (proc != null) proc.ProcessInPlace(readBuf, S.W, S.H);

                    // Priority #1: submit immediately to virtual camera
                    var rawCb = RawFrame;
                    if (rawCb != null) rawCb(readBuf);

                    Interlocked.Exchange(ref LastFrameTicks, DateTime.UtcNow.Ticks);
                    Interlocked.Increment(ref Frames);
                    fpsFrames++;
                    long el = fpsSw.ElapsedMilliseconds;
                    if (el >= 1000)
                    {
                        MeasuredFps = fpsFrames * 1000.0 / el;
                        fpsFrames = 0;
                        fpsSw.Restart();
                    }

                    int max = 0, min = 255;
                    for (int k = 0; k < ySize; k += 1021)
                    {
                        int v = readBuf[k] - 16;
                        if (v < 0) v = 0;
                        if (v > max) max = v;
                        if (v < min) min = v;
                    }
                    Interlocked.Exchange(ref SampleMax, max);
                    Interlocked.Exchange(ref SampleMin, min);
                    if (max <= 3) Interlocked.Increment(ref BlackFrames);
                    else Interlocked.Exchange(ref BlackFrames, 0);

                    if (!PausePreview && Monitor.TryEnter(previewGate))
                    {
                        try
                        {
                            if (!previewReady)
                            {
                                Buffer.BlockCopy(readBuf, 0, previewBuf, 0, frameSize);
                                previewReady = true;
                                previewSignal.Set();
                            }
                        }
                        finally { Monitor.Exit(previewGate); }
                    }

                    lock (latestGate)
                    {
                        var tmp = savedBuf;
                        savedBuf = readBuf;
                        readBuf = tmp;
                        latestFrame = savedBuf;
                    }

                    FirstFrame.TrySetResult(true);
                }
            }
            catch (Exception e) { if (!IsStopping) Fail("Декодер: " + e.Message); }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    static void RenderPreview32(byte[] src, int w, int h, int pw, int ph, int[] xMap, Bitmap target)
    {
        var d = target.LockBits(new Rectangle(0, 0, pw, ph), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
        try
        {
            int ys = w * h;
            int stride = d.Stride;
            byte* dstBase = (byte*)d.Scan0;
            fixed (byte* srcPtr = src)
            {
                for (int dy = 0; dy < ph; dy++)
                {
                    int sy = dy * h / ph;
                    byte* yRow = srcPtr + sy * w;
                    byte* uvRow = srcPtr + ys + (sy >> 1) * w;
                    uint* dst = (uint*)(dstBase + dy * stride);

                    for (int dx = 0; dx < pw; dx++)
                    {
                        int sx = xMap[dx];
                        int Y = yRow[sx] - 16;
                        if (Y < 0) Y = 0;
                        int uvIdx = sx & ~1;
                        int U = uvRow[uvIdx] - 128;
                        int V = uvRow[uvIdx + 1] - 128;

                        int c = 298 * Y + 128;
                        int B = (c + 516 * U) >> 8;
                        int G = (c - 100 * U - 208 * V) >> 8;
                        int R = (c + 409 * V) >> 8;

                        uint b = (uint)(B < 0 ? 0 : (B > 255 ? 255 : B));
                        uint g = (uint)(G < 0 ? 0 : (G > 255 ? 255 : G));
                        uint r = (uint)(R < 0 ? 0 : (R > 255 ? 255 : R));
                        dst[dx] = 0xFF000000u | (r << 16) | (g << 8) | b;
                    }
                }
            }
        }
        finally { target.UnlockBits(d); }
    }

    public void Dispose()
    {
        IsStopping = true;
        try { previewSignal.Set(); } catch { }
        try { if (tcpClient != null) tcpClient.Close(); } catch { }
        try { if (listener != null) listener.Stop(); } catch { }
        try { if (ffmpeg != null && !ffmpeg.HasExited) ffmpeg.Kill(); } catch { }
        try { if (adbServer != null && !adbServer.HasExited) adbServer.Kill(); } catch { }

        string scid = activeScid;
        activeScid = null;
        if (!string.IsNullOrEmpty(scid) && !string.IsNullOrEmpty(adbExe))
        {
            Task.Run(() => { try { RunAdbSync(AdbPrefix() + " reverse --remove localabstract:scrcpy_" + scid, 2500); } catch { } });
        }

        FirstFrame.TrySetResult(false);
        try { previewSignal.Dispose(); } catch { }
    }
}

class FrameCam : Form
{
    static readonly string Home = AppDomain.CurrentDomain.BaseDirectory;
    static readonly string Engine = Path.Combine(Home, "engine");

    // Top bar & status
    Label topStatus;
    GlassButton btnToggleLog;

    // Main action buttons
    GlassButton start, stop, output, refresh, driver;
    GlassSegmentBar tabs;
    FlowLayoutPanel tabCamera, tabColor, tabFilters;

    // Camera settings
    GlassSelect device, cam, size, fps, codec, rate, rotate, vcamMode;
    GlassToggle gpuDecode, mirror, torch, autoReconnect, autoOutput, keepAwake;

    // Live Color & Zoom controls
    GlassSlider slZoom, slIso, slBright, slContrast, slGamma, slSat, slTemp, slTint, slVignette;
    GlassButton btnResetColor;

    // Filter / LUT controls
    readonly List<FilterTile> filterTiles = new List<FilterTile>();
    GlassSlider slFilterStrength;
    GlassButton btnLoadCube;
    Label lblCustomLut;

    // Preview & log
    PreviewView preview;
    GlassCard logCard;
    TextBox log;
    Label summary;
    System.Windows.Forms.Timer timer;

    readonly VideoProcessor processor = new VideoProcessor();
    readonly List<DetectedCamera> detectedCameras = new List<DetectedCamera>();
    CameraSession session;
    CameraSettings requested;
    bool running, busyOutput, virtualOn, reconnecting, closing;
    int generation, activeLoopGen;
    string adb, scrcpy, scrcpyServer, ffmpeg;
    DirectVirtualCam publisher;
    MfVirtualCam mfPublisher;
    int failureCount;
    bool warnedBlack;
    string awakeSerial;
    int awakeOriginal = -1, awakeApplied = -1;
    int autoBrightOriginal = -1;
    string customLutDisplayName = "";

    [STAThread]
    static void Main()
    {
        bool createdNew;
        using (var mutex = new Mutex(true, "Local\\FrameCam_SingleInstance_Mutex", out createdNew))
        {
            if (!createdNew) return;
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new FrameCam());
        }
    }

    static string Find(string n)
    {
        try { return Directory.GetFiles(Engine, n, SearchOption.AllDirectories).FirstOrDefault() ?? ""; }
        catch { return ""; }
    }

    FrameCam()
    {
        DoubleBuffered = true;
        Text = "FrameCam 3.0 — Liquid Glass Studio";
        MinimumSize = new Size(1060, 740);
        Size = new Size(1280, 860);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = GlassTheme.BgVoid;
        ForeColor = GlassTheme.Ink;
        Font = new Font("Segoe UI", 9.5f);
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

        adb = Find("adb.exe");
        scrcpy = Find("scrcpy.exe");
        scrcpyServer = Find("scrcpy-server");
        ffmpeg = Find("ffmpeg.exe");

        BuildUi();
        LoadUiSettings();

        timer = new System.Windows.Forms.Timer { Interval = 1000 };
        timer.Tick += (s, e) => Watch();
        timer.Start();

        HandleCreated += (s, e) => GlassTheme.ApplyDarkGlassWindow(this);

        Shown += async (s, e) =>
        {
            GlassTheme.ApplyDarkGlassWindow(this);
            Note("FrameCam 3.0 Liquid Glass • HEVC + Live ISO/Color/3D LUT + Live Zoom + Win11 MF");
            await Scan();
            await RecoverAwake();
            UpdateHudOverlay();
        };

        FormClosing += (s, e) =>
        {
            closing = true;
            running = false;
            generation++;
            timer.Stop();
            SaveUiSettings();
            if (session != null) { session.Dispose(); session = null; }
            try { RestoreAwakeOnClose(); } catch { }
            try { if (mfPublisher != null) mfPublisher.Dispose(); } catch { }
            try { if (publisher != null) publisher.Dispose(); } catch { }
            if (preview != null) preview.Dispose();
        };
    }

    void BuildUi()
    {
        // 1. Top Obsidian Glass Header
        var topBar = new Panel { Dock = DockStyle.Top, Height = 64, Padding = new Padding(18, 10, 18, 6), BackColor = GlassTheme.BgVoid };
        topBar.Paint += (s, e) =>
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            GlassTheme.DrawChromeLogo(e.Graphics, new RectangleF(20, 14, 34, 34));
            using (var line = new LinearGradientBrush(new Rectangle(18, topBar.Height - 1, Math.Max(10, topBar.Width - 36), 1),
                Color.FromArgb(10, 255, 255, 255), Color.FromArgb(55, 255, 255, 255), LinearGradientMode.Horizontal))
            using (var pen = new Pen(line, 1f))
                e.Graphics.DrawLine(pen, 18, topBar.Height - 1, topBar.Width - 18, topBar.Height - 1);
        };

        topBar.Controls.Add(new Label
        {
            Text = "FrameCam",
            Font = new Font("Segoe UI Semibold", 17.5f),
            ForeColor = Color.White,
            AutoSize = true,
            Location = new Point(62, 13),
            BackColor = Color.Transparent
        });
        topBar.Controls.Add(new Label
        {
            Text = "LIQUID GLASS  •  STUDIO WEBCAM",
            Font = new Font("Segoe UI", 8.2f),
            ForeColor = GlassTheme.InkMuted,
            AutoSize = true,
            Location = new Point(196, 23),
            BackColor = Color.Transparent
        });

        btnToggleLog = new GlassButton("Логи", GlassButtonStyle.Subtle) { Width = 72, Height = 30, Dock = DockStyle.Right };
        btnToggleLog.Click += (s, e) => { logCard.Visible = !logCard.Visible; };

        topStatus = new Label
        {
            Dock = DockStyle.Right,
            Width = 300,
            TextAlign = ContentAlignment.MiddleRight,
            Padding = new Padding(0, 0, 14, 0),
            ForeColor = GlassTheme.InkSoft,
            Text = "Поиск USB…",
            BackColor = Color.Transparent
        };
        topBar.Controls.Add(topStatus);
        topBar.Controls.Add(btnToggleLog);

        // 2. Main workspace padding container
        var body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(16, 12, 16, 16), BackColor = GlassTheme.BgVoid };

        // Left Glass Control Dock (348px)
        var leftCard = new GlassCard { Dock = DockStyle.Left, Width = 348, Padding = new Padding(14, 14, 14, 14) };

        // Top action strip inside left card
        var actionPanel = new Panel { Dock = DockStyle.Top, Height = 128, BackColor = Color.Transparent };
        start = new GlassButton("▶  Запустить камеру", GlassButtonStyle.ChromePrimary) { Location = new Point(0, 0), Width = 204, Height = 38 };
        stop = new GlassButton("■  Стоп", GlassButtonStyle.Danger) { Location = new Point(212, 0), Width = 108, Height = 38, Enabled = false };
        output = new GlassButton("Включить системную камеру", GlassButtonStyle.Glass) { Location = new Point(0, 44), Width = 320, Height = 34, Enabled = false };
        tabs = new GlassSegmentBar(new[] { "Камера", "Цвет / Зум", "Фильтры" }) { Location = new Point(0, 86), Width = 320, Height = 36 };
        actionPanel.Controls.AddRange(new Control[] { start, stop, output, tabs });

        // Scrollable tab host
        var tabHost = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(12, 14, 20) };
        tabCamera = CreateTabPanel();
        tabColor = CreateTabPanel();
        tabFilters = CreateTabPanel();
        tabColor.Visible = false;
        tabFilters.Visible = false;
        tabHost.Controls.Add(tabCamera);
        tabHost.Controls.Add(tabColor);
        tabHost.Controls.Add(tabFilters);

        BuildCameraTab(tabCamera);
        BuildColorTab(tabColor);
        BuildFiltersTab(tabFilters);

        tabs.SelectedIndexChanged += (s, e) =>
        {
            tabCamera.Visible = tabs.SelectedIndex == 0;
            tabColor.Visible = tabs.SelectedIndex == 1;
            tabFilters.Visible = tabs.SelectedIndex == 2;
        };

        leftCard.Controls.Add(tabHost);
        leftCard.Controls.Add(actionPanel);

        // Spacer between left and right
        var gap = new Panel { Dock = DockStyle.Left, Width = 14, BackColor = GlassTheme.BgVoid };

        // Right Stage: Preview Glass Card + Collapsible Log Glass Card
        var rightPanel = new Panel { Dock = DockStyle.Fill, BackColor = GlassTheme.BgVoid };

        var previewCard = new GlassCard { Dock = DockStyle.Fill, Padding = new Padding(8), Radius = 18, FillTop = 16, FillBot = 6, RimTop = 88, RimBot = 24 };
        preview = new PreviewView { Dock = DockStyle.Fill };
        preview.ZoomWheelDelta += delta =>
        {
            slZoom.Value = slZoom.Value + delta;
        };
        preview.PanDragDelta += (dx, dy) =>
        {
            if (slZoom.Value <= 1.01f) return;
            processor.Update(st =>
            {
                st.PanX = Math.Max(-1f, Math.Min(1f, st.PanX + dx));
                st.PanY = Math.Max(-1f, Math.Min(1f, st.PanY + dy));
            });
        };
        preview.ResetZoomRequested += () =>
        {
            slZoom.Value = 1.0f;
            processor.Update(st => { st.PanX = 0f; st.PanY = 0f; });
        };
        previewCard.Controls.Add(preview);

        // Compact status + utility strip under preview
        var bottomStrip = new Panel { Dock = DockStyle.Bottom, Height = 46, Padding = new Padding(0, 10, 0, 0), BackColor = GlassTheme.BgVoid };
        summary = new Label
        {
            Dock = DockStyle.Fill,
            ForeColor = GlassTheme.InkMuted,
            TextAlign = ContentAlignment.MiddleLeft,
            Font = new Font("Segoe UI", 8.8f),
            Text = "Колёсико мыши по видео — плавный зум • Двойной клик по слайдеру — сброс"
        };
        var utilFlow = new FlowLayoutPanel { Dock = DockStyle.Right, Width = 360, FlowDirection = FlowDirection.RightToLeft, WrapContents = false, BackColor = GlassTheme.BgVoid };
        driver = new GlassButton("Драйвер", GlassButtonStyle.Subtle) { Width = 96, Height = 30, Margin = new Padding(6, 2, 0, 0) };
        var btnHelp = new GlassButton("60 FPS", GlassButtonStyle.Subtle) { Width = 86, Height = 30, Margin = new Padding(6, 2, 0, 0) };
        var btnModes = new GlassButton("Режимы", GlassButtonStyle.Subtle) { Width = 92, Height = 30, Margin = new Padding(6, 2, 0, 0) };
        utilFlow.Controls.AddRange(new Control[] { driver, btnHelp, btnModes });
        bottomStrip.Controls.Add(summary);
        bottomStrip.Controls.Add(utilFlow);

        // Collapsible log glass drawer
        logCard = new GlassCard { Dock = DockStyle.Bottom, Height = 124, Padding = new Padding(12, 10, 12, 10), Visible = false, Radius = 14 };
        log = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Dock = DockStyle.Fill,
            BackColor = Color.FromArgb(12, 14, 20),
            ForeColor = GlassTheme.InkMuted,
            BorderStyle = BorderStyle.None,
            Font = new Font("Consolas", 8.5f)
        };
        logCard.Controls.Add(log);

        rightPanel.Controls.Add(previewCard);
        rightPanel.Controls.Add(bottomStrip);
        rightPanel.Controls.Add(logCard);

        body.Controls.Add(rightPanel);
        body.Controls.Add(gap);
        body.Controls.Add(leftCard);

        Controls.Add(body);
        Controls.Add(topBar);

        // Wire core events
        refresh.Click += async (s, e) => await Scan();
        start.Click += async (s, e) => await Begin();
        stop.Click += async (s, e) => await End();
        output.Click += async (s, e) => { if (virtualOn) await DisableOutput(); else await EnableOutput(); };
        btnModes.Click += async (s, e) => { logCard.Visible = true; try { Note(await Run(scrcpy, GetSerialArg() + " --list-camera-sizes")); } catch (Exception ex) { Note(ex.Message); } };
        btnHelp.Click += (s, e) => MessageBox.Show(
            "Подключение любого Android 12+ телефона:\n" +
            "1. Включите «Режим разработчика» и «Отладка по USB» (на Xiaomi/POCO также включите «Отладка по USB (Настройки безопасности)»).\n" +
            "2. Подключите телефон качественным USB-кабелем и подтвердите запрос отладки на экране.\n" +
            "3. Нажмите «Обновить» — FrameCam автоматически определит все объективы, 4K и 60 FPS.\n\n" +
            "Режим «Экран 60 FPS» (обход для телефонов с ограничением Camera2 30 FPS):\n" +
            "• Откройте на телефоне стандартное приложение Камеры в режиме Видео 60 FPS (горизонтально).\n" +
            "• FrameCam обрежет интерфейс до 16:9 и передаст плавные 60 FPS.\n\n" +
            "Управление в прямом эфире:\n" +
            "• Вкладки «Цвет / Зум» и «Фильтры» работают мгновенно без остановки камеры.\n" +
            "• Колесо мыши на видео — плавный Zoom, перетаскивание — панорамирование, двойной клик — сброс.",
            "FrameCam 3.0 — Подсказка");
        driver.Click += (s, e) => InstallDriver(false);
        cam.SelectedIndexChanged += (s, e) => ValidateSelection();
        size.SelectedIndexChanged += (s, e) => ValidateSelection();
    }

    FlowLayoutPanel CreateTabPanel()
    {
        return new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoScroll = true,
            BackColor = Color.FromArgb(12, 14, 20),
            Padding = new Padding(0, 4, 4, 8)
        };
    }

    void AddSectionLabel(FlowLayoutPanel p, string text)
    {
        p.Controls.Add(new Label
        {
            Text = text.ToUpperInvariant(),
            Font = new Font("Segoe UI Semibold", 7.8f),
            ForeColor = GlassTheme.InkMuted,
            Width = 300,
            Height = 22,
            Margin = new Padding(2, 8, 0, 2),
            BackColor = Color.Transparent
        });
    }

    void AddFieldLabel(FlowLayoutPanel p, string text)
    {
        p.Controls.Add(new Label
        {
            Text = text,
            Font = new Font("Segoe UI", 8.5f),
            ForeColor = GlassTheme.InkSoft,
            Width = 300,
            Height = 18,
            Margin = new Padding(2, 4, 0, 2),
            BackColor = Color.Transparent
        });
    }

    GlassSelect AddSelect(FlowLayoutPanel p, string[] items, int sel = 0)
    {
        var c = new GlassSelect(items, sel) { Width = 302, Margin = new Padding(0, 0, 0, 4) };
        p.Controls.Add(c);
        return c;
    }

    GlassToggle AddToggle(FlowLayoutPanel p, string text, bool initial)
    {
        var t = new GlassToggle(text, initial) { Width = 302, Margin = new Padding(0, 1, 0, 1) };
        p.Controls.Add(t);
        return t;
    }

    void BuildCameraTab(FlowLayoutPanel p)
    {
        AddSectionLabel(p, "Подключение USB");
        var devRow = new Panel { Width = 304, Height = 34, Margin = new Padding(0, 0, 0, 4), BackColor = Color.Transparent };
        device = new GlassSelect(new[] { "Автоматически (USB)" }, 0) { Location = new Point(0, 0), Width = 220, Height = 32 };
        refresh = new GlassButton("Обновить", GlassButtonStyle.Glass) { Location = new Point(226, 0), Width = 76, Height = 32 };
        devRow.Controls.Add(device);
        devRow.Controls.Add(refresh);
        p.Controls.Add(devRow);

        AddSectionLabel(p, "Видеопоток");
        AddFieldLabel(p, "Камера / Источник");
        cam = AddSelect(p, new[] {
            "Основная (авто, back)",
            "Фронтальная (авто, front)",
            "Экран 60 FPS (любой Android)"
        }, 0);

        AddFieldLabel(p, "Разрешение и чёткость");
        size = AddSelect(p, new[] {
            "1280x720",
            "1920x1080",
            "1920x1080 (из 4K — макс. чёткость)",
            "3840x2160 (4K)"
        }, 1);

        AddFieldLabel(p, "Кодек передачи");
        codec = AddSelect(p, new[] {
            "H.265 (HEVC — макс. качество)",
            "H.264 (совместимость)"
        }, 0);

        var rowFpsRate = new Panel { Width = 304, Height = 54, Margin = new Padding(0, 2, 0, 2), BackColor = Color.Transparent };
        rowFpsRate.Controls.Add(new Label { Text = "FPS", Font = new Font("Segoe UI", 8.5f), ForeColor = GlassTheme.InkSoft, Location = new Point(2, 0), Width = 140, Height = 18 });
        rowFpsRate.Controls.Add(new Label { Text = "Битрейт", Font = new Font("Segoe UI", 8.5f), ForeColor = GlassTheme.InkSoft, Location = new Point(156, 0), Width = 140, Height = 18 });
        fps = new GlassSelect(new[] { "24", "30", "60" }, 1) { Location = new Point(0, 20), Width = 146, Height = 32 };
        rate = new GlassSelect(new[] { "12 Mbps", "20 Mbps", "28 Mbps", "40 Mbps" }, 1) { Location = new Point(154, 20), Width = 148, Height = 32 };
        rowFpsRate.Controls.AddRange(new Control[] { fps, rate });
        p.Controls.Add(rowFpsRate);

        var rowRotDrv = new Panel { Width = 304, Height = 54, Margin = new Padding(0, 2, 0, 2), BackColor = Color.Transparent };
        rowRotDrv.Controls.Add(new Label { Text = "Поворот", Font = new Font("Segoe UI", 8.5f), ForeColor = GlassTheme.InkSoft, Location = new Point(2, 0), Width = 92, Height = 18 });
        rowRotDrv.Controls.Add(new Label { Text = "Системная камера", Font = new Font("Segoe UI", 8.5f), ForeColor = GlassTheme.InkSoft, Location = new Point(102, 0), Width = 200, Height = 18 });
        rotate = new GlassSelect(new[] { "0°", "90°", "180°", "270°" }, 0) { Location = new Point(0, 20), Width = 94, Height = 32 };
        vcamMode = new GlassSelect(new[] { "DirectShow (OBS)", "Windows 11 MF (FrameCam)" }, 1) { Location = new Point(100, 20), Width = 202, Height = 32 };
        rowRotDrv.Controls.AddRange(new Control[] { rotate, vcamMode });
        p.Controls.Add(rowRotDrv);

        AddSectionLabel(p, "Параметры");
        gpuDecode = AddToggle(p, "Аппаратное декодирование (GPU)", true);
        mirror = AddToggle(p, "Зеркальное изображение", false);
        torch = AddToggle(p, "Фонарик телефона", false);
        autoOutput = AddToggle(p, "Включать системную камеру сразу", true);
        autoReconnect = AddToggle(p, "Автопереподключение", true);
        keepAwake = AddToggle(p, "Не выключать экран телефона", true);
    }

    void BuildColorTab(FlowLayoutPanel p)
    {
        AddSectionLabel(p, "Живой Zoom (в прямом эфире)");
        slZoom = new GlassSlider("Зум (эфир)", 1.0f, 4.0f, 1.0f, v => v.ToString("0.00", CultureInfo.InvariantCulture) + "×") { Width = 302 };
        slZoom.ValueChanged += (s, e) =>
        {
            processor.Update(st =>
            {
                st.Zoom = slZoom.Value;
                if (st.Zoom <= 1.01f) { st.PanX = 0f; st.PanY = 0f; }
            });
            UpdateHudOverlay();
        };
        p.Controls.Add(slZoom);

        AddSectionLabel(p, "Свет и Экспозиция (в прямом эфире)");
        slIso = new GlassSlider("ISO / Экспозиция", -2.0f, 2.0f, 0.0f, v =>
        {
            int iso = (int)Math.Round(400.0 * Math.Pow(2.0, v));
            return (v >= 0 ? "+" : "") + v.ToString("0.0", CultureInfo.InvariantCulture) + " • " + iso;
        }) { Width = 302 };
        slIso.ValueChanged += (s, e) => processor.Update(st => st.ExposureIso = slIso.Value);
        p.Controls.Add(slIso);

        slBright = new GlassSlider("Яркость", -100f, 100f, 0f, v => (v > 0 ? "+" : "") + Math.Round(v)) { Width = 302 };
        slBright.ValueChanged += (s, e) => processor.Update(st => st.Brightness = slBright.Value);
        p.Controls.Add(slBright);

        slContrast = new GlassSlider("Контраст", -100f, 100f, 0f, v => (v > 0 ? "+" : "") + Math.Round(v)) { Width = 302 };
        slContrast.ValueChanged += (s, e) => processor.Update(st => st.Contrast = slContrast.Value);
        p.Controls.Add(slContrast);

        slGamma = new GlassSlider("Гамма / Тени", -100f, 100f, 0f, v => (v > 0 ? "+" : "") + Math.Round(v)) { Width = 302 };
        slGamma.ValueChanged += (s, e) => processor.Update(st => st.Gamma = slGamma.Value);
        p.Controls.Add(slGamma);

        AddSectionLabel(p, "Цвет и Баланс белого");
        slSat = new GlassSlider("Насыщенность", -100f, 100f, 0f, v => (v > 0 ? "+" : "") + Math.Round(v)) { Width = 302 };
        slSat.ValueChanged += (s, e) => processor.Update(st => st.Saturation = slSat.Value);
        p.Controls.Add(slSat);

        slTemp = new GlassSlider("Температура (WB)", -100f, 100f, 0f, v =>
        {
            int k = (int)Math.Round(5500 + v * 25);
            return k + "K";
        }) { Width = 302 };
        slTemp.ValueChanged += (s, e) => processor.Update(st => st.Temperature = slTemp.Value);
        p.Controls.Add(slTemp);

        slTint = new GlassSlider("Оттенок (Tint)", -100f, 100f, 0f, v => (v > 0 ? "+" : "") + Math.Round(v)) { Width = 302 };
        slTint.ValueChanged += (s, e) => processor.Update(st => st.Tint = slTint.Value);
        p.Controls.Add(slTint);

        slVignette = new GlassSlider("Виньетка", 0f, 100f, 0f, v => Math.Round(v) + "%") { Width = 302 };
        slVignette.ValueChanged += (s, e) => processor.Update(st => st.Vignette = slVignette.Value);
        p.Controls.Add(slVignette);

        btnResetColor = new GlassButton("Сбросить цвет и зум", GlassButtonStyle.Glass) { Width = 302, Height = 34, Margin = new Padding(0, 10, 0, 4) };
        btnResetColor.Click += (s, e) => ResetColorAndZoom(false);
        p.Controls.Add(btnResetColor);
    }

    void BuildFiltersTab(FlowLayoutPanel p)
    {
        AddSectionLabel(p, "Кинофильтры и пресеты (в эфире)");

        var grid = new FlowLayoutPanel
        {
            Width = 306,
            AutoSize = true,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 2, 0, 6)
        };

        foreach (var preset in VideoProcessor.Presets)
        {
            var tile = new FilterTile(preset) { Size = new Size(146, 56), Margin = new Padding(0, 0, 6, 6) };
            tile.Selected = preset.Id == "none";
            tile.Click += (s, e) => SelectFilter(preset.Id);
            filterTiles.Add(tile);
            grid.Controls.Add(tile);
        }
        p.Controls.Add(grid);

        slFilterStrength = new GlassSlider("Интенсивность фильтра", 0f, 100f, 100f, v => Math.Round(v) + "%") { Width = 302 };
        slFilterStrength.ValueChanged += (s, e) =>
        {
            processor.Update(st => st.FilterStrength = slFilterStrength.Value / 100f);
            UpdateHudOverlay();
        };
        p.Controls.Add(slFilterStrength);

        AddSectionLabel(p, "Пользовательский 3D LUT (.cube)");
        btnLoadCube = new GlassButton("Загрузить .cube LUT файл…", GlassButtonStyle.Glass) { Width = 302, Height = 34, Margin = new Padding(0, 2, 0, 4) };
        btnLoadCube.Click += (s, e) =>
        {
            using (var ofd = new OpenFileDialog { Title = "Выберите 3D LUT (.cube)", Filter = "3D LUT (*.cube)|*.cube|Все файлы (*.*)|*.*" })
            {
                if (ofd.ShowDialog(this) == DialogResult.OK)
                {
                    string name;
                    if (processor.LoadCustomLut(ofd.FileName, out name))
                    {
                        customLutDisplayName = name;
                        foreach (var t in filterTiles) t.Selected = false;
                        lblCustomLut.Text = "Активен LUT: " + name;
                        lblCustomLut.ForeColor = Color.White;
                        Note("Загружен 3D LUT: " + name);
                        UpdateHudOverlay();
                    }
                    else
                    {
                        Note("Не удалось прочитать .cube файл (поддерживаются стандартные 3D LUT).");
                    }
                }
            }
        };
        p.Controls.Add(btnLoadCube);

        lblCustomLut = new Label
        {
            Text = "Можно загрузить любой .cube LUT из Premiere / DaVinci",
            Font = new Font("Segoe UI", 8.2f),
            ForeColor = GlassTheme.InkMuted,
            Width = 302,
            Height = 32,
            Margin = new Padding(2, 2, 0, 4)
        };
        p.Controls.Add(lblCustomLut);
    }

    void SelectFilter(string filterId)
    {
        foreach (var t in filterTiles)
            t.Selected = t.Preset.Id == filterId;
        customLutDisplayName = "";
        lblCustomLut.Text = "Можно загрузить любой .cube LUT из Premiere / DaVinci";
        lblCustomLut.ForeColor = GlassTheme.InkMuted;
        processor.Update(st => { st.FilterId = filterId; st.CustomLutPath = ""; });
        UpdateHudOverlay();
    }

    void ResetColorAndZoom(bool resetFilterToo)
    {
        slZoom.Value = 1.0f;
        slIso.Value = 0.0f;
        slBright.Value = 0.0f;
        slContrast.Value = 0.0f;
        slGamma.Value = 0.0f;
        slSat.Value = 0.0f;
        slTemp.Value = 0.0f;
        slTint.Value = 0.0f;
        slVignette.Value = 0.0f;
        processor.Update(st => { st.PanX = 0f; st.PanY = 0f; });
        if (resetFilterToo)
        {
            slFilterStrength.Value = 100f;
            SelectFilter("none");
        }
        UpdateHudOverlay();
    }

    void UpdateHudOverlay()
    {
        if (preview == null || IsDisposed) return;
        var st = processor.GetState();
        var subParts = new List<string>();
        if (st.Zoom > 1.02f) subParts.Add("ZOOM " + st.Zoom.ToString("0.0", CultureInfo.InvariantCulture) + "×");
        if (st.FilterId == "custom" && !string.IsNullOrEmpty(customLutDisplayName))
            subParts.Add("LUT: " + customLutDisplayName);
        else if (!string.IsNullOrEmpty(st.FilterId) && st.FilterId != "none")
        {
            var p = VideoProcessor.Presets.FirstOrDefault(x => x.Id == st.FilterId);
            if (p != null) subParts.Add(p.Name);
        }
        if (Math.Abs(st.ExposureIso) > 0.05f)
            subParts.Add("ISO " + (int)Math.Round(400.0 * Math.Pow(2.0, st.ExposureIso)));

        string sub = string.Join("  •  ", subParts);

        if (running && session != null && session.Frames > 0 && requested != null)
        {
            string modeTag = requested.DisplayMode ? "Экран 60"
                           : requested.Supersample4K ? "4K→1080p"
                           : (requested.W + "×" + requested.H);
            string fpsStr = session.MeasuredFps > 0.5
                ? session.MeasuredFps.ToString("F1", CultureInfo.InvariantCulture) + " FPS"
                : requested.SourceFps + " FPS";
            preview.SetHud("LIVE  " + modeTag + "  •  " + fpsStr, sub, true);
        }
        else if (running)
        {
            preview.SetHud("ПОДКЛЮЧЕНИЕ…", sub, false);
        }
        else
        {
            preview.SetHud("OFFLINE", sub, false);
        }
    }

    bool IsDisplayModeSelected()
    {
        return cam != null && cam.Items.Count > 0 && cam.SelectedIndex == cam.Items.Count - 1;
    }

    DetectedCamera GetSelectedDetectedCamera()
    {
        if (cam == null || IsDisplayModeSelected()) return null;
        if (detectedCameras.Count > 0 && cam.SelectedIndex >= 0 && cam.SelectedIndex < detectedCameras.Count)
            return detectedCameras[cam.SelectedIndex];
        return null;
    }

    void ValidateSelection()
    {
        if (cam == null || size == null) return;
        bool isDisplay = IsDisplayModeSelected();
        var det = GetSelectedDetectedCamera();
        bool isFront = det != null ? (det.Facing == "front") : (cam.SelectedIndex == 1);
        bool supports4K = det != null ? det.Has4K : !isFront;
        bool is4KMode = size.SelectedIndex == 2 || size.SelectedIndex == 3;

        if ((isDisplay || !supports4K) && is4KMode)
        {
            size.SelectedIndex = 1;
            if (isDisplay) Note("Режим экрана 60 FPS работает в 1920x1080 (или 1280x720).");
            else Note("Выбранная камера не поддерживает 4K; выбрано 1920x1080.");
        }
        if (isDisplay && fps != null && fps.SelectedIndex != 2)
            fps.SelectedIndex = 2;
        if (torch != null) torch.Enabled = !isDisplay && !isFront && !running;
    }

    string UiSettingsFile { get { return Path.Combine(Home, "ui-settings.json"); } }

    void SaveUiSettings()
    {
        try
        {
            var st = processor.GetState();
            var data = new Dictionary<string, object>
            {
                { "cam", cam.SelectedIndex },
                { "size", size.SelectedIndex },
                { "codec", codec.SelectedIndex },
                { "fps", fps.SelectedIndex },
                { "rate", rate.SelectedIndex },
                { "rotate", rotate.SelectedIndex },
                { "vcamMode", vcamMode.SelectedIndex },
                { "gpuDecode", gpuDecode.Checked },
                { "mirror", mirror.Checked },
                { "autoReconnect", autoReconnect.Checked },
                { "autoOutput", autoOutput.Checked },
                { "keepAwake", keepAwake.Checked },
                { "iso", st.ExposureIso },
                { "bright", st.Brightness },
                { "contrast", st.Contrast },
                { "gamma", st.Gamma },
                { "sat", st.Saturation },
                { "temp", st.Temperature },
                { "tint", st.Tint },
                { "vignette", st.Vignette },
                { "filterId", st.FilterId },
                { "filterStrength", st.FilterStrength },
                { "customLut", st.CustomLutPath }
            };
            File.WriteAllText(UiSettingsFile, new JavaScriptSerializer().Serialize(data), Encoding.UTF8);
        }
        catch { }
    }

    static void SetIdx(GlassSelect c, Dictionary<string, object> d, string key)
    {
        object v;
        if (c != null && d.TryGetValue(key, out v))
        {
            int idx = Convert.ToInt32(v);
            if (idx >= 0 && idx < c.Items.Count) c.SelectedIndex = idx;
        }
    }

    static void SetTog(GlassToggle c, Dictionary<string, object> d, string key)
    {
        object v;
        if (c != null && d.TryGetValue(key, out v))
            c.Checked = Convert.ToBoolean(v);
    }

    static void SetSl(GlassSlider s, Dictionary<string, object> d, string key)
    {
        object v;
        if (s != null && d.TryGetValue(key, out v))
            s.Value = Convert.ToSingle(v, CultureInfo.InvariantCulture);
    }

    void LoadUiSettings()
    {
        if (!File.Exists(UiSettingsFile)) return;
        try
        {
            var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(UiSettingsFile, Encoding.UTF8));
            if (d == null) return;
            SetIdx(cam, d, "cam");
            SetIdx(size, d, "size");
            SetIdx(codec, d, "codec");
            SetIdx(fps, d, "fps");
            SetIdx(rate, d, "rate");
            SetIdx(rotate, d, "rotate");
            SetIdx(vcamMode, d, "vcamMode");
            SetTog(gpuDecode, d, "gpuDecode");
            SetTog(mirror, d, "mirror");
            SetTog(autoReconnect, d, "autoReconnect");
            SetTog(autoOutput, d, "autoOutput");
            SetTog(keepAwake, d, "keepAwake");

            SetSl(slIso, d, "iso");
            SetSl(slBright, d, "bright");
            SetSl(slContrast, d, "contrast");
            SetSl(slGamma, d, "gamma");
            SetSl(slSat, d, "sat");
            SetSl(slTemp, d, "temp");
            SetSl(slTint, d, "tint");
            SetSl(slVignette, d, "vignette");

            object fs;
            if (d.TryGetValue("filterStrength", out fs))
                slFilterStrength.Value = Convert.ToSingle(fs, CultureInfo.InvariantCulture) * 100f;

            object fidObj;
            if (d.TryGetValue("filterId", out fidObj))
            {
                string fid = Convert.ToString(fidObj);
                object lutObj;
                if (fid == "custom" && d.TryGetValue("customLut", out lutObj))
                {
                    string lutPath = Convert.ToString(lutObj);
                    string name;
                    if (processor.LoadCustomLut(lutPath, out name))
                    {
                        customLutDisplayName = name;
                        foreach (var t in filterTiles) t.Selected = false;
                        lblCustomLut.Text = "Активен LUT: " + name;
                        lblCustomLut.ForeColor = Color.White;
                    }
                }
                else if (!string.IsNullOrEmpty(fid))
                {
                    SelectFilter(fid);
                }
            }
            ValidateSelection();
        }
        catch { }
    }

    void Note(string s)
    {
        if (closing || IsDisposed) return;
        if (InvokeRequired) { try { BeginInvoke(new Action<string>(Note), s); } catch { } return; }
        if (log == null) return;
        var line = "[" + DateTime.Now.ToString("HH:mm:ss") + "] " + s + Environment.NewLine;
        try
        {
            var path = Path.Combine(Home, "FrameCam.log");
            if (File.Exists(path) && new FileInfo(path).Length > 1500000) File.WriteAllText(path, "");
            File.AppendAllText(path, line, Encoding.UTF8);
        }
        catch { }
        if (log.TextLength > 3500) log.Text = log.Text.Substring(log.TextLength - 2300);
        log.AppendText(line);
    }

    void State(string t, bool good = false)
    {
        topStatus.Text = (good ? "●  " : "") + t;
        topStatus.ForeColor = good ? GlassTheme.LiveGreen : GlassTheme.InkSoft;
    }

    void Lock(bool l)
    {
        foreach (var c in new Control[] { device, cam, size, fps, codec, rate, rotate, vcamMode, mirror, torch, autoOutput, autoReconnect, keepAwake, gpuDecode, refresh })
            c.Enabled = !l;
        if (!l) ValidateSelection();
        start.Enabled = !l;
        stop.Enabled = l;
        output.Enabled = l && session != null && session.Frames > 0 && !busyOutput;
    }

    string GetSerialArg() { return device.SelectedIndex > 0 ? "-s \"" + device.Text.Split(' ')[0] + "\"" : "-d"; }

    async Task<string> Run(string exe, string args)
    {
        return await Task.Run(() =>
        {
            if (!File.Exists(exe)) throw new Exception("Не найден компонент: " + Path.GetFileName(exe));
            using (var p = new Process
            {
                StartInfo = new ProcessStartInfo(exe, args)
                {
                    WorkingDirectory = Path.GetDirectoryName(exe),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            })
            {
                p.Start();
                var a = p.StandardOutput.ReadToEndAsync();
                var b = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(15000)) { p.Kill(); throw new Exception("Устройство не отвечает"); }
                Task.WaitAll(a, b);
                return a.Result + "\n" + b.Result;
            }
        });
    }

    async Task Scan()
    {
        if (running) return;
        try
        {
            var d = await Run(adb, "devices -l");
            device.Items.Clear();
            device.Items.Add("Автоматически (USB)");
            foreach (var line in d.Split('\n'))
            {
                var p = line.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (p.Length >= 2 && p[1] == "device" && !p[0].Contains(":") && !p[0].StartsWith("emulator-"))
                    device.Items.Add(string.Join(" ", p));
            }
            device.SelectedIndex = device.Items.Count > 1 ? 1 : 0;
            device.Invalidate();
            bool connected = device.Items.Count > 1;
            State(connected ? "Телефон подключён" : d.Contains("unauthorized") ? "Разрешите USB-отладку" : "Телефон не подключён", connected);
            Note(d.Trim());
            if (connected) await ProbeDeviceCameras();
        }
        catch (Exception e) { Note(e.Message); State("Ошибка USB"); }
    }

    async Task ProbeDeviceCameras()
    {
        if (running || !File.Exists(scrcpy)) return;
        try
        {
            string raw = await Run(scrcpy, GetSerialArg() + " --list-camera-sizes");
            var parsed = new List<DetectedCamera>();
            DetectedCamera cur = null;
            bool inHighSpeed = false;
            foreach (var rawLine in raw.Split('\n'))
            {
                string line = rawLine.Trim();
                if (line.StartsWith("--camera-id="))
                {
                    inHighSpeed = false;
                    int eq = line.IndexOf('=');
                    int sp = line.IndexOf(' ', eq + 1);
                    string id = sp > eq ? line.Substring(eq + 1, sp - eq - 1).Trim() : line.Substring(eq + 1).Trim();
                    string facing = line.Contains("(front") ? "front" : (line.Contains("(external") ? "external" : "back");
                    int maxFps = 30;
                    int fpsIdx = line.IndexOf("fps={");
                    if (fpsIdx >= 0)
                    {
                        int endIdx = line.IndexOf('}', fpsIdx);
                        if (endIdx > fpsIdx)
                        {
                            string fpsList = line.Substring(fpsIdx + 5, endIdx - fpsIdx - 5);
                            int best = 0;
                            foreach (var tok in fpsList.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                            {
                                int v;
                                if (int.TryParse(tok, out v) && v <= 60 && v > best) best = v;
                            }
                            if (best > 0) maxFps = best;
                        }
                    }
                    cur = new DetectedCamera { Id = id, Facing = facing, MaxFps = maxFps };
                    parsed.Add(cur);
                }
                else if (cur != null)
                {
                    if (line.StartsWith("High speed", StringComparison.OrdinalIgnoreCase)) inHighSpeed = true;
                    else if (!inHighSpeed)
                    {
                        if (line.Contains("3840x2160")) cur.Has4K = true;
                        if (line.Contains("1920x1080")) cur.Has1080p = true;
                    }
                }
            }

            if (parsed.Count == 0) return;

            int backN = 0, frontN = 0;
            foreach (var c in parsed)
            {
                string label;
                if (c.Facing == "back")
                {
                    backN++;
                    label = backN == 1 ? "Основная" : ("Задняя " + backN);
                }
                else if (c.Facing == "front")
                {
                    frontN++;
                    label = frontN == 1 ? "Фронтальная" : ("Фронтальная " + frontN);
                }
                else
                {
                    label = "Внешняя";
                }
                c.DisplayName = label + " (id=" + c.Id + ", " + c.MaxFps + " FPS" + (c.Has4K ? ", 4K" : "") + ")";
            }

            int prevIdx = cam.SelectedIndex;
            detectedCameras.Clear();
            detectedCameras.AddRange(parsed);
            cam.Items.Clear();
            foreach (var c in detectedCameras) cam.Items.Add(c.DisplayName);
            cam.Items.Add("Экран 60 FPS (любой Android)");
            cam.SelectedIndex = (prevIdx >= 0 && prevIdx < cam.Items.Count) ? prevIdx : 0;
            cam.Invalidate();
            ValidateSelection();
            Note("Обнаружено камер на телефоне: " + parsed.Count + ".");
        }
        catch { }
    }

    CameraSettings ReadSettings()
    {
        bool displayMode = IsDisplayModeSelected();
        var det = GetSelectedDetectedCamera();
        string camId = det != null ? det.Id : "";
        string camFacing = det != null ? det.Facing : (cam.SelectedIndex == 1 ? "front" : "back");
        int hwMaxFps = det != null ? det.MaxFps : 30;

        bool supersample4K = !displayMode && size.SelectedIndex == 2;
        int w = 1920, h = 1080;
        string captureSize = "1920x1080";
        if (size.SelectedIndex == 0) { w = 1280; h = 720; captureSize = "1280x720"; }
        else if (size.SelectedIndex == 1) { w = 1920; h = 1080; captureSize = "1920x1080"; }
        else if (size.SelectedIndex == 2) { w = 1920; h = 1080; captureSize = "3840x2160"; }
        else if (size.SelectedIndex == 3) { w = 3840; h = 2160; captureSize = "3840x2160"; }

        if (rotate.SelectedIndex % 2 != 0) { int t = w; w = h; h = t; }

        int outFps = int.Parse(fps.Text);
        int srcFps = displayMode ? outFps : Math.Min(outFps, hwMaxFps);

        return new CameraSettings
        {
            Serial = device.SelectedIndex > 0 ? device.Text.Split(' ')[0] : "",
            CaptureSize = captureSize,
            CameraId = camId,
            CameraFacing = camFacing,
            Codec = codec.SelectedIndex == 0 ? "h265" : "h264",
            Fps = outFps,
            SourceFps = srcFps,
            Bitrate = int.Parse(rate.Text.Split(' ')[0]),
            Rotation = rotate.Text.TrimEnd('°'),
            Mirror = mirror.Checked,
            Mic = false,
            Torch = torch.Checked,
            UseGpuDecode = gpuDecode.Checked,
            DisplayMode = displayMode,
            Supersample4K = supersample4K,
            Zoom = 1,
            W = w,
            H = h,
            PreviewW = w > h ? Math.Min(w, 960) : Math.Min(w, 540),
            PreviewH = w > h ? Math.Min(h, 540) : Math.Min(h, 960)
        };
    }

    async Task Begin()
    {
        if (running) return;
        ValidateSelection();
        if (!File.Exists(adb) || !File.Exists(scrcpyServer) || !File.Exists(ffmpeg))
        {
            State("Отсутствует scrcpy или FFmpeg");
            Note("Нужны engine/scrcpy (adb.exe, scrcpy-server) и engine/ffmpeg.");
            return;
        }
        running = true;
        failureCount = 0;
        warnedBlack = false;
        requested = ReadSettings();
        SaveUiSettings();
        int g = ++generation;
        Lock(true);

        if (requested.DisplayMode)
            Note("Режим обхода 60 FPS: откройте стандартное приложение Камеры на телефоне (Видео → 60 FPS, горизонтально).");
        else if (requested.Supersample4K)
            Note("Суперсэмплинг: захват 4K → чёткий 1080p (" + requested.Codec.ToUpperInvariant() + ", " + requested.Bitrate + " Mbps).");

        await PreparePhoneForCamera();
        if (!running || generation != g) return;
        await ConnectLoop(g);
    }

    async Task ConnectLoop(int g)
    {
        if (reconnecting && activeLoopGen == g) return;
        reconnecting = true;
        activeLoopGen = g;
        try
        {
            while (running && g == generation)
            {
                if (session != null) { session.Dispose(); session = null; }
                State(failureCount == 0 ? "Запуск USB-потока…" : "Переподключение…");
                preview.SetEmptyMessage("Ожидание кадра с телефона…", "Устанавливаю прямой USB-канал с низкой задержкой");
                UpdateHudOverlay();

                preview.ResetSlots(requested.PreviewW, requested.PreviewH);
                var c = new CameraSession(requested);
                session = c;
                c.Log = Note;
                c.Processor = processor;
                c.TargetPreview = preview;
                c.RawFrame = data =>
                {
                    var mf = mfPublisher; if (mf != null) mf.Submit(data);
                    var pub = publisher; if (pub != null) pub.Submit(data);
                };
                c.Failure = m =>
                {
                    if (closing) return;
                    try
                    {
                        BeginInvoke(new Action(() =>
                        {
                            if (session != c || !running || reconnecting) return;
                            Note(m);
                            if (autoReconnect.Checked)
                            {
                                failureCount++;
                                var ignore = ConnectLoop(generation);
                            }
                        }));
                    }
                    catch { }
                };

                bool ok = false;
                Exception error = null;
                try
                {
                    await Task.Run(() => c.Start(adb, scrcpyServer, ffmpeg));
                    var result = await Task.WhenAny(c.FirstFrame.Task, Task.Delay(15000));
                    ok = result == c.FirstFrame.Task && c.FirstFrame.Task.Result;
                }
                catch (Exception e) { error = e; }

                if (!running || g != generation) { c.Dispose(); return; }

                if (ok)
                {
                    failureCount = 0;
                    string modeTag = requested.DisplayMode ? "Экран 60 FPS"
                                   : requested.Supersample4K ? "4K→1080p"
                                   : (requested.W + "x" + requested.H);
                    string decTag = requested.UseGpuDecode ? "GPU" : "CPU";
                    State("Камера подключена", true);
                    summary.Text = "USB raw " + requested.Codec.ToUpperInvariant() + " • " + modeTag + " • " + decTag + " • Колесо мыши — Zoom";
                    output.Enabled = true;
                    Note("Поток активен: " + modeTag + ", " + requested.Codec.ToUpperInvariant() + ", " + decTag + ", " + requested.SourceFps + " FPS.");
                    UpdateHudOverlay();
                    if (autoOutput.Checked && !virtualOn && !busyOutput) { var ignore = EnableOutput(); }
                    return;
                }

                bool adbFailed = error != null && error.Message != null && error.Message.StartsWith("ADB");
                if (!adbFailed)
                {
                    if (requested.UseGpuDecode && failureCount == 0)
                    {
                        Note("GPU декодирование не запустилось — пробую CPU slice-декодер.");
                        requested.UseGpuDecode = false;
                    }
                    else if (requested.Codec == "h265" && failureCount == 1)
                    {
                        Note("Устройство не запустило H.265 — переключаюсь на универсальный H.264.");
                        requested.Codec = "h264";
                    }
                    else if ((requested.Supersample4K || requested.CaptureSize == "3840x2160") && failureCount == 2)
                    {
                        Note("4K захват не поддерживается этим телефоном — снижаю до 1920x1080.");
                        requested.Supersample4K = false;
                        requested.CaptureSize = "1920x1080";
                        requested.W = 1920; requested.H = 1080;
                    }
                }

                failureCount++;
                c.Dispose();
                if (session == c) session = null;
                Note(error != null ? error.Message : "Нет изображения за 15 секунд");
                if (!autoReconnect.Checked)
                {
                    running = false;
                    Lock(false);
                    State("Нет изображения");
                    preview.SetEmptyMessage("Не получен видеопоток", "Проверьте USB-подключение телефона и попробуйте снова");
                    UpdateHudOverlay();
                    return;
                }
                preview.SetEmptyMessage("Камера не ответила", "Переподключаю через 2 секунды…");
                await Task.Delay(2000);
            }
        }
        finally { if (activeLoopGen == g) reconnecting = false; }
    }

    void Watch()
    {
        if (!running || closing || reconnecting || session == null) return;
        var c = session;
        c.PausePreview = (WindowState == FormWindowState.Minimized);
        UpdateHudOverlay();

        double age = (DateTime.UtcNow - new DateTime(Interlocked.Read(ref c.LastFrameTicks), DateTimeKind.Utc)).TotalSeconds;
        if (!requested.DisplayMode && Interlocked.CompareExchange(ref c.BlackFrames, 0, 0) >= 90 && !warnedBlack)
        {
            warnedBlack = true;
            Note("Камера отдаёт чёрные кадры. Разблокируйте телефон и проверьте объектив.");
            State("Чёрные кадры — проверьте телефон");
        }
        else if (warnedBlack && Interlocked.CompareExchange(ref c.SampleMax, 0, 0) > 8)
        {
            warnedBlack = false;
            State(virtualOn ? "Камера FrameCam активна" : "Камера подключена", true);
            Note("Изображение восстановлено.");
        }

        double maxAge = requested.DisplayMode ? 60 : 8;
        if (age > maxAge)
        {
            Note("Видеопоток прервался — переподключение.");
            var mf = mfPublisher; if (mf != null) mf.Blank();
            var pub = publisher; if (pub != null) pub.Blank();
            if (autoReconnect.Checked) { failureCount++; var ignore = ConnectLoop(generation); }
            else { var ignore = End(); }
        }
    }

    async Task End()
    {
        if (!running && !virtualOn) return;
        running = false;
        generation++;
        if (session != null) { session.Dispose(); session = null; }
        for (int wait = 0; busyOutput && wait < 30; wait++) await Task.Delay(300);
        await DisableOutput();
        await RestoreAwake();
        preview.ClearImage();
        preview.SetEmptyMessage("Камера остановлена", "Нажмите «Запустить камеру» для начала трансляции");
        summary.Text = "Колёсико мыши по видео — плавный зум • Двойной клик по слайдеру — сброс";
        State("Камера остановлена");
        Lock(false);
        UpdateHudOverlay();
    }

    string AwakeFile { get { return Path.Combine(Home, "awake-recovery.json"); } }
    string AdbFor(string serial) { return string.IsNullOrEmpty(serial) ? "-d" : "-s \"" + serial + "\""; }

    async Task PreparePhoneForCamera()
    {
        try
        {
            awakeSerial = requested.Serial;
            string prefix = AdbFor(awakeSerial) + " shell ";

            if (keepAwake.Checked && awakeOriginal < 0)
            {
                string value = (await Run(adb, prefix + "settings get global stay_on_while_plugged_in")).Trim();
                int old;
                if (int.TryParse(value, out old))
                {
                    awakeOriginal = old;
                    awakeApplied = old | 2;
                    await Run(adb, prefix + "settings put global stay_on_while_plugged_in " + awakeApplied);
                    await Run(adb, prefix + "input keyevent KEYCODE_WAKEUP");
                    Note("Экран телефона будет оставаться включённым, пока подключён USB.");
                }
            }

            // On Samsung S20 FE / similar phones without hardware ambient light sensor,
            // com.samsung.adaptivebrightnessgo opens the front camera every ~3s and EVICTS Camera2!
            if (!requested.DisplayMode && autoBrightOriginal < 0)
            {
                string bmVal = (await Run(adb, prefix + "settings get system screen_brightness_mode")).Trim();
                int oldBm;
                if (int.TryParse(bmVal, out oldBm) && oldBm == 1)
                {
                    autoBrightOriginal = oldBm;
                    await Run(adb, prefix + "settings put system screen_brightness_mode 0");
                    Note("Автояркость телефона временно приостановлена (чтобы Samsung не отбирал камеру).");
                }
            }

            if (awakeOriginal >= 0 || autoBrightOriginal >= 0)
            {
                File.WriteAllText(AwakeFile, new JavaScriptSerializer().Serialize(new
                {
                    serial = awakeSerial,
                    original = awakeOriginal,
                    applied = awakeApplied,
                    autoBright = autoBrightOriginal
                }));
            }
        }
        catch (Exception e) { Note("Подготовка телефона: " + e.Message); }
    }

    async Task RecoverAwake()
    {
        if (!File.Exists(AwakeFile)) return;
        try
        {
            var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(AwakeFile));
            awakeSerial = Convert.ToString(d["serial"]);
            awakeOriginal = d.ContainsKey("original") ? Convert.ToInt32(d["original"]) : -1;
            awakeApplied = d.ContainsKey("applied") ? Convert.ToInt32(d["applied"]) : -1;
            autoBrightOriginal = d.ContainsKey("autoBright") ? Convert.ToInt32(d["autoBright"]) : -1;
            await RestoreAwake();
        }
        catch (Exception e) { Note("Восстановление настроек телефона: " + e.Message); }
    }

    async Task RestoreAwake()
    {
        if (awakeOriginal < 0 && autoBrightOriginal < 0) return;
        try
        {
            string prefix = AdbFor(awakeSerial) + " shell ";
            if (awakeOriginal >= 0)
            {
                int now;
                string value = (await Run(adb, prefix + "settings get global stay_on_while_plugged_in")).Trim();
                if (!int.TryParse(value, out now)) throw new Exception("Телефон не подключён");
                if (now == awakeApplied)
                {
                    await Run(adb, prefix + "settings put global stay_on_while_plugged_in " + awakeOriginal);
                    Note("Прежняя настройка сна восстановлена.");
                }
            }
            if (autoBrightOriginal >= 0)
            {
                await Run(adb, prefix + "settings put system screen_brightness_mode " + autoBrightOriginal);
                Note("Автояркость телефона восстановлена.");
            }
            awakeOriginal = -1;
            awakeApplied = -1;
            autoBrightOriginal = -1;
            if (File.Exists(AwakeFile)) File.Delete(AwakeFile);
        }
        catch (Exception e) { Note("Настройки телефона восстановлю при следующем подключении: " + e.Message); }
    }

    void RestoreAwakeOnClose()
    {
        if ((awakeOriginal < 0 && autoBrightOriginal < 0) || !File.Exists(adb)) return;
        try
        {
            string prefix = AdbFor(awakeSerial) + " shell ";
            if (awakeOriginal >= 0)
            {
                var pi = new ProcessStartInfo(adb, prefix + "settings get global stay_on_while_plugged_in") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
                using (var p = Process.Start(pi))
                {
                    string value = p.StandardOutput.ReadToEnd().Trim();
                    if (p.WaitForExit(2500))
                    {
                        int now;
                        if (int.TryParse(value, out now) && now == awakeApplied)
                        {
                            var restore = new ProcessStartInfo(adb, prefix + "settings put global stay_on_while_plugged_in " + awakeOriginal) { UseShellExecute = false, CreateNoWindow = true };
                            using (var q = Process.Start(restore)) { q.WaitForExit(2500); }
                        }
                    }
                }
            }
            if (autoBrightOriginal >= 0)
            {
                var restoreBm = new ProcessStartInfo(adb, prefix + "settings put system screen_brightness_mode " + autoBrightOriginal) { UseShellExecute = false, CreateNoWindow = true };
                using (var q = Process.Start(restoreBm)) { q.WaitForExit(2500); }
            }
            if (File.Exists(AwakeFile)) File.Delete(AwakeFile);
        }
        catch { }
    }

    void InstallDriver(bool silent = false)
    {
        string bat = Path.Combine(Engine, "driver", "virtualcam-install.bat");
        if (!File.Exists(bat)) bat = Find("virtualcam-install.bat");
        if (!File.Exists(bat)) { Note("Не найден компонент драйвера в engine/driver."); return; }
        try
        {
            var psi = new ProcessStartInfo(bat)
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Path.GetDirectoryName(bat),
                Arguments = silent ? "/nopause" : ""
            };
            var proc = Process.Start(psi);
            if (silent && proc != null) proc.WaitForExit(15000);
            Note(silent ? "Обновление драйвера FrameCamMF выполнено." : "Подтвердите UAC Windows для установки виртуальной камеры.");
        }
        catch (Exception e) { Note(e.Message); }
    }

    async Task EnableOutput()
    {
        if (busyOutput || virtualOn || !running || session == null) return;
        busyOutput = true;
        output.Enabled = false;
        State("Запуск системной камеры…");
        try
        {
            byte[] first = session.CopyLatest();
            bool preferMf = vcamMode != null && vcamMode.SelectedIndex == 1;
            bool mfStarted = false;

            if (preferMf)
            {
                string srcDll = Path.Combine(Engine, "driver", "FrameCamMF.dll");
                if (File.Exists(srcDll) && MfVirtualCam.NeedsUpdate(srcDll))
                {
                    if (!MfVirtualCam.TrySilentCopyUpdate(srcDll))
                        InstallDriver(true);
                }
            }

            if (preferMf && MfVirtualCam.IsInstalled())
            {
                try
                {
                    int mfFps = Math.Min(requested.Fps, requested.SourceFps);
                    mfPublisher = new MfVirtualCam(requested.W, requested.H, mfFps);
                    if (first != null) mfPublisher.Submit(first);
                    mfPublisher.Start();
                    await Task.Delay(250);
                    if (!running) return;
                    if (mfPublisher.Error != null) throw mfPublisher.Error;
                    mfStarted = true;
                }
                catch (Exception mfEx)
                {
                    Note("Windows 11 MF-камера: " + mfEx.Message + " — пробую DirectShow.");
                    if (mfPublisher != null) { mfPublisher.Dispose(); mfPublisher = null; }
                }
            }

            if (mfStarted)
            {
                int mfFps = Math.Min(requested.Fps, requested.SourceFps);
                virtualOn = true;
                output.Text = "Выключить системную камеру";
                State(warnedBlack ? "Чёрные кадры — проверьте телефон" : "Камера FrameCam активна", !warnedBlack);
                Note("Системная камера Windows 11 активна: «FrameCam» (" + requested.W + "×" + requested.H + " / " + mfFps + " FPS).");
                return;
            }

            using (var key = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(@"CLSID\{A3FCE0F5-3493-419F-958A-ABA1250EC20B}"))
            {
                if (key == null) throw new Exception("Драйвер камеры не установлен. Нажмите «Драйвер» и подтвердите UAC.");
            }
            Exception last = null;
            for (int i = 0; i < 12 && running; i++)
            {
                try { publisher = new DirectVirtualCam(requested.W, requested.H, requested.Fps); last = null; break; }
                catch (Exception e) { last = e; }
                await Task.Delay(300);
            }
            if (!running) return;
            if (publisher == null) throw new Exception("Виртуальная камера занята другим приложением. Закройте OBS или повторите через несколько секунд.", last);

            if (first != null) publisher.Submit(first);
            publisher.Start();
            await Task.Delay(250);
            if (!running) return;
            if (publisher.Error != null) throw publisher.Error;
            if (publisher.Published == 0) throw new Exception("Драйвер не получил кадр");

            virtualOn = true;
            output.Text = "Выключить системную камеру";
            State(warnedBlack ? "Чёрные кадры — проверьте телефон" : "Системная камера активна", !warnedBlack);
            Note("Прямой DirectShow-вывод активен: " + requested.W + "×" + requested.H + " / " + requested.Fps + " FPS.");
        }
        catch (Exception e)
        {
            if (mfPublisher != null) { mfPublisher.Dispose(); mfPublisher = null; }
            if (publisher != null) { publisher.Dispose(); publisher = null; }
            Note("Системная камера: " + e.Message);
            State("Ошибка системной камеры");
        }
        finally
        {
            busyOutput = false;
            output.Enabled = running && session != null;
        }
    }

    async Task DisableOutput()
    {
        var oldMf = mfPublisher; mfPublisher = null;
        var old = publisher; publisher = null;
        if (oldMf != null || old != null)
        {
            await Task.Run(() =>
            {
                if (oldMf != null) oldMf.Dispose();
                if (old != null) old.Dispose();
            });
        }
        virtualOn = false;
        output.Text = "Включить системную камеру";
        output.Enabled = running && session != null;
    }
}
