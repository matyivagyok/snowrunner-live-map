// A map in the browser with live data, served to this computer only.
//
//   Probe map [port]            opens http://localhost:8765/ and keeps running until its window is closed
//   Probe                       the same, so that a double click is enough
//   --no-open                   do not open the browser
//
// Pictures and places come from the installed game's own files, positions and progress from
// its memory (read-only). Nothing is sent anywhere.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

sealed class Place { public string Id, Icon, Text; public float X, Z; }

static class MapFiles
{
    public const float PixelsPerMetre = 2;

    public static string Folder(string exe) { return Path.GetDirectoryName(Names.PakPath(exe)); }

    // Alone, the game does not say which map is loaded. The vehicles do: only on the right one
    // do their heights follow the ground. Tried live: 0.1 m off on the right map, 6.7 m on the next best.
    public static string WhichLevel(string folder, List<Vehicle> vehicles)
    {
        if (vehicles.Count < 5) return null;
        var fits = new List<KeyValuePair<double, string>>();
        foreach (string pak in Directory.GetFiles(folder, "level_*.pak", SearchOption.AllDirectories))
        {
            string level = Path.GetFileNameWithoutExtension(pak);
            try { double off = Misfit(pak, level, vehicles); if (off < 1000) fits.Add(new KeyValuePair<double, string>(off, level)); }
            catch (IOException) { }
            catch (InvalidDataException) { }
        }
        fits.Sort((a, b) => a.Key.CompareTo(b.Key));
        return fits.Count > 0 && fits[0].Key < 2 && (fits.Count == 1 || fits[1].Key > fits[0].Key * 2) ? fits[0].Value : null;
    }

    // How far the vehicles are from the ground, in metres. The scale of the stored heights is not known,
    // so a straight line is laid through them. Reads along the file and keeps only the points it needs.
    static double Misfit(string pak, string level, List<Vehicle> vehicles)
    {
        using (var z = new ZipArchive(new FileStream(pak, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)))
        {
            var entry = z.Entries.FirstOrDefault(e => e.FullName.Replace((char)92, '/').EndsWith(level + "_height_map.pct"));
            if (entry == null) return double.MaxValue;
            using (var s = entry.Open())
            {
                var part = new byte[1 << 16];
                int have = 0, n;
                while (have < 82 && (n = s.Read(part, have, 82 - have)) > 0) have += n;
                int w = BitConverter.ToInt32(part, 16), h = BitConverter.ToInt32(part, 20);
                var spots = new List<KeyValuePair<long, double>>();
                foreach (var v in vehicles)
                {
                    int x = (int)Math.Round((v.X + (w - 1) / 4.0) * PixelsPerMetre), y = (int)Math.Round((v.Z + (h - 1) / 4.0) * PixelsPerMetre);
                    if (x < 0 || y < 0 || x >= w || y >= h) return double.MaxValue;             // outside this map
                    spots.Add(new KeyValuePair<long, double>(82 + ((long)y * w + x) * 2, v.Y));
                }
                spots.Sort((a, b) => a.Key.CompareTo(b.Key));
                var stored = new List<double>();
                long at = 82;                                                                   // position of the start of "part"
                have = 0;
                foreach (var p in spots)
                {
                    while (p.Key + 1 >= at + have)
                    {
                        byte keep = have > 0 ? part[have - 1] : (byte)0;                         // a value can lie across two parts
                        int kept = have > 0 ? 1 : 0;
                        at += have - kept;
                        part[0] = keep;
                        n = s.Read(part, kept, part.Length - kept);
                        if (n <= 0) return double.MaxValue;
                        have = kept + n;
                    }
                    stored.Add(part[p.Key - at] | part[p.Key - at + 1] << 8);
                }
                double mx = stored.Average(), my = spots.Average(p => p.Value), xx = 0, xy = 0;
                for (int i = 0; i < stored.Count; i++) { xx += (stored[i] - mx) * (stored[i] - mx); xy += (stored[i] - mx) * (spots[i].Value - my); }
                double slope = xx == 0 ? 0 : xy / xx;
                if (slope <= 0) return double.MaxValue;
                var off = spots.Select((p, i) => Math.Abs(my + slope * (stored[i] - mx) - p.Value)).OrderBy(d => d).ToList();
                return off[off.Count * 3 / 4];                                                  // a truck on a bridge or a trailer may stick out
            }
        }
    }

    static byte[] ReadEntry(string pak, Func<string, bool> wanted)
    {
        using (var z = new ZipArchive(new FileStream(pak, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)))
            foreach (var e in z.Entries)
                if (wanted(e.FullName.Replace((char)92, '/')))
                    using (var s = e.Open())
                    {
                        var m = new MemoryStream((int)e.Length);
                        s.CopyTo(m);
                        return m.ToArray();
                    }
        return null;
    }

    // In the level's scene file every place is stored as
    // float x, z, cos, sin, -1; then texts, each { ushort length with the final zero, chars, 0 }: id, small icon, icon, name.
    public static List<Place> Places(string folder, string level)
    {
        var found = new Dictionary<string, Place>();
        string pak = Path.Combine(folder, level + ".pak");
        byte[] d = File.Exists(pak) ? ReadEntry(pak, n => n.EndsWith("data_for_ssl.bin")) : null;
        if (d == null) return new List<Place>();
        for (int i = 16; i + 8 < d.Length; i++)
        {
            if (d[i] != 0 || d[i + 1] != 0 || d[i + 2] != 0x80 || d[i + 3] != 0xBF) continue;      // -1
            int at = i + 4;
            string id = Text(d, ref at);
            if (id == null || !Regex.IsMatch(id, "^[A-Za-z][A-Za-z0-9_]{3,}$") || found.ContainsKey(id)) continue;
            float x = BitConverter.ToSingle(d, i - 16), z = BitConverter.ToSingle(d, i - 12), c = BitConverter.ToSingle(d, i - 8), s = BitConverter.ToSingle(d, i - 4);
            if (!(Math.Abs(c * c + s * s - 1) < 0.01f && Math.Abs(x) < 3000 && Math.Abs(z) < 3000)) continue;
            Text(d, ref at);
            found[id] = new Place { Id = id, X = x, Z = z, Icon = Text(d, ref at) ?? "", Text = Text(d, ref at) ?? "" };
        }
        return found.Values.ToList();
    }

    static string Text(byte[] d, ref int at)
    {
        if (at + 2 > d.Length) return null;
        int n = BitConverter.ToUInt16(d, at);
        if (n < 1 || n > 200 || at + 2 + n > d.Length || d[at + 1 + n] != 0) return null;
        for (int k = 0; k < n - 1; k++) if (d[at + 2 + k] < 32 || d[at + 2 + k] > 126) return null;
        string s = Encoding.ASCII.GetString(d, at + 2, n - 1);
        at += 2 + n;
        return s;
    }

    // Only the flat picture, for a level that cannot be drawn in full.
    public static byte[] Flat(string folder, string level)
    {
        string pak = Path.Combine(folder, "shared_textures.pak");
        int w, h;
        byte[] d = File.Exists(pak) ? Relief.Bc3(ReadEntry(pak, n => n.EndsWith("/" + level + "_map.pct")), out w, out h) : Relief.Bc3(null, out w, out h);
        if (d == null) return null;
        var up = new byte[d.Length];                      // the file starts in the south
        for (int y = 0; y < h; y++) Buffer.BlockCopy(d, y * w * 3, up, (h - 1 - y) * w * 3, w * 3);
        return Relief.Jpeg(up, w, h, 88);
    }
}

// Draws the pictures of a level: the whole map (2 pixels per metre, z = 0) and square tiles
// with 4, 8 or 16 pixels per metre when somebody looks closer. The coarse ones stay on disk.
sealed class Pictures
{
    public const int TilePixels = 512;
    const string Style = "b1";                            // change it when the drawing changes

    readonly string folder, cache;
    readonly object loading = new object(), deciding = new object();
    readonly Dictionary<string, object> whole = new Dictionary<string, object>();
    readonly SemaphoreSlim pens = new SemaphoreSlim(Math.Max(2, Environment.ProcessorCount / 4));
    readonly Timer tidy;
    string loaded;
    Relief relief;
    DateTime used;

    public Pictures(string folder, string cache)
    {
        this.folder = folder; this.cache = cache;
        // A loaded level takes about 250 MB; give it back when nobody has looked closer for a while.
        tidy = new Timer(o => { lock (loading) if (relief != null && DateTime.UtcNow - used > TimeSpan.FromMinutes(2)) { relief = null; loaded = null; GC.Collect(); } }, null, 30000, 30000);
    }

    public string Version(string level)
    {
        long time = 0;
        foreach (string f in new[] { level + ".pak", "shared_textures.pak" }) if (File.Exists(Path.Combine(folder, f))) time = Math.Max(time, new FileInfo(Path.Combine(folder, f)).LastWriteTimeUtc.Ticks);
        return Style + "-" + time;
    }

    Relief Level(string level, string dir)
    {
        lock (loading)
        {
            if (loaded != dir) { relief = null; GC.Collect(); relief = Relief.Load(folder, level); loaded = dir; }
            used = DateTime.UtcNow;
            return relief;
        }
    }

    public byte[] Get(string level, int z, int x, int y)
    {
        string dir = Path.Combine(cache, level + "-" + Version(level)), file = Path.Combine(dir, z == 0 ? "map.jpg" : z + "-" + x + "-" + y + ".jpg");
        if (File.Exists(file)) return File.ReadAllBytes(file);
        byte[] jpg = null;
        if (z == 0)
        {
            object one;
            lock (deciding) if (!whole.TryGetValue(dir, out one)) whole[dir] = one = new object();
            lock (one)                                    // two pages may ask at the same time
            {
                if (File.Exists(file)) return File.ReadAllBytes(file);
                Directory.CreateDirectory(cache);
                foreach (string old in Directory.GetDirectories(cache, level + "-*")) if (old != dir && Regex.IsMatch(Path.GetFileName(old), "^" + level + "-[a-z][0-9]+-[0-9]+$")) Directory.Delete(old, true);
                var r = Level(level, dir);
                int w, h;
                jpg = r == null ? MapFiles.Flat(folder, level) : Relief.Jpeg(r.Whole(MapFiles.PixelsPerMetre, out w, out h), w, h, 88);
                if (jpg != null) Write(file, jpg);
                return jpg;
            }
        }
        pens.Wait();
        try
        {
            var r = Level(level, dir);
            if (r == null) return null;
            float side = (float)TilePixels / z, left = x * side, top = y * side;
            int w = Math.Min(TilePixels, (int)((r.Width / MapFiles.PixelsPerMetre - left) * z)), h = Math.Min(TilePixels, (int)((r.Height / MapFiles.PixelsPerMetre - top) * z));
            if (w <= 0 || h <= 0) return null;
            jpg = Relief.Jpeg(r.Draw(left, top, w, h, z), w, h, 88);
        }
        finally { pens.Release(); }
        if (z <= 8) Write(file, jpg);
        return jpg;
    }

    static void Write(string file, byte[] data)
    {
        string part = file + "." + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            File.WriteAllBytes(part, data);
            if (File.Exists(file)) File.Delete(part); else File.Move(part, file);
        }
        catch (IOException) { try { File.Delete(part); } catch (IOException) { } }        // drawn all the same, only not kept
    }
}

// Watches the game in the background and always has the last known state ready.
sealed class LiveFeed
{
    readonly Tracker tracker;
    readonly object gate = new object();
    List<Vehicle> vehicles = new List<Vehicle>();
    List<Player> players = new List<Player>();
    Dictionary<string, float[][]> routes = new Dictionary<string, float[][]>();
    // In the garage the game deletes the player's entry, so being there shows only by the name missing.
    bool inGarage;
    string myLevel;                                       // where the player on this PC was last seen
    LiveState progress;
    DateTime progressAt;
    string error = "Connecting to the game...";
    int version;

    public LiveFeed(Tracker tracker) { this.tracker = tracker; }

    public void Start()
    {
        var t = new Thread(Loop) { IsBackground = true, Priority = ThreadPriority.BelowNormal };
        t.Start();
    }

    void Loop()
    {
        while (true)
        {
            try { tracker.WithGame(r => { Watch(r); return 0; }); }
            catch (Exception e) { lock (gate) { off = true; error = e.Message; vehicles = new List<Vehicle>(); players = new List<Player>(); } }
            Thread.Sleep(2000);
        }
    }

    /* ---- how much to do: a lot while somebody looks, little otherwise ---- */
    DateTime looked = DateTime.UtcNow, asked = DateTime.UtcNow;       // last request from a visible page, from any page

    readonly AutoResetEvent search = new AutoResetEvent(true);        // look for things now

    public void Touch(bool visible)
    {
        asked = DateTime.UtcNow;
        if (!visible) return;
        bool back = !Looking;
        looked = asked;
        if (back) search.Set();                           // somebody switched to the page: do not let them wait
    }

    bool Looking { get { return DateTime.UtcNow - looked < TimeSpan.FromSeconds(4); } }

    // The way of each player on every level, kept here so that nothing is missing after the page was hidden.
    // A null in it is a jump: back to the garage, or into a truck somewhere else.
    sealed class Way { public string Name, Level; public List<float[]> Path = new List<float[]>(); }
    readonly Dictionary<string, Way> ways = new Dictionary<string, Way>();
    const int Longest = 8000;

    void Walk(List<Player> p)
    {
        lock (ways)
            foreach (var x in p)
            {
                if (x.In == null) continue;
                Way w;
                string key = x.Name + "|" + x.Level;
                if (!ways.TryGetValue(key, out w)) ways[key] = w = new Way { Name = x.Name, Level = x.Level };
                var last = w.Path.Count == 0 ? null : w.Path[w.Path.Count - 1];
                double step = last == null ? 1e9 : Math.Sqrt((x.In.X - last[0]) * (x.In.X - last[0]) + (x.In.Z - last[1]) * (x.In.Z - last[1]));
                if (step <= 3) continue;
                if (step > 80 && last != null) w.Path.Add(null);
                w.Path.Add(new[] { (float)Math.Round(x.In.X, 1), (float)Math.Round(x.In.Z, 1) });
                if (w.Path.Count > Longest) w.Path.RemoveRange(0, Longest / 10);
            }
    }

    public object Ways() { lock (ways) return ways.Values.Select(w => new Dictionary<string, object> { { "name", w.Name }, { "level", w.Level }, { "path", w.Path.ToArray() } }).ToArray(); }

    // Changes when somebody comes, goes, changes maps, or when a truck appears or is lost. A partner on another
    // map may have no truck here for as long as they stay there, which is no reason to search again and again.
    /* ---- for the MCP tools: what the map knows, looked up again if nobody has been watching ---- */
    DateTime searched = DateTime.MinValue;                // start of the last search that is done
    bool off;                                             // no game, or no way into it

    // Looks as if a page were open until "ready" (called with the lock held) says so; false when time is up.
    bool Await(Func<DateTime, bool> ready)
    {
        DateTime start = DateTime.UtcNow;
        lock (gate) if (start - searched > TimeSpan.FromSeconds(5)) search.Set();
        while (DateTime.UtcNow - start < TimeSpan.FromSeconds(25))
        {
            Touch(true);
            lock (gate)
            {
                if (off) throw new Exception(error);
                if (ready(start)) return true;
            }
            Thread.Sleep(150);
        }
        return false;
    }

    public LiveState ProgressNow(out DateTime at)
    {
        bool fresh = Await(start => progress != null && start - progressAt < TimeSpan.FromSeconds(15));
        lock (gate)
        {
            at = progressAt;
            if (progress == null || !fresh && vehicles.Count == 0) throw new Exception(error ?? "The game is running, but its progress could not be read yet. Load a map and ask again.");
            return progress;
        }
    }

    // True when the player on this PC is in the garage.
    public bool PositionsNow(List<Vehicle> v, List<Player> p)
    {
        Await(start => start - searched < TimeSpan.FromSeconds(6));
        lock (gate)
        {
            if (vehicles.Count == 0) throw new Exception(error ?? "No map is loaded.");
            v.AddRange(vehicles); p.AddRange(players);
            return inGarage;
        }
    }

    static string Whereabouts(List<Player> p) { return string.Join(",", p.Select(x => x.Name + x.Level + (x.In == null ? "-" : "+")).OrderBy(x => x).ToArray()); }

    // A quick search can miss somebody whose entry the game has just made anew elsewhere. As long as the truck
    // is there they stay on the map; the next full search, a few seconds later, decides.
    void KeepMissing(LiveReader r, List<Vehicle> v, List<Player> p)
    {
        List<Player> before;
        lock (gate) before = players;
        foreach (var old in before)
            if (old.In != null && p.All(x => x.Name != old.Name && (x.In == null || x.In.Guid != old.Guid)) && r.Update(old.In))
                p.Add(new Player { Name = old.Name, Level = old.Level, Type = old.Type, Host = old.Host, Guid = old.Guid, In = v.FirstOrDefault(x => x.Guid == old.Guid) ?? old.In });
    }

    public int Searches;                                  // full ones so far, for the self-test

    void Watch(LiveReader r)
    {
        bool stop = false;
        int lostNow = 1;
        bool nobody = false;                              // a map with vehicles, but nobody in one yet
        lock (gate) { off = false; error = "Connecting to the game..."; }
        search.Set();
        // Searching has a thread of its own and never holds up the positions. Usually it reads only the
        // places where things were before; a full search is for the start, for changes, and now and then.
        var find = new Thread(() =>
        {
            DateTime full = DateTime.MinValue, read = DateTime.MinValue, deepAt = DateTime.MinValue;
            string levels = "", deepFor = null;                // the map that was searched thoroughly
            while (!stop)
            {
                search.WaitOne(Looking ? 5000 : 20000);
                if (stop) break;
                bool lost = Interlocked.Exchange(ref lostNow, 0) != 0, looking = Looking;
                if (!lost && !looking && DateTime.UtcNow - asked > TimeSpan.FromMinutes(3)) continue;       // no page is open
                try
                {
                    DateTime began = DateTime.UtcNow;
                    int before;
                    lock (gate) before = vehicles.Count;
                    bool all = DateTime.UtcNow - full > TimeSpan.FromSeconds(!looking ? nobody ? 60 : 300 : nobody || inGarage ? 15 : 90);          // getting into a truck makes a new entry, anywhere
                    var v = new List<Vehicle>();
                    var p = new List<Player>();
                    var found = r.Search(all, false);
                    r.FindVehicles(found, v, p);
                    string where = Whereabouts(p);
                    if (!all && (v.Count < before || v.Count == 0 || where != levels) && DateTime.UtcNow - full > TimeSpan.FromSeconds(v.Count == 0 ? 15 : 6))
                    {
                        all = true; v.Clear(); p.Clear();
                        found = r.Search(true, false);
                        r.FindVehicles(found, v, p);
                        where = Whereabouts(p);
                    }
                    if (!all && v.Count > 0) { KeepMissing(r, v, p); where = Whereabouts(p); }
                    string who = Tracker.Me();
                    var self = p.FirstOrDefault(x => x.Name == who);          // where the others go does not matter
                    string map = self != null ? self.Level : string.Join(",", p.Select(x => x.Level).Distinct().OrderBy(x => x).ToArray());
                    bool deep = v.Count > 0 && map != deepFor && map != "" || v.Count == 0 && DateTime.UtcNow - deepAt > TimeSpan.FromMinutes(2);
                    if (deep)
                    {
                        all = true; v.Clear(); p.Clear();
                        found = r.Search(true, true);
                        r.FindVehicles(found, v, p);
                        where = Whereabouts(p);
                        if (v.Count > 0 && map != "") deepFor = map;
                        deepAt = DateTime.UtcNow;
                    }
                    if (all) { full = DateTime.UtcNow; Searches++; }
                    r.FindRoutes(found);
                    var ways = r.Routes();
                    bool fresh = where != levels;
                    levels = where;
                    nobody = v.Count > 0 && p.Count == 0;
                    lock (gate)
                    {
                        vehicles = v; players = p; routes = ways;
                        string name = Tracker.Me();
                        var mine = p.FirstOrDefault(x => x.Name == name);
                        if (v.Count == 0) { myLevel = null; inGarage = false; }
                        else if (mine != null) { myLevel = mine.Level; inGarage = false; }
                        else if (all) inGarage = !string.IsNullOrEmpty(name) && (myLevel != null || p.Count > 0);   // a quick search may just have missed it
                        error = v.Count == 0 ? "The game is running, but no map is loaded." : p.Count == 0 && !inGarage ? "No player entry found." : null;
                    }
                    if (all || fresh || looking && DateTime.UtcNow - read > TimeSpan.FromSeconds(9))
                    {
                        var s = r.Read(found, tracker.SavesDir);
                        LiveState old;
                        lock (gate) old = progress;
                        bool good = s.FinishedFound && s.ActiveFound && s.TowersFound;
                        // A quick search that finds less than before missed something: keep the old state until the next full one.
                        if (good || deep || all && old == null && (s.FinishedFound || s.ActiveFound || s.TowersFound)) { lock (gate) { progress = s; progressAt = DateTime.UtcNow; version++; } }
                        read = DateTime.UtcNow;
                    }
                    lock (gate) searched = began;
                }
                catch (Exception e) { lock (gate) error = e.Message; }
                Thread.Sleep(1000);
            }
        }) { IsBackground = true, Priority = ThreadPriority.BelowNormal };
        find.Start();
        try
        {
            for (int tick = 0; r.Alive(); tick++)
            {
                List<Vehicle> v; List<Player> p;
                bool looking = Looking;
                lock (gate) { v = vehicles; p = players; }
                bool lost = p.Any(x => x.In != null && !r.Update(x.In));
                if (looking && tick % 5 == 0) foreach (var x in v) lost |= !r.Update(x);
                if (lost) { Interlocked.Exchange(ref lostNow, 1); search.Set(); }
                Walk(p);
                if (looking && tick % 5 == 0) { var ways = r.Routes(); lock (gate) routes = ways; }
                Thread.Sleep(looking ? 200 : 700);
            }
        }
        finally { stop = true; search.Set(); find.Join(15000); }
    }

    public Dictionary<string, object> Positions(GameData data)
    {
        lock (gate)
        {
            string me = Tracker.Me();
            bool unknown = string.IsNullOrEmpty(me);
            var list = players.Select(p => new Dictionary<string, object> {
                    { "name", p.Name }, { "me", p.Name == me || unknown && players.Count == 1 }, { "garage", false }, { "host", p.Host }, { "level", p.Level }, { "map", data == null ? p.Level : data.Map(p.Level) },
                    { "vehicle", data == null ? p.Type : data.Vehicle(p.Type) }, { "id", p.Guid },
                    { "x", p.In == null ? (object)null : p.In.X }, { "z", p.In == null ? (object)null : p.In.Z }, { "y", p.In == null ? (object)null : p.In.Y } }).ToList();
            if (inGarage)
            {
                string level = myLevel ?? players[0].Level;
                list.Insert(0, new Dictionary<string, object> { { "name", me }, { "me", true }, { "garage", true }, { "level", level }, { "map", data == null ? level : data.Map(level) }, { "vehicle", "" }, { "x", null }, { "z", null } });
            }
            return new Dictionary<string, object> {
                { "error", error }, { "app", About.Version }, { "searches", Searches }, { "version", version }, { "routes", routes },
                { "players", list.ToArray() },
                { "vehicles", vehicles.Where(v => players.All(p => p.In == null || p.In.Guid != v.Guid)).Select(v => new Dictionary<string, object> {
                    { "id", v.Guid }, { "type", v.Type }, { "name", data == null ? v.Type : data.Vehicle(v.Type) }, { "x", v.X }, { "z", v.Z } }).ToArray() } };
        }
    }

    public LiveState Progress(out int number, out DateTime at) { lock (gate) { number = version; at = progressAt; return progress; } }
}

sealed class MapServer
{
    readonly Tracker tracker;
    readonly LiveFeed feed;
    readonly string dataDir;
    readonly Dictionary<string, List<Place>> places = new Dictionary<string, List<Place>>();
    Pictures pictures;
    Pictures Drawn { get { lock (places) return pictures ?? (pictures = new Pictures(MapFiles.Folder(tracker.Exe), Path.Combine(dataDir, "maps"))); } }

    MapServer(Tracker tracker, string dataDir) { this.tracker = tracker; this.dataDir = dataDir; feed = new LiveFeed(tracker); tracker.Feed = feed; }

    public static int Run(Tracker tracker, string dataDir, int port, bool open)
    {
        // Started twice: show the map that is already running.
        string first = "http://localhost:" + port + "/";
        string other = Running(first);
        if (other != null)
        {
            if (other != About.Version)
            {
                Console.WriteLine(Say("Version " + (other == "" ? "1.2.0 or older" : other) + " of the map is still running, and this is " + About.Version + ".\nClose its black window first, then start this one again.",
                                      "Még fut a térkép " + (other == "" ? "1.2.0-s vagy régebbi" : other + "-s") + " változata, ez pedig a " + About.Version + ".\nElőbb zárd be annak a fekete ablakát, aztán indítsd el újra ezt."));
                Hold();
                return 2;
            }
            Console.WriteLine(Say("The map is already running: ", "A térkép már fut: ") + first);
            if (open) Show(first);
            return 0;
        }
        HttpListener web = null;
        for (int p = port; web == null && p < port + 10; p++)
        {
            var l = new HttpListener();
            l.Prefixes.Add("http://localhost:" + p + "/");       // this computer only
            try { l.Start(); web = l; port = p; } catch (HttpListenerException) { l.Close(); }
        }
        if (web == null) { Console.WriteLine(Say("ERROR: ports " + port + "-" + (port + 9) + " are all in use. Close some programs and start again.", "HIBA: a " + port + "-" + (port + 9) + " kapuk mind foglaltak. Zárj be néhány programot, és indítsd újra.")); Hold(); return 2; }
        var server = new MapServer(tracker, dataDir);
        server.feed.Start();
        string url = "http://localhost:" + port + "/";
        string title = "LiveRunner";
        try { Console.Title = title; } catch (IOException) { }
        Console.WriteLine();
        Console.WriteLine("  " + title + " " + About.Version + Say(" - live map for SnowRunner", " - élő térkép a SnowRunnerhez"));
        Console.WriteLine();
        Console.WriteLine(Say("  The map is here:  ", "  A térkép itt van:  ") + url);
        Console.WriteLine(Say("  For AI assistants (MCP):  ", "  AI-asszisztensnek (MCP):  ") + url + "mcp");
        Console.WriteLine(Say("  Start the game and load a map. The page finds it by itself.", "  Indítsd el a játékot, és tölts be egy pályát. A térkép magától megtalálja."));
        Console.WriteLine();
        Console.WriteLine(Say("  Keep this window open. Closing it stops the map.", "  Ezt az ablakot hagyd nyitva. Ha bezárod, a térkép leáll."));
        Console.WriteLine(Say("  The program only reads the game and sends nothing to the internet.", "  A program csak olvassa a játékot, és semmit nem küld az internetre."));
        Console.WriteLine();
        if (open) Show(url);
        while (true)
        {
            var c = web.GetContext();
            ThreadPool.QueueUserWorkItem(x =>
            {
                try { server.Answer(c); }
                catch (HttpListenerException) { }                 // the browser went away
                catch (Exception e)
                {
                    try { Send(c, 500, "application/json", Encoding.UTF8.GetBytes(Json(new Dictionary<string, object> { { "error", e.Message } })), false); }
                    catch (Exception) { }
                }
            });
        }
    }

    // The window speaks Hungarian on a Hungarian Windows and English everywhere else; --lang decides otherwise.
    public static string Language = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
    static string Say(string english, string hungarian) { return Language == "hu" ? hungarian : english; }

    static void Show(string url)
    {
        try { Process.Start(url); }
        catch (Exception) { Console.WriteLine(Say("  I could not open the browser. Copy this address into it: ", "  Nem tudtam megnyitni a böngészőt. Másold be ezt a címet: ") + url); }
    }

    // null: nothing is there. Otherwise the version of the map that is running, empty before 1.3.0.
    static string Running(string url)
    {
        try
        {
            var q = (HttpWebRequest)WebRequest.Create(url + "api/live?away=1");
            q.Timeout = 1500;
            q.Proxy = null;
            using (var a = new StreamReader(q.GetResponse().GetResponseStream())) { string all = a.ReadToEnd(); return all.Contains("\"players\"") ? Regex.Match(all, "\"app\":\"([\\d.]+)\"").Groups[1].Value : null; }
        }
        catch (WebException) { return null; }
    }

    [DllImport("kernel32.dll")] static extern uint GetConsoleProcessList(uint[] ids, uint count);

    // After a double click the window belongs to this program alone and would close before anybody can read it.
    static void Hold()
    {
        if (GetConsoleProcessList(new uint[2], 2) != 1) return;
        Console.WriteLine(Say("Press Enter to close.", "Nyomj Entert a bezáráshoz."));
        Console.ReadLine();
    }

    static string Json(object o) { return new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(o); }

    static void Send(HttpListenerContext c, int status, string type, byte[] body, bool keep)
    {
        c.Response.StatusCode = status;
        c.Response.ContentType = type;
        c.Response.Headers["Cache-Control"] = keep ? "max-age=86400" : "no-store";
        c.Response.Headers["X-Content-Type-Options"] = "nosniff";
        c.Response.ContentLength64 = body.Length;
        c.Response.OutputStream.Write(body, 0, body.Length);
        c.Response.Close();
    }

    void Answer(HttpListenerContext c)
    {
        string path = c.Request.Url.AbsolutePath, level = c.Request.QueryString["level"] ?? "";
        // Windows only checks the name in the request, and anyone on the network can write "localhost" there.
        if (!IPAddress.IsLoopback(c.Request.RemoteEndPoint.Address)) { Send(c, 403, "text/plain", new byte[0], false); return; }
        if (path == "/mcp") { Mcp(c); return; }
        if (c.Request.HttpMethod != "GET") { Send(c, 405, "text/plain", new byte[0], false); return; }
        if (level != "" && !Regex.IsMatch(level, "^level_[a-z0-9_]{1,40}$")) { Send(c, 400, "text/plain", new byte[0], false); return; }
        if (path == "/")
        {
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("map.html"))
            {
                var m = new MemoryStream();
                s.CopyTo(m);
                Send(c, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(m.ToArray()).Replace("{{version}}", About.Version)), false);
            }
            return;
        }
        object reply = null;
        if (path.StartsWith("/api/")) feed.Touch(c.Request.QueryString["away"] == null);
        if (path == "/api/live") reply = feed.Positions(tracker.Data);
        else if (path == "/api/ways") reply = feed.Ways();
        else if (tracker.Data == null) reply = new Dictionary<string, object> { { "waiting", true } };
        else if (path == "/api/levels") reply = tracker.Data.Levels.Select(l => new Dictionary<string, object> { { "level", l }, { "name", tracker.Data.Map(l) }, { "region", tracker.Data.Region(l) } }).ToArray();
        else if (path == "/api/map" && level != "") reply = Map(level);
        else if (path == "/api/progress" && level != "") reply = Progress(level);
        else if ((path == "/picture" || path == "/tile") && level != "" && tracker.Data.Levels.Contains(level))
        {
            int x = 0, y = 0, z = 0;
            if (path == "/tile" && !(int.TryParse(c.Request.QueryString["x"], out x) && int.TryParse(c.Request.QueryString["y"], out y) && int.TryParse(c.Request.QueryString["z"], out z) && (z == 4 || z == 8 || z == 16) && x >= 0 && y >= 0 && x < 1000 && y < 1000)) { Send(c, 400, "text/plain", new byte[0], false); return; }
            byte[] jpg = Drawn.Get(level, z, x, y);
            if (jpg == null) Send(c, 404, "text/plain", new byte[0], false); else Send(c, 200, "image/jpeg", jpg, true);
            return;
        }
        if (reply == null) { Send(c, 404, "text/plain", new byte[0], false); return; }
        Send(c, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(Json(reply)), false);
    }

    List<Place> PlacesOf(string level)
    {
        lock (places)
        {
            List<Place> p;
            if (!places.TryGetValue(level, out p)) places[level] = p = MapFiles.Places(MapFiles.Folder(tracker.Exe), level);
            return p;
        }
    }

    static string Kind(Place p, ZoneInfo z)
    {
        var has = z == null ? new List<string>() : z.Properties;
        if (has.Contains("Watchpoint")) return "tower";
        if (has.Contains("GarageEntrance") || p.Icon.StartsWith("garage") && p.Id.Contains("ENTER")) return "garage";
        if (has.Contains("FuelStation")) return "fuel";
        if (has.Contains("TrailerAttach")) return "trailers";
        if (has.Contains("ResupplyRepairParts") || has.Contains("AutoRepairAndRestore")) return "repair";
        if (has.Contains("UpgradesGiver")) return "upgrade";
        if (has.Contains("Gateway")) return "gateway";
        if (has.Contains("WaterStation")) return "water";
        if (has.Contains("CargoLoading") || has.Contains("CargoLoadingAllCargo") || has.Contains("StorehouseCraft")) return "cargo";
        return "";
    }

    // Everything that does not change while playing.
    object Map(string level)
    {
        var data = tracker.Data;
        string map = GameData.Short(level);
        var spots = PlacesOf(level);
        var at = spots.ToDictionary(p => p.Id);
        return new Dictionary<string, object> {
            { "level", level }, { "name", data.Map(level) }, { "region", data.Region(level) }, { "pixelsPerMetre", MapFiles.PixelsPerMetre }, { "tilePixels", Pictures.TilePixels }, { "picture", Drawn.Version(level) },
            { "places", spots.Select(p => {
                ZoneInfo z;
                data.Zones.TryGetValue(p.Id, out z);
                string kind = Kind(p, z);
                return new Dictionary<string, object> { { "id", p.Id }, { "kind", kind }, { "x", p.X }, { "z", p.Z },
                    { "name", data.Text(p.Id) ?? data.Text(p.Text) ?? "" },
                    { "cargo", z == null ? new string[0] : z.Cargo.Select(data.Cargo).Distinct().ToArray() },
                    { "to", z == null || z.Link == null ? null : data.Map(z.Link) },
                    { "upgrades", z == null ? new object[0] : z.Upgrades.Select(u => { UpgradeInfo i; data.Upgrades.TryGetValue(u, out i); return (object)new Dictionary<string, object> {
                        { "id", u }, { "title", i == null ? null : i.Title }, { "about", i == null ? null : i.About }, { "trucks", (i == null ? new List<string>() : i.Trucks).Select(t => new Dictionary<string, object> { { "type", t }, { "name", data.Vehicle(t) } }).ToArray() } }; }).ToArray() } };
            }).ToArray() },
            { "tasks", data.Tasks.Values.Where(t => t.Map == map).Select(t => new Dictionary<string, object> {
                { "id", t.Id }, { "title", t.Title }, { "kind", t.Kind }, { "money", t.Money }, { "xp", t.Xp }, { "steps", t.Steps.Select(x => x.Trim()).ToArray() },
                { "giver", t.Giver != null && at.ContainsKey(t.Giver) ? t.Giver : null }, { "zones", t.Zones.Where(at.ContainsKey).Distinct().ToArray() } }).ToArray() } };
    }

    // MCP over HTTP ("Streamable HTTP"): every message is a POST, the answer is plain JSON. No sessions, no streams.
    void Mcp(HttpListenerContext c)
    {
        // A web page somewhere must not be able to ask through the browser of whoever visits it.
        string from = c.Request.Headers["Origin"];
        if (from != null && from != c.Request.Url.GetLeftPart(UriPartial.Authority)) { Send(c, 403, "text/plain", new byte[0], false); return; }
        if (c.Request.HttpMethod != "POST") { c.Response.Headers["Allow"] = "POST"; Send(c, 405, "text/plain", new byte[0], false); return; }
        if ((c.Request.ContentType ?? "").IndexOf("application/json", StringComparison.OrdinalIgnoreCase) < 0) { Send(c, 415, "text/plain", new byte[0], false); return; }
        var text = new MemoryStream();
        var part = new byte[8192];
        for (int n; (n = c.Request.InputStream.Read(part, 0, part.Length)) > 0; )
        {
            text.Write(part, 0, n);
            if (text.Length > 1 << 20) { Send(c, 413, "text/plain", new byte[0], false); return; }
        }
        string reply = McpServer.Answer(tracker, Encoding.UTF8.GetString(text.ToArray()));
        if (reply == null) Send(c, 202, "application/json", new byte[0], false);
        else Send(c, reply.Contains("\"code\":-32700") ? 400 : 200, "application/json", Encoding.UTF8.GetBytes(reply), false);
    }

    object Progress(string level)
    {
        int number; DateTime when;
        var s = feed.Progress(out number, out when);
        if (s == null) return new Dictionary<string, object> { { "waiting", true } };
        var data = tracker.Data;
        string map = GameData.Short(level);
        SortedDictionary<string, bool> towers; Dictionary<string, int> upgrades;
        s.Towers.TryGetValue(level, out towers);
        s.Upgrades.TryGetValue(level, out upgrades);
        var states = new Dictionary<string, object>();
        foreach (var t in data.Tasks.Values.Where(t => t.Map == map))
        {
            ActiveTask a;
            s.Active.TryGetValue(t.Id, out a);
            var one = new Dictionary<string, object> { { "state", s.Finished.Contains(t.Id) ? "finished" : a != null ? "active" : tracker.Available(t, s) ? "available" : "locked" } };
            if (a != null)
                one["parts"] = a.Cargo.Select(c => Part("cargo", data.Cargo(c.Type), c.Done, c.Needed, c.Zones))
                    .Concat(a.Visits.Select(v => Part("visit", null, v.Value ? 1 : 0, 1, new[] { v.Key })))
                    .Concat(a.Trucks.Select(v => { string[] p = v.Key.Split(new[] { " -> " }, StringSplitOptions.None); return Part("vehicle", p[0], v.Value ? 1 : 0, 1, p[1].Split(new[] { ", " }, StringSplitOptions.None)); })).ToArray();
            else if ((string)one["state"] == "locked") one["first"] = t.Blockers.Where(b => !s.Finished.Contains(b)).Select(b => { TaskInfo x; return data.Tasks.TryGetValue(b, out x) ? x.Title : b; }).ToArray();
            states[t.Id] = one;
        }
        return new Dictionary<string, object> { { "version", number }, { "age", (int)(DateTime.UtcNow - when).TotalSeconds }, { "tasks", states }, { "owned", s.OwnedTrucks.ToArray() },
            { "towers", towers == null ? null : towers.ToDictionary(t => t.Key, t => t.Value) },
            { "upgrades", upgrades == null ? null : upgrades.ToDictionary(t => t.Key, t => t.Value == 2) } };
    }

    Dictionary<string, object> Part(string kind, string name, int done, int needed, IEnumerable<string> zones)
    {
        return new Dictionary<string, object> { { "kind", kind }, { "name", name }, { "done", done }, { "needed", needed }, { "zones", zones.ToArray() },
            { "to", string.Join(" / ", zones.Select(z => tracker.Data.Text(z) ?? "").Where(z => z != "").Distinct().ToArray()) } };
    }
}
