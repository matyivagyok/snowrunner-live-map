// Live progress for Claude, read from the running game (read-only, see Probe.cs).
//
//   Probe live [place]          prints the current progress once
//   Probe tasks [words]         lists tasks (status:available|active|finished|locked, place, words)
//   Probe where                 players and vehicles on the current map, with their positions
//   Probe follow [seconds]      the players' positions, several times a second
//   Probe mcp                   the same as an MCP server on stdin/stdout, for Claude
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

sealed class TaskInfo
{
    public string Id, Kind, Title, Map, Giver;
    public List<string> Zones = new List<string>();
    public int Money, Xp;
    public string[] Blockers = new string[0];
    public List<string> Steps = new List<string>();
}

sealed class UpgradeInfo { public string Title, About; public List<string> Trucks = new List<string>(); }

sealed class ZoneInfo { public List<string> Properties = new List<string>(), Cargo = new List<string>(), Upgrades = new List<string>(); public string Link; }

// What the installed game says about its tasks, maps and cargo.
sealed class GameData
{
    public readonly Dictionary<string, TaskInfo> Tasks = new Dictionary<string, TaskInfo>();
    public readonly Dictionary<string, ZoneInfo> Zones = new Dictionary<string, ZoneInfo>();
    public readonly List<string> Levels = new List<string>();
    public readonly Dictionary<string, UpgradeInfo> Upgrades = new Dictionary<string, UpgradeInfo>();
    readonly Dictionary<string, string> text = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, string> cargo = new Dictionary<string, string>(), vehicles = new Dictionary<string, string>();

    public static GameData Load(string pak)
    {
        var g = new GameData();
        string all = "";
        var parts = new Dictionary<string, string>();          // engines, suspensions...: file name -> text
        var trucks = new Dictionary<string, string>();
        var addons = new Dictionary<string, ZipArchiveEntry>();
        using (var z = new ZipArchive(new FileStream(pak, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)))
        {
            foreach (var e in z.Entries)
            {
                if (e.FullName.EndsWith("strings_english.str"))
                {
                    using (var r = new StreamReader(e.Open(), Encoding.Unicode))
                        for (string l; (l = r.ReadLine()) != null; )
                        {
                            int a = l.IndexOf('"'), b = l.LastIndexOf('"');
                            if (a <= 0 || b <= a) continue;
                            string key = l.Substring(0, a).Trim();
                            if (!g.text.ContainsKey(key))                 // the first one is what the game shows
                                g.text[key] = Regex.Replace(l.Substring(a + 1, b - a - 1).Replace("\\\"", "\""), "<[^>]*>", "").Trim();
                        }
                }
                else if (e.FullName == "initial.cache_block")
                    using (var r = new StreamReader(e.Open(), Encoding.GetEncoding(28591))) all = r.ReadToEnd();
                else if (Regex.IsMatch(e.FullName, @"[\\/]classes[\\/]trucks[\\/](trailers[\\/])?[^\\/]+\.xml$", RegexOptions.IgnoreCase))
                    using (var r = new StreamReader(e.Open()))
                    {
                        string xml = r.ReadToEnd();
                        Match m = Regex.Match(xml, @"UiName=""(\w+)""");
                        if (!e.FullName.Contains("trailers")) trucks[FileName(e)] = xml;
                        if (m.Success) g.vehicles[Path.GetFileNameWithoutExtension(e.FullName.Replace((char)92, (char)47))] = m.Groups[1].Value;
                    }
                else if (Regex.IsMatch(e.FullName, @"[\\/]classes[\\/](engines|suspensions|gearboxes|winches)[\\/][^\\/]+\.xml$", RegexOptions.IgnoreCase))
                    using (var r = new StreamReader(e.Open())) parts[FileName(e)] = r.ReadToEnd();
                else if (Regex.IsMatch(e.FullName, @"[\\/]classes[\\/]trucks[\\/].+\.xml$", RegexOptions.IgnoreCase)) addons[FileName(e)] = e;
                else if (Regex.IsMatch(e.FullName, @"[\\/]cargo_types[\\/]", RegexOptions.IgnoreCase) && e.FullName.EndsWith(".xml"))
                    using (var r = new StreamReader(e.Open()))
                    {
                        Match m = Regex.Match(r.ReadToEnd(), @"UiName=""(\w+)""");
                        if (m.Success) g.cargo[Path.GetFileNameWithoutExtension(e.FullName.Replace((char)92, (char)47))] = m.Groups[1].Value;
                    }
            }
            g.ReadTasks(all);
            g.ReadUpgrades(parts, trucks, addons);
        }
        foreach (string f in Directory.GetFiles(Path.GetDirectoryName(pak), "level_*.pak"))
            if (Regex.IsMatch(Path.GetFileNameWithoutExtension(f), @"^level_(us|ru)_\d\d_\d\d(_\w+)?$")) g.Levels.Add(Path.GetFileNameWithoutExtension(f));
        return g;
    }

    static string FileName(ZipArchiveEntry e) { return Path.GetFileNameWithoutExtension(e.FullName.Replace((char)92, (char)47)); }

    // An upgrade found on a map is either a part listed in a file of parts, which the trucks
    // name in their sockets, or an add-on with a file of its own in the folder of its truck.
    void ReadUpgrades(Dictionary<string, string> parts, Dictionary<string, string> trucks, Dictionary<string, ZipArchiveEntry> addons)
    {
        var wanted = new HashSet<string>(Zones.Values.SelectMany(z => z.Upgrades));
        foreach (var file in parts)
            foreach (Match m in Regex.Matches(file.Value, @"\bName=""([^""]+)"""))
            {
                if (!wanted.Contains(m.Groups[1].Value) || Upgrades.ContainsKey(m.Groups[1].Value)) continue;
                int from = file.Value.LastIndexOf('<', m.Index), next = file.Value.IndexOf("</GameData>", m.Index);
                var u = Describe(next < 0 ? "" : file.Value.Substring(from, next - from));
                u.Trucks = trucks.Where(t => Regex.IsMatch(t.Value, @"Type=""[^""]*\b" + Regex.Escape(file.Key) + @"\b[^""]*""")).Select(t => t.Key).OrderBy(t => t, StringComparer.Ordinal).ToList();
                Upgrades[m.Groups[1].Value] = u;
            }
        foreach (string id in wanted.Where(w => !Upgrades.ContainsKey(w)))
        {
            ZipArchiveEntry e;
            if (!addons.TryGetValue(id, out e)) continue;
            using (var r = new StreamReader(e.Open())) Upgrades[id] = Describe(r.ReadToEnd());
            Match dir = Regex.Match(e.FullName, @"[\\/]([^\\/]+)_tuning[\\/][^\\/]+$");
            if (dir.Success) Upgrades[id].Trucks.Add(dir.Groups[1].Value);
        }
    }

    UpgradeInfo Describe(string xml)
    {
        return new UpgradeInfo { Title = Text(Regex.Match(xml, @"UiName=""(\w+)""").Groups[1].Value), About = Text(Regex.Match(xml, @"UiDesc=""(\w+)""").Groups[1].Value) };
    }

    void ReadTasks(string all)
    {
        string id = null;
        var body = new List<string>();
        foreach (string raw in all.Split('\n'))
        {
            string l = raw.TrimEnd('\r');
            if (id == null)
            {
                Match m = l.StartsWith("   ") && l.EndsWith("{") && l[3] != ' ' ? Regex.Match(l, @"^   ([A-Za-z]\w+)   =   \{$") : Match.Empty;
                if (m.Success) { id = m.Groups[1].Value; body.Clear(); }
            }
            else if (l == "   }" || l == "   },") { AddTask(id, body); id = null; }
            else body.Add(l);
        }
    }

    void AddTask(string id, List<string> body)
    {
        string kind = body.Where(l => l.StartsWith("      __type")).Select(l => Quoted(l)).LastOrDefault() ?? "";
        if (kind == "ZoneSettings")
        {
            var z = new ZoneInfo();
            bool upgrades = false;
            foreach (string l in body)
            {
                string s = l.Trim();
                if (s.StartsWith("upgrades ")) upgrades = true;
                else if (upgrades && s.StartsWith("]")) upgrades = false;
                else if (upgrades && s.StartsWith("\"")) z.Upgrades.Add(Quoted(s));
                if (l.StartsWith("         ZoneProperty")) z.Properties.Add(s.Split(' ')[0].Substring(12));
                else if (s.StartsWith("name ") && Quoted(s).StartsWith("Cargo")) z.Cargo.Add(Quoted(s));
                else if (s.StartsWith("levelZoneLink ")) z.Link = Quoted(s).Split(' ')[0];
            }
            Zones[id] = z;
            return;
        }
        if (!Regex.IsMatch(id, @"^(?:US|RU)_\d\d_\d\d_")) return;
        var t = new TaskInfo { Id = id, Map = id.Substring(0, 8) };
        t.Kind = kind.StartsWith("Contract") ? "contract" : kind.StartsWith("Contest") ? "contest" : id.EndsWith("_OBJ") ? "contract" : "task";
        string title = Text(id);
        t.Title = title == null || title.Length > 80 ? id : title;
        string name = null, inside = null;
        foreach (string l in body)
        {
            string s = l.Trim();
            if (l.StartsWith("      blockerObjectives")) inside = "blockers";
            else if (l.StartsWith("      ") && l.Length > 6 && l[6] != ' ') inside = s.StartsWith("stages ") ? "stages" : s.StartsWith("rewards ") ? "rewards" : s.StartsWith("taskGiverZone ") ? "giver" : null;
            if (inside == "blockers" && s.StartsWith("\"")) t.Blockers = t.Blockers.Concat(new[] { Quoted(s) }).ToArray();
            else if (inside == "giver") { if (s.StartsWith("globalZoneId ") && s.EndsWith("\"")) t.Giver = Quoted(s).Split(' ').Last(); }
            else if (inside == "rewards")
            {
                if (s.StartsWith("ObjectiveReward")) name = s.Split(' ')[0];
                int n;
                if (s.StartsWith("amount ") && int.TryParse(s.Substring(s.LastIndexOf(' ') + 1), out n))
                { if (name == "ObjectiveRewardMoney") t.Money = n; else if (name == "ObjectiveRewardExperience") t.Xp = n; }
            }
            else if (inside == "stages")
            {
                if (s.StartsWith("uiDesc "))
                {
                    string d = Text(Quoted(s));
                    if (d != null && (t.Steps.Count == 0 || t.Steps[t.Steps.Count - 1] != d)) t.Steps.Add(d);
                }
                else if (s.StartsWith("globalZoneId ") && s.EndsWith("\"")) t.Zones.Add(Quoted(s).Split(' ').Last());
                else if (s.StartsWith("name ")) name = Quoted(s);
                else if (s.StartsWith("count ") && name != null && name.StartsWith("Cargo"))
                    t.Steps.Add("   " + s.Substring(s.LastIndexOf(' ') + 1) + "x " + Cargo(name));
            }
        }
        Tasks[id] = t;
    }

    static string Quoted(string s) { int a = s.IndexOf('"'), b = s.LastIndexOf('"'); return a >= 0 && b > a ? s.Substring(a + 1, b - a - 1) : ""; }

    public string Text(string key) { string v; return key != null && text.TryGetValue(key, out v) && v != "" ? v : null; }

    public string Cargo(string type) { string k; return type == null ? "?" : (cargo.TryGetValue(type, out k) ? Text(k) : null) ?? Regex.Replace(type, "^Cargo", ""); }

    public string Vehicle(string type) { string k; return (vehicles.TryGetValue(type, out k) ? Text(k) : null) ?? type; }

    public static string Short(string level) { return Regex.Replace(level.ToUpperInvariant(), "^LEVEL_|_(NEW|CROP)$", ""); }

    // "level_ru_03_02" or "RU_03_02" -> "Imandra"
    public string Map(string level)
    {
        string s = Short(level);
        return (Text("LEVEL_" + s + "_NAME") ?? Text(s + "_NAME") ?? Text("LEVEL_" + s) ?? Text("LEVEL_" + s + "_NEW_NAME") ?? Text(s + "_NEW_NAME") ?? Text("LEVEL_" + s + "_NEW") ?? s).Trim('"');
    }

    public string Region(string level) { string s = Short(level); return s.Length < 5 ? s : (Text(s.Substring(0, 5)) ?? s.Substring(0, 5)).Split(',')[0]; }
}

sealed class Vehicle
{
    public ulong Addr, Class;
    public uint Uses;                     // how many places in the game point to it
    public string Type, Guid;
    public float X, Y, Z;                 // x grows to the east, z to the north, y is the height; metres
}

sealed class Player { public string Name, Level, Type, Guid; public bool Host; public Vehicle In; public int Since; }     // Since: the search that saw this entry first

sealed class CargoState { public string Type, Map; public int Done, Needed; public List<string> Zones = new List<string>(); }

sealed class ActiveTask
{
    public string Id;
    public float Time;                    // seconds since the task was found
    public List<CargoState> Cargo = new List<CargoState>();
    public List<KeyValuePair<string, bool>> Visits = new List<KeyValuePair<string, bool>>(), Trucks = new List<KeyValuePair<string, bool>>();
}

sealed class LiveState
{
    public HashSet<string> Finished = new HashSet<string>();
    public Dictionary<string, ActiveTask> Active = new Dictionary<string, ActiveTask>();
    public Dictionary<string, SortedDictionary<string, bool>> Towers = new Dictionary<string, SortedDictionary<string, bool>>();
    public Dictionary<string, Dictionary<string, int>> Upgrades = new Dictionary<string, Dictionary<string, int>>();     // 2 = taken
    public bool FinishedFound, ActiveFound, TowersFound;
    public List<string> Notes = new List<string>(), OwnedTrucks = new List<string>();      // owned: by the player on this PC
    public double Seconds;
}

// Values of the game's script engine carry their type in the top 16 bits.
sealed class LiveReader
{
    const ulong Low = (1UL << 48) - 1;
    const uint Int = 1, Bool = 2, Real = 3, Text = 0x10, Object = 0x20;
    readonly Scanner mem;
    readonly Names names;

    readonly Func<List<Vehicle>, string> whichLevel;

    public LiveReader(Scanner mem, Names names, Func<List<Vehicle>, string> whichLevel) { this.mem = mem; this.names = names; this.whichLevel = whichLevel; }

    // Megabytes of the game's memory where something useful was found, to look there first.
    HashSet<ulong> warm = new HashSet<ulong>();

    // The quick search reads a few dozen MB, the full one a few thousand.
    // A deep one also reads what Windows has moved out of RAM. That can make the game stutter, so it is only
    // for the start and for a new map; what lies there is not in use and does not change.
    public List<Hit> Search(bool full, bool deep)
    {
        if (!full && warm.Count > 0) return mem.FindObjects(false, warm, null);
        if (!deep) return mem.FindObjects(true, null, new HashSet<ulong>(warm));
        var found = mem.FindObjects(true, null, null);
        if (!found.Any(h => h.Kind == 'M')) found = mem.FindObjects(false, null, null);      // another layout than usual
        warm = new HashSet<ulong>();
        return found;
    }

    void Remember(ulong addr) { warm.Add(addr >> 20); }

    static uint Tag(ulong v) { return (uint)(v >> 48); }

    string ReadString(ulong v)
    {
        if (Tag(v) != Text) return null;
        var s = mem.Words(v & Low, 3);
        if (s == null) return null;
        uint n = (uint)s[1];
        return n == 0 ? "" : n > 400 ? null : mem.ReadBytesAsText(n < 16 ? (v & Low) + 16 : s[2], (int)n);
    }

    // list { refs, type, ?, class, .., .., .., type, ulong* items at 0x40, uint count at 0x48 }
    ulong[] ReadList(ulong v)
    {
        if (Tag(v) != Object || (v & Low) == 0) return new ulong[0];
        var l = mem.Words(v & Low, 10);
        if (l == null || l[1] != l[7]) return null;
        uint n = (uint)l[9];
        return n == 0 ? new ulong[0] : n > 1000 ? null : mem.Words(l[8], (int)n);
    }

    ulong[] ReadObject(ulong v, int fields) { return Tag(v) != Object || (v & Low) == 0 ? null : mem.Words((v & Low) + 0x28, fields); }

    static int Number(ulong v) { return (int)(uint)v; }

    ActiveTask ReadTask(string id, ulong v)
    {
        var o = ReadObject(v, 6);                              // ?, id, time, finished, stages, ...
        if (o == null || Tag(o[2]) != Real || Tag(o[3]) != Bool || Tag(o[4]) != Object || ReadString(o[1]) != id) return null;
        var t = new ActiveTask { Id = id, Time = Float((uint)o[2]) };
        var stages = ReadList(o[4]);
        if (stages == null) return null;
        foreach (ulong stage in stages)
        {
            var s = ReadObject(stage, 6);                      // ?, cargo, trucks, repairs, spawns, visits, ...
            if (s == null) return null;
            foreach (ulong c in ReadList(s[1]) ?? new ulong[0])
            {
                var a = ReadObject(c, 4);                      // ?, cargo, map, zones
                var k = a == null ? null : ReadObject(a[1], 4); // ?, type, done, needed
                if (k == null || Tag(k[2]) != Int || Tag(k[3]) != Int) return null;
                t.Cargo.Add(new CargoState { Type = ReadString(k[1]), Done = Number(k[2]), Needed = Number(k[3]), Map = ReadString(a[2]),
                                             Zones = (ReadList(a[3]) ?? new ulong[0]).Select(ReadString).Where(z => !string.IsNullOrEmpty(z)).ToList() });
            }
            foreach (ulong c in ReadList(s[2]) ?? new ulong[0])
            {
                var a = ReadObject(c, 5);                      // ?, truck, zones, map, delivered
                if (a == null || Tag(a[4]) != Bool) continue;
                string to = string.Join(", ", (ReadList(a[2]) ?? new ulong[0]).Select(ReadString).ToArray());
                t.Trucks.Add(new KeyValuePair<string, bool>(ReadString(a[1]) + " -> " + to, (a[4] & 0xFF) == 1));
            }
            var visit = ReadObject(s[5], 3);                   // ?, map, zones
            if (visit != null)
                foreach (ulong z in ReadList(visit[2]) ?? new ulong[0])
                {
                    var a = ReadObject(z, 3);                  // ?, zone, visited
                    if (a != null && Tag(a[2]) == Bool) t.Visits.Add(new KeyValuePair<string, bool>(ReadString(a[1]), (a[2] & 0xFF) == 1));
                }
        }
        return t;
    }

    Dictionary<string, SortedDictionary<string, bool>> ReadWorld(Dictionary<string, ulong> levels)
    {
        var w = new Dictionary<string, SortedDictionary<string, bool>>();
        foreach (var l in levels)
        {
            if (Tag(l.Value) != Object) return null;
            var m = mem.ReadValues((l.Value & Low) + 0x30, null);
            if (m == null || m.Values.Any(v => Tag(v) != Bool)) return null;
            var t = new SortedDictionary<string, bool>(StringComparer.Ordinal);
            foreach (var x in m) t[x.Key] = (x.Value & 0xFF) == 1;
            w[l.Key] = t;
        }
        return w;
    }

    Dictionary<string, Dictionary<string, int>> ReadUpgrades(Dictionary<string, ulong> levels)
    {
        var w = new Dictionary<string, Dictionary<string, int>>();
        foreach (var l in levels)
        {
            if (Tag(l.Value) != Object) return null;
            var m = mem.ReadValues((l.Value & Low) + 0x30, null);
            if (m == null) continue;                                       // a map without upgrades
            if (m.Values.Any(v => Tag(v) != Int)) return null;
            w[l.Key] = m.ToDictionary(x => x.Key, x => Number(x.Value));
        }
        return w.Values.Count(l => l.Keys.Any(k => k.Contains("UPG"))) * 2 > w.Count ? w : null;         // a few have other names
    }

    static bool Same(Dictionary<string, SortedDictionary<string, bool>> a, Dictionary<string, SortedDictionary<string, bool>> b)
    {
        return b.All(l => a.ContainsKey(l.Key) && State.Same(a[l.Key], l.Value));
    }

    public bool Alive() { return mem.Alive(); }

    static bool IsGuid(string s) { return s != null && s.Length == 38 && s[0] == '{' && s[37] == '}'; }

    // Reads the position again; false once the vehicle is gone or the memory was reused.
    // The game makes a new position part for every move, so it has to be looked up each time.
    public bool Update(Vehicle v)
    {
        var o = mem.Words(v.Addr + 0x18, 1);
        var part = mem.Words(v.Addr + 0x1A8, 1);
        if (o == null || o[0] != v.Class || part == null) return false;
        var p = mem.Words((part[0] & Low) + 0x38, 2);
        if (p == null) return false;
        float x = Float((uint)p[0]), y = Float((uint)(p[0] >> 32)), z = Float((uint)p[1]);
        if (!(Math.Abs(x) < 5000 && Math.Abs(y) < 5000 && Math.Abs(z) < 5000)) return false;
        v.X = x; v.Y = y; v.Z = z;
        return true;
    }

    static float Float(uint v) { return BitConverter.ToSingle(BitConverter.GetBytes(v), 0); }

    readonly Dictionary<string, int> entries = new Dictionary<string, int>();       // place and truck of a player's entry -> search that saw it first
    readonly Dictionary<string, string> chosen = new Dictionary<string, string>();  // player -> truck, last time
    int searches;

    public void FindVehicles(List<Hit> found, List<Vehicle> vehicles, List<Player> players)
    {
        var all = new List<Vehicle>();
        searches++;
        if (entries.Count > 1000) entries.Clear();
        foreach (var h in found)
        {
            if (h.Kind == 'M') continue;
            var o = mem.Words(h.Addr, 60);
            if (o == null) continue;
            if (h.Kind == 'V')
            {
                var v = new Vehicle { Addr = h.Addr, Class = o[3], Uses = (uint)o[0], Type = ReadString(o[0x150 / 8]) };
                if (v.Type == null || v.Type.StartsWith("level_") || !Regex.IsMatch(v.Type, "^[a-z0-9_]{3,80}$")) continue;
                var id = mem.Words((o[0x1C0 / 8] & Low) + 0xF0, 1);
                v.Guid = id == null ? null : ReadString(id[0]);
                if (!IsGuid(v.Guid)) v.Guid = null;
                if (Update(v) && (v.X != 0 || v.Z != 0)) all.Add(v);
            }
            else
            {
                var p = new Player { Name = ReadString(o[6]), Level = ReadString(o[7]), Type = ReadString(o[11]), Host = (o[14] & 0xFF) == 1, Guid = ReadString(o[16]) };
                if (IsGuid(p.Guid) && p.Level != null && p.Level.StartsWith("level_") && (ReadString(o[12]) ?? "").StartsWith("hash:"))
                {
                    string entry = h.Addr + p.Guid;
                    if (!entries.TryGetValue(entry, out p.Since)) entries[entry] = p.Since = searches;
                    players.Add(p); Remember(h.Addr);
                }
            }
        }
        // Alone, the game gives the vehicles no ids and makes no player entries.
        bool alone = players.Count == 0 && all.All(v => v.Guid == null);
        if (!alone) all.RemoveAll(v => v.Guid == null);
        foreach (var v in all) if (v.Guid == null) v.Guid = "@" + v.Addr.ToString("X");
        // The real ones all share one class. There are look-alikes: the entries of the levels, all at 0, 0.
        var best = all.GroupBy(v => v.Class).OrderByDescending(g => g.Count()).FirstOrDefault();
        if (best != null) vehicles.AddRange(best.GroupBy(v => v.Guid).Select(g => g.First()));
        foreach (var v in vehicles) Remember(v.Addr);
        if (alone) AddDriver(vehicles, players);
        foreach (var p in players) p.In = vehicles.FirstOrDefault(v => v.Guid == p.Guid);
        // Old entries linger after somebody changed trucks, and may name a truck that another player drives by now.
        // Nobody shares a truck, so whoever is sure comes first, and the others get what is left. Sure is a name with
        // one truck only, and above all the player on this PC in the truck that the game uses the most.
        // Of several entries the one that appeared last counts, and if they are of the same age, the earlier choice.
        string me = Tracker.Me();
        var taken = new HashSet<string>();
        var known = new List<Player>();
        foreach (var g in players.GroupBy(p => p.Name).OrderBy(g => g.Key == me && g.Any(p => p.In != null && p.In.Uses >= 25) ? 0 : 1)
                                 .ThenBy(g => g.Select(p => p.Guid).Distinct().Count()).ThenBy(g => g.Key, StringComparer.Ordinal))
        {
            var p = g.OrderByDescending(x => x.In != null && !taken.Contains(x.Guid)).ThenByDescending(x => g.Key == me && x.In != null && x.In.Uses >= 25)
                     .ThenByDescending(x => x.Since).ThenByDescending(x => chosen.ContainsKey(g.Key) && chosen[g.Key] == x.Guid).First();
            if (p.In != null && !taken.Add(p.Guid)) p.In = null;
            if (p.In != null) chosen[g.Key] = p.Guid;
            known.Add(p);
        }
        players.Clear();
        players.AddRange(known);
    }

    string aloneLevel;
    HashSet<ulong> aloneCars = new HashSet<ulong>();

    // The vehicle being driven is used in many more places of the game than the parked ones (51 against 13 or less).
    void AddDriver(List<Vehicle> vehicles, List<Player> players)
    {
        if (vehicles.Count == 0) { aloneCars.Clear(); return; }
        if (!vehicles.Any(v => aloneCars.Contains(v.Addr))) aloneLevel = whichLevel(vehicles);       // another map was loaded
        aloneCars = new HashSet<ulong>(vehicles.Select(v => v.Addr));
        if (aloneLevel == null) return;
        var order = vehicles.OrderByDescending(v => v.Uses).ToList();
        if (order[0].Uses < (order.Count > 1 ? Math.Max(25, order[1].Uses * 3 / 2) : 25)) return;    // nobody is driving
        string me = Tracker.Me();
        players.Add(new Player { Name = string.IsNullOrEmpty(me) ? "Player" : me, Level = aloneLevel, Type = order[0].Type, Host = true, Guid = order[0].Guid });
    }

    /* ---- the route the player on this PC has drawn on the game's map ---- */
    // A table level -> list of points { type at 0x48, position part at 0x38 with x, y, z at 0x38 in it }.
    // One unit is 150 metres; checked against the height maps of two levels.
    const float RouteUnit = 150;
    List<ulong> routeHeads = new List<ulong>();

    static bool IsCode(ulong v) { return v >> 40 == 0x7F; }

    // null when these are not route points
    float[][] ReadRoute(ulong v)
    {
        var items = ReadList(v);
        if (items == null || items.Length > 200) return null;
        var way = new float[items.Length][];
        for (int i = 0; i < items.Length; i++)
        {
            var o = mem.Words(items[i] & Low, 10);
            var p = o == null || !IsCode(o[6]) ? null : mem.Words(o[7] & Low, 9);
            if (p == null || !IsCode(p[6])) return null;
            float x = Float((uint)p[7]) * RouteUnit, z = Float((uint)p[8]) * RouteUnit;
            if (!(Math.Abs(x) < 5000 && Math.Abs(z) < 5000)) return null;
            way[i] = new[] { x, z };
        }
        return way;
    }

    Dictionary<string, float[][]> ReadRoutes(ulong head)
    {
        var m = mem.ReadValues(head, k => k.StartsWith("level_") && k.IndexOf(' ') < 0);
        if (m == null) return null;
        var all = new Dictionary<string, float[][]>();
        foreach (var x in m)
        {
            var way = Tag(x.Value) == Object ? ReadRoute(x.Value) : null;
            if (way == null) return null;
            all[x.Key] = way;
        }
        return all;
    }

    // Tables with only empty lists are kept too: the route may be drawn later.
    public void FindRoutes(List<Hit> found)
    {
        var heads = found.Where(h => h.Kind == 'M').Select(h => h.Addr).Concat(routeHeads).Distinct().ToList();
        var good = new List<KeyValuePair<ulong, int>>();
        foreach (ulong h in heads)
        {
            var r = ReadRoutes(h);
            if (r == null) continue;
            good.Add(new KeyValuePair<ulong, int>(h, r.Count(x => x.Value.Length > 0) * 1000 + r.Count));
            if (r.Any(x => x.Value.Length > 0)) Remember(h);
        }
        routeHeads = good.OrderByDescending(x => x.Value).Select(x => x.Key).Take(20).ToList();
    }

    // The first point is where the truck stood when the route was drawn. The game does not show it:
    // its line starts at the truck, so only the points after it are given.
    public Dictionary<string, float[][]> Routes()
    {
        var all = new Dictionary<string, float[][]>();
        foreach (ulong h in routeHeads)
            foreach (var x in ReadRoutes(h) ?? new Dictionary<string, float[][]>())
                if (x.Value.Length > 1 && !all.ContainsKey(x.Key)) all[x.Key] = x.Value.Skip(1).ToArray();
        return all;
    }

    public LiveState Read(List<Hit> found, string savesDir)
    {
        var clock = Stopwatch.StartNew();
        var live = new LiveState();
        var done = new List<HashSet<string>>();
        var open = new List<Dictionary<string, ulong>>();
        var worlds = new List<Dictionary<string, SortedDictionary<string, bool>>>();
        var upgrades = new List<Dictionary<string, Dictionary<string, int>>>();
        foreach (ulong head in found.Where(h => h.Kind == 'M').Select(h => h.Addr))
        {
            var m = mem.ReadValues(head, k => names.Tasks.Contains(k) || k.StartsWith("MINI_OBJ_") || (k.StartsWith("level_") || k.StartsWith("test_zone")) && k.IndexOf(' ') < 0);
            if (m == null) continue;
            if (m.Count > 1) Remember(head);
            var first = m.First();
            if (first.Key.StartsWith("level_") || first.Key.StartsWith("test_zone"))
            {
                if (m.Count < 2 || Tag(first.Value) != Object) continue;
                var w = m.Keys.All(k => k.StartsWith("level_")) ? ReadWorld(m) : null;
                if (w != null) worlds.Add(w);
                else { var u = ReadUpgrades(m); if (u != null) upgrades.Add(u); }
            }
            else if (m.Values.All(v => Tag(v) == Bool && (v & 0xFF) == 1)) { if (names.LooksFinished(m.Keys)) done.Add(new HashSet<string>(m.Keys)); }
            else if (Tag(first.Value) == Object && m.Keys.All(k => names.Tasks.Contains(k) || k.StartsWith("MINI_OBJ_")) && ReadTask(first.Key, first.Value) != null) open.Add(m);
        }

        var finishedOf = new Dictionary<string, HashSet<string>>();
        var saves = State.ReadSaves(savesDir, finishedOf);

        var best = done.OrderByDescending(d => d.Count).FirstOrDefault();
        if (best != null) { live.Finished = best; live.FinishedFound = true; }
        if (best != null && best.Count < 5) live.Notes.Add("Fewer than 5 finished tasks were found, so that list is uncertain.");

        // The game being played keeps its open tasks in two maps; a loaded copy of a save sits in
        // one, and may still have tasks that are finished by now. Of the two, the clock of the
        // current one is ahead.
        var tasks = open.Where(o => !o.Keys.Any(live.Finished.Contains))
                        .OrderByDescending(o => open.Count(p => p.Count == o.Count && p.Keys.All(o.ContainsKey)) > 1)
                        .ThenByDescending(o => o.Count).ThenByDescending(o => o.Sum(x => { var t = ReadTask(x.Key, x.Value); return t == null ? 0 : (double)t.Time; })).FirstOrDefault();
        if (tasks != null)
        {
            live.ActiveFound = true;
            foreach (var x in tasks)
            {
                var t = ReadTask(x.Key, x.Value);
                if (t != null) live.Active[x.Key] = t;
            }
            if (live.Active.Count < tasks.Count) live.Notes.Add((tasks.Count - live.Active.Count) + " open task(s) could not be read.");
        }

        // One tower table per save slot plus the live one. The live one differs from every
        // save, or, right after saving, is there a second time.
        var own = worlds.Where(w => !saves.Values.Any(s => Same(w, s))).OrderByDescending(w => w.Values.Sum(l => l.Values.Count(v => v))).FirstOrDefault();
        if (own == null)
        {
            var twice = saves.Where(s => worlds.Count(w => Same(w, s.Value)) > 1).ToList();
            var match = twice.Count == 1 ? twice[0] : saves.FirstOrDefault(s => live.FinishedFound && finishedOf.ContainsKey(s.Key) && finishedOf[s.Key].SetEquals(live.Finished));
            if (match.Key != null) own = worlds.FirstOrDefault(w => Same(w, match.Value));
        }
        if (own != null) { live.Towers = own; live.TowersFound = true; }
        // Upgrades work the same way: a table per save slot and the live one.
        var savedUpgrades = State.ReadUpgrades(savesDir);
        Func<Dictionary<string, Dictionary<string, int>>, Dictionary<string, Dictionary<string, int>>, bool> equal = (a, b) =>
            b.All(l => a.ContainsKey(l.Key) && l.Value.All(x => { int n; return a[l.Key].TryGetValue(x.Key, out n) && n == x.Value; }));
        var fresh = upgrades.Where(u => !savedUpgrades.Any(s => equal(u, s))).OrderByDescending(u => u.Values.Sum(l => l.Values.Count(x => x == 2))).FirstOrDefault()
                 ?? upgrades.OrderByDescending(u => upgrades.Count(v => equal(u, v))).ThenByDescending(u => u.Values.Sum(l => l.Values.Count(x => x == 2))).FirstOrDefault();
        if (fresh != null) live.Upgrades = fresh;
        live.OwnedTrucks = State.OwnedTrucks(savesDir, live.Finished);
        live.Seconds = clock.Elapsed.TotalSeconds;
        return live;
    }
}

sealed class Tracker
{
    readonly int threads;
    readonly int? pid;
    readonly string savesDir, dataDir;
    GameData data;
    Names names;
    string exe;

    public GameData Data { get { return data; } }
    public string Exe { get { return exe; } }
    public string SavesDir { get { return savesDir; } }

    public Tracker(int threads, int? pid, string savesDir, string dataDir) { this.threads = threads; this.pid = pid; this.savesDir = savesDir; this.dataDir = dataDir; }

    // Set while the map runs: it watches the game anyway, so questions are answered from what it knows.
    public LiveFeed Feed;

    LiveState Read(out DateTime at)
    {
        if (Feed != null) return Feed.ProgressNow(out at);
        at = DateTime.UtcNow;
        return WithGame(r =>
        {
            var live = r.Read(r.Search(true, true), savesDir);
            if (!live.FinishedFound && !live.ActiveFound && !live.TowersFound)
                throw new Exception("The game is running, but no progress was found in its memory. Load a map; if one is loaded, a game update may have changed the layout.");
            return live;
        });
    }

    public T WithGame<T>(Func<LiveReader, T> work)
    {
        Process game = pid.HasValue ? Process.GetProcessById(pid.Value) : Process.GetProcessesByName("SnowRunner").FirstOrDefault();
        if (game == null) throw new Exception("SnowRunner is not running. Start the game and load a map first.");
        string path = game.MainModule.FileName;
        if (data == null || path != exe)
        {
            exe = path;
            steam = path.IndexOf("steamapps", StringComparison.OrdinalIgnoreCase) >= 0;
            names = Names.Load(exe, Path.Combine(dataDir, "names.cache"));
            data = GameData.Load(Names.PakPath(exe));
        }
        IntPtr h = Native.OpenProcess(Native.PROCESS_QUERY_INFORMATION | Native.PROCESS_VM_READ, false, game.Id);
        if (h == IntPtr.Zero) throw new Exception("Windows refused read access to the game (error " + Marshal.GetLastWin32Error() + ").");
        try
        {
            return work(new LiveReader(new Scanner(h, threads, names), names, v => MapFiles.WhichLevel(MapFiles.Folder(exe), v)));
        }
        finally { Native.CloseHandle(h); }
    }

    bool Here(string map, string place)
    {
        if (string.IsNullOrEmpty(place)) return true;
        return new[] { GameData.Short(map), data.Map(map), data.Region(map) }.Any(x => x.IndexOf(place.Trim(), StringComparison.OrdinalIgnoreCase) >= 0);
    }

    static string At(Vehicle v) { return "x " + Math.Round(v.X) + ", z " + Math.Round(v.Z); }

    static double Distance(Vehicle a, Vehicle b) { return Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z)); }

    static string Direction(Vehicle from, Vehicle to)
    {
        double a = Math.Atan2(to.X - from.X, to.Z - from.Z) * 180 / Math.PI;     // 0 = north, 90 = east
        return new[] { "north", "northeast", "east", "southeast", "south", "southwest", "west", "northwest" }[(int)Math.Round((a + 360) / 45) % 8];
    }

    // The Steam name of whoever plays on this PC, to tell "you" from the others.
    public static string NameGiven;                       // --name
    static bool steam = true;                             // another shop's copy knows nothing of the Steam name
    public static string Me() { return NameGiven ?? (!steam ? null : Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "LastGameNameUsed", null) as string); }

    static void Find(LiveReader r, List<Vehicle> vehicles, List<Player> players)
    {
        r.FindVehicles(r.Search(true, true), vehicles, players);
        if (vehicles.Count == 0) throw new Exception("No vehicles found in the game's memory. Load a map; if one is loaded, a game update may have changed the layout.");
    }

    public string Where()
    {
        var vehicles = new List<Vehicle>();
        var players = new List<Player>();
        if (Feed != null)
        {
            bool garage = Feed.PositionsNow(vehicles, players);
            return Where(vehicles, players, garage, null);       // the map keeps the positions up to date by itself
        }
        return WithGame(r =>
        {
            Find(r, vehicles, players);
            return Where(vehicles, players, false, r);
        });
    }

    string Where(List<Vehicle> vehicles, List<Player> players, bool garage, LiveReader r)
    {
        var before = new Dictionary<string, Vehicle>();      // by name and truck: the map may have found everybody anew by then
        foreach (var p in players) if (p.In != null) before[p.Name + p.Guid] = new Vehicle { X = p.In.X, Z = p.In.Z };
        var clock = Stopwatch.StartNew();
        Thread.Sleep(1000);
        if (r != null) foreach (var p in players) { if (p.In != null) r.Update(p.In); }
        else { vehicles.Clear(); players.Clear(); garage = Feed.PositionsNow(vehicles, players); }
        double seconds = clock.Elapsed.TotalSeconds;
        string me = Me();
        var o = new StringBuilder();
        o.AppendLine("Positions in metres, x to the east, z to the north, middle of the map = 0, 0.");
        foreach (var p in players.OrderByDescending(p => p.Name == me).ThenBy(p => p.Name, StringComparer.Ordinal))
        {
            o.Append((p.Name == me ? "You (" + p.Name + ")" : "Player " + p.Name) + (p.Host ? ", host" : "") + ", " + data.Map(p.Level) + ", " + data.Vehicle(p.Type) + ": ");
            if (p.In == null) { o.AppendLine("position not found (another map, or in the garage)"); continue; }
            Vehicle was;
            if (!before.TryGetValue(p.Name + p.Guid, out was)) was = p.In;
            double speed = Distance(was, p.In) / seconds * 3.6;
            o.AppendLine(At(p.In) + ", height " + Math.Round(p.In.Y) + (speed < 1 ? ", standing" : ", " + Math.Round(speed) + " km/h towards " + Direction(was, p.In)));
        }
        if (garage) o.AppendLine("You (" + me + "): in the garage");
        else if (players.Count == 0) o.AppendLine("No player entry found: nobody is in a truck yet, or you are in the garage.");
        var from = players.Where(p => p.In != null).OrderByDescending(p => p.Name == me).ThenBy(p => p.Name, StringComparer.Ordinal).Select(p => p.In).FirstOrDefault();
        var rest = vehicles.Where(v => players.All(p => p.In != v));
        o.AppendLine("Parked vehicles, trailers and big cargo on the map: " + rest.Count() + (from == null ? "" : ", nearest first"));
        foreach (var v in from == null ? rest : rest.OrderBy(v => Distance(from, v)))
            o.AppendLine("  " + data.Vehicle(v.Type) + " [" + v.Type + "]: " + At(v) + (from == null ? "" : ", " + Math.Round(Distance(from, v)) + " m " + Direction(from, v)));
        return o.ToString();
    }

    static string Age(DateTime at)
    {
        double s = (DateTime.UtcNow - at).TotalSeconds;
        return s < 40 ? "" : "Note: the last complete reading was " + (s < 120 ? Math.Round(s) + " seconds" : Math.Round(s / 60) + " minutes") + " ago.\r\n";
    }

    public void Follow(int duration, TextWriter output)
    {
        WithGame(r =>
        {
            var vehicles = new List<Vehicle>();
            var players = new List<Player>();
            Find(r, vehicles, players);
            var all = Stopwatch.StartNew();
            var scan = Stopwatch.StartNew();
            while (all.Elapsed.TotalSeconds < duration)
            {
                // Changing vehicle or map makes new objects, so look for them again when one is gone, and now and then.
                bool lost = players.Count(p => p.In != null) == 0 || players.Any(p => p.In != null && !r.Update(p.In));
                if (lost && scan.Elapsed.TotalSeconds > 3 || scan.Elapsed.TotalSeconds > 30)
                {
                    vehicles.Clear(); players.Clear();
                    r.FindVehicles(r.Search(lost, false), vehicles, players);
                    scan.Restart();
                }
                output.WriteLine(all.Elapsed.TotalSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " s  " + string.Join("  |  ",
                    players.Select(p => p.Name + " " + (p.In == null ? "?" : p.In.X.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + ", " + p.In.Z.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture))).ToArray()));
                Thread.Sleep(250);
            }
            return 0;
        });
    }

    string Zone(string z) { return data.Text(z) ?? z; }

    string Name(string id) { TaskInfo t; return data.Tasks.TryGetValue(id, out t) && t.Title != id ? t.Title + " [" + id + "]" : id; }

    static string MapOf(string id) { Match m = Regex.Match(id, @"(?:US|RU)_\d\d_\d\d"); return m.Success ? m.Value : ""; }

    IEnumerable<string> Parts(ActiveTask t)
    {
        foreach (var c in t.Cargo)
            yield return data.Cargo(c.Type) + " " + c.Done + "/" + c.Needed + (c.Zones.Count > 0 ? " to " + string.Join(" / ", c.Zones.Select(Zone).Distinct().ToArray()) : "");
        foreach (var v in t.Visits) yield return "visit " + Zone(v.Key) + (v.Value ? " (done)" : "");
        foreach (var v in t.Trucks)
        {
            string[] p = v.Key.Split(new[] { " -> " }, StringSplitOptions.None);
            yield return "deliver vehicle " + p[0] + " to " + string.Join(", ", p[1].Split(new[] { ", " }, StringSplitOptions.None).Select(Zone).ToArray()) + (v.Value ? " (done)" : "");
        }
    }

    public bool Available(TaskInfo t, LiveState s) { return !s.Finished.Contains(t.Id) && t.Blockers.All(s.Finished.Contains); }

    // Everything that can change, one fact per line, to tell what is new since the last question.
    static HashSet<string> Facts(LiveState s)
    {
        var f = new HashSet<string>(s.Finished.Select(x => "F\t" + x));
        foreach (var l in s.Towers) foreach (var t in l.Value) if (t.Value) f.Add("T\t" + l.Key + "\t" + t.Key);
        foreach (var a in s.Active.Values)
            for (int i = 0; i < a.Cargo.Count; i++) if (a.Cargo[i].Done > 0) f.Add("C\t" + a.Id + "\t" + i + "\t" + a.Cargo[i].Type + "\t" + a.Cargo[i].Done + "/" + a.Cargo[i].Needed);
        return f;
    }

    void AddNews(StringBuilder o, LiveState s)
    {
        string file = Path.Combine(dataDir, "last-progress.txt");
        var now = Facts(s);
        HashSet<string> old = null;
        try { if (File.Exists(file)) old = new HashSet<string>(File.ReadAllLines(file).Skip(1)); } catch (IOException) { }
        if (old != null)
        {
            string when = File.ReadLines(file).First();
            if (old.Any(x => x[0] != 'C' && !now.Contains(x))) o.AppendLine("Since the last check (" + when + "): another save or game is loaded now, so nothing to compare.");
            else
            {
                var fresh = now.Where(x => !old.Contains(x)).ToList();
                o.AppendLine("New since the last check (" + when + "): " + (fresh.Count == 0 ? "nothing" : ""));
                foreach (string x in fresh)
                {
                    string[] p = x.Split('\t');
                    o.AppendLine("  " + (p[0] == "F" ? "finished: " + Name(p[1]) : p[0] == "T" ? "watchtower: " + p[2] + " on " + data.Map(p[1])
                                                    : "cargo: " + data.Cargo(p[3]) + " " + p[4] + " for " + Name(p[1])));
                }
            }
        }
        try { File.WriteAllLines(file, new[] { DateTime.Now.ToString("yyyy-MM-dd HH:mm") }.Concat(now).ToArray()); }
        catch (Exception e) { o.AppendLine("(could not remember this check: " + e.Message + ")"); }
    }

    public string Progress(string place)
    {
        DateTime at;
        var s = Read(out at);
        var o = new StringBuilder();
        o.AppendLine("SnowRunner, live from memory at " + at.ToLocalTime().ToString("HH:mm:ss") + (string.IsNullOrEmpty(place) ? "" : ", only: " + place));
        o.Append(Age(at));
        if (!s.FinishedFound) o.AppendLine("Finished tasks: none found.");
        AddNews(o, s);
        o.AppendLine();

        var maps = data.Tasks.Values.Select(t => t.Map).Concat(s.Towers.Keys.Select(GameData.Short)).Distinct().Where(m => Here(m, place)).OrderBy(m => m, StringComparer.Ordinal);
        o.AppendLine("Per map: finished/all tasks, visited/all watchtowers. Maps with nothing done are left out" + (string.IsNullOrEmpty(place) ? "." : " unless asked for."));
        foreach (string m in maps)
        {
            var all = data.Tasks.Values.Where(t => t.Map == m).ToList();
            int d = all.Count(t => s.Finished.Contains(t.Id));
            var towers = s.Towers.Where(l => GameData.Short(l.Key) == m).Select(l => l.Value).FirstOrDefault();
            int v = towers == null ? 0 : towers.Values.Count(x => x);
            if (d + v == 0 && string.IsNullOrEmpty(place)) continue;
            o.Append("  " + data.Region(m) + ", " + data.Map(m) + " (" + m + "): tasks " + d + "/" + all.Count + ", watchtowers " + (towers == null ? "unknown" : v + "/" + towers.Count));
            if (towers != null && v > 0 && v < towers.Count) o.Append(", missing: " + string.Join(", ", towers.Where(x => !x.Value).Select(x => x.Key).ToArray()));
            o.AppendLine();
        }
        o.AppendLine();
        // Side jobs of never visited maps are open from the start; they only matter when asked for.
        var visited = new HashSet<string>(s.Finished.Select(MapOf).Concat(s.Towers.Where(l => l.Value.Values.Any(x => x)).Select(l => GameData.Short(l.Key))));
        var open = s.Active.Values.Where(a => string.IsNullOrEmpty(place) ? visited.Contains(MapOf(a.Id)) && !a.Id.StartsWith("MINI_") : Here(MapOf(a.Id), place)).OrderBy(a => MapOf(a.Id)).ThenBy(a => a.Id).ToList();
        o.AppendLine("Open tasks the players have found: " + open.Count + (s.Active.Count > open.Count ? " (" + (s.Active.Count - open.Count) + " more on other maps)" : ""));
        foreach (var a in open)
        {
            var parts = Parts(a).ToList();
            TaskInfo t;
            if (parts.Count == 0 && data.Tasks.TryGetValue(a.Id, out t)) parts = t.Steps.Select(x => x.Trim()).ToList();
            o.AppendLine("  " + data.Map(MapOf(a.Id)) + ": " + Name(a.Id) + ": " + string.Join("; ", parts.ToArray()));
        }
        foreach (string n in s.Notes) o.AppendLine("Note: " + n);
        o.AppendLine("Finished in total: " + s.Finished.Count + ". Read in " + s.Seconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " s.");
        return o.ToString();
    }

    public string TaskList(string status, string place, string words, int limit)
    {
        DateTime at;
        var s = Read(out at);
        string want = (status ?? "").Trim().ToLowerInvariant();
        if (want != "" && !new[] { "available", "active", "finished", "locked" }.Contains(want)) throw new Exception("status must be available, active, finished or locked.");
        string[] w = (words ?? "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        var found = data.Tasks.Values.Where(t => Here(t.Map, place)
                        && w.All(x => (t.Id + " " + t.Title + " " + string.Join(" ", t.Steps.ToArray())).IndexOf(x, StringComparison.OrdinalIgnoreCase) >= 0))
            .Select(t => new { T = t, S = s.Finished.Contains(t.Id) ? "finished" : s.Active.ContainsKey(t.Id) ? "active" : Available(t, s) ? "available" : "locked" })
            .Where(x => want == "" || x.S == want || want == "available" && x.S == "active")
            .OrderBy(x => x.T.Map, StringComparer.Ordinal).ThenByDescending(x => x.T.Money).ToList();
        if (limit <= 0) limit = 25;
        var o = new StringBuilder();
        o.AppendLine(found.Count + " task(s)" + (found.Count > limit ? ", first " + limit + " shown" : "") + ". active = the players have found it, available = everything it needs is done, locked = needs another task first.");
        foreach (var x in found.Take(limit))
        {
            var t = x.T;
            o.AppendLine();
            o.AppendLine(t.Title + " [" + t.Id + "] " + t.Kind + ", " + data.Map(t.Map) + ", " + data.Region(t.Map) + ", " + x.S + ", reward " + t.Money + " money, " + t.Xp + " XP");
            if (x.S == "active") foreach (string p in Parts(s.Active[t.Id])) o.AppendLine("  now: " + p);
            else if (x.S != "finished") foreach (string p in t.Steps) o.AppendLine("  " + p);
            if (x.S == "locked") o.AppendLine("  first: " + string.Join("; ", t.Blockers.Where(b => !s.Finished.Contains(b)).Select(Name).ToArray()));
        }
        o.Append(Age(at));
        foreach (string n in s.Notes) o.AppendLine("Note: " + n);
        return o.ToString();
    }
}

// Model Context Protocol. Two ways to it: over stdin/stdout, one JSON-RPC message per line ("mcp" on the
// command line), and over HTTP at /mcp of the running map, one message per POST.
static class McpServer
{
    const string Tools = @"[
{""name"":""progress"",""description"":""Current SnowRunner progress, read live from the running game on this PC (also as a co-op guest): finished tasks and watchtowers per map, open tasks with delivered cargo, and what is new since the last check. Takes 5-25 seconds."",
 ""inputSchema"":{""type"":""object"",""properties"":{""place"":{""type"":""string"",""description"":""Optional region or map, in English: Kola, Imandra, RU_03_02""}}},
 ""annotations"":{""readOnlyHint"":true}},
{""name"":""tasks"",""description"":""SnowRunner tasks and contracts with rewards, steps, needed cargo and live status. Use it to suggest what to do next. Takes 5-25 seconds."",
 ""inputSchema"":{""type"":""object"",""properties"":{
  ""status"":{""type"":""string"",""enum"":[""available"",""active"",""finished"",""locked""],""description"":""available also lists active ones""},
  ""place"":{""type"":""string"",""description"":""Region or map, in English: Kola, Imandra, RU_03_02""},
  ""words"":{""type"":""string"",""description"":""Words from the title, ID, steps or cargo, in English""},
  ""limit"":{""type"":""integer"",""description"":""Default 25""}}},
 ""annotations"":{""readOnlyHint"":true}},
{""name"":""where"",""description"":""Where every SnowRunner player is right now (name, map, vehicle, position, speed) and all parked vehicles and trailers on the map with distance. Takes 3-10 seconds."",
 ""inputSchema"":{""type"":""object"",""properties"":{}},
 ""annotations"":{""readOnlyHint"":true}}]";

    static string Arg(Dictionary<string, object> a, string k) { object v; return a != null && a.TryGetValue(k, out v) && v != null ? v.ToString() : null; }

    public static int Run(Tracker tracker)
    {
        var utf8 = new UTF8Encoding(false);
        var input = new StreamReader(Console.OpenStandardInput(), utf8);
        var output = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true, NewLine = "\n" };
        Console.SetOut(Console.Error);              // stdout is for the protocol only
        for (string line; (line = input.ReadLine()) != null; )
        {
            if (line.Trim() == "") continue;
            string reply = Answer(tracker, line);
            if (reply != null) output.WriteLine(reply);
        }
        return 0;
    }

    static readonly object oneAtATime = new object();

    // null when the message wants no answer
    public static string Answer(Tracker tracker, string message)
    {
        var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        object id = null;
        var reply = new Dictionary<string, object> { { "jsonrpc", "2.0" } };
        try
        {
            var m = json.DeserializeObject(message) as Dictionary<string, object>;
            if (m == null) throw new ArgumentException("not a request");
            if (!m.TryGetValue("id", out id) || m.ContainsKey("result") || m.ContainsKey("error")) return null;     // notification, or an answer to nothing
            reply["id"] = id;
            object p;
            m.TryGetValue("params", out p);
            var args = p as Dictionary<string, object>;
            switch (Arg(m, "method"))
            {
                case "initialize":
                    reply["result"] = new Dictionary<string, object> {
                        { "protocolVersion", Arg(args, "protocolVersion") ?? "2025-06-18" },
                        { "capabilities", new Dictionary<string, object> { { "tools", new Dictionary<string, object>() } } },
                        { "serverInfo", new Dictionary<string, object> { { "name", "snowrunner" }, { "version", About.Version } } } };
                    break;
                case "ping": reply["result"] = new Dictionary<string, object>(); break;
                case "tools/list": reply["result"] = new Dictionary<string, object> { { "tools", json.DeserializeObject(Tools) } }; break;
                case "tools/call": lock (oneAtATime) reply["result"] = Call(tracker, args); break;
                default: reply["error"] = new Dictionary<string, object> { { "code", -32601 }, { "message", "unknown method" } }; break;
            }
        }
        catch (ArgumentException e)
        {
            reply["id"] = id;
            reply["error"] = new Dictionary<string, object> { { "code", -32700 }, { "message", e.Message } };
        }
        return json.Serialize(reply);
    }

    static Dictionary<string, object> Call(Tracker tracker, Dictionary<string, object> args)
    {
        string text;
        bool failed = false;
        try
        {
            object a = null;
            if (args != null) args.TryGetValue("arguments", out a);
            var x = a as Dictionary<string, object>;
            int limit;
            int.TryParse(Arg(x, "limit"), out limit);
            string tool = Arg(args, "name");
            text = tool == "progress" ? tracker.Progress(Arg(x, "place"))
                 : tool == "tasks" ? tracker.TaskList(Arg(x, "status"), Arg(x, "place"), Arg(x, "words"), limit)
                 : tool == "where" ? tracker.Where() : null;
            if (text == null) { text = "Unknown tool: " + tool; failed = true; }
        }
        catch (Exception e) { text = e.Message; failed = true; }
        return new Dictionary<string, object> { { "content", new object[] { new Dictionary<string, object> { { "type", "text" }, { "text", text } } } }, { "isError", failed } };
    }
}
