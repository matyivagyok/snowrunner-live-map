// Draws a level from above, from the game's own files: the flat map picture, the shape of the
// land, water depth, contour lines, and every tree, rock and building the level contains.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

sealed class Relief
{
    const int PerMetre = 2, WaterStep = 12;               // the pictures have 2 pixels per metre, water one value per 6 m
    const float Sun = 1.05f;                              // shadow length per metre of height; the light comes from the northwest

    // The game's colour chart for small models (models/landmark__d): 8 x 8 fields, the lower half unused.
    static readonly string[] Chart = "9e564f 546373 a7a091 898b8e 343334 635a57 845d56 426d8e a49a31 424e57 7e7963 6b6e78 6d9c2b 3e3735 4a5bb1 ca8b63 424242 bab3af b7a678 5e5f63 ba713f 525737 94612d 3149e0 3149e0 817a5d 948f81 868684 3149e0 3149e0 3149e0 3149e0".Split(' ');
    const string Rock = "69665f", Ice = "c3d0d8", Branches = "6a6058";

    // A repeating picture with its smaller copies, so that it can be read at any size without flicker.
    sealed class Texture
    {
        public List<byte[]> Level = new List<byte[]>();       // blue, green, red
        public int Size;
        public float[] Mean = new float[3];

        // DXT1 or DXT3 .dds; starts with the copy that is at most "limit" wide
        public static Texture Load(byte[] d, int limit)
        {
            if (d == null || d.Length < 128) return null;
            int h = BitConverter.ToInt32(d, 12), w = BitConverter.ToInt32(d, 16), block = d[87] == (byte)'1' ? 8 : 16, at = 128;
            if (w != h || w < 4 || (w & w - 1) != 0) return null;
            while (w > limit) { at += w / 4 * (w / 4) * block; w /= 2; }
            if (at + w / 4 * (w / 4) * block > d.Length) return null;
            var t = new Texture { Size = w };
            var o = new byte[w * w * 3];
            var c = new int[4, 3];
            for (int by = 0; by < w / 4; by++)
                for (int bx = 0; bx < w / 4; bx++)
                {
                    int q = at + (by * (w / 4) + bx) * block + block - 8, c0 = d[q] | d[q + 1] << 8, c1 = d[q + 2] | d[q + 3] << 8;
                    for (int k = 0; k < 2; k++) { int v = k == 0 ? c0 : c1; c[k, 2] = (v >> 11) * 255 / 31; c[k, 1] = (v >> 5 & 63) * 255 / 63; c[k, 0] = (v & 31) * 255 / 31; }
                    for (int k = 0; k < 3; k++)
                    {
                        bool four = block == 16 || c0 > c1;
                        c[2, k] = four ? (2 * c[0, k] + c[1, k]) / 3 : (c[0, k] + c[1, k]) / 2;
                        c[3, k] = four ? (c[0, k] + 2 * c[1, k]) / 3 : c[2, k];
                    }
                    for (int y = 0; y < 4; y++) for (int x = 0; x < 4; x++) { int v = d[q + 4 + y] >> 2 * x & 3, to = ((by * 4 + y) * w + bx * 4 + x) * 3; for (int k = 0; k < 3; k++) o[to + k] = (byte)c[v, k]; }
                }
            t.Level.Add(o);
            for (int n = w; n > 1; n /= 2)
            {
                byte[] a = t.Level[t.Level.Count - 1], b = new byte[n / 2 * (n / 2) * 3];
                for (int y = 0; y < n / 2; y++) for (int x = 0; x < n / 2; x++) for (int k = 0; k < 3; k++)
                    b[(y * (n / 2) + x) * 3 + k] = (byte)((a[(2 * y * n + 2 * x) * 3 + k] + a[(2 * y * n + 2 * x + 1) * 3 + k] + a[((2 * y + 1) * n + 2 * x) * 3 + k] + a[((2 * y + 1) * n + 2 * x + 1) * 3 + k]) / 4);
                t.Level.Add(b);
            }
            for (int k = 0; k < 3; k++) t.Mean[k] = Math.Max(1f, t.Level[t.Level.Count - 1][k]);
            return t;
        }

        // detail: how many texels of the largest copy one drawn pixel covers
        public int Pick(float detail) { int l = 0; while (detail > 1.4f && l + 1 < Level.Count) { detail /= 2; l++; } return l; }

        public void Read(int level, float u, float v, float[] to)
        {
            int n = Size >> level;
            byte[] p = Level[level];
            float x = (u - (float)Math.Floor(u)) * n, y = (v - (float)Math.Floor(v)) * n;
            int x0 = (int)x & n - 1, y0 = (int)y & n - 1, x1 = x0 + 1 & n - 1, y1 = y0 + 1 & n - 1;
            float s = x - (int)x, t = y - (int)y;
            for (int k = 0; k < 3; k++)
                to[k] = (p[(y0 * n + x0) * 3 + k] * (1 - s) + p[(y0 * n + x1) * 3 + k] * s) * (1 - t) + (p[(y1 * n + x0) * 3 + k] * (1 - s) + p[(y1 * n + x1) * 3 + k] * s) * t;
        }
    }

    Texture snowSkin, frozenSkin, gravelSkin, earthSkin, grassSkin, iceSkin;

    sealed class Mesh { public bool Plant, Bare; public Texture Skin; public float[] Pos, Uv, Normal; public float Top; public byte[] Color; public ushort[] Tri; public float Radius; }
    struct Thing { public Mesh Mesh; public float X, Y, Z, Qx, Qy, Qz, Qw, Scale; public byte R, G, B; }

    public int Width, Height;                             // of the flat picture
    public float Step = 100f / 65535, Base;               // height = Base + stored value * Step; differs between levels
    float gain = 1;
    byte[] flat;                                          // blue, green, red; row 0 = north
    ushort[] land;
    float[] soft, broad, water;                           // soft: half size, broad: an eighth
    int softW, softH, broadW, broadH;
    byte[] snow;                                          // one value per picture pixel, or null
    int waterW, waterH;
    Thing[] things;
    Dictionary<int, List<int>> cells;
    const int Cell = 64;
    float reach;                                          // how far an object or its shadow can stick out

    /* ---- files ---- */

    static byte[] Read(ZipArchive z, string end)
    {
        foreach (var e in z.Entries)
            if (e.FullName.Replace((char)92, '/').EndsWith(end))
                using (var s = e.Open()) { var m = new MemoryStream((int)e.Length); s.CopyTo(m); return m.ToArray(); }
        return null;
    }

    static ZipArchive Open(string file) { return new ZipArchive(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)); }

    // BC3 picture, the largest copy only. Rows as in the file.
    public static byte[] Bc3(byte[] d, out int w, out int h)
    {
        w = h = 0;
        if (d == null || d.Length < 130 || BitConverter.ToInt32(d, 44) != 52) return null;
        w = BitConverter.ToInt32(d, 16); h = BitConverter.ToInt32(d, 20);
        if (w < 4 || h < 4 || w % 4 != 0 || h % 4 != 0 || w > 8192 || h > 8192) return null;
        int header = 74 + 8 * BitConverter.ToInt32(d, 48);      // grows with the number of smaller copies
        if (header < 82 || d.Length < header + w * h) return null;
        var o = new byte[w * h * 3];
        int bw = w / 4, ww = w;
        Parallel.For(0, h / 4, by =>
        {
            var c = new int[4, 3];
            for (int bx = 0; bx < bw; bx++)
            {
                int at = header + (by * bw + bx) * 16 + 8;       // the first 8 bytes are transparency
                for (int k = 0; k < 2; k++)
                {
                    int v = d[at + 2 * k] | d[at + 2 * k + 1] << 8;
                    c[k, 2] = (v >> 11) * 255 / 31; c[k, 1] = (v >> 5 & 63) * 255 / 63; c[k, 0] = (v & 31) * 255 / 31;
                }
                for (int k = 0; k < 3; k++) { c[2, k] = (2 * c[0, k] + c[1, k]) / 3; c[3, k] = (c[0, k] + 2 * c[1, k]) / 3; }
                for (int y = 0; y < 4; y++)
                    for (int x = 0; x < 4; x++)
                    {
                        int v = d[at + 4 + y] >> 2 * x & 3, to = ((by * 4 + y) * ww + bx * 4 + x) * 3;
                        for (int k = 0; k < 3; k++) o[to + k] = (byte)c[v, k];
                    }
            }
        });
        return o;
    }

    public static Relief Load(string folder, string level)
    {
        string own = Path.Combine(folder, level + ".pak"), textures = Path.Combine(folder, "shared_textures.pak");
        if (!File.Exists(own) || !File.Exists(textures)) return null;
        var r = new Relief();
        byte[] picture, scene, heights, waters, snows;
        using (var z = Open(textures)) picture = Read(z, "/" + level + "_map.pct");
        using (var z = Open(own)) { heights = Read(z, "/" + level + "_height_map.pct"); waters = Read(z, "/" + level + "_water_height_map.pct"); scene = Read(z, "data_for_ssl.bin"); snows = Read(z, "/" + level + "_snow_map.pct"); }
        var up = Bc3(picture, out r.Width, out r.Height);
        if (up == null) return null;
        int w = r.Width, h = r.Height;
        r.flat = new byte[up.Length];                     // files start in the south
        for (int y = 0; y < h; y++) Buffer.BlockCopy(up, y * w * 3, r.flat, (h - 1 - y) * w * 3, w * 3);
        r.LoadLand(heights);
        r.LoadWater(waters);
        r.LoadThings(folder, scene);
        r.Calibrate();
        r.Smooth();
        if (snows != null && snows.Length >= 82 + (w + 1) * (h + 1) && BitConverter.ToInt32(snows, 16) == w + 1)
        {
            r.snow = new byte[w * h];
            for (int y = 0; y < h; y++) Buffer.BlockCopy(snows, 82 + (h - 1 - y) * (w + 1), r.snow, y * w, w);
        }
        return r;
    }

    void LoadLand(byte[] f)
    {
        int w = Width, h = Height;
        land = new ushort[w * h];
        if (f != null && BitConverter.ToInt32(f, 16) == w + 1 && BitConverter.ToInt32(f, 20) == h + 1 && f.Length >= 82 + (w + 1) * (h + 1) * 2)
            for (int y = 0; y < h; y++) Buffer.BlockCopy(f, 82 + (h - 1 - y) * (w + 1) * 2, land, y * w * 2, w * 2);
    }

    // Plants stand on the ground and their heights are known in metres, so a straight line
    // through (stored value, height) gives the scale. What lies far off the line is left out.
    void Calibrate()
    {
        var on = things.Where(t => t.Mesh.Plant).ToList();
        if (on.Count < 200) on = things.ToList();
        var a = new List<float>();
        var b = new List<float>();
        foreach (var t in on)
        {
            int x = (int)((t.X + Width / 2f / PerMetre) * PerMetre), y = (int)((Height / 2f / PerMetre - t.Z) * PerMetre);
            if (x >= 0 && y >= 0 && x < Width && y < Height) { a.Add(land[y * Width + x]); b.Add(t.Y); }
        }
        double step = 0, zero = 0, limit = double.MaxValue;
        for (int round = 0; round < 8; round++)
        {
            double n = 0, sa = 0, sb = 0, saa = 0, sab = 0;
            for (int i = 0; i < a.Count; i++)
                if (round == 0 || Math.Abs(zero + step * a[i] - b[i]) < limit) { n++; sa += a[i]; sb += b[i]; saa += (double)a[i] * a[i]; sab += (double)a[i] * b[i]; }
            double d = n * saa - sa * sa;
            if (n < 50 || d <= 0) return;
            step = (n * sab - sa * sb) / d;
            zero = (sb - step * sa) / n;
            var off = new List<double>();
            for (int i = 0; i < a.Count; i++) off.Add(Math.Abs(zero + step * a[i] - b[i]));
            off.Sort();
            limit = Math.Max(0.3, off[off.Count / 2] * 3);
        }
        if (step > 1f / 65535 && step < 2000f / 65535) { Step = (float)step; Base = (float)zero; }
    }

    void Smooth()
    {
        int w = Width, h = Height;
        var z = new float[w * h];
        for (int i = 0; i < z.Length; i++) z[i] = Base + land[i] * Step;
        // Some pictures are much darker than others: bring the average to about the same.
        double sum = 0;
        int count = 0;
        for (int i = 0; i + 2 < flat.Length; i += 3 * 97) { int v = flat[i] + flat[i + 1] + flat[i + 2]; if (v > 150) { sum += v / 765.0; count++; } }
        gain = count == 0 ? 1 : (float)Math.Max(1, Math.Min(1.7, 0.50 / (sum / count)));
        // The smoothed heights change slowly, so much smaller copies are enough.
        softW = w / 2; softH = h / 2; broadW = w / 8; broadH = h / 8;
        soft = Blur(Blur(Shrink(z, w, h, 2), softW, softH, 3), softW, softH, 3);
        broad = Blur(Blur(Shrink(z, w, h, 8), broadW, broadH, 3), broadW, broadH, 3);
    }

    void LoadWater(byte[] f)
    {
        if (f == null) return;
        waterW = BitConverter.ToInt32(f, 16); waterH = BitConverter.ToInt32(f, 20);
        if (waterW != Width / WaterStep + 1 || waterH != Height / WaterStep + 1 || f.Length < 82 + waterW * waterH * 4) return;
        water = new float[waterW * waterH];
        Buffer.BlockCopy(f, 82, water, 0, water.Length * 4);
    }

    static float[] Shrink(float[] a, int w, int h, int by)
    {
        int nw = w / by, nh = h / by;
        var b = new float[Math.Max(1, nw * nh)];
        Parallel.For(0, nh, y =>
        {
            for (int x = 0; x < nw; x++)
            {
                float sum = 0;
                for (int v = 0; v < by; v++) for (int u = 0; u < by; u++) sum += a[(y * by + v) * w + x * by + u];
                b[y * nw + x] = sum / (by * by);
            }
        });
        return b;
    }

    float Soft(float x, float y) { return At(soft, softW, softH, x / 2 - 0.25f, y / 2 - 0.25f); }
    float Broad(float x, float y) { return At(broad, broadW, broadH, x / 8 - 0.4375f, y / 8 - 0.4375f); }

    static float[] Blur(float[] src, int w, int h, int r)
    {
        var a = new float[src.Length];
        var b = new float[src.Length];
        Parallel.For(0, h, y =>
        {
            float sum = 0;
            for (int x = -r; x <= r; x++) sum += src[y * w + Math.Max(0, Math.Min(w - 1, x))];
            for (int x = 0; x < w; x++) { a[y * w + x] = sum / (2 * r + 1); sum += src[y * w + Math.Min(w - 1, x + r + 1)] - src[y * w + Math.Max(0, x - r)]; }
        });
        Parallel.For(0, w, x =>
        {
            float sum = 0;
            for (int y = -r; y <= r; y++) sum += a[Math.Max(0, Math.Min(h - 1, y)) * w + x];
            for (int y = 0; y < h; y++) { b[y * w + x] = sum / (2 * r + 1); sum += a[Math.Min(h - 1, y + r + 1) * w + x] - a[Math.Max(0, y - r) * w + x]; }
        });
        return b;
    }

    // Objects in the scene file: "landmarks/<name>", 0, uint count, then per object
    // float x, y, z, ?; bytes: turn (quaternion around 128), ?, ?, size as big-endian 1/256, red, green, blue, ?.
    void LoadThings(string folder, byte[] d)
    {
        var list = new List<Thing>();
        string models = Path.Combine(folder, "shared.pak"), pictures = Path.Combine(folder, "editor.pak");
        var skins = new Dictionary<string, ZipArchiveEntry>();
        ZipArchive art = File.Exists(pictures) ? Open(pictures) : null;      // without it everything still works, in plain colours
        if (art != null) foreach (var e in art.Entries) if (e.FullName.EndsWith("__d.dds") || e.FullName.EndsWith("__d_a.dds")) skins[Path.GetFileName(e.FullName.Replace((char)92, '/')).ToLowerInvariant()] = e;
        Func<string, int, Texture> skin = (name, limit) =>
        {
            ZipArchiveEntry e;
            if (!skins.TryGetValue(name.ToLowerInvariant() + ".dds", out e)) return null;
            using (var s = e.Open()) { var b = new MemoryStream((int)e.Length); s.CopyTo(b); return Texture.Load(b.ToArray(), limit); }
        };
        snowSkin = skin("tiles_snow_01__d_a", 1024); frozenSkin = skin("tiles_ground_frozen_01__d_a", 1024); gravelSkin = skin("tiles_gravel_road_rus__d_a", 1024);
        earthSkin = skin("tiles_ground_rus_01__d_a", 1024); grassSkin = skin("tiles_grass_rus_02__d_a", 1024); iceSkin = skin("tiles_ice_01__d_a", 1024);
        var used = new Dictionary<string, Texture>();
        if (d != null && File.Exists(models))
        {
            byte[] key = Encoding.ASCII.GetBytes("landmarks/");
            using (var z = Open(models))
            {
                var entries = new Dictionary<string, ZipArchiveEntry>();
                foreach (var e in z.Entries) entries[e.FullName.Replace((char)92, '/')] = e;
                var known = new Dictionary<string, Mesh>();
                for (int i = 0; i + 40 < d.Length; i++)
                {
                    int k = 0;
                    while (k < key.Length && d[i + k] == key[k]) k++;
                    if (k < key.Length) continue;
                    int end = i + k;
                    while (end < d.Length && end - i < 100 && d[end] > 32) end++;
                    if (d[end] != 0 || end + 5 > d.Length) continue;
                    string name = Encoding.ASCII.GetString(d, i + k, end - i - k);
                    int n = BitConverter.ToInt32(d, end + 1), at = end + 5;
                    if (n <= 0 || n > 300000 || at + 28L * n > d.Length) continue;
                    Mesh m;
                    if (!known.TryGetValue(name, out m))
                    {
                        ZipArchiveEntry e;
                        if (entries.TryGetValue("[meshes]/landmarks_" + name, out e))
                            using (var s = e.Open()) { var b = new MemoryStream(); s.CopyTo(b); m = ReadMesh(b.ToArray(), name, n2 => { Texture t; if (!used.TryGetValue(n2, out t)) used[n2] = t = skin(n2, 1024); return t; }); }
                        known[name] = m;
                    }
                    for (int j = 0; m != null && j < n; j++)
                    {
                        int o = at + 28 * j;
                        var t = new Thing { Mesh = m, X = BitConverter.ToSingle(d, o), Y = BitConverter.ToSingle(d, o + 4), Z = BitConverter.ToSingle(d, o + 8),
                            Qx = d[o + 16] - 128, Qy = d[o + 17] - 128, Qz = d[o + 18] - 128, Qw = d[o + 19] - 128, Scale = (d[o + 22] << 8 | d[o + 23]) / 256f, R = 128, G = 128, B = 128 };
                        if (d[o + 24] + d[o + 25] + d[o + 26] > 0) { t.R = Math.Min(d[o + 24], (byte)150); t.G = Math.Min(d[o + 25], (byte)150); t.B = Math.Min(d[o + 26], (byte)150); }
                        float q = (float)Math.Sqrt(t.Qx * t.Qx + t.Qy * t.Qy + t.Qz * t.Qz + t.Qw * t.Qw);
                        if (q < 1 || !(Math.Abs(t.X) < 5000 && Math.Abs(t.Z) < 5000 && Math.Abs(t.Y) < 2000)) continue;
                        t.Qx /= q; t.Qy /= q; t.Qz /= q; t.Qw /= q;
                        list.Add(t);
                    }
                    i = at + 28 * n - 1;
                }
            }
        }
        if (art != null) art.Dispose();
        things = list.ToArray();
        cells = new Dictionary<int, List<int>>();
        reach = 0;
        for (int i = 0; i < things.Length; i++)
        {
            List<int> c;
            int id = CellOf(things[i].X, things[i].Z);
            if (!cells.TryGetValue(id, out c)) cells[id] = c = new List<int>();
            c.Add(i);
            reach = Math.Max(reach, things[i].Mesh.Radius * things[i].Scale);
        }
        reach = Math.Min(reach * (1 + Sun), 220);
    }

    static int CellOf(float x, float z) { return ((int)Math.Floor(x / Cell) + 500) * 1000 + (int)Math.Floor(z / Cell) + 500; }

    static bool IsPlant(string name) { return Regex.IsMatch(name, "spruce|birch|aspen|pine|tsuga|tree|bush|oak|fir_|maple|willow|poplar|larch|cedar|palm|plant"); }

    // After the vertex layout (position at 0, colour chart position at 12, 28 bytes each) come the vertices, then the triangles.
    static Mesh ReadMesh(byte[] b, string name, Func<string, Texture> skin)
    {
        // the material text at the start names the picture; big rocks have pictures of their own
        string material = Encoding.ASCII.GetString(b, 0, Math.Min(b.Length, 400));
        bool chart = material.Contains("models/landmark__d"), ice = name.StartsWith("ice_");
        Match own = Regex.Match(material, @"AlbedoMap=""(models/\w+)\.tga""");
        byte[] end = { 0xFF, 0, 0, 0, 0x11, 0, 0, 0 };
        for (int i = 48; i + 8 < b.Length; i++)
        {
            int k = 0;
            while (k < 8 && b[i + k] == end[k]) k++;
            if (k < 8) continue;
            int triangles = BitConverter.ToInt32(b, i - 48), vertices = BitConverter.ToInt32(b, i - 40), v = i + 8;
            if (triangles <= 0 || vertices <= 0 || vertices > 65535 || v + 28L * vertices + 6L * triangles > b.Length) continue;
            var m = new Mesh { Pos = new float[vertices * 3], Color = new byte[vertices * 3], Tri = new ushort[triangles * 3], Uv = new float[vertices * 2], Normal = new float[vertices * 3] };
            if (!chart && !ice && own.Success) m.Skin = skin(own.Groups[1].Value.Replace('/', '_'));
            for (int j = 0; j < vertices; j++)
            {
                float far = 0;
                for (k = 0; k < 3; k++) { float p = m.Pos[j * 3 + k] = BitConverter.ToSingle(b, v + 28 * j + 4 * k); far += p * p; }
                m.Radius = Math.Max(m.Radius, (float)Math.Sqrt(far));
                float a = BitConverter.ToSingle(b, v + 28 * j + 12), c = BitConverter.ToSingle(b, v + 28 * j + 16);
                int field = Math.Max(0, Math.Min(7, (int)((c - Math.Floor(c)) * 8))) * 8 + Math.Max(0, Math.Min(7, (int)((a - Math.Floor(a)) * 8)));
                m.Uv[j * 2] = a; m.Uv[j * 2 + 1] = c;
                for (k = 0; k < 3; k++) m.Normal[j * 3 + k] = (b[v + 28 * j + 20 + k] - 128) / 127f;
                m.Top = Math.Max(m.Top, m.Pos[j * 3 + 1]);
                string rgb = ice ? Ice : IsPlant(name) && name.Contains("dry") ? Branches : chart && field < Chart.Length ? Chart[field] : Rock;
                bool plant = IsPlant(name);
                int red = Convert.ToByte(rgb.Substring(0, 2), 16), green = Convert.ToByte(rgb.Substring(2, 2), 16), blue = Convert.ToByte(rgb.Substring(4, 2), 16), grey = (red + green + blue) / 3;
                float dull = plant ? 0.35f : 0;                // leaves are glaring in the chart
                m.Color[j * 3] = (byte)(blue + (grey - blue) * dull); m.Color[j * 3 + 1] = (byte)(green + (grey - green) * dull); m.Color[j * 3 + 2] = (byte)(red + (grey - red) * dull);
            }
            Buffer.BlockCopy(b, v + 28 * vertices, m.Tri, 0, triangles * 6);
            m.Plant = IsPlant(name);
            m.Bare = m.Plant && name.Contains("dry");
            return m.Tri.Any(t => t >= vertices) || float.IsNaN(m.Radius) || m.Radius > 500 ? null : m;
        }
        return null;
    }

    /* ---- drawing ---- */

    static float At(float[] a, int w, int h, float x, float y)
    {
        if (w < 2 || h < 2) return a[0];
        x = Math.Max(0, Math.Min(w - 1.001f, x)); y = Math.Max(0, Math.Min(h - 1.001f, y));
        int i = (int)x, j = (int)y, o = j * w + i;
        float s = x - i, t = y - j;
        return (a[o] * (1 - s) + a[o + 1] * s) * (1 - t) + (a[o + w] * (1 - s) + a[o + w + 1] * s) * t;
    }

    float Ground(float x, float y)                        // in picture pixels
    {
        x = Math.Max(0, Math.Min(Width - 1.001f, x)); y = Math.Max(0, Math.Min(Height - 1.001f, y));
        int i = (int)x, j = (int)y, o = j * Width + i;
        float s = x - i, t = y - j;
        return ((land[o] * (1 - s) + land[o + 1] * s) * (1 - t) + (land[o + Width] * (1 - s) + land[o + Width + 1] * s) * t) * Step + Base;
    }

    // Water surface, and how much of the surroundings has any (0..1).
    float Water(float x, float y, out float share)
    {
        share = 0;
        if (water == null) return 0;
        float fx = x / WaterStep, fy = (Height - 1 - y) / WaterStep;
        int x0 = Math.Max(0, Math.Min((int)fx, waterW - 2)), y0 = Math.Max(0, Math.Min((int)fy, waterH - 2));
        float s = fx - x0, t = fy - y0, sum = 0;
        for (int k = 0; k < 4; k++)
        {
            float v = water[(y0 + k / 2) * waterW + x0 + k % 2], a = (k % 2 == 0 ? 1 - s : s) * (k / 2 == 0 ? 1 - t : t);
            if (v > -1000) { sum += v * a; share += a; }
        }
        return share > 0.01f ? sum / share : 0;
    }

    static float Light(float gx, float gy, float steep)   // slope to the east and to the south; 0 on flat ground
    {
        gx *= steep; gy *= steep;
        return (gx * 0.5f + gy * 0.5f + 0.7071f) / (float)Math.Sqrt(gx * gx + gy * gy + 1) - 0.7071f;
    }

    // Slope to the east and south at a point, from the nearest four stored heights so that no steps show when close.
    void Slope(float x, float y, out float gx, out float gy)
    {
        x = Math.Max(1, Math.Min(Width - 2.001f, x)); y = Math.Max(1, Math.Min(Height - 2.001f, y));
        int i = (int)x, j = (int)y, o = j * Width + i, w = Width;
        float s = x - i, t = y - j;
        gx = ((land[o + 1] - land[o - 1]) * (1 - s) + (land[o + 2] - land[o]) * s) * (1 - t) + ((land[o + w + 1] - land[o + w - 1]) * (1 - s) + (land[o + w + 2] - land[o + w]) * s) * t;
        int up = o - w, down = o + w, low = Math.Min(land.Length - 2, o + 2 * w);
        gy = ((land[down] - land[up]) * (1 - s) + (land[down + 1] - land[up + 1]) * s) * (1 - t) + ((land[low] - land[o]) * (1 - s) + (land[low + 1] - land[o + 1]) * s) * t;
        gx *= Step; gy *= Step;                            // two pixels are one metre, so this is metres per metre
    }

    static float Random(int x, int y) { unchecked { int n = x * 374761393 + y * 668265263; n = (n ^ n >> 13) * 1274126177; return ((n ^ n >> 16) & 0xFFFF) / 65535f; } }

    static float Noise(float x, float y)                  // smooth, 0..1
    {
        int i = (int)Math.Floor(x), j = (int)Math.Floor(y);
        float s = x - i, t = y - j;
        s = s * s * (3 - 2 * s); t = t * t * (3 - 2 * t);
        return (Random(i, j) * (1 - s) + Random(i + 1, j) * s) * (1 - t) + (Random(i, j + 1) * (1 - s) + Random(i + 1, j + 1) * s) * t;
    }

    static float Ramp(float v, float a, float b) { v = (v - a) / (b - a); return v <= 0 ? 0 : v >= 1 ? 1 : v * v * (3 - 2 * v); }

    // How much a repeating picture brightens or darkens this spot, 1 = not at all.
    static void Detail(Texture t, int level, float x, float y, float metres, float amount, float weight, float[] tmp, float[] sum)
    {
        if (t == null || weight < 0.02f) { for (int k = 0; k < 3; k++) sum[k] += weight; return; }
        // twice, turned and in another size: otherwise the repetition shows as a grid
        t.Read(level, x / metres, y / metres, tmp);
        for (int k = 0; k < 3; k++) sum[k] += weight * (0.5f + (tmp[k] / t.Mean[k] - 1) * amount * 0.62f);
        t.Read(level, (x * 0.819f + y * 0.574f) / metres * 0.617f, (y * 0.819f - x * 0.574f) / metres * 0.617f, tmp);
        for (int k = 0; k < 3; k++) sum[k] += weight * (0.5f + (tmp[k] / t.Mean[k] - 1) * amount * 0.62f);
    }

    // Part of the map as blue, green, red. left/top in metres from the northwest corner.
    // Objects are drawn at twice the size and then averaged, for smooth edges.
    public byte[] Draw(float left, float top, int w, int h, float perMetre)
    {
        int w2 = w * 2, h2 = h * 2;
        var big = new byte[w2 * h2 * 3];
        var depth = new float[w2 * h2];
        var shade = new byte[w2 * h2];
        var wet = new bool[w * h];
        float f = PerMetre / perMetre;                    // picture pixels per drawn pixel
        float px = left * PerMetre, py = top * PerMetre, half = 0.5f * f - 0.5f;
        float[] tmp = new float[3], sum = new float[3];
        const float Tile = 5;
        int lod = snowSkin == null ? 0 : snowSkin.Pick(snowSkin.Size / Tile / perMetre);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                float sx = px + x * f + half, sy = py + y * f + half, ground = Ground(sx, sy), share, surface = Water(sx, sy, out share), gx, gy;
                Slope(sx, sy, out gx, out gy);
                float light = 0.95f * Light(gx, gy, 1.3f)
                            + 0.42f * Light((Broad(sx + 8, sy) - Broad(sx - 8, sy)) / 8, (Broad(sx, sy + 8) - Broad(sx, sy - 8)) / 8, 2.2f);
                float cx = Math.Max(0, Math.Min(Width - 1.001f, sx)), cy = Math.Max(0, Math.Min(Height - 1.001f, sy));
                int fx = (int)cx, fy = (int)cy, p = (fy * Width + fx) * 3, q = p + Width * 3;
                float s = cx - fx, t = cy - fy;
                float b = (flat[p] * (1 - s) + flat[p + 3] * s) * (1 - t) + (flat[q] * (1 - s) + flat[q + 3] * s) * t;
                float g = (flat[p + 1] * (1 - s) + flat[p + 4] * s) * (1 - t) + (flat[q + 1] * (1 - s) + flat[q + 4] * s) * t;
                float r = (flat[p + 2] * (1 - s) + flat[p + 5] * s) * (1 - t) + (flat[q + 2] * (1 - s) + flat[q + 5] * s) * t;
                float bright = (b + g + r) / 765, most = Math.Max(b, Math.Max(g, r)), colour = most < 1 ? 0 : (most - Math.Min(b, Math.Min(g, r))) / most;
                float k = (0.94f - 0.20f * bright) * gain;      // snow is nearly white: leave room for sunlit slopes
                float deep = share < 0.5f ? 0 : surface - ground;
                bool hint = deep > 0.05f && bright > 0.4f;
                if (perMetre > 2.5f)
                {
                    // what the ground is made of, judged by its colour on the flat picture
                    float white = Ramp(bright, 0.60f, 0.78f) * (1 - Ramp(colour, 0.12f, 0.28f));
                    float green = (1 - white) * Ramp((g - Math.Max(b, r * 0.92f)) / Math.Max(1, most), 0.0f, 0.12f);
                    float earth = (1 - white - green) * Ramp((r - b) / Math.Max(1, most), 0.08f, 0.22f), road = earth * (1 - Ramp(bright, 0.30f, 0.45f)), rest = 1 - white - green - earth;
                    earth -= road;
                    float mx = left + (x + 0.5f) / perMetre, my = top + (y + 0.5f) / perMetre, ice = hint ? 0.8f : 0;
                    sum[0] = sum[1] = sum[2] = 0;
                    Detail(iceSkin, lod, mx, my, Tile * 1.7f, 0.30f, ice, tmp, sum);
                    Detail(snowSkin, lod, mx, my, Tile, 0.9f, white * (1 - ice), tmp, sum);
                    Detail(grassSkin, lod, mx, my, Tile, 0.75f, green * (1 - ice), tmp, sum);
                    Detail(gravelSkin, lod, mx, my, Tile, 0.65f, road * (1 - ice), tmp, sum);
                    Detail(earthSkin, lod, mx, my, Tile, 0.9f, earth * (1 - ice), tmp, sum);
                    Detail(snow == null ? earthSkin : frozenSkin, lod, mx, my, Tile, snow == null ? 0.8f : 0.38f, rest * (1 - ice), tmp, sum);
                    b *= Math.Max(0.35f, Math.Min(1.8f, sum[0])); g *= Math.Max(0.35f, Math.Min(1.8f, sum[1])); r *= Math.Max(0.35f, Math.Min(1.8f, sum[2]));
                }
                b *= k; g *= k; r *= k;
                float height = ground;
                if (deep > 0.05f)
                {
                    // where the flat picture shows no open water it is ice, a ford or a flooded road: only a hint of blue
                    float m = Math.Min(1, deep / 5), c = Math.Min(1, 0.5f + deep * 0.5f) * (hint ? 0.30f : 1);
                    b = b * (1 - c) + (122 - 68 * m) * c; g = g * (1 - c) + (98 - 62 * m) * c; r = r * (1 - c) + (58 - 44 * m) * c;
                    light *= 0.4f * (1 - m);
                    height = surface;
                    wet[y * w + x] = true;
                }
                float a = Math.Max(0.5f, 1 + (light > 0 ? 0.62f : 0.85f) * light);
                b *= a + (a < 1 ? (1 - a) * 0.14f : 0); g *= a + (a < 1 ? (1 - a) * 0.03f : 0); r *= a;       // shadows lean to blue
                if (deep <= 0.05f)
                {
                    // contour lines every 5 m, wider and stronger every 25 m; the slope turns height into distance
                    float z = Soft(sx, sy) / 5, n = (float)Math.Round(z);
                    float ex = Soft(sx + 1, sy) / 5 - z, ey = Soft(sx, sy + 1) / 5 - z, rise = (float)Math.Sqrt(ex * ex + ey * ey) * f;
                    bool main = ((int)n % 5) == 0;
                    float away = Math.Abs(z - n) / Math.Max(rise, 0.0006f), c = rise < 0.0006f ? 0 : Math.Max(0, Math.Min(1, (main ? 1.5f : 0.95f) - away)) * (main ? 0.72f : 0.42f);
                    if (c > 0) { b = b * (1 - c) + 40 * c; g = g * (1 - c) + 66 * c; r = r * (1 - c) + 104 * c; }
                }
                byte bb = Clip(b), bg = Clip(g), br = Clip(r);
                for (int v = 0; v < 2; v++) for (int u = 0; u < 2; u++)
                {
                    int i = (2 * y + v) * w2 + 2 * x + u;
                    depth[i] = height; big[i * 3] = bb; big[i * 3 + 1] = bg; big[i * 3 + 2] = br;
                }
            }
        var objects = Near(left, top, w / perMetre, h / perMetre);
        foreach (int i in objects) Shadow(things[i], left, top, w2, h2, perMetre * 2, shade);
        for (int i = 0; i < shade.Length; i++)
            if (shade[i] > 0)
            {
                bool water = wet[i / w2 / 2 * w + i % w2 / 2];
                float a = water ? 0.8f : 0.62f;
                big[i * 3] = (byte)(big[i * 3] * (a + 0.05f)); big[i * 3 + 1] = (byte)(big[i * 3 + 1] * (a + 0.01f)); big[i * 3 + 2] = (byte)(big[i * 3 + 2] * a);
            }
        foreach (int i in objects) Solid(things[i], left, top, w2, h2, perMetre * 2, depth, big);
        var o = new byte[w * h * 3];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                for (int k = 0; k < 3; k++)
                {
                    int i = (2 * y * w2 + 2 * x) * 3 + k;
                    o[(y * w + x) * 3 + k] = (byte)((big[i] + big[i + 3] + big[i + w2 * 3] + big[i + w2 * 3 + 3] + 2) / 4);
                }
        return o;
    }

    static byte Clip(float v) { return (byte)(v < 0 ? 0 : v > 255 ? 255 : v); }

    List<int> Near(float left, float top, float wide, float high)
    {
        float west = left - Width / 2f / PerMetre, north = Height / 2f / PerMetre - top;
        var found = new List<int>();
        for (float x = west - reach; x < west + wide + reach + Cell; x += Cell)
            for (float z = north - high - reach; z < north + reach + Cell; z += Cell)
            {
                List<int> c;
                if (cells.TryGetValue(CellOf(x, z), out c)) found.AddRange(c);
            }
        return found;
    }

    [ThreadStatic] static float[] corners;
    [ThreadStatic] static float[] lights;              // per corner: light, snow

    // Corners in drawn pixels (x, y) and height; false if the object is outside.
    bool Place(Thing t, float left, float top, int w, int h, float s, float stretch)
    {
        float cx = (t.X + Width / 2f / PerMetre - left) * s, cy = (Height / 2f / PerMetre - t.Z - top) * s, r = t.Mesh.Radius * t.Scale * s * (1 + stretch);
        if (cx + r < 0 || cy + r < 0 || cx - r > w || cy - r > h) return false;
        int n = t.Mesh.Pos.Length;
        if (corners == null || corners.Length < n) corners = new float[Math.Max(n, 6000)];
        for (int i = 0; i < n; i += 3)
        {
            float x = t.Mesh.Pos[i] * t.Scale, y = t.Mesh.Pos[i + 1] * t.Scale, z = t.Mesh.Pos[i + 2] * t.Scale;
            float ux = 2 * (t.Qy * z - t.Qz * y), uy = 2 * (t.Qz * x - t.Qx * z), uz = 2 * (t.Qx * y - t.Qy * x);
            corners[i] = cx + (x + t.Qw * ux + t.Qy * uz - t.Qz * uy) * s;
            corners[i + 1] = cy - (z + t.Qw * uz + t.Qx * uy - t.Qy * ux) * s;
            corners[i + 2] = t.Y + y + t.Qw * uy + t.Qz * ux - t.Qx * uz;
        }
        return true;
    }

    void Shadow(Thing t, float left, float top, int w, int h, float s, byte[] shade)
    {
        if (!Place(t, left, top, w, h, s, Sun)) return;
        var c = corners;
        float foot = Ground((t.X + Width / 2f / PerMetre) * PerMetre, (Height / 2f / PerMetre - t.Z) * PerMetre);
        for (int i = 0; i < t.Mesh.Pos.Length; i += 3) { float d = Math.Max(0, c[i + 2] - foot) * Sun * 0.7071f * s; c[i] += d; c[i + 1] += d; }
        var tri = t.Mesh.Tri;
        for (int i = 0; i < tri.Length; i += 3) Fill(c, tri[i] * 3, tri[i + 1] * 3, tri[i + 2] * 3, w, h, (at, a, b, d) => shade[at] = 1);
    }

    void Solid(Thing t, float left, float top, int w, int h, float s, float[] depth, byte[] o)
    {
        if (!Place(t, left, top, w, h, s, 0)) return;
        var c = corners;
        var tri = t.Mesh.Tri;
        var col = t.Mesh.Color;
        float white = 0;
        if (snow != null)
        {
            int sx = Math.Max(0, Math.Min(Width - 1, (int)((t.X + Width / 2f / PerMetre) * PerMetre))), sy = Math.Max(0, Math.Min(Height - 1, (int)((Height / 2f / PerMetre - t.Z) * PerMetre)));
            white = Math.Min(1, snow[sy * Width + sx] / 60f) * (t.Mesh.Plant ? 0.42f : 0.85f);
        }
        int n = c.Length;
        if (lights == null || lights.Length < n) lights = new float[n];
        var l = lights;
        var m = t.Mesh;
        for (int i = 0; i < m.Pos.Length; i += 3)
        {
            // the corner's own direction, turned with the object
            float x = m.Normal[i], y = m.Normal[i + 1], z = m.Normal[i + 2];
            float ux = 2 * (t.Qy * z - t.Qz * y), uy = 2 * (t.Qz * x - t.Qx * z), uz = 2 * (t.Qx * y - t.Qy * x);
            float east = x + t.Qw * ux + t.Qy * uz - t.Qz * uy, up = y + t.Qw * uy + t.Qz * ux - t.Qx * uz, north = z + t.Qw * uz + t.Qx * uy - t.Qy * ux;
            float light = 0.60f + 0.66f * Math.Max(0, -0.5f * east + 0.5f * north + 0.7071f * up);
            if (m.Plant)
            {
                // leaves have no useful direction of their own: lighter at the top and towards the sun
                float cx = (t.X + Width / 2f / PerMetre - left) * s, cy = (Height / 2f / PerMetre - t.Z - top) * s, r = Math.Max(0.5f, m.Radius * 0.5f * t.Scale * s);
                light = 0.62f + 0.42f * Math.Max(0, m.Pos[i + 1] / Math.Max(0.1f, m.Top)) + 0.22f * Math.Max(-1, Math.Min(1, (cx - c[i] + cy - c[i + 1]) / r / 1.4f));
                up = 0.4f + 0.6f * m.Pos[i + 1] / Math.Max(0.1f, m.Top);
            }
            l[i] = light;
            l[i + 1] = white * Math.Max(0, Math.Min(1, up * 1.7f - 0.7f));
        }
        var texel = new float[3];
        bool plant = m.Plant, bare = m.Bare, leaves = plant && s > 5;             // from far away single leaves would only flicker
        float ox = left * s, oy = top * s, mid = (t.X + Width / 2f / PerMetre - left) * s, row = (Height / 2f / PerMetre - t.Z - top) * s, crown = 1, turn = t.X * 7.3f + t.Z * 3.1f;
        if (leaves)
        {
            float far = 0;
            for (int i = 0; i < m.Pos.Length; i += 3) far = Math.Max(far, (c[i] - mid) * (c[i] - mid) + (c[i + 1] - row) * (c[i + 1] - row));
            crown = Math.Max(1, (float)Math.Sqrt(far));
        }
        for (int i = 0; i < tri.Length; i += 3)
        {
            int p = tri[i] * 3, q = tri[i + 1] * 3, r = tri[i + 2] * 3;
            float cb = (col[p] + col[q] + col[r]) / 3f * t.B / 128f, cg = (col[p + 1] + col[q + 1] + col[r + 1]) / 3f * t.G / 128f, cr = (col[p + 2] + col[q + 2] + col[r + 2]) / 3f * t.R / 128f;
            Texture skin = m.Skin;
            float expose = skin == null ? 1 : Math.Min(1.3f, 112f / ((skin.Mean[0] + skin.Mean[1] + skin.Mean[2]) / 3));     // some rock pictures are nearly white
            int lod = 0, up = tri[i] * 2, uq = tri[i + 1] * 2, ur = tri[i + 2] * 2;
            if (skin != null)
            {
                float drawn = Math.Abs((c[q] - c[p]) * (c[r + 1] - c[p + 1]) - (c[r] - c[p]) * (c[q + 1] - c[p + 1]));
                float used = Math.Abs((m.Uv[uq] - m.Uv[up]) * (m.Uv[ur + 1] - m.Uv[up + 1]) - (m.Uv[ur] - m.Uv[up]) * (m.Uv[uq + 1] - m.Uv[up + 1])) * skin.Size * skin.Size;
                lod = skin.Pick((float)Math.Sqrt(used / Math.Max(0.5f, drawn)));
            }
            Fill(c, p, q, r, w, h, (at, a, b, d) =>
            {
                float height = a * c[p + 2] + b * c[q + 2] + d * c[r + 2];
                if (height < depth[at]) return;
                float leaf = 1;
                if (leaves)
                {
                    // a crown is made of branches with gaps, not a ball
                    float gx = at % w - mid, gy = at / w - row, out2 = (float)Math.Sqrt(gx * gx + gy * gy) / crown, wx = (at % w + ox) / s, wy = (at / w + oy) / s;
                    float fine = Noise(wx * 5.5f, wy * 5.5f), star = 0.5f + 0.5f * (float)Math.Cos(Math.Atan2(gy, gx) * 9 + turn);
                    if (bare ? fine > 0.62f - 0.45f * out2 + 0.25f * star : out2 > 0.55f + 0.30f * star + 0.25f * fine) return;
                    leaf = 0.68f + 0.42f * fine + 0.18f * star * out2;
                }
                depth[at] = height;
                float light = (a * l[p] + b * l[q] + d * l[r]) * leaf, cover = a * l[p + 1] + b * l[q + 1] + d * l[r + 1], xb = cb, xg = cg, xr = cr;
                if (skin != null)
                {
                    skin.Read(lod, a * m.Uv[up] + b * m.Uv[uq] + d * m.Uv[ur], a * m.Uv[up + 1] + b * m.Uv[uq + 1] + d * m.Uv[ur + 1], texel);
                    float grey = (texel[0] + texel[1] + texel[2]) / 3;       // the pictures are browner than the rocks look in the game
                    xb = (texel[0] * 0.6f + grey * 0.4f) * t.B / 128f * expose; xg = (texel[1] * 0.6f + grey * 0.4f) * t.G / 128f * expose; xr = (texel[2] * 0.6f + grey * 0.4f) * t.R / 128f * expose;
                    cover *= Math.Max(0, Math.Min(1.25f, grey / 95f));      // snow stays out of the cracks
                    if (cover > 1) cover = 1;
                }
                o[at * 3] = Clip((xb * (1 - cover) + 226 * cover) * light); o[at * 3 + 1] = Clip((xg * (1 - cover) + 220 * cover) * light); o[at * 3 + 2] = Clip((xr * (1 - cover) + 214 * cover) * light);
            });
        }
    }

    delegate void Dot(int at, float a, float b, float c);

    static void Fill(float[] c, int p, int q, int r, int w, int h, Dot dot)
    {
        float x0 = c[p], y0 = c[p + 1], x1 = c[q], y1 = c[q + 1], x2 = c[r], y2 = c[r + 1];
        float area = (x1 - x0) * (y2 - y0) - (x2 - x0) * (y1 - y0);
        if (Math.Abs(area) < 1e-4f) return;
        int left = Math.Max(0, (int)Math.Ceiling(Math.Min(x0, Math.Min(x1, x2)) - 0.5f)), right = Math.Min(w - 1, (int)Math.Floor(Math.Max(x0, Math.Max(x1, x2)) - 0.5f));
        int top = Math.Max(0, (int)Math.Ceiling(Math.Min(y0, Math.Min(y1, y2)) - 0.5f)), bottom = Math.Min(h - 1, (int)Math.Floor(Math.Max(y0, Math.Max(y1, y2)) - 0.5f));
        for (int y = top; y <= bottom; y++)
            for (int x = left; x <= right; x++)
            {
                float fx = x + 0.5f, fy = y + 0.5f;
                float a = ((x1 - fx) * (y2 - fy) - (x2 - fx) * (y1 - fy)) / area, b = ((x2 - fx) * (y0 - fy) - (x0 - fx) * (y2 - fy)) / area, d = 1 - a - b;
                if (a < 0 || b < 0 || d < 0) continue;
                dot(y * w + x, a, b, d);
            }
    }

    public int Objects { get { return things.Length; } }

    public static byte[] Jpeg(byte[] bgr, int w, int h, long quality)
    {
        using (var b = new Bitmap(w, h, PixelFormat.Format24bppRgb))
        {
            var bits = b.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
            for (int y = 0; y < h; y++) Marshal.Copy(bgr, y * w * 3, bits.Scan0 + y * bits.Stride, w * 3);
            b.UnlockBits(bits);
            var m = new MemoryStream();
            var p = new EncoderParameters(1);
            p.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
            b.Save(m, ImageCodecInfo.GetImageEncoders().First(e => e.MimeType == "image/jpeg"), p);
            return m.ToArray();
        }
    }

    // The whole map, drawn in strips side by side.
    public byte[] Whole(float perMetre, out int w, out int h)
    {
        const int Tile = 252;
        int tw = w = (int)(Width * perMetre / PerMetre), th = h = (int)(Height * perMetre / PerMetre);
        var all = new byte[w * h * 3];
        int nx = (w + Tile - 1) / Tile, ny = (h + Tile - 1) / Tile;
        Parallel.For(0, nx * ny, i =>
        {
            int x = i % nx * Tile, y = i / nx * Tile, cw = Math.Min(Tile, tw - x), ch = Math.Min(Tile, th - y);
            var t = Draw(x / perMetre, y / perMetre, cw, ch, perMetre);
            for (int k = 0; k < ch; k++) Buffer.BlockCopy(t, k * cw * 3, all, ((y + k) * tw + x) * 3, cw * 3);
        });
        return all;
    }
}
