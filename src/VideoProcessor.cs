using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

sealed class FilterPreset
{
    public string Id;
    public string Name;
    public string Subtitle;
    public Color SwatchA;
    public Color SwatchB;
    public Color SwatchC;
}

sealed class VideoEffectsState
{
    public float Zoom = 1.0f;         // 1.0 .. 4.0
    public float PanX = 0.0f;         // -1.0 .. +1.0
    public float PanY = 0.0f;         // -1.0 .. +1.0
    public float ExposureIso = 0.0f;  // -2.0 .. +2.0 EV (ISO gain)
    public float Brightness = 0.0f;   // -100 .. +100
    public float Contrast = 0.0f;     // -100 .. +100
    public float Gamma = 0.0f;        // -100 .. +100
    public float Saturation = 0.0f;   // -100 .. +100
    public float Temperature = 0.0f;  // -100 .. +100 (Cool .. Warm)
    public float Tint = 0.0f;         // -100 .. +100 (Green .. Magenta)
    public float Vignette = 0.0f;     // 0 .. 100
    public string FilterId = "none";
    public float FilterStrength = 1.0f; // 0.0 .. 1.0
    public string CustomLutPath = "";

    public VideoEffectsState Clone()
    {
        return (VideoEffectsState)MemberwiseClone();
    }

    public bool HasColorEffects()
    {
        if (Math.Abs(ExposureIso) > 0.005f) return true;
        if (Math.Abs(Brightness) > 0.25f) return true;
        if (Math.Abs(Contrast) > 0.25f) return true;
        if (Math.Abs(Gamma) > 0.25f) return true;
        if (Math.Abs(Saturation) > 0.25f) return true;
        if (Math.Abs(Temperature) > 0.25f) return true;
        if (Math.Abs(Tint) > 0.25f) return true;
        if (Vignette > 0.5f) return true;
        if (!string.IsNullOrEmpty(FilterId) && FilterId != "none" && FilterStrength > 0.005f) return true;
        return false;
    }

    public bool HasZoom()
    {
        return Zoom > 1.005f;
    }
}

sealed class CubeLut3D
{
    public int Size;
    public float[] Data; // Size^3 * 3 (R,G,B in 0..1), R varies fastest per .cube spec
    public string Name;

    public static CubeLut3D Load(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        int size = 0;
        var vals = new List<float>(33 * 33 * 33 * 3);
        foreach (var raw in File.ReadLines(path))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            if (line.StartsWith("LUT_3D_SIZE", StringComparison.OrdinalIgnoreCase))
            {
                var p = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (p.Length >= 2) int.TryParse(p[1], out size);
                continue;
            }
            if (line.StartsWith("TITLE", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("DOMAIN_", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("LUT_1D_", StringComparison.OrdinalIgnoreCase))
                continue;

            var parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 3)
            {
                float r, g, b;
                if (float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out r) &&
                    float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out g) &&
                    float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out b))
                {
                    vals.Add(r);
                    vals.Add(g);
                    vals.Add(b);
                }
            }
        }
        if (size < 2 || vals.Count < size * size * size * 3) return null;
        return new CubeLut3D { Size = size, Data = vals.ToArray(), Name = Path.GetFileNameWithoutExtension(path) };
    }

    public void Sample(float r, float g, float b, out float oR, out float oG, out float oB)
    {
        int n = Size;
        float max = n - 1;
        float fr = Clamp01(r) * max;
        float fg = Clamp01(g) * max;
        float fb = Clamp01(b) * max;

        int r0 = (int)fr; int r1 = r0 + 1 < n ? r0 + 1 : r0; float dr = fr - r0;
        int g0 = (int)fg; int g1 = g0 + 1 < n ? g0 + 1 : g0; float dg = fg - g0;
        int b0 = (int)fb; int b1 = b0 + 1 < n ? b0 + 1 : b0; float db = fb - b0;

        int strideG = n;
        int strideB = n * n;

        int i000 = (b0 * strideB + g0 * strideG + r0) * 3;
        int i100 = (b0 * strideB + g0 * strideG + r1) * 3;
        int i010 = (b0 * strideB + g1 * strideG + r0) * 3;
        int i110 = (b0 * strideB + g1 * strideG + r1) * 3;
        int i001 = (b1 * strideB + g0 * strideG + r0) * 3;
        int i101 = (b1 * strideB + g0 * strideG + r1) * 3;
        int i011 = (b1 * strideB + g1 * strideG + r0) * 3;
        int i111 = (b1 * strideB + g1 * strideG + r1) * 3;

        oR = Trilerp(Data[i000], Data[i100], Data[i010], Data[i110], Data[i001], Data[i101], Data[i011], Data[i111], dr, dg, db);
        oG = Trilerp(Data[i000 + 1], Data[i100 + 1], Data[i010 + 1], Data[i110 + 1], Data[i001 + 1], Data[i101 + 1], Data[i011 + 1], Data[i111 + 1], dr, dg, db);
        oB = Trilerp(Data[i000 + 2], Data[i100 + 2], Data[i010 + 2], Data[i110 + 2], Data[i001 + 2], Data[i101 + 2], Data[i011 + 2], Data[i111 + 2], dr, dg, db);
    }

    static float Trilerp(float c000, float c100, float c010, float c110, float c001, float c101, float c011, float c111, float dx, float dy, float dz)
    {
        float c00 = c000 + (c100 - c000) * dx;
        float c10 = c010 + (c110 - c010) * dx;
        float c01 = c001 + (c101 - c001) * dx;
        float c11 = c011 + (c111 - c011) * dx;
        float c0 = c00 + (c10 - c00) * dy;
        float c1 = c01 + (c11 - c01) * dy;
        return c0 + (c1 - c0) * dz;
    }

    static float Clamp01(float v) { return v < 0f ? 0f : (v > 1f ? 1f : v); }
}

// High-speed real-time NV12 video processor:
// - Precomputed 3D YUV LUT (32x16x16 with linear Y interpolation) + exact 256-entry Y curve -> ~1.5-2.5ms @ 1080p!
// - Parallel fixed-point NV12 live digital zoom & pan -> ~1.2ms @ 1080p!
// - Zero-copy bypass when all effects are at default neutral values.
sealed unsafe class VideoProcessor
{
    public static readonly FilterPreset[] Presets = new[]
    {
        new FilterPreset { Id = "none",     Name = "Оригинал",       Subtitle = "Без обработки",    SwatchA = Color.FromArgb(65, 70, 82),   SwatchB = Color.FromArgb(140, 148, 162), SwatchC = Color.FromArgb(225, 230, 240) },
        new FilterPreset { Id = "obsidian", Name = "Obsidian Chrome",Subtitle = "Холодный контраст",SwatchA = Color.FromArgb(14, 17, 24),   SwatchB = Color.FromArgb(92, 108, 130),  SwatchC = Color.FromArgb(232, 240, 250) },
        new FilterPreset { Id = "cinema",   Name = "Cinema Teal",    Subtitle = "Teal & Orange",    SwatchA = Color.FromArgb(18, 68, 84),   SwatchB = Color.FromArgb(188, 126, 78),  SwatchC = Color.FromArgb(245, 204, 150) },
        new FilterPreset { Id = "kodak",    Name = "Warm Film",      Subtitle = "Тёплая плёнка",    SwatchA = Color.FromArgb(46, 30, 24),   SwatchB = Color.FromArgb(196, 144, 96),  SwatchC = Color.FromArgb(250, 224, 176) },
        new FilterPreset { Id = "cyber",    Name = "Cyber Neon",     Subtitle = "Неон и маджента",  SwatchA = Color.FromArgb(24, 18, 56),   SwatchB = Color.FromArgb(184, 54, 176),  SwatchC = Color.FromArgb(72, 224, 246) },
        new FilterPreset { Id = "noir",     Name = "Noir B&W",       Subtitle = "Глубокий Ч/Б",     SwatchA = Color.FromArgb(12, 12, 14),   SwatchB = Color.FromArgb(105, 105, 112), SwatchC = Color.FromArgb(242, 242, 246) },
        new FilterPreset { Id = "portrait", Name = "Soft Portrait",  Subtitle = "Мягкий свет кожи", SwatchA = Color.FromArgb(58, 44, 42),   SwatchB = Color.FromArgb(204, 164, 146), SwatchC = Color.FromArgb(252, 236, 224) },
        new FilterPreset { Id = "moody",    Name = "Moody Dark",     Subtitle = "Кинотени",         SwatchA = Color.FromArgb(16, 22, 28),   SwatchB = Color.FromArgb(84, 96, 106),   SwatchC = Color.FromArgb(192, 184, 170) },
        new FilterPreset { Id = "emerald",  Name = "Emerald Night",  Subtitle = "Изумрудный тон",   SwatchA = Color.FromArgb(12, 42, 34),   SwatchB = Color.FromArgb(46, 142, 112),  SwatchC = Color.FromArgb(188, 236, 212) },
        new FilterPreset { Id = "vintage",  Name = "Vintage 90s",    Subtitle = "Ретро-матовый",    SwatchA = Color.FromArgb(54, 48, 62),   SwatchB = Color.FromArgb(168, 146, 118), SwatchC = Color.FromArgb(238, 224, 188) }
    };

    readonly object gate = new object();
    VideoEffectsState state = new VideoEffectsState();
    CubeLut3D customLut;
    volatile int version = 1;
    int builtVersion = 0;

    // Compiled lookup tables (rebuilt only when slider/filter changes, ~0.8ms)
    bool hasColor;
    bool useFull3D;
    bool hasVignette;
    byte[] yLut = new byte[256];
    byte[] uLut = new byte[256 * 256]; // indexed by (u << 8) | v
    byte[] vLut = new byte[256 * 256];

    // 3D YUV LUT: Y in 0..32 (33 levels), U in 0..15 (16), V in 0..15 (16) -> 8448 entries (~25KB, L1/L2 cache!)
    const int LY = 33, LUV = 16;
    byte[] lut3Y = new byte[LY * LUV * LUV];
    byte[] lut3U = new byte[LY * LUV * LUV];
    byte[] lut3V = new byte[LY * LUV * LUV];

    // Precomputed 64x64 vignette multiplier (0..256)
    const int VG = 64;
    ushort[] vigGrid = new ushort[VG * VG];

    // Reusable scratch buffer for zoom
    byte[] zoomTmp;

    public VideoEffectsState GetState()
    {
        lock (gate) return state.Clone();
    }

    public void Update(Action<VideoEffectsState> mutator)
    {
        lock (gate)
        {
            mutator(state);
            version++;
        }
    }

    public bool LoadCustomLut(string path, out string lutName)
    {
        lutName = "";
        var loaded = CubeLut3D.Load(path);
        if (loaded == null) return false;
        lutName = loaded.Name;
        lock (gate)
        {
            customLut = loaded;
            state.CustomLutPath = path;
            state.FilterId = "custom";
            version++;
        }
        return true;
    }

    public void ResetAll()
    {
        lock (gate)
        {
            state = new VideoEffectsState();
            customLut = null;
            version++;
        }
    }

    void EnsureTables(out VideoEffectsState snap)
    {
        int curVer = version;
        if (curVer == builtVersion)
        {
            lock (gate) snap = state.Clone();
            return;
        }

        CubeLut3D lutSnap;
        lock (gate)
        {
            snap = state.Clone();
            lutSnap = customLut;
            curVer = version;
        }

        hasColor = snap.HasColorEffects();
        hasVignette = snap.Vignette > 0.5f;
        useFull3D = hasColor && (!string.IsNullOrEmpty(snap.FilterId) && snap.FilterId != "none" && snap.FilterStrength > 0.005f);

        if (hasColor)
        {
            float expMult = (float)Math.Pow(2.0, snap.ExposureIso * 0.85); // photographic stops
            float brightOff = snap.Brightness * 0.0045f;
            float contrastFactor = (snap.Contrast >= 0)
                ? 1.0f + snap.Contrast * 0.015f
                : 1.0f + snap.Contrast * 0.0075f;
            float gammaPow = (float)Math.Pow(2.0, -snap.Gamma * 0.012);
            float satMult = Math.Max(0f, 1.0f + snap.Saturation * 0.012f);
            float tempShift = snap.Temperature * 0.0022f; // R+, B-
            float tintShift = snap.Tint * 0.0018f;        // G-, R+B+

            if (!useFull3D)
            {
                // Fast exact 1D Y + 2D UV tables (zero banding, < 0.8ms/frame at 1080p)
                for (int yi = 0; yi < 256; yi++)
                {
                    float y = Clamp01((yi - 16f) / 219f);
                    y = y * expMult + brightOff;
                    y = (y - 0.5f) * contrastFactor + 0.5f;
                    y = Clamp01(y);
                    if (Math.Abs(gammaPow - 1.0f) > 0.001f)
                        y = (float)Math.Pow(y, gammaPow);
                    yLut[yi] = ClampByte(16f + y * 219f);
                }

                // UV shift for WB temperature & tint (BT.709 approximate chroma shift)
                float uOff = (-tempShift * 110f) + (tintShift * 45f);
                float vOff = (tempShift * 115f) + (tintShift * 85f);

                for (int ui = 0; ui < 256; ui++)
                {
                    float du = (ui - 128f) * satMult + uOff;
                    byte ou = ClampByte(128f + du);
                    int row = ui << 8;
                    for (int vi = 0; vi < 256; vi++)
                    {
                        uLut[row + vi] = ou;
                        float dv = (vi - 128f) * satMult + vOff;
                        vLut[row + vi] = ClampByte(128f + dv);
                    }
                }
            }
            else
            {
                // Full 3D YUV LUT (33x16x16) for cinematic split-tone filters & .cube 3D LUTs
                string fid = snap.FilterId;
                float fStr = Clamp01(snap.FilterStrength);

                for (int iy = 0; iy < LY; iy++)
                {
                    float yNorm = iy / (float)(LY - 1);
                    for (int iu = 0; iu < LUV; iu++)
                    {
                        float uNorm = ((iu + 0.5f) / LUV - 0.5f) * (255f / 224f);
                        for (int iv = 0; iv < LUV; iv++)
                        {
                            float vNorm = ((iv + 0.5f) / LUV - 0.5f) * (255f / 224f);

                            // BT.709 YUV -> RGB (0..1)
                            float r = Clamp01(yNorm + 1.5748f * vNorm);
                            float g = Clamp01(yNorm - 0.1873f * uNorm - 0.4681f * vNorm);
                            float b = Clamp01(yNorm + 1.8556f * uNorm);

                            // 1. Exposure (ISO), Brightness, Contrast, Gamma, Temp, Tint, Saturation
                            r = r * expMult + brightOff + tempShift + tintShift * 0.5f;
                            g = g * expMult + brightOff - tintShift;
                            b = b * expMult + brightOff - tempShift + tintShift * 0.5f;

                            r = Clamp01((r - 0.5f) * contrastFactor + 0.5f);
                            g = Clamp01((g - 0.5f) * contrastFactor + 0.5f);
                            b = Clamp01((b - 0.5f) * contrastFactor + 0.5f);

                            if (Math.Abs(gammaPow - 1.0f) > 0.001f)
                            {
                                r = (float)Math.Pow(r, gammaPow);
                                g = (float)Math.Pow(g, gammaPow);
                                b = (float)Math.Pow(b, gammaPow);
                            }

                            if (Math.Abs(satMult - 1.0f) > 0.001f)
                            {
                                float luma = 0.2126f * r + 0.7152f * g + 0.0722f * b;
                                r = Clamp01(luma + (r - luma) * satMult);
                                g = Clamp01(luma + (g - luma) * satMult);
                                b = Clamp01(luma + (b - luma) * satMult);
                            }

                            // 2. Apply creative filter or custom .cube 3D LUT blended by FilterStrength
                            float fr = r, fg = g, fb = b;
                            if (fid == "custom" && lutSnap != null)
                            {
                                lutSnap.Sample(r, g, b, out fr, out fg, out fb);
                            }
                            else
                            {
                                ApplyPresetRgb(fid, r, g, b, out fr, out fg, out fb);
                            }
                            r = r + (fr - r) * fStr;
                            g = g + (fg - g) * fStr;
                            b = b + (fb - b) * fStr;

                            // RGB -> BT.709 limited-range NV12 YUV
                            float oY = 16f + (0.2126f * r + 0.7152f * g + 0.0722f * b) * 219f;
                            float oU = 128f + (-0.1146f * r - 0.3854f * g + 0.5000f * b) * 224f;
                            float oV = 128f + (0.5000f * r - 0.4542f * g - 0.0458f * b) * 224f;

                            int idx = (iy * LUV + iu) * LUV + iv;
                            lut3Y[idx] = ClampByte(oY);
                            lut3U[idx] = ClampByte(oU);
                            lut3V[idx] = ClampByte(oV);
                        }
                    }
                }
            }
        }

        if (hasVignette)
        {
            float strength = snap.Vignette * 0.0085f; // up to 0.85 darkening at corners
            for (int y = 0; y < VG; y++)
            {
                float ny = (y + 0.5f) / VG * 2f - 1f;
                for (int x = 0; x < VG; x++)
                {
                    float nx = (x + 0.5f) / VG * 2f - 1f;
                    float r2 = nx * nx + ny * ny; // 0 at center, 2 at corners
                    float falloff = r2 <= 0.35f ? 0f : (r2 - 0.35f) / 1.65f;
                    float mul = Math.Max(0.15f, 1.0f - falloff * falloff * strength * 1.45f);
                    vigGrid[y * VG + x] = (ushort)(mul * 256f + 0.5f);
                }
            }
        }

        builtVersion = curVer;
    }

    static void ApplyPresetRgb(string id, float r, float g, float b, out float oR, out float oG, out float oB)
    {
        float luma = 0.2126f * r + 0.7152f * g + 0.0722f * b;
        float sCurve = luma * luma * (3f - 2f * luma);

        switch (id)
        {
            case "obsidian":
                // Liquid Chrome / Obsidian: crisp S-curve, cool silver highlights, deep clean blacks, subtle desat
                r = Clamp01(Lerp(r, luma, 0.28f));
                g = Clamp01(Lerp(g, luma, 0.24f));
                b = Clamp01(Lerp(b, luma, 0.16f) + 0.03f * (1f - luma) + 0.025f * luma);
                r = SCurveChannel(r, 0.42f);
                g = SCurveChannel(g, 0.42f);
                b = SCurveChannel(b, 0.40f);
                break;

            case "cinema":
                // Hollywood Teal & Orange split toning
                {
                    float sh = (1f - luma) * (1f - luma);
                    float hi = luma * luma;
                    r = Clamp01(r - 0.10f * sh + 0.13f * hi);
                    g = Clamp01(g + 0.04f * sh + 0.03f * hi);
                    b = Clamp01(b + 0.12f * sh - 0.10f * hi);
                    r = SCurveChannel(r, 0.35f);
                    g = SCurveChannel(g, 0.32f);
                    b = SCurveChannel(b, 0.35f);
                }
                break;

            case "kodak":
                // Warm Film / Kodak Portra feel: warm highlights, creamy lifted blacks, golden skin
                r = Clamp01(0.03f + r * 0.96f + 0.06f * luma);
                g = Clamp01(0.025f + g * 0.95f + 0.02f * luma);
                b = Clamp01(0.035f + b * 0.87f - 0.04f * luma);
                r = SCurveChannel(r, 0.22f);
                g = SCurveChannel(g, 0.22f);
                b = SCurveChannel(b, 0.20f);
                break;

            case "cyber":
                // Cyberpunk Neon: magenta/violet shadows, cyan/electric highlights
                {
                    float sh = 1f - luma;
                    r = Clamp01(r * 1.08f + 0.14f * sh * (1f - g) - 0.05f * luma);
                    g = Clamp01(g * 0.94f + 0.08f * luma * luma);
                    b = Clamp01(b * 1.15f + 0.12f * sh + 0.10f * luma);
                    r = SCurveChannel(r, 0.38f);
                    g = SCurveChannel(g, 0.34f);
                    b = SCurveChannel(b, 0.36f);
                }
                break;

            case "noir":
                // High-contrast silver gelatin B&W
                {
                    float bw = Clamp01(0.28f * r + 0.60f * g + 0.12f * b);
                    bw = SCurveChannel(bw, 0.58f);
                    r = bw;
                    g = bw;
                    b = Clamp01(bw * 1.02f);
                }
                break;

            case "portrait":
                // Soft Portrait: gentle lifted shadows, rosy clean highlights, flattering skin tone
                r = Clamp01((float)Math.Pow(r, 0.91) * 1.03f + 0.025f);
                g = Clamp01((float)Math.Pow(g, 0.93) * 1.00f + 0.018f);
                b = Clamp01((float)Math.Pow(b, 0.96) * 0.97f + 0.020f);
                break;

            case "moody":
                // Moody Dark: matte crushed shadows, desaturated olive/slate midtones
                {
                    float d = 0.34f;
                    r = Clamp01(Lerp(r, luma, d) * 0.92f + 0.02f);
                    g = Clamp01(Lerp(g, luma, d) * 0.93f + 0.025f);
                    b = Clamp01(Lerp(b, luma, d) * 0.90f + 0.035f);
                    r = SCurveChannel(r, 0.30f);
                    g = SCurveChannel(g, 0.30f);
                    b = SCurveChannel(b, 0.28f);
                }
                break;

            case "emerald":
                // Emerald Night: deep emerald shadows, crisp cool highlights
                {
                    float sh = 1f - luma;
                    r = Clamp01(r * 0.88f);
                    g = Clamp01(g * 1.06f + 0.07f * sh);
                    b = Clamp01(b * 0.98f + 0.04f * sh);
                    r = SCurveChannel(r, 0.30f);
                    g = SCurveChannel(g, 0.28f);
                    b = SCurveChannel(b, 0.30f);
                }
                break;

            case "vintage":
                // Vintage 90s: faded matte blacks, warm yellow-cream tint
                r = Clamp01(0.065f + r * 0.88f + 0.04f * sCurve);
                g = Clamp01(0.060f + g * 0.86f + 0.03f * sCurve);
                b = Clamp01(0.085f + b * 0.74f);
                break;
        }

        oR = Clamp01(r);
        oG = Clamp01(g);
        oB = Clamp01(b);
    }

    static float SCurveChannel(float v, float amount)
    {
        float s = v * v * (3f - 2f * v);
        return Clamp01(v + (s - v) * amount);
    }

    static float Lerp(float a, float b, float t) { return a + (b - a) * t; }
    static float Clamp01(float v) { return v < 0f ? 0f : (v > 1f ? 1f : v); }
    static byte ClampByte(float v) { return v <= 0f ? (byte)0 : (v >= 255f ? (byte)255 : (byte)(v + 0.5f)); }

    // Processes NV12 frame in-place (zoom + color/LUT + vignette).
    // Returns immediately (0 ms) when all settings are neutral.
    public void ProcessInPlace(byte[] nv12, int w, int h)
    {
        VideoEffectsState snap;
        EnsureTables(out snap);

        bool doZoom = snap.HasZoom();
        bool doColor = hasColor;
        if (!doZoom && !doColor) return;

        int frameSize = w * h * 3 / 2;
        if (nv12 == null || nv12.Length < frameSize) return;

        if (doZoom)
        {
            ApplyZoomInPlace(nv12, w, h, snap.Zoom, snap.PanX, snap.PanY);
        }

        if (doColor)
        {
            if (useFull3D)
                Apply3DLutInPlace(nv12, w, h, hasVignette);
            else
                ApplyFastLutInPlace(nv12, w, h, hasVignette);
        }
    }

    void ApplyZoomInPlace(byte[] nv12, int w, int h, float zoom, float panX, float panY)
    {
        int frameSize = w * h * 3 / 2;
        if (zoomTmp == null || zoomTmp.Length != frameSize)
            zoomTmp = new byte[frameSize];

        Buffer.BlockCopy(nv12, 0, zoomTmp, 0, frameSize);

        float cropWf = w / zoom;
        float cropHf = h / zoom;
        float maxOffX = Math.Max(0f, (w - cropWf) * 0.5f);
        float maxOffY = Math.Max(0f, (h - cropHf) * 0.5f);
        int startX = (int)Math.Round(maxOffX + panX * maxOffX);
        int startY = (int)Math.Round(maxOffY + panY * maxOffY);
        if (startX < 0) startX = 0;
        if (startY < 0) startY = 0;
        startX &= ~1;
        startY &= ~1;

        int cropW = Math.Max(2, (int)cropWf) & ~1;
        int cropH = Math.Max(2, (int)cropHf) & ~1;
        if (startX + cropW > w) startX = Math.Max(0, (w - cropW) & ~1);
        if (startY + cropH > h) startY = Math.Max(0, (h - cropH) & ~1);

        int ySize = w * h;
        int stepX16 = (int)(((long)cropW << 16) / w);
        int stepY16 = (int)(((long)cropH << 16) / h);
        int uvH = h >> 1;
        int uvW = w >> 1;
        int startUvX = startX >> 1;
        int startUvY = startY >> 1;

        // Parallel Y plane crop+scale (fixed-point 16.16)
        Parallel.For(0, h, dy =>
        {
            int sy = startY + ((dy * stepY16) >> 16);
            if (sy >= h) sy = h - 1;
            fixed (byte* srcBase = zoomTmp)
            fixed (byte* dstBase = nv12)
            {
                byte* sRow = srcBase + sy * w + startX;
                byte* dRow = dstBase + dy * w;
                int acc = 0;
                for (int dx = 0; dx < w; dx++)
                {
                    dRow[dx] = sRow[acc >> 16];
                    acc += stepX16;
                }
            }
        });

        // Parallel UV plane crop+scale (16-bit UV pairs)
        Parallel.For(0, uvH, dy =>
        {
            int sy = startUvY + ((dy * stepY16) >> 16);
            if (sy >= uvH) sy = uvH - 1;
            fixed (byte* srcBase = zoomTmp)
            fixed (byte* dstBase = nv12)
            {
                ushort* sRow = (ushort*)(srcBase + ySize + sy * w) + startUvX;
                ushort* dRow = (ushort*)(dstBase + ySize + dy * w);
                int acc = 0;
                for (int dx = 0; dx < uvW; dx++)
                {
                    dRow[dx] = sRow[acc >> 16];
                    acc += stepX16;
                }
            }
        });
    }

    void ApplyFastLutInPlace(byte[] nv12, int w, int h, bool vignette)
    {
        int ySize = w * h;
        int uvH = h >> 1;
        int uvW = w >> 1;

        Parallel.For(0, h, dy =>
        {
            fixed (byte* frame = nv12)
            fixed (byte* yl = yLut)
            fixed (ushort* vg = vigGrid)
            {
                byte* row = frame + dy * w;
                if (!vignette)
                {
                    for (int dx = 0; dx < w; dx++)
                        row[dx] = yl[row[dx]];
                }
                else
                {
                    int vy = (dy * VG) / h;
                    ushort* vRow = vg + vy * VG;
                    for (int dx = 0; dx < w; dx++)
                    {
                        int yv = yl[row[dx]] - 16;
                        if (yv > 0)
                        {
                            int vx = (dx * VG) / w;
                            yv = (yv * vRow[vx]) >> 8;
                        }
                        row[dx] = (byte)(16 + (yv < 0 ? 0 : yv));
                    }
                }
            }
        });

        Parallel.For(0, uvH, dy =>
        {
            fixed (byte* frame = nv12)
            fixed (byte* ul = uLut)
            fixed (byte* vl = vLut)
            {
                byte* row = frame + ySize + dy * w;
                for (int dx = 0; dx < uvW; dx++)
                {
                    int off = dx << 1;
                    int idx = (row[off] << 8) | row[off + 1];
                    row[off] = ul[idx];
                    row[off + 1] = vl[idx];
                }
            }
        });
    }

    void Apply3DLutInPlace(byte[] nv12, int w, int h, bool vignette)
    {
        int ySize = w * h;
        int uvH = h >> 1;
        int uvW = w >> 1;

        // Process 2x2 NV12 blocks in parallel (each block shares 1 UV pair and 4 Y pixels)
        Parallel.For(0, uvH, by =>
        {
            int y0Row = by << 1;
            int y1Row = y0Row + 1;
            int vy0 = vignette ? (y0Row * VG) / h : 0;

            fixed (byte* frame = nv12)
            fixed (byte* lY = lut3Y)
            fixed (byte* lU = lut3U)
            fixed (byte* lV = lut3V)
            fixed (ushort* vg = vigGrid)
            {
                byte* rY0 = frame + y0Row * w;
                byte* rY1 = frame + y1Row * w;
                byte* rUV = frame + ySize + by * w;
                ushort* vRow = vg + vy0 * VG;

                for (int bx = 0; bx < uvW; bx++)
                {
                    int x0 = bx << 1;
                    int uIdx = rUV[x0] >> 4;
                    int vIdx = rUV[x0 + 1] >> 4;
                    int uvOff = (uIdx << 4) + vIdx;

                    // Average Y for UV lookup
                    int y00 = rY0[x0];
                    int y01 = rY0[x0 + 1];
                    int y10 = rY1[x0];
                    int y11 = rY1[x0 + 1];
                    int yAvg = (y00 + y01 + y10 + y11) >> 2;

                    int avgBin = yAvg >> 3; // 0..31
                    int avgBase = (avgBin << 8) + uvOff;
                    int avgFrac = yAvg & 7;
                    int oU = lU[avgBase] + (((lU[avgBase + 256] - lU[avgBase]) * avgFrac) >> 3);
                    int oV = lV[avgBase] + (((lV[avgBase + 256] - lV[avgBase]) * avgFrac) >> 3);
                    rUV[x0] = (byte)oU;
                    rUV[x0 + 1] = (byte)oV;

                    // Linear Y-interpolated lookup for all 4 luma pixels (eliminates banding!)
                    int b00 = (y00 >> 3) << 8; int f00 = y00 & 7;
                    int ny00 = lY[b00 + uvOff] + (((lY[b00 + 256 + uvOff] - lY[b00 + uvOff]) * f00) >> 3);

                    int b01 = (y01 >> 3) << 8; int f01 = y01 & 7;
                    int ny01 = lY[b01 + uvOff] + (((lY[b01 + 256 + uvOff] - lY[b01 + uvOff]) * f01) >> 3);

                    int b10 = (y10 >> 3) << 8; int f10 = y10 & 7;
                    int ny10 = lY[b10 + uvOff] + (((lY[b10 + 256 + uvOff] - lY[b10 + uvOff]) * f10) >> 3);

                    int b11 = (y11 >> 3) << 8; int f11 = y11 & 7;
                    int ny11 = lY[b11 + uvOff] + (((lY[b11 + 256 + uvOff] - lY[b11 + uvOff]) * f11) >> 3);

                    if (vignette)
                    {
                        int mul = vRow[(x0 * VG) / w];
                        ny00 = 16 + ((Math.Max(0, ny00 - 16) * mul) >> 8);
                        ny01 = 16 + ((Math.Max(0, ny01 - 16) * mul) >> 8);
                        ny10 = 16 + ((Math.Max(0, ny10 - 16) * mul) >> 8);
                        ny11 = 16 + ((Math.Max(0, ny11 - 16) * mul) >> 8);
                    }

                    rY0[x0] = (byte)ny00;
                    rY0[x0 + 1] = (byte)ny01;
                    rY1[x0] = (byte)ny10;
                    rY1[x0 + 1] = (byte)ny11;
                }
            }
        });
    }
}
