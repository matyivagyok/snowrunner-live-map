// LiveRunner, a live map for SnowRunner. This file: the read-only memory probe it is built on.
//
// Question it answers: can the co-op objective state be found in the memory of
// the local game? It never writes: the process handle is opened with
// QUERY + VM_READ only, so Windows itself refuses any write through it.
//
//   Probe check                 scan once, print what is there
//   Probe snap  <file>          scan once, save a snapshot
//   Probe diff  <a1> <a2> <b1> <b2>   two scans before, two after; only changes that
//                               were stable before and are stable after are reported
//   Probe                       opens the live map in the browser (see MapServer.cs)
//   Probe version               prints the version
//   Probe guided                walks through the four scans interactively
//   Probe state [snapshot]      lists the watchtower states and finished tasks found in memory
//                               and says which ones do not come from a save on this computer
//   --saves <dir>  compare with the saves in that folder    --data <dir>  where snapshots and
//                               the name cache go (default: next to Probe.exe)
//   Watchtowers are followed too; "tower" as the task name judges all of them.
//   --lang en|hu   language of the map's window (the page has a switch of its own)
//   --name <name>  your name in the game, if it is not the one Steam used last
//   options: --pid N   --threads N   --task "name or ID" (diff: judge that objective)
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

[assembly: System.Reflection.AssemblyTitle("LiveRunner, a live map for SnowRunner")]
[assembly: System.Reflection.AssemblyProduct("LiveRunner")]
[assembly: System.Reflection.AssemblyCopyright("MIT License, matyivagyok")]
[assembly: System.Reflection.AssemblyVersion(About.Version)]

// The only place where the version is written. Raise it together with CHANGELOG.md.
static class About { public const string Version = "1.4.0"; }

static class Native
{
    public const uint PROCESS_VM_READ = 0x0010, PROCESS_QUERY_INFORMATION = 0x0400;

    [StructLayout(LayoutKind.Sequential)]
    public struct MBI
    {
        public ulong BaseAddress, AllocationBase;
        public uint AllocationProtect, Pad1;
        public ulong RegionSize;
        public uint State, Protect, Type, Pad2;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")]
    public static extern bool GetExitCodeProcess(IntPtr h, out uint code);
    [DllImport("kernel32.dll")]
    public static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern unsafe bool ReadProcessMemory(IntPtr h, ulong addr, byte* buf, UIntPtr size, out UIntPtr read);
    [DllImport("kernel32.dll")]
    public static extern UIntPtr VirtualQueryEx(IntPtr h, ulong addr, out MBI mbi, UIntPtr len);
    [DllImport("psapi.dll", SetLastError = true)]
    public static extern unsafe bool QueryWorkingSetEx(IntPtr h, ulong* pages, uint size);      // pairs: address, flags (bit 0 = in RAM)
}

// Kind 'S' = the ID text itself, 'P' = a pointer to it, 'B' = a pointer to the table node of a tower,
// 'F' = entry of a finished-task list (Addr = the list, empty Id = the list itself, no context),
// 'L' = the same for the live table of the running game.
sealed class Hit
{
    public ulong Addr;
    public string Id;
    public char Kind;
    public byte Back;      // pointer aims this many bytes before the text (string header)
    public byte[] Ctx;     // bytes around Addr, starting at Addr - CtxBefore
}

sealed class Snapshot
{
    public const int CtxBefore = 64, CtxAfter = 128;
    public int Pid;
    public DateTime Time;
    public bool Truncated;
    public List<Hit> Hits = new List<Hit>();

    public void Save(string path)
    {
        using (var w = new BinaryWriter(new GZipStream(File.Create(path), CompressionLevel.Fastest)))
        {
            w.Write("SRPROBE1"); w.Write(Pid); w.Write(Time.Ticks); w.Write(Truncated); w.Write(Hits.Count);
            foreach (var h in Hits)
            {
                w.Write(h.Addr); w.Write(h.Id); w.Write((byte)h.Kind); w.Write(h.Back);
                w.Write(h.Ctx.Length); w.Write(h.Ctx);
            }
        }
    }

    public static Snapshot Load(string path)
    {
        using (var r = new BinaryReader(new GZipStream(File.OpenRead(path), CompressionMode.Decompress)))
        {
            if (r.ReadString() != "SRPROBE1") throw new Exception(path + " is not a probe snapshot");
            var s = new Snapshot { Pid = r.ReadInt32(), Time = new DateTime(r.ReadInt64()), Truncated = r.ReadBoolean() };
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                var h = new Hit { Addr = r.ReadUInt64(), Id = r.ReadString(), Kind = (char)r.ReadByte(), Back = r.ReadByte() };
                h.Ctx = r.ReadBytes(r.ReadInt32());
                s.Hits.Add(h);
            }
            return s;
        }
    }
}

sealed unsafe class Scanner
{
    const int Chunk = 8 << 20, Pad = 512, MaxHits = 400000;
    static readonly byte[] HeaderSizes = { 0, 8, 16, 24, 32 };

    readonly IntPtr handle;
    readonly int threads;
    readonly HashSet<string> known, towers;
    readonly Names names;
    public long BytesRead, BytesFailed;
    public int WideHits;
    readonly List<ulong> finishedNames = new List<ulong>(), mapHeads = new List<ulong>();
    static readonly byte[] FinishedName = Encoding.ASCII.GetBytes("finishedObjs\0");

    struct Piece { public ulong Start; public int Size; public ulong RegionStart, RegionEnd; public bool Private; }

    public Scanner(IntPtr handle, int threads, Names names)
    {
        this.handle = handle; this.threads = threads; known = names.Ids; towers = names.Towers; this.names = names;
    }

    List<Piece> Pieces()
    {
        var list = new List<Piece>();
        ulong addr = 0x10000;
        Native.MBI m;
        while (addr < 0x7FFFFFFF0000UL &&
               Native.VirtualQueryEx(handle, addr, out m, (UIntPtr)(uint)sizeof(Native.MBI)) != UIntPtr.Zero)
        {
            ulong end = m.BaseAddress + m.RegionSize;
            bool committed = m.State == 0x1000;
            bool blocked = (m.Protect & (0x100 | 0x200 | 0x400)) != 0; // guard, no-cache, write-combine (GPU)
            bool writable = (m.Protect & (0x04 | 0x08 | 0x40 | 0x80)) != 0;
            bool priv = m.Type == 0x20000, image = m.Type == 0x1000000;
            if (committed && !blocked && writable && (priv || image))
                for (ulong p = m.BaseAddress; p < end; p += Chunk)
                    list.Add(new Piece { Start = p, Size = (int)Math.Min((ulong)Chunk, end - p),
                                         RegionStart = m.BaseAddress, RegionEnd = end, Private = priv });
            if (end <= addr) break;
            addr = end;
        }
        return list;
    }

    delegate void Visit(byte* core, int size, ulong addr, byte* lo, byte* hi, List<Hit> output);

    List<Hit> Run(IEnumerable<Piece> work, Visit visit) { return Run(work, visit, null); }

    // "always": when given, pages that Windows has compressed or moved to the disk are left alone, except in
    // these megabytes. Reading them would bring them back into RAM at the cost of the running game.
    List<Hit> Run(IEnumerable<Piece> work, Visit visit, HashSet<ulong> always)
    {
        var queue = new Queue<Piece>(work);
        var all = new List<Hit>();
        Exception error = null;
        var workers = new List<Thread>();
        for (int t = 0; t < threads; t++)
        {
            var th = new Thread(delegate()
            {
                IntPtr mem = Marshal.AllocHGlobal(Chunk + 2 * Pad);
                try
                {
                    byte* buf = (byte*)mem;
                    var local = new List<Hit>();
                    while (true)
                    {
                        Piece p;
                        lock (queue) { if (queue.Count == 0 || error != null) break; p = queue.Dequeue(); }
                        ulong from = Math.Max(p.RegionStart, p.Start - Pad);
                        ulong to = Math.Min(p.RegionEnd, p.Start + (ulong)p.Size + Pad);
                        if (always == null) ReadBlock(from, buf, (int)(to - from));
                        else if (!ReadPresent(from, buf, (int)(to - from), always)) continue;
                        visit(buf + (p.Start - from), p.Size, p.Start, buf, buf + (to - from), local);
                    }
                    lock (all) all.AddRange(local);
                }
                catch (Exception e) { lock (queue) error = e; }
                finally { Marshal.FreeHGlobal(mem); }
            });
            th.IsBackground = true;
            th.Priority = ThreadPriority.BelowNormal;
            th.Start();
            workers.Add(th);
        }
        foreach (var w in workers) w.Join();
        if (error != null) throw error;
        return all;
    }

    // The game frees memory while we read. If the big read fails, go page-group by
    // page-group and zero only what is really gone.
    void ReadBlock(ulong addr, byte* buf, int size)
    {
        UIntPtr got;
        if (Native.ReadProcessMemory(handle, addr, buf, (UIntPtr)(uint)size, out got) && (ulong)got == (ulong)size)
        { Interlocked.Add(ref BytesRead, size); return; }
        const int Step = 64 << 10;
        for (int o = 0; o < size; )
        {
            int n = Math.Min(size - o, Step - (int)((addr + (ulong)o) % Step));
            if (Native.ReadProcessMemory(handle, addr + (ulong)o, buf + o, (UIntPtr)(uint)n, out got) && (ulong)got == (ulong)n)
                Interlocked.Add(ref BytesRead, n);
            else
            {
                for (int i = 0; i < n; i++) buf[o + i] = 0;
                Interlocked.Add(ref BytesFailed, n);
            }
            o += n;
        }
    }

    // Reads only the pages that are in RAM and leaves zeros for the others; false if there is nothing at all.
    bool ReadPresent(ulong addr, byte* buf, int size, HashSet<ulong> always)
    {
        ulong first = addr >> 12;
        int n = (int)((addr + (ulong)size - 1 >> 12) - first) + 1;
        var pages = new ulong[2 * n];
        for (int i = 0; i < n; i++) pages[2 * i] = first + (ulong)i << 12;
        fixed (ulong* p = pages)
            if (!Native.QueryWorkingSetEx(handle, p, (uint)(16 * n))) { ReadBlock(addr, buf, size); return true; }
        bool any = false;
        for (int i = 0; i < n; )
        {
            bool read = Present(pages, i, always);
            int j = i + 1;
            while (j < n && Present(pages, j, always) == read) j++;
            ulong lo = Math.Max(addr, first + (ulong)i << 12), hi = Math.Min(addr + (ulong)size, first + (ulong)j << 12);
            if (read) { ReadBlock(lo, buf + (lo - addr), (int)(hi - lo)); any = true; }
            else for (byte* q = buf + (lo - addr), e = buf + (hi - addr); q < e; q++) *q = 0;
            i = j;
        }
        return any;
    }

    static bool Present(ulong[] pages, int i, HashSet<ulong> always) { return (pages[2 * i + 1] & 1) != 0 || always.Contains(pages[2 * i] >> 20); }

    static byte[] Context(byte* at, byte* lo, byte* hi)
    {
        var c = new byte[Snapshot.CtxBefore + Snapshot.CtxAfter];
        for (int i = 0; i < c.Length; i++)
        {
            byte* q = at - Snapshot.CtxBefore + i;
            if (q >= lo && q < hi) c[i] = *q;
        }
        return c;
    }

    static bool IdChar(byte b)
    {
        return (b >= 'A' && b <= 'Z') || (b >= '0' && b <= '9') || (b >= 'a' && b <= 'z') || b == '_';
    }

    static bool Digit(byte b) { return b >= '0' && b <= '9'; }

    bool IsObjective(string s)
    {
        return known.Contains(s) || towers.Contains(s) || s.EndsWith("_OBJ") || s.EndsWith("_TSK") || s.EndsWith("_CNT");
    }

    void FindText(byte* core, int size, ulong addr, byte* lo, byte* hi, List<Hit> output)
    {
        for (int i = 0; i < size; i++)
        {
            byte* p = core + i;
            if (p + 10 >= hi) break;
            byte a = p[0];
            // Some towers have no map prefix: WATCHPOINT_HILL_EAST
            if (a == 'W' && p[1] == 'A' && p[2] == 'T' && p[3] == 'C' && p[4] == 'H' && p[5] == 'P')
            {
                if (p > lo && IdChar(p[-1])) continue;
                int w = 6;
                while (p + w < hi && w < 100 && IdChar(p[w])) w++;
                if (p + w >= hi) continue;
                string tower = new string((sbyte*)p, 0, w, Encoding.ASCII);
                if (!towers.Contains(tower)) continue;
                output.Add(new Hit { Addr = addr + (ulong)i, Id = tower, Kind = 'S', Ctx = Context(p, lo, hi) });
                i += w - 1;
                continue;
            }
            if (a == 'f' && p[1] == 'i' && p + FinishedName.Length <= hi && (p == lo || !IdChar(p[-1])))
            {
                int m = 2;
                while (m < FinishedName.Length && p[m] == FinishedName[m]) m++;
                if (m == FinishedName.Length) lock (finishedNames) finishedNames.Add(addr + (ulong)i);
                continue;
            }
            if (a != 'U' && a != 'R') continue;
            byte want = a == 'U' ? (byte)'S' : (byte)'U';
            if (p[1] == 0 && p[2] == want && p[3] == 0 && p[4] == '_' && p[5] == 0 && Digit(p[6]) && p[7] == 0)
            { Interlocked.Increment(ref WideHits); continue; }
            if (p[1] != want || p[2] != '_' || !Digit(p[3]) || !Digit(p[4]) || p[5] != '_'
                || !Digit(p[6]) || !Digit(p[7]) || p[8] != '_') continue;
            if (p > lo && IdChar(p[-1])) continue;
            int n = 9;
            while (p + n < hi && n < 100 && IdChar(p[n])) n++;
            if (p + n >= hi) continue;
            string id = new string((sbyte*)p, 0, n, Encoding.ASCII);
            if (!IsObjective(id)) continue;
            output.Add(new Hit { Addr = addr + (ulong)i, Id = id, Kind = 'S', Ctx = Context(p, lo, hi) });
            i += n - 1;
        }
    }

    public Snapshot Scan(int pid, bool nodes)
    {
        var snap = new Snapshot { Pid = pid, Time = DateTime.Now };
        var pieces = Pieces();
        var text = Run(pieces.Where(p => p.Private), FindText);
        if (text.Count > MaxHits) { snap.Truncated = true; text = text.Take(MaxHits).ToList(); }
        snap.Hits.AddRange(text);

        // Second pass: who points at those strings (or at a small header in front of them)?
        var targets = new Dictionary<ulong, KeyValuePair<string, byte>>();
        foreach (byte back in HeaderSizes)          // exact match wins over header guesses
            foreach (var h in text)
                if (!targets.ContainsKey(h.Addr - back))
                    targets.Add(h.Addr - back, new KeyValuePair<string, byte>(h.Id, back));
        FindPointers(pieces, targets, 'P', snap);
        if (nodes)
        {
            // Third pass: the tables hold pointers to nodes, not to the names.
            var node = new Dictionary<ulong, KeyValuePair<string, byte>>();
            foreach (var n in TowerNode.All(snap)) node[n.Addr] = new KeyValuePair<string, byte>(n.Id, 0);
            FindPointers(pieces, node, 'B', snap);
            foreach (ulong name in finishedNames) ReadFinished(name, snap);
            foreach (ulong head in mapHeads.Distinct()) ReadLive(head, snap);
        }
        return snap;
    }

    public bool Alive() { uint code; return Native.GetExitCodeProcess(handle, out code) && code == 259; }

    public ulong[] Words(ulong addr, int count)
    {
        var w = new ulong[count];
        UIntPtr got;
        fixed (ulong* p = w)
            return count > 0 && Native.ReadProcessMemory(handle, addr, (byte*)p, (UIntPtr)(uint)(count * 8), out got) ? w : null;
    }

    // Hash map of the game: { type, type, uint count, uint, node** buckets, uint size, uint size, uint 16, ... },
    // with TowerNode-like nodes { next node in the same bucket, uint length, uint, name or char* name, value at 32 }.
    static bool IsMapSize(uint n) { return n == 17 || n == 71 || n == 293 || n == 1181 || n == 4729; }

    // Everything the live reader needs, in one pass: objects of the script engine that look like a
    // vehicle ('V') or a player ('U'), and heads of its hash maps ('M'). LiveReader checks them.
    // The game keeps all of these in many small blocks of memory; textures and models are in big ones.
    public const int Small = 1 << 20;

    public List<Hit> FindObjects(bool smallOnly, HashSet<ulong> megabytes, HashSet<ulong> always)
    {
        var work = Pieces().Where(p => p.Private && (!smallOnly || p.RegionEnd - p.RegionStart <= Small));
        if (megabytes != null)                            // only the megabytes where something was found before
            work = work.Where(p => { for (ulong a = p.Start >> 20; a <= p.Start + (ulong)p.Size - 1 >> 20; a++) if (megabytes.Contains(a)) return true; return false; });
        return Run(work, delegate(byte* core, int size, ulong addr, byte* lo, byte* hi, List<Hit> output)
        {
            for (int i = 0; i + 8 <= size; i += 8)
            {
                ulong* q = (ulong*)(core + i);
                ulong v = q[0];
                if ((uint)v == (uint)(v >> 32))
                {
                    if (IsMapSize((uint)v) && (byte*)(q + 2) <= hi && (uint)q[1] == 16) output.Add(new Hit { Addr = addr + (ulong)i - 0x20, Kind = 'M' });
                    continue;
                }
                if (v >> 48 != 0x10) continue;
                // vehicle: q is its type name at 0x150, the position part at 0x1A8, its saved state at 0x1C0
                if ((byte*)(q - 42) >= lo && (byte*)(q + 15) <= hi && q[14] >> 48 == 0x20 && (uint)q[-42] - 1 < 10000
                    && q[-39] > 0x10000UL && q[-39] < 0x7FF000000000UL && (q[11] & 0xFFFFFFFFFFFFUL) > 0x10000UL)
                    output.Add(new Hit { Addr = addr + (ulong)i - 0x150, Kind = 'V' });
                // player: q is the name at 0x30, then map, slot, ?, level, vehicle type, "hash:...", ?, host, ?, vehicle id
                if ((byte*)(q + 11) <= hi && q[1] >> 48 == 0x10 && q[2] >> 48 == 1 && q[4] >> 48 == 1 && q[5] >> 48 == 0x10
                    && q[6] >> 48 == 0x10 && q[8] >> 48 == 2 && q[10] >> 48 == 0x10)
                    output.Add(new Hit { Addr = addr + (ulong)i - 0x30, Kind = 'U' });
            }
        }, always);
    }

    // Name -> raw value. Stops at once if the first name is not wanted; null if anything looks wrong.
    public Dictionary<string, ulong> ReadValues(ulong head, Func<string, bool> wanted)
    {
        var h = Words(head, 6);
        if (h == null || (uint)h[4] != (uint)(h[4] >> 32) || !IsMapSize((uint)h[4]) || (uint)h[5] != 16) return null;
        uint count = (uint)h[2];
        if (count == 0 || count > 10000) return null;
        var buckets = Words(h[3], (int)(uint)h[4]);
        if (buckets == null) return null;
        var map = new Dictionary<string, ulong>();
        foreach (ulong first in buckets)
            for (ulong b = first; b != 0; )
            {
                var n = Words(b, 5);
                if (n == null) return null;
                uint len = (uint)n[1];
                if (len == 0 || len > 120) return null;
                string key = ReadBytesAsText(len < 16 ? b + 16 : n[2], (int)len);
                if (key == null || map.ContainsKey(key) || map.Count == 0 && wanted != null && !wanted(key)) return null;
                map[key] = n[4];
                b = n[0];
            }
        return map.Count == count ? map : null;
    }

    public string ReadBytesAsText(ulong at, int length)
    {
        var b = new byte[length];
        UIntPtr got;
        fixed (byte* p = b)
            if (!Native.ReadProcessMemory(handle, at, p, (UIntPtr)(uint)length, out got)) return null;
        return b.Any(c => c < 32) ? null : Encoding.UTF8.GetString(b);
    }

    // Only maps of tasks that are all true; anything else ends the reading at once.
    HashSet<string> ReadTrueTasks(ulong head)
    {
        var h = Words(head, 6);
        if (h == null || (uint)h[4] != (uint)(h[4] >> 32) || !IsMapSize((uint)h[4]) || (uint)h[5] != 16) return null;
        var buckets = Words(h[3], (int)(uint)h[4]);
        if (buckets == null) return null;
        uint count = (uint)h[2];
        if (count == 0 || count > 10000) return null;
        var map = new HashSet<string>();
        foreach (ulong first in buckets)
        for (ulong b = first; b != 0; )
        {
            var n = Words(b, 5);
            if (n == null) return null;
            uint len = (uint)n[1];
            if (len == 0 || len > 120) return null;
            string key = ReadText(len < 16 ? b + 16 : n[2]);
            if (key == null || key.Length != len || (n[4] & 0xFF) != 1 || !names.Tasks.Contains(key) || !map.Add(key)) return null;
            b = n[0];
        }
        return map.Count == count ? map : null;
    }

    // The running game notes every finished task in a map task -> true, also those of a loaded
    // save and, for a co-op guest, those of the host. Saves are only updated later.
    // Other maps look the same (tasks that are still locked, for one). In a finished list the
    // tasks that had to be done first are finished too; in the others most of those are missing.
    void ReadLive(ulong head, Snapshot snap)
    {
        var done = ReadTrueTasks(head);
        if (done == null) return;
        if (!names.LooksFinished(done)) return;
        snap.Hits.Add(new Hit { Addr = head, Id = "", Kind = 'L', Ctx = new byte[0] });
        foreach (string id in done) snap.Hits.Add(new Hit { Addr = head, Id = id, Kind = 'L', Ctx = new byte[0] });
    }

    // Zero-terminated name of at most 126 letters, digits and _; null if it is anything else.
    string ReadText(ulong at)
    {
        byte* text = stackalloc byte[128];
        for (int len = 0; len < 127; len++)
        {
            UIntPtr got;
            // names can end right before unreadable memory, so fetch them in aligned steps
            if ((len == 0 || (at + (ulong)len) % 16 == 0) &&
                !Native.ReadProcessMemory(handle, at + (ulong)len, text + len,
                    (UIntPtr)Math.Min(16 - (uint)((at + (ulong)len) % 16), (uint)(128 - len)), out got)) return null;
            if (text[len] == 0) return len == 0 ? null : new string((sbyte*)text, 0, len, Encoding.ASCII);
            if (!IdChar(text[len])) return null;
        }
        return null;
    }

    // A state object keeps its fields as { value, ?, name }, so the list hangs 16 bytes before
    // its name: list { type 1, refs, capacity, count, items }, item { type 2, refs, char* text }.
    void ReadFinished(ulong name, Snapshot snap)
    {
        var field = Words(name - 16, 1);
        var list = field == null ? null : Words(field[0], 5);
        if (list == null || (uint)list[0] != 1 || list[2] > 65536 || list[3] > list[2]) return;
        var found = new List<Hit> { new Hit { Addr = field[0], Id = "", Kind = 'F', Ctx = new byte[0] } };
        int n = (int)list[3];
        var items = n == 0 ? new ulong[0] : Words(list[4], n);
        if (items == null) return;
        foreach (ulong item in items)
        {
            var v = Words(item, 3);
            if (v == null || (uint)v[0] != 2) return;      // half-read or freed list: better none than a wrong one
            string id = ReadText(v[2]);
            if (id == null) return;
            found.Add(new Hit { Addr = field[0], Id = id, Kind = 'F', Ctx = new byte[0] });
        }
        snap.Hits.AddRange(found);
    }

    void FindPointers(List<Piece> pieces, Dictionary<ulong, KeyValuePair<string, byte>> targets, char kind, Snapshot snap)
    {
        if (targets.Count == 0) return;
        const int Bits = 24;
        var filter = new uint[1 << (Bits - 5)];
        foreach (ulong t in targets.Keys)
        { uint k = (uint)(t >> 3) & ((1u << Bits) - 1); filter[k >> 5] |= 1u << (int)(k & 31); }

        int found = 0;
        bool heads = kind == 'B';
        var ptrs = Run(pieces, delegate(byte* core, int size, ulong addr, byte* lo, byte* hi, List<Hit> output)
        {
            fixed (uint* f = filter)
            {
                ulong* q = (ulong*)core;
                int n = size / 8;
                for (int i = 0; i < n; i++)
                {
                    ulong v = q[i];
                    if (heads && (uint)v == (uint)(v >> 32) && IsMapSize((uint)v) && (byte*)(q + i + 2) <= hi && (uint)q[i + 1] == 16)
                    { lock (mapHeads) mapHeads.Add(addr + (ulong)i * 8 - 0x20); continue; }
                    if (v - 0x10000UL > 0x7FFFFFFF0000UL) continue;
                    uint k = (uint)(v >> 3) & ((1u << Bits) - 1);
                    if ((f[k >> 5] & (1u << (int)(k & 31))) == 0) continue;
                    KeyValuePair<string, byte> t;
                    if (!targets.TryGetValue(v, out t)) continue;
                    if (Interlocked.Increment(ref found) > MaxHits) return;
                    output.Add(new Hit { Addr = addr + (ulong)i * 8, Id = t.Key, Kind = kind, Back = t.Value,
                                         Ctx = Context((byte*)(q + i), lo, hi) });
                }
            }
        });
        if (found > MaxHits) snap.Truncated = true;
        snap.Hits.AddRange(ptrs);
    }
}

// One entry of a tower table: { next node in the same bucket, uint length, uint 1, char[16] name, bool visited },
// or for names of 16+ characters { next, uint length, uint ?, char* name, uint length+1, uint ?, bool visited }.
sealed class TowerNode
{
    public ulong Addr, Next;
    public string Id;
    public bool Visited;

    public static IEnumerable<TowerNode> All(Snapshot s)
    {
        const int At = Snapshot.CtxBefore;
        foreach (var h in s.Hits)
        {
            int n = h.Id.Length;
            if (h.Kind != 'S' && h.Kind != 'P') continue;
            if (h.Ctx[At + 16] > 1 || BitConverter.ToUInt32(h.Ctx, At - 8) != n) continue;
            bool fits = h.Kind == 'S' ? n < 16 && BitConverter.ToUInt32(h.Ctx, At - 4) == 1
                                      : h.Kind == 'P' && h.Back == 0 && n >= 16 && BitConverter.ToUInt32(h.Ctx, At + 8) == n + 1;
            if (fits) yield return new TowerNode { Addr = h.Addr - 16, Next = BitConverter.ToUInt64(h.Ctx, At - 16), Id = h.Id, Visited = h.Ctx[At + 16] == 1 };
        }
    }
}

// Objective IDs and English names, read from the installed game's own archive.
sealed class Names
{
    public readonly HashSet<string> Ids = new HashSet<string>();
    public readonly HashSet<string> Towers = new HashSet<string>();
    public readonly HashSet<string> Tasks = new HashSet<string>();                             // contracts, tasks, contests
    public readonly Dictionary<string, string[]> Blockers = new Dictionary<string, string[]>(); // task -> what must be done first
    public readonly Dictionary<string, string> Title = new Dictionary<string, string>();

    // In a finished list, the tasks that had to be done first are there too.
    public bool LooksFinished(ICollection<string> done)
    {
        var all = new HashSet<string>(done);
        int gated = 0, broken = 0;
        foreach (string id in all)
        {
            string[] first;
            if (!Blockers.TryGetValue(id, out first)) continue;
            gated++;
            if (!first.All(all.Contains)) broken++;
        }
        return broken * 10 <= gated && all.All(Tasks.Contains);
    }

    const string CacheTag = "SRNAMES2";

    // Reading the archive takes seconds, so its names are kept in a small text file until
    // the archive changes. Without a running game the last file is used as it is.
    public static Names Load(string exePath, string cache)
    {
        string stamp = null;
        if (exePath != null)
        {
            var pak = new FileInfo(PakPath(exePath));
            if (!pak.Exists) return new Names();
            stamp = CacheTag + "|" + pak.FullName + "|" + pak.Length + "|" + pak.LastWriteTimeUtc.Ticks;
        }
        try
        {
            if (File.Exists(cache))
            {
                string[] lines = File.ReadAllLines(cache);
                if (lines.Length > 2 && lines[lines.Length - 1] == "end" && (stamp == null ? lines[0].StartsWith(CacheTag + "|") : lines[0] == stamp))
                {
                    var c = new Names();
                    foreach (string l in lines)
                    {
                        string[] f = l.Split('\t');
                        if (f[0] == "I") c.Ids.Add(f[1]);
                        else if (f[0] == "T") c.Towers.Add(f[1]);
                        else if (f[0] == "K") c.Tasks.Add(f[1]);
                        else if (f[0] == "B") c.Blockers[f[1]] = f[2].Split(',');
                        else if (f[0] == "N") c.Title[f[1]] = f[2];
                    }
                    return c;
                }
            }
        }
        catch (Exception) { }                               // damaged cache: read the archive again
        if (exePath == null) return new Names();
        var n = FromArchive(exePath);
        if (n.Ids.Count + n.Towers.Count == 0) return n;    // failed read must not be remembered
        try
        {
            File.WriteAllLines(cache, new[] { stamp }.Concat(n.Ids.Select(x => "I\t" + x)).Concat(n.Towers.Select(x => "T\t" + x))
                .Concat(n.Tasks.Select(x => "K\t" + x)).Concat(n.Blockers.Select(x => "B\t" + x.Key + "\t" + string.Join(",", x.Value)))
                .Concat(n.Title.Select(x => "N\t" + x.Key + "\t" + x.Value.Replace('\t', ' '))).Concat(new[] { "end" }).ToArray());
        }
        catch (Exception e) { Console.WriteLine("note: could not save the name cache (" + e.Message + ")"); }
        return n;
    }

    public static string PakPath(string exePath)
    {
        return Path.GetFullPath(Path.Combine(Path.GetDirectoryName(exePath), @"..\..\preload\paks\client\initial.pak"));
    }

    static Names FromArchive(string exePath)
    {
        var n = new Names();
        try
        {
            string pak = PakPath(exePath);
            using (var z = new ZipArchive(new FileStream(pak, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)))
                foreach (var e in z.Entries)
                {
                    if (e.FullName.EndsWith("strings_english.str"))
                        using (var r = new StreamReader(e.Open(), Encoding.Unicode))
                            foreach (Match m in Regex.Matches(r.ReadToEnd(), @"(?m)^\s*((?:US|RU)_\d\d_\d\d_\S+)\s+""(.*)""\s*$"))
                                n.Title[m.Groups[1].Value] = m.Groups[2].Value;
                    if (e.FullName == "initial.cache_block")
                        using (var r = new StreamReader(e.Open(), Encoding.GetEncoding(28591)))
                        {
                            string all = r.ReadToEnd();
                            foreach (Match m in Regex.Matches(all, @"\n   ((?:US|RU)_\d\d_\d\d_\w+)   =   \{"))
                                n.Ids.Add(m.Groups[1].Value);
                            foreach (Match m in Regex.Matches(all, @"\n   (\w+)   =   \{\r?\n((?:      .*\n|\s*\n)*?)   \}"))
                            {
                                string body = m.Groups[2].Value;
                                if (Regex.IsMatch(body, @"(?m)^      __type   =   ""(?:ZoneSettings|Ui\w*|SteeringWheel\w*)""")) continue;
                                n.Tasks.Add(m.Groups[1].Value);
                                Match b = Regex.Match(body, @"(?m)^      blockerObjectives   =   \[([^\]]*)\]");
                                string[] first = Regex.Matches(b.Groups[1].Value, @"""(\w+)""").Cast<Match>().Select(x => x.Groups[1].Value).ToArray();
                                if (first.Length > 0) n.Blockers[m.Groups[1].Value] = first;
                            }
                            // A tower is any zone that carries this property: NAME = { props = { ... ZonePropertyWatchpoint = {
                            string zone = "";
                            foreach (Match m in Regex.Matches(all, @"(\w+)\s*=\s*\{\s*props\s*=\s*\{|\bZonePropertyWatchpoint\s*=\s*\{"))
                                if (m.Groups[1].Success) zone = m.Groups[1].Value;
                                else if (zone.Length > 10 || zone.StartsWith("US_") || zone.StartsWith("RU_")) n.Towers.Add(zone);
                            // A few towers get the property indirectly; their names still give them away.
                            foreach (Match m in Regex.Matches(all, @"\b(?:US|RU)_\d\d_\d\d_(?:BIG_)?WATCH(?:TOWER|POINT)(?:_\d+)?\b"))
                                n.Towers.Add(m.Value);
                        }
                }
        }
        catch (Exception e) { Console.WriteLine("note: objective names unavailable (" + e.Message + ")"); }
        return n;
    }

    static bool MeansTower(string task)
    {
        string s = task.ToLowerInvariant();
        return s == "tower" || s == "watchtower" || s == "torony" || s == "kilátó";
    }

    // Accepts an objective ID, (part of) its English name, or "tower" for every watchtower.
    public HashSet<string> Match(string task)
    {
        var r = new HashSet<string>();
        if (string.IsNullOrEmpty(task)) return r;
        if (MeansTower(task)) return new HashSet<string>(Towers);
        foreach (string id in Ids.Concat(Towers).Concat(Title.Keys))
        {
            string t;
            if (id.Equals(task, StringComparison.OrdinalIgnoreCase)
                || (Title.TryGetValue(id, out t) && t.Length < 60 && t.IndexOf(task, StringComparison.OrdinalIgnoreCase) >= 0))
                r.Add(id);
        }
        return r;
    }

    public string Show(string id)
    {
        string t;
        if (Towers.Contains(id)) return id + " [watchtower]";
        return Title.TryGetValue(id, out t) && t.Length < 60 ? id + " (" + t + ")" : id;
    }
}

static class Differ
{
    sealed class Score
    {
        public string Id;
        public int NewText, GoneText, NewPtr, GonePtr, Flips, Flags, Noise;
        public List<string> Notes = new List<string>();
        public int Signal { get { return NewText + GoneText + NewPtr + GonePtr + Flips; } }
    }

    // Addresses fit in 47 bits, so the kind can share the key.
    static Dictionary<ulong, Hit> Index(Snapshot s)
    {
        var d = new Dictionary<ulong, Hit>(s.Hits.Count);
        foreach (var h in s.Hits) d[(h.Addr << 1) | (h.Kind == 'S' ? 1UL : 0UL)] = h;
        return d;
    }

    static Hit Find(Dictionary<ulong, Hit> index, ulong key, string id)
    {
        Hit h;
        return index.TryGetValue(key, out h) && h.Id == id ? h : null;
    }

    // Offsets that held one value before and hold another one after.
    static List<int> Changed(byte[] a1, byte[] a2, byte[] b1, byte[] b2)
    {
        var r = new List<int>();
        for (int i = 0; i < b1.Length; i++)
            if (a1[i] == a2[i] && b1[i] == b2[i] && a2[i] != b1[i]) r.Add(i);
        return r;
    }

    // Flags, states and counters are small numbers. Anything else is an unrelated
    // neighbour in the heap: pointers, floats, recycled blocks.
    static bool LooksLikeState(List<int> at, byte[] before, byte[] after)
    {
        return at.Count > 0 && at.Count <= 4 && at.All(i => before[i] <= 32 && after[i] <= 32);
    }

    public static int Report(Snapshot a1, Snapshot a2, Snapshot b1, Snapshot b2, Names names, string task)
    {
        var all = new[] { a1, a2, b1, b2 };
        if (all.Any(s => s.Pid != a1.Pid))
        { Console.WriteLine("ERROR: snapshots come from different game runs; take all four without restarting."); return 2; }
        if (all.Any(s => s.Truncated))
            Console.WriteLine("WARNING: a snapshot hit the size limit, results are incomplete.");

        var i1 = Index(a1); var i2 = Index(a2); var j1 = Index(b1); var j2 = Index(b2);
        var scores = new Dictionary<string, Score>();
        Func<string, Score> get = id =>
        {
            Score s;
            if (!scores.TryGetValue(id, out s)) scores[id] = s = new Score { Id = id };
            return s;
        };

        foreach (var kv in i1) if (Find(i2, kv.Key, kv.Value.Id) == null) get(kv.Value.Id).Noise++;
        foreach (var kv in i2) if (Find(i1, kv.Key, kv.Value.Id) == null) get(kv.Value.Id).Noise++;
        foreach (var kv in j1)
        {
            Hit h = kv.Value, h1 = Find(i1, kv.Key, h.Id), h2 = Find(i2, kv.Key, h.Id), later = Find(j2, kv.Key, h.Id);
            if (later == null) continue;
            if (h1 == null && h2 == null)
            {
                var s = get(h.Id);
                if (h.Kind == 'S') s.NewText++; else s.NewPtr++;
                if (s.Notes.Count < 6) s.Notes.Add((h.Kind == 'S' ? "new text    " : "new pointer ") + "at " + h.Addr.ToString("X"));
            }
            else if (h1 != null && h2 != null)
            {
                var c = Changed(h1.Ctx, h2.Ctx, h.Ctx, later.Ctx);
                if (!LooksLikeState(c, h2.Ctx, h.Ctx)) continue;
                var s = get(h.Id);
                s.Flips++;
                if (c.Count == 1 && h2.Ctx[c[0]] == 0 && h.Ctx[c[0]] == 1) s.Flags++;   // false -> true
                if (s.Notes.Count < 6)
                    s.Notes.Add("changed     at " + h.Addr.ToString("X") + "  " + string.Join(", ", c.Select(i =>
                        string.Format("{0:+0;-0;+0}: {1}->{2}", i - Snapshot.CtxBefore, h2.Ctx[i], h.Ctx[i])).ToArray()));
            }
        }
        foreach (var kv in i2)
        {
            string id = kv.Value.Id;
            if (Find(i1, kv.Key, id) != null && Find(j1, kv.Key, id) == null && Find(j2, kv.Key, id) == null)
            { if (kv.Value.Kind == 'S') get(id).GoneText++; else get(id).GonePtr++; }
        }

        var ranked = scores.Values.Where(s => s.Signal > 0)
            .OrderByDescending(s => s.Flags > 0).ThenByDescending(s => s.Signal / (1.0 + s.Noise)).ThenByDescending(s => s.Signal).ToList();
        Console.WriteLine();
        Console.WriteLine("Objectives whose memory changed after the 'before' scans: {0} (noise: {1} objectives moved on their own)",
            ranked.Count, scores.Values.Count(s => s.Noise > 0));
        var wanted = names.Match(task);
        var hits = ranked.Where(s => wanted.Contains(s.Id)).ToList();
        foreach (var s in (wanted.Count > 0 ? hits : ranked).Take(15))
        {
            Console.WriteLine();
            Console.WriteLine("#" + (ranked.IndexOf(s) + 1) + " " + names.Show(s.Id));
            Console.WriteLine("   text +{0}/-{1}   pointers +{2}/-{3}   byte changes {4} (false->true: {5})   noise {6}",
                s.NewText, s.GoneText, s.NewPtr, s.GonePtr, s.Flips, s.Flags, s.Noise);
            foreach (var n in s.Notes) Console.WriteLine("      " + n);
        }
        Console.WriteLine();
        if (!string.IsNullOrEmpty(task) && wanted.Count == 0)
            Console.WriteLine("No objective is called '" + task + "'; showing the general ranking.");
        bool towers = wanted.Count > 1 && names.Towers.IsSupersetOf(wanted);
        int flags = hits.Count(s => s.Flags > 0);
        if (towers && flags > 3)
            Console.WriteLine("VERDICT: {0} watchtowers switched at once, so a map was probably loading. Repeat while staying on one map.", flags);
        else if (towers && flags > 0)
            Console.WriteLine("VERDICT: {0} watchtower(s) switched false->true. PROMISING if it is the one you visited; repeat with a second tower to confirm.", flags);
        else if (towers && hits.Count > 0)
            Console.WriteLine("VERDICT: nothing switched in place. The game rebuilds its tower table on every visit, so use 'Probe state' for towers.");
        else if (wanted.Count > 0 && hits.Count > 0)
            Console.WriteLine("VERDICT: PROMISING, not proof. Your task changed, but so did {0} others, and the active map moves by itself. Repeat with a second task: the same kind of change must show up again.", ranked.Count - hits.Count);
        else if (wanted.Count > 0)
            Console.WriteLine("VERDICT: no trace of '" + task + "' in this run. If a second task gives the same, this method does not work.");
        else if (ranked.Count == 0) Console.WriteLine("VERDICT: nothing changed in this run.");
        else if (ranked.Count <= 40) Console.WriteLine("VERDICT: few enough to be useful. Is the objective you just handed in near the top?");
        else Console.WriteLine("VERDICT: too much moved at once (map change or loading?). Repeat while staying on one map.");
        return 0;
    }
}

// The game keeps watchtower states as one small table per map: a run of pointers to
// TowerNodes. Every save slot has a loaded copy of each table. The game rebuilds a table
// on every change, so addresses are useless but the layout is not.
static class State
{
    sealed class Copy
    {
        public ulong Addr;
        public string Level;
        public SortedDictionary<string, bool> Towers = new SortedDictionary<string, bool>(StringComparer.Ordinal);
        public string Done { get { return string.Join(", ", Towers.Where(t => t.Value).Select(t => t.Key).ToArray()); } }
    }

    static List<string> SaveFiles(string dir)
    {
        var files = new List<string>();
        if (dir != null) files.AddRange(Directory.GetFiles(dir, "CompleteSave*.cfg"));
        else
        {
            string steam = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string;
            string users = steam == null ? null : Path.Combine(steam, "userdata");
            if (users != null && Directory.Exists(users))
                foreach (string u in Directory.GetDirectories(users))
                {
                    string remote = Path.Combine(u, @"1465360\remote");
                    if (Directory.Exists(remote)) files.AddRange(Directory.GetFiles(remote, "CompleteSave*.cfg"));
                }
            // Copies of the game from other shops keep them here. With Steam these would only be old leftovers.
            string own = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), @"My Games\SnowRunner\base\storage");
            if (files.Count == 0 && Directory.Exists(own))
                foreach (string u in Directory.GetDirectories(own))
                    if (!u.EndsWith("backupSlots")) files.AddRange(Directory.GetFiles(u, "CompleteSave*.cfg"));
        }
        return files;
    }

    // save file name -> map -> tower -> visited
    public static Dictionary<string, Dictionary<string, SortedDictionary<string, bool>>> ReadSaves(string dir, Dictionary<string, HashSet<string>> finished)
    {
        var files = SaveFiles(dir);
        string stamp = string.Join("|", files.Select(f => f + File.GetLastWriteTimeUtc(f).Ticks).ToArray());
        lock (Kept)
        {
            if (keptStamp != stamp) { Kept.Clear(); keptFinished.Clear(); foreach (var x in ParseSaves(files, keptFinished)) Kept[x.Key] = x.Value; keptStamp = stamp; }
            foreach (var x in keptFinished) finished[x.Key] = x.Value;
            return new Dictionary<string, Dictionary<string, SortedDictionary<string, bool>>>(Kept);
        }
    }

    // Reading the saves takes longer than looking into the game, so the result is kept until one changes.
    static string keptStamp;
    static readonly Dictionary<string, Dictionary<string, SortedDictionary<string, bool>>> Kept = new Dictionary<string, Dictionary<string, SortedDictionary<string, bool>>>();
    static readonly Dictionary<string, HashSet<string>> keptFinished = new Dictionary<string, HashSet<string>>();

    static Dictionary<string, Dictionary<string, SortedDictionary<string, bool>>> ParseSaves(List<string> files, Dictionary<string, HashSet<string>> finished)
    {
        var saves = new Dictionary<string, Dictionary<string, SortedDictionary<string, bool>>>();
        foreach (string f in files)
        {
            string json;
            using (var r = new StreamReader(new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))) json = r.ReadToEnd();
            var levels = new Dictionary<string, SortedDictionary<string, bool>>();
            Match all = Regex.Match(json, @"""watchPointsData"":\{""data"":\{((?:""level_\w+"":\{[^{}]*\},?)*)");
            foreach (Match m in Regex.Matches(all.Groups[1].Value, @"""(level_\w+)"":\{([^{}]*)\}"))
            {
                var t = new SortedDictionary<string, bool>(StringComparer.Ordinal);
                foreach (Match k in Regex.Matches(m.Groups[2].Value, @"""(\w+)"":(true|false)")) t[k.Groups[1].Value] = k.Groups[2].Value == "true";
                levels[m.Groups[1].Value] = t;
            }
            if (levels.Count == 0) continue;
            string name = Path.GetFileNameWithoutExtension(f);
            if (saves.ContainsKey(name)) name += " (" + f + ")";
            saves[name] = levels;
            Match done = Regex.Match(json, @"""finishedObjs"":\[([^\]]*)\]");
            if (done.Success) finished[name] = new HashSet<string>(Regex.Matches(done.Groups[1].Value, @"""(\w+)""").Cast<Match>().Select(m => m.Groups[1].Value));
        }
        return saves;
    }

    public static List<Dictionary<string, Dictionary<string, int>>> ReadUpgrades(string dir)
    {
        string stamp = string.Join("|", SaveFiles(dir).Select(f => f + File.GetLastWriteTimeUtc(f).Ticks).ToArray());
        lock (Kept) if (upgradeStamp == stamp) return keptUpgrades;
        var all = ParseUpgrades(dir);
        lock (Kept) { upgradeStamp = stamp; keptUpgrades = all; }
        return all;
    }

    static string upgradeStamp, ownedStamp;
    static List<Dictionary<string, Dictionary<string, int>>> keptUpgrades;
    static List<string> keptOwned;

    static List<Dictionary<string, Dictionary<string, int>>> ParseUpgrades(string dir)
    {
        var all = new List<Dictionary<string, Dictionary<string, int>>>();
        foreach (string f in SaveFiles(dir))
        {
            string json;
            using (var r = new StreamReader(new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))) json = r.ReadToEnd();
            Match m = Regex.Match(json, @"""upgradesGiverData"":\{((?:""\w+"":\{[^{}]*\},?)*)");
            var levels = new Dictionary<string, Dictionary<string, int>>();
            foreach (Match l in Regex.Matches(m.Groups[1].Value, @"""(\w+)"":\{([^{}]*)\}"))
                if (l.Groups[2].Value != "")
                    levels[l.Groups[1].Value] = Regex.Matches(l.Groups[2].Value, @"""(\w+)"":(\d+)").Cast<Match>().ToDictionary(x => x.Groups[1].Value, x => int.Parse(x.Groups[2].Value));
            if (levels.Count > 0) all.Add(levels);
        }
        return all;
    }

    // Trucks in the save that fits the running game: the one with the most finished tasks that are all finished there too.
    public static List<string> OwnedTrucks(string dir, HashSet<string> finished)
    {
        string stamp = finished.Count + "|" + string.Join("|", SaveFiles(dir).Select(f => f + File.GetLastWriteTimeUtc(f).Ticks).ToArray());
        lock (Kept) if (ownedStamp == stamp) return keptOwned;
        var owned = ParseOwned(dir, finished);
        lock (Kept) { ownedStamp = stamp; keptOwned = owned; }
        return owned;
    }

    static List<string> ParseOwned(string dir, HashSet<string> finished)
    {
        var best = new List<string>();
        int most = -1;
        foreach (string f in SaveFiles(dir))
        {
            string json;
            using (var r = new StreamReader(new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))) json = r.ReadToEnd();
            var done = Regex.Matches(Regex.Match(json, @"""finishedObjs"":\[([^\]]*)\]").Groups[1].Value, @"""(\w+)""").Cast<Match>().Select(m => m.Groups[1].Value).ToList();
            if (done.Count <= most || !done.All(finished.Contains)) continue;
            most = done.Count;
            best = Regex.Matches(json, @"""ownedTrucks"":\{([^{}]*)\}").Cast<Match>()          // it is there twice, once empty
                .SelectMany(o => Regex.Matches(o.Groups[1].Value, @"""([^""]+)"":([1-9]\d*)").Cast<Match>()).Select(m => m.Groups[1].Value).Distinct().ToList();
        }
        return best;
    }

    static List<Copy> Find(Snapshot s, Dictionary<string, string> levelOf)
    {
        var nodes = new Dictionary<ulong, TowerNode>();
        foreach (var n in TowerNode.All(s)) nodes[n.Addr] = n;
        var copies = new List<Copy>();
        // Tables of different maps can sit side by side, so follow each map on its own.
        var mapsOf = new Dictionary<string, string>();
        foreach (var l in levelOf)
            foreach (string tower in l.Key.Split('|'))
                mapsOf[tower] = mapsOf.ContainsKey(tower) ? mapsOf[tower] + "|" + l.Value : l.Value;
        var open = new Dictionary<string, Copy>();
        var last = new Dictionary<string, ulong>();
        Action<string> close = map =>
        {
            Copy c; string level;
            if (!open.TryGetValue(map, out c)) return;
            if (levelOf.TryGetValue(string.Join("|", c.Towers.Keys.ToArray()), out level)) { c.Level = level; copies.Add(c); }
            open.Remove(map);
        };
        // Snapshots without a third pass still have the short names: P with Back 16.
        bool third = s.Hits.Any(h => h.Kind == 'B');
        foreach (var p in s.Hits.Where(h => third ? h.Kind == 'B' : h.Kind == 'P' && h.Back == 16).OrderBy(h => h.Addr))
        {
            TowerNode t; string map;
            if (!mapsOf.TryGetValue(p.Id, out map) || !nodes.TryGetValue(BitConverter.ToUInt64(p.Ctx, Snapshot.CtxBefore), out t)) continue;
            Copy cur;
            if (open.TryGetValue(map, out cur) && (p.Addr - last[map] > 0x100 || cur.Towers.ContainsKey(t.Id))) { close(map); cur = null; }
            if (cur == null) open[map] = cur = new Copy { Addr = p.Addr };
            // Names that fall into the same bucket hang on each other instead of the table.
            for (int i = 0; t != null && i < 32 && !cur.Towers.ContainsKey(t.Id); i++)
            {
                cur.Towers[t.Id] = t.Visited;
                if (!nodes.TryGetValue(t.Next, out t)) t = null;
            }
            last[map] = p.Addr;
        }
        foreach (string map in open.Keys.ToList()) close(map);
        return copies;
    }

    public static bool Same(SortedDictionary<string, bool> a, SortedDictionary<string, bool> b)
    {
        return a.Count == b.Count && a.All(x => { bool v; return b.TryGetValue(x.Key, out v) && v == x.Value; });
    }

    // Returns how many lists differ from every save.
    static int ReportFinished(Snapshot s, Dictionary<string, HashSet<string>> saves, Names names)
    {
        Func<char, List<HashSet<string>>> read = kind => s.Hits.Where(h => h.Kind == kind).GroupBy(h => h.Addr)
                     .Select(g => new HashSet<string>(g.Where(h => h.Id != "").Select(h => h.Id))).ToList();
        var lists = read('F');
        // Many small maps pass as a finished list, so only the biggest one counts, and a very
        // small one only if a save confirms it.
        var live = read('L').OrderByDescending(l => l.Count).ToList();
        bool unsure = false;
        if (live.Count > 0)
        {
            var best = live[0].Count >= 5 ? live[0] : live.FirstOrDefault(l => saves.Values.Any(v => v.SetEquals(l)));
            unsure = best == null;
            live = best == null ? new List<HashSet<string>>() : new List<HashSet<string>> { best };
        }
        Console.WriteLine();
        Console.WriteLine("Finished-task lists in memory: {0}", lists.Count);
        foreach (var save in saves)
            Console.WriteLine("   {0}: {1} finished, {2}", save.Key, save.Value.Count,
                lists.Any(l => l.SetEquals(save.Value)) ? "same list found in memory" : "no equal list in memory");
        if (unsure) Console.WriteLine("   running game: fewer than 5 finished tasks, too few to recognise the list");
        else if (live.Count == 0) Console.WriteLine("   running game: no live table (nothing finished yet, or no map loaded)");
        foreach (var l in live)
            Console.WriteLine("   running game: {0} finished, {1}", l.Count,
                saves.Any(v => v.Value.SetEquals(l)) ? "same as " + saves.First(v => v.Value.SetEquals(l)).Key : "differs from every save, see below");
        var foreign = new List<HashSet<string>>();
        foreach (var l in live.Concat(lists))
            if (!saves.Values.Any(v => v.SetEquals(l)) && !foreign.Any(f => f.SetEquals(l))) foreign.Add(l);
        foreach (var l in foreign)
        {
            // Usually a save plus what was finished since: then only the new ones matter.
            var basis = saves.Where(v => v.Value.Count > 0 && v.Value.IsSubsetOf(l)).OrderByDescending(v => v.Value.Count).FirstOrDefault();
            var show = basis.Key == null ? l : new HashSet<string>(l.Except(basis.Value));
            Console.WriteLine();
            Console.WriteLine("   NOT IN YOUR SAVES  {0} finished tasks{1}", l.Count, basis.Key == null ? ":" : ", " + basis.Key + " plus " + show.Count + ":");
            foreach (string id in show.OrderBy(x => x, StringComparer.Ordinal)) Console.WriteLine("      " + names.Show(id));
        }
        return foreign.Count;
    }

    public static int Report(Snapshot s, string dir, Names names)
    {
        var finished = new Dictionary<string, HashSet<string>>();
        var saves = ReadSaves(dir, finished);
        if (saves.Count == 0) { Console.WriteLine("ERROR: no SnowRunner save found, nothing to compare with."); return 2; }
        // Maps are told apart by their set of tower names; sets used by two maps are skipped.
        var levelOf = new Dictionary<string, string>();
        var ambiguous = new HashSet<string>();
        foreach (var save in saves.Values)
            foreach (var l in save)
            {
                string key = string.Join("|", l.Value.Keys.ToArray()), old;
                if (levelOf.TryGetValue(key, out old) && old != l.Key) ambiguous.Add(key);
                levelOf[key] = l.Key;
            }
        foreach (string key in ambiguous) levelOf.Remove(key);

        var copies = Find(s, levelOf);
        Console.WriteLine();
        Console.WriteLine("Watchtower tables in memory: {0}, covering {1} of {2} maps", copies.Count,
            copies.Select(c => c.Level).Distinct().Count(), saves.Values.SelectMany(x => x.Keys).Distinct().Count());
        var missing = saves.Values.SelectMany(x => x.Keys).Distinct().Except(copies.Select(c => c.Level)).OrderBy(x => x).ToArray();
        if (missing.Length > 0 && missing.Length < 15) Console.WriteLine("   not readable: " + string.Join(", ", missing));
        foreach (var save in saves)
            Console.WriteLine("   {0}: {1} maps in memory equal this save", save.Key,
                copies.Where(c => save.Value.ContainsKey(c.Level) && Same(c.Towers, save.Value[c.Level])).Select(c => c.Level).Distinct().Count());
        var foreign = copies.Where(c => !saves.Values.Any(v => v.ContainsKey(c.Level) && Same(c.Towers, v[c.Level])))
                            .GroupBy(c => c.Level + "|" + c.Done).Select(g => g.First())
                            .OrderBy(c => c.Level, StringComparer.Ordinal).ToList();
        Console.WriteLine();
        foreach (var c in foreign)
            Console.WriteLine("   NOT IN YOUR SAVES  {0}: {1}/{2} visited [{3}]  at {4:X}", c.Level, c.Towers.Count(t => t.Value), c.Towers.Count, c.Done, c.Addr);
        int lists = ReportFinished(s, finished, names);
        Console.WriteLine();
        if (copies.Count == 0 && !s.Hits.Any(h => h.Kind == 'F' || h.Kind == 'L')) Console.WriteLine("VERDICT: no watchtower table and no finished-task list found. Is a map loaded?");
        else if (foreign.Count + lists == 0) Console.WriteLine("VERDICT: everything in memory matches a save on this computer. In co-op this means the host's progress was not found.");
        else Console.WriteLine("VERDICT: {0} tower table(s) and {1} finished-task list(s) differ from every save here. In co-op that is the host's progress if it fits what the host has; in single player it is progress not saved yet.", foreign.Count, lists);
        return 0;
    }
}

static class Program
{
    static int threads = 2;
    static int? pidArg;
    static bool open = true;
    static string task, savesDir, dataDir;

    static Process FindGame()
    {
        if (pidArg.HasValue) return Process.GetProcessById(pidArg.Value);
        return Process.GetProcessesByName("SnowRunner").FirstOrDefault();
    }

    static Snapshot Take(Names names, Process game, bool nodes = false)
    {
        IntPtr h = Native.OpenProcess(Native.PROCESS_QUERY_INFORMATION | Native.PROCESS_VM_READ, false, game.Id);
        if (h == IntPtr.Zero)
            throw new Exception("Windows refused read access (error " + Marshal.GetLastWin32Error() + ").");
        try
        {
            var sw = Stopwatch.StartNew();
            var scanner = new Scanner(h, threads, names);
            var s = scanner.Scan(game.Id, nodes);
            Console.WriteLine("scan: {0:n1} s, {1:n0} MB read, {2:n0} MB unreadable; {3} texts, {4} pointers, {5} objectives, {6} UTF-16 texts{7}",
                sw.Elapsed.TotalSeconds, scanner.BytesRead / 1048576.0, scanner.BytesFailed / 1048576.0,
                s.Hits.Count(x => x.Kind == 'S'), s.Hits.Count(x => x.Kind == 'P'),
                s.Hits.Where(x => x.Kind == 'S').Select(x => x.Id).Distinct().Count(), scanner.WideHits, s.Truncated ? "  [TRUNCATED]" : "");
            return s;
        }
        finally { Native.CloseHandle(h); }
    }

    static void Pause(string message)
    {
        Console.WriteLine(); Console.WriteLine(message); Console.Write("Enter = continue ");
        Console.ReadLine();
    }

    // Pictures and names are kept next to the program, or in the user's own folder if that is not allowed.
    static string Writable(string folder)
    {
        try
        {
            string test = Path.Combine(folder, "test-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(test, "");
            File.Delete(test);
            return folder;
        }
        catch (Exception)
        {
            string own = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LiveRunner");
            Directory.CreateDirectory(own);
            return own;
        }
    }

    static int Main(string[] argv)
    {
        try { Console.OutputEncoding = new UTF8Encoding(false); } catch (IOException) { }
        var args = new List<string>();
        for (int i = 0; i < argv.Length; i++)
        {
            if (argv[i] == "--pid" && i + 1 < argv.Length) pidArg = int.Parse(argv[++i]);
            else if (argv[i] == "--threads" && i + 1 < argv.Length) threads = Math.Max(1, Math.Min(8, int.Parse(argv[++i])));
            else if (argv[i] == "--task" && i + 1 < argv.Length) task = argv[++i];
            else if (argv[i] == "--saves" && i + 1 < argv.Length) savesDir = argv[++i];
            else if (argv[i] == "--no-open") open = false;
            else if (argv[i] == "--lang" && i + 1 < argv.Length) MapServer.Language = argv[++i];
            else if (argv[i] == "--name" && i + 1 < argv.Length) Tracker.NameGiven = argv[++i];
            else if (argv[i] == "--data" && i + 1 < argv.Length) dataDir = argv[++i];
            else args.Add(argv[i]);
        }
        // A double click brings the map.
        string cmd = args.Count > 0 ? args[0] : "map";
        if (cmd == "version" || cmd == "--version") { Console.WriteLine(About.Version); return 0; }
        if (dataDir == null) dataDir = Writable(AppDomain.CurrentDomain.BaseDirectory);
        try
        {
            Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal;
            if (cmd == "mcp" || cmd == "live" || cmd == "tasks" || cmd == "where" || cmd == "follow" || cmd == "map")
            {
                var tracker = new Tracker(threads, pidArg, savesDir, dataDir);
                if (cmd == "mcp") return McpServer.Run(tracker);
                if (cmd == "map") return MapServer.Run(tracker, dataDir, args.Count > 1 ? int.Parse(args[1]) : 8765, open);
                string rest = string.Join(" ", args.Skip(1).ToArray());
                if (cmd == "live") Console.Write(tracker.Progress(rest));
                else if (cmd == "where") Console.Write(tracker.Where());
                else if (cmd == "follow") tracker.Follow(args.Count > 1 ? int.Parse(args[1]) : 60, Console.Out);
                else
                {
                    string status = args.Where(x => x.StartsWith("status:")).Select(x => x.Substring(7)).FirstOrDefault();
                    string place = args.Where(x => x.StartsWith("place:")).Select(x => x.Substring(6)).FirstOrDefault();
                    Console.Write(tracker.TaskList(status, place, string.Join(" ", args.Skip(1).Where(x => !x.StartsWith("status:") && !x.StartsWith("place:")).ToArray()), 0));
                }
                return 0;
            }
            var game = FindGame();
            string exe = null;
            if (game != null) try { exe = game.MainModule.FileName; } catch (Exception) { }
            var names = Names.Load(exe, Path.Combine(dataDir, "names.cache"));

            if (cmd == "diff" && args.Count == 5)
                return Differ.Report(Snapshot.Load(args[1]), Snapshot.Load(args[2]), Snapshot.Load(args[3]), Snapshot.Load(args[4]), names, task);

            if (cmd == "state" && args.Count == 2) return State.Report(Snapshot.Load(args[1]), savesDir, names);

            if (game == null) { Console.WriteLine("SnowRunner is not running."); return 1; }
            Console.WriteLine("game pid {0}, {1} known objectives, {2} watchtowers, read-only access", game.Id, names.Ids.Count, names.Towers.Count);

            if (cmd == "check")
            {
                var s = Take(names, game);
                foreach (var g in s.Hits.GroupBy(x => x.Id.Substring(0, 8)).OrderByDescending(g => g.Count()).Take(12))
                    Console.WriteLine("   {0}: {1} objectives, {2} texts, {3} pointers", g.Key,
                        g.Select(x => x.Id).Distinct().Count(), g.Count(x => x.Kind == 'S'), g.Count(x => x.Kind == 'P'));
                return 0;
            }
            if (cmd == "snap" && args.Count == 2)
            {
                Take(names, game).Save(args[1]);
                Console.WriteLine("saved " + args[1]);
                return 0;
            }
            if (cmd == "state")
            {
                var s = Take(names, game, true);
                string dir = Path.Combine(dataDir, "snaps");
                Directory.CreateDirectory(dir);
                string file = Path.Combine(dir, DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-state.snap");
                s.Save(file);
                Console.WriteLine("snapshot kept: " + file);
                return State.Report(s, savesDir, names);
            }
            if (cmd == "guided")
            {
                Pause("1/3  Join the co-op game, load the map and stand next to the place where you can hand in a task (or just outside a watchtower).");
                var a1 = Take(names, game);
                Console.WriteLine("Waiting 10 s for the noise scan, do not hand anything in yet...");
                Thread.Sleep(10000);
                var a2 = Take(names, game);
                Pause("2/3  Now hand in ONE task (or visit ONE watchtower). Stay on the same map.");
                var b1 = Take(names, game);
                Console.WriteLine("Waiting 10 s for the last scan, do not hand in another one yet...");
                Thread.Sleep(10000);
                var b2 = Take(names, game);
                string dir = Path.Combine(dataDir, "snaps");
                Directory.CreateDirectory(dir);
                string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                a1.Save(Path.Combine(dir, stamp + "-a1.snap"));
                a2.Save(Path.Combine(dir, stamp + "-a2.snap"));
                b1.Save(Path.Combine(dir, stamp + "-b1.snap"));
                b2.Save(Path.Combine(dir, stamp + "-b2.snap"));
                Console.Write("English name of the task, or \"tower\" (Enter = skip): ");
                string typed = (Console.ReadLine() ?? "").Trim();
                if (typed != "") task = typed;
                Console.WriteLine("3/3  Result (snapshots kept in " + dir + "):");
                return Differ.Report(a1, a2, b1, b2, names, task);
            }
            Console.WriteLine("usage: Probe check | snap <file> | diff <a1> <a2> <b1> <b2> | guided | state [file] | live [place] | where | follow [seconds] | map [port] | tasks [status:..] [place:..] [words] | mcp   [--pid N] [--threads N] [--task \"name\"] [--saves dir] [--data dir]");
            return 2;
        }
        catch (Exception e) { Console.WriteLine("ERROR: " + e.Message); return 2; }
    }
}
