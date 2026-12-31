// Stand-in for the game: holds objective records in native memory and changes one on command.
using System;
using System.Runtime.InteropServices;
using System.Text;

static class FakeGame
{
    [DllImport("kernel32.dll")] static extern IntPtr VirtualAlloc(IntPtr at, UIntPtr size, uint type, uint protect);

    static IntPtr Text(string s)
    {
        byte[] b = Encoding.UTF8.GetBytes(s + "\0");
        IntPtr p = Marshal.AllocHGlobal(b.Length);
        Marshal.Copy(b, 0, p, b.Length);
        return p;
    }

    // Zeroed block with the data in the middle, so that contexts of neighbours never overlap.
    static IntPtr Block(params object[] parts)
    {
        IntPtr p = Marshal.AllocHGlobal(768);
        for (int i = 0; i < 768; i++) Marshal.WriteByte(p, i, 0);
        IntPtr at = p + 256;
        int o = 0;
        foreach (object x in parts)
        {
            if (x is IntPtr) { Marshal.WriteIntPtr(at, o, (IntPtr)x); o += 8; }
            else if (x is int) { Marshal.WriteInt32(at, o, (int)x); o += 4; }
            else { byte[] b = Encoding.UTF8.GetBytes((string)x); Marshal.Copy(b, 0, at + o, b.Length); o += (b.Length + 8) / 8 * 8; }
        }
        return at;
    }

    static IntPtr Item(string id) { return Block(2, 0, 1, 0, Text(id)); }

    // A map with one entry, like the live table of finished tasks.
    static void Map(string id, int value)
    {
        IntPtr p = Block();
        IntPtr buckets = Block(0, 0, Block(0, 0, id.Length, id.Length < 16 ? 1 : 0, id.Length < 16 ? (object)id : Text(id), id.Length < 16 ? 1 : id.Length + 1, 0, value, 0));
        Marshal.WriteInt32(p, 0x10, 1);
        Marshal.WriteIntPtr(p, 0x18, buckets);
        Marshal.WriteInt32(p, 0x20, 17); Marshal.WriteInt32(p, 0x24, 17); Marshal.WriteInt32(p, 0x28, 16);
    }

    // Script values: the type sits in the top 16 bits.
    static IntPtr Tagged(int tag, IntPtr p) { return (IntPtr)(p.ToInt64() | (long)tag << 48); }
    static IntPtr Int(int n) { return (IntPtr)(1L << 48 | (uint)n); }
    static IntPtr Bool(bool b) { return (IntPtr)(2L << 48 | 0xABCD00 | (b ? 1L : 0L)); }          // the engine leaves dirt above the first byte
    static IntPtr Str(string s) { int n = Encoding.UTF8.GetByteCount(s); return Tagged(0x10, n < 16 ? Block(1, 0, n, 0, s) : Block(1, 0, n, 0, Text(s))); }
    static IntPtr Obj(params object[] fields) { var all = new object[5 + fields.Length]; for (int i = 0; i < 5; i++) all[i] = IntPtr.Zero; fields.CopyTo(all, 5); return Tagged(0x20, Block(all)); }
    static IntPtr List(params object[] items)
    {
        IntPtr type = (IntPtr)0x1234;
        return Tagged(0x20, Block((IntPtr)1, type, IntPtr.Zero, (IntPtr)0x5678, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, type, Block(items), items.Length, items.Length));
    }

    // Hash map with everything in one bucket; the table starts at "offset" in the returned block.
    static IntPtr Table(int offset, params object[] pairs)
    {
        IntPtr p = Block(), chain = IntPtr.Zero;
        for (int i = 0; i < pairs.Length; i += 2)
        {
            string id = (string)pairs[i];
            chain = id.Length < 16 ? Block(chain, id.Length, 1, id.PadRight(15, '\0'), (IntPtr)pairs[i + 1])
                                   : Block(chain, id.Length, 0, Text(id), id.Length + 1, 0, (IntPtr)pairs[i + 1]);
        }
        Marshal.WriteInt32(p, offset + 0x10, pairs.Length / 2);
        Marshal.WriteIntPtr(p, offset + 0x18, Block(IntPtr.Zero, chain));
        Marshal.WriteInt32(p, offset + 0x20, 17); Marshal.WriteInt32(p, offset + 0x24, 17); Marshal.WriteInt32(p, offset + 0x28, 16);
        return p;
    }

    static IntPtr Towers(params object[] pairs) { return Tagged(0x20, Table(0x30, pairs)); }

    static IntPtr Real(float f) { return (IntPtr)(long)(uint)BitConverter.ToInt32(BitConverter.GetBytes(f), 0); }

    // A vehicle: type name at 0x150, position part at 0x1A8 (x, y, z at 0x38 in it), saved state at 0x1C0 (id at 0xF0).
    static IntPtr Car(string type, string guid, float x, float z) { return Car(type, guid, x, z, 12, 1); }

    static IntPtr Car(string type, string guid, float x, float z, float y, int uses)
    {
        IntPtr car = Marshal.AllocHGlobal(1024), part = Block(), state = Block();
        for (int i = 0; i < 1024; i++) Marshal.WriteByte(car, i, 0);
        Marshal.WriteInt64(part, 0x38, Real(x).ToInt64() | Real(y).ToInt64() << 32);
        Marshal.WriteInt64(part, 0x40, Real(z).ToInt64());
        if (guid != null) Marshal.WriteIntPtr(state, 0xF0, Str(guid));
        Marshal.WriteInt32(car, 0, uses);
        Marshal.WriteIntPtr(car, 0x18, carClass);
        Marshal.WriteIntPtr(car, 0x150, Str(type));
        Marshal.WriteIntPtr(car, 0x1A8, Tagged(0x20, part));
        Marshal.WriteIntPtr(car, 0x1C0, Tagged(0x20, state));
        return car;
    }

    static IntPtr carClass = (IntPtr)0x10000001000;

    static IntPtr Driver(string name, string type, string guid, bool host) { return Driver(name, type, guid, host, "level_us_01_02"); }

    static IntPtr Driver(string name, string type, string guid, bool host, string level)
    {
        return Obj(IntPtr.Zero, Str(name), Str(level), Int(1), IntPtr.Zero, Int(24), Str(type), Str("hash:123"), Str(""), Bool(host), Bool(true), Str(guid), Str(""));
    }

    // A point of the route on the game's map; one unit is 150 m.
    static IntPtr Point(float x, float z, bool marked)
    {
        IntPtr part = Block(), p = Block(), code = (IntPtr)0x7FF700001000;
        Marshal.WriteIntPtr(part, 0x30, code);
        Marshal.WriteInt64(part, 0x38, Real(x).ToInt64() | Real(0.1f).ToInt64() << 32);
        Marshal.WriteInt64(part, 0x40, Real(z).ToInt64());
        Marshal.WriteIntPtr(p, 0x30, code);
        Marshal.WriteIntPtr(p, 0x38, marked ? Tagged(0x20, part) : part);           // the game does both
        return Tagged(0x20, p);
    }

    static IntPtr lastCargo;

    static IntPtr OpenTask(string id, int done, int needed)
    {
        lastCargo = Obj(IntPtr.Zero, Str("CargoCrateLarge"), Int(done), Int(needed));
        IntPtr cargo = Obj(IntPtr.Zero, lastCargo, Str("level_us_01_02"), List(Str("US_01_02_DRILLING")));
        IntPtr stage = Obj(IntPtr.Zero, List(cargo), List(), List(), List(), IntPtr.Zero);
        return Obj(IntPtr.Zero, Str(id), (IntPtr)(3L << 48 | Real(60).ToInt64()), Bool(false), List(stage), IntPtr.Zero);
    }

    static void Main()
    {
        string[] ids = { "US_02_04_LOGS_01_OBJ", "RU_02_01_PROSPECTING_02_OBJ", "US_01_01_TOWN_STORAGE_OBJ", "US_01_04_LOST_CARGO_TSK",
                         "WATCHPOINT_CLIFFSIDE_WEST", "US_01_01_W8" };
        // record: [0] pointer to id, [8] finished flag, [16] progress; 512 apart so contexts do not overlap
        IntPtr rec = Marshal.AllocHGlobal(512 * ids.Length);
        for (int i = 0; i < 512 * ids.Length; i++) Marshal.WriteByte(rec, i, 0);
        for (int i = 0; i < ids.Length; i++) Marshal.WriteIntPtr(rec, i * 512, Text(ids[i]));
        IntPtr finished = Marshal.AllocHGlobal(512);
        for (int i = 0; i < 512; i++) Marshal.WriteByte(finished, i, 0);
        // finished-task list and tower tables, laid out like the game does
        IntPtr first = Item("US_02_04_LOGS_01_OBJ"), second = Item("RU_02_01_PROSPECTING_02_OBJ");
        IntPtr items = Block(first, second), list = Block(1, 0, 1, 0, 8, 0, 1, 0, items);
        Block(list, 0, 0, "finishedObjs");
        Block(Item("US_01_04_LOST_CARGO_TSK"), 0, 0, "finishedObjs");                         // not a list: must be ignored
        IntPtr shortNode = Block(0, 0, 11, 1, "US_01_01_W8", 0, 0);
        IntPtr longNode = Block(0, 0, 25, 0, Text("WATCHPOINT_CLIFFSIDE_WEST"), 26, 0, 0, 0);
        Block(shortNode); Block(longNode);
        // two towers in one bucket: only the first is in the table
        Block(Block(Block(0, 0, 14, 1, "US_02_01_WP_02", 1, 0), 14, 1, "US_02_01_WP_01", 0, 0));
        // not objectives: must be ignored
        Text("XUS_02_04_LOGS_01_OBJ"); Text("US_02_04_MAIN_ZONE"); Text("WATCHPOINT_NOT_A_TOWER");
        Console.WriteLine(finished.ToInt64().ToString("X")); Console.Out.Flush();
        IntPtr liveCargo = IntPtr.Zero, moving = IntPtr.Zero, route = IntPtr.Zero, anna = IntPtr.Zero;
        string line; int tick = 0;
        while ((line = Console.ReadLine()) != null)
        {
            if (line == "noise") Marshal.WriteInt32(rec, 3 * 512 + 16, ++tick);          // a timer that always moves
            if (line == "finish")
            {
                Marshal.WriteInt32(rec, 3 * 512 + 16, ++tick);
                Marshal.WriteByte(rec, 1 * 512 + 8, 1);                                    // finished flag
                Marshal.WriteIntPtr(finished, 0, Marshal.ReadIntPtr(rec, 1 * 512));        // listed as finished
            }
            if (line == "tower") Marshal.WriteByte(rec, 4 * 512 + 8, 1);
            if (line == "tower2") Marshal.WriteByte(rec, 5 * 512 + 8, 1);
            if (line == "live")
            {
                Map("US_01_04_LOST_CARGO_TSK", 1);
                Map("US_01_01_TOWN_STORAGE_OBJ", 0);            // not finished
                Map("RU_02_01_PROSPECTING_02_OBJ", 1);          // locked: what comes first is not in the map
                Map("US_01_01_W8", 1);                          // a tower, no task
            }
            if (line == "loaded")
            {
                // a loaded save: five tasks in one bucket, among them one that needed another
                IntPtr p = Block(), chain = IntPtr.Zero;
                foreach (string id in new[] { "US_02_04_LOGS_01_OBJ", "RU_02_01_PROSPECTING_01_OBJ", "RU_02_01_PROSPECTING_02_OBJ",
                                              "US_01_04_LOST_CARGO_TSK", "US_01_01_TOWN_STORAGE_OBJ" })
                    chain = Block(chain, id.Length, 0, Text(id), id.Length + 1, 0, 1, 0x20000);    // tag 2 = true/false
                IntPtr buckets = Block(0, 0, 0, 0, chain);
                Marshal.WriteInt32(p, 0x10, 5); Marshal.WriteIntPtr(p, 0x18, buckets);
                Marshal.WriteInt32(p, 0x20, 17); Marshal.WriteInt32(p, 0x24, 17); Marshal.WriteInt32(p, 0x28, 16);
            }
            if (line == "four")                                   // a full game: four players, names that are not plain letters
            {
                string[] who = { "Anna", "Łukasz Żółw", "Иван Дорожный", "雪だるま" };
                for (int i = 0; i < 4; i++)
                {
                    string id = "{00000000-0000-0000-0000-00000000000" + (i + 1) + "}";
                    Car("test_scout", id, 10 * i + 10, 20 * i + 10);
                    Driver(who[i], "test_scout", id, i == 1);
                }
                Car("test_truck", "{00000000-0000-0000-0000-000000000009}", 50, 50);
            }
            if (line == "twins")                                  // two players in two trucks of the same kind
            {
                for (int i = 1; i < 5; i++) Car("test_truck", "{00000000-0000-0000-0000-00000000000" + i + "}", 40 * i, 10);
                anna = Driver("Anna", "test_truck", "{00000000-0000-0000-0000-000000000001}", false);
                Driver("Bela", "test_truck", "{00000000-0000-0000-0000-000000000002}", true);
            }
            if (line == "move")                                   // the game makes Anna's entry anew, far away; nobody changes trucks
            {
                long entry = anna.ToInt64() & 0xFFFFFFFFFFFF;
                IntPtr far = VirtualAlloc(IntPtr.Zero, (UIntPtr)(1u << 20), 0x3000, 4);
                for (int i = 0; i < 512; i += 8) { Marshal.WriteInt64(far, 4096 + i, Marshal.ReadInt64((IntPtr)(entry + i))); Marshal.WriteInt64((IntPtr)(entry + i), 0); }
                anna = (IntPtr)(far.ToInt64() + 4096);
            }
            if (line == "stale")                                  // an old entry of Bela is still there, from when he drove what is Anna's truck now
                for (int i = 0; i < 3; i++) Driver("Bela", "test_truck", "{00000000-0000-0000-0000-000000000001}", true);
            if (line == "parked")                                 // a map is loaded, but nobody is in a truck yet
                for (int i = 1; i < 5; i++) Car("test_truck", "{00000000-0000-0000-0000-00000000000" + i + "}", 40 * i, 10);
            if (line == "enter")                                  // now somebody is, far from everything seen before
            {
                long entry = Driver("Anna", "test_truck", "{00000000-0000-0000-0000-000000000002}", true).ToInt64() & 0xFFFFFFFFFFFF;
                IntPtr far = VirtualAlloc(IntPtr.Zero, (UIntPtr)(1u << 20), 0x3000, 4);
                for (int i = 0; i < 512; i += 8) { Marshal.WriteInt64(far, 4096 + i, Marshal.ReadInt64((IntPtr)(entry + i))); Marshal.WriteInt64((IntPtr)(entry + i), 0); }
            }
            if (line == "apart")                                  // one partner on another map, with nothing of theirs here
            {
                Car("test_scout", "{00000000-0000-0000-0000-000000000001}", 10, 10);
                Driver("Anna", "test_scout", "{00000000-0000-0000-0000-000000000001}", true);
                Driver("Bela", "test_truck", "{00000000-0000-0000-0000-000000000002}", false, "level_us_01_01");
            }
            if (line == "alone")                                  // single player: no ids, no player entry; heights follow level_us_08_01
            {
                carClass = (IntPtr)0x10000002000;                 // entries of the levels, built like vehicles
                for (int i = 0; i < 9; i++) Car("level_us_0" + i + "_01", null, 0, 0, 0, 12);
                carClass = (IntPtr)0x10000001000;
                for (int i = 0; i < 7; i++) { float x = i * 6 - 20, z = i * i % 7 * 6 - 15; Car(i == 3 ? "test_scout" : "test_truck", null, x, z, 10 + (x + 25) * 0.4f + (z + 25) * 0.14f, i == 3 ? 51 : 12); }
            }
            if (line == "leave") Marshal.WriteInt64((IntPtr)(anna.ToInt64() & 0xFFFFFFFFFFFF), 0x30, 0);       // into the garage: the entry goes
            if (line == "clear") Marshal.WriteInt64((IntPtr)(route.ToInt64() & 0xFFFFFFFFFFFF), 0x48, 0);      // the route is removed
            if (line == "drive" || line == "garage")
            {
                float x = line == "drive" ? 100 : 900;
                IntPtr part = Block();                                       // a move makes a new position part
                Marshal.WriteInt64(part, 0x38, Real(x).ToInt64() | Real(12).ToInt64() << 32);
                Marshal.WriteInt64(part, 0x40, Real(250).ToInt64());
                Marshal.WriteIntPtr(moving, 0x1A8, Tagged(0x20, part));
            }
            if (line == "delivered") Marshal.WriteIntPtr((IntPtr)(liveCargo.ToInt64() & 0xFFFFFFFFFFFF), 0x28 + 16, Int(2));
            if (line == "connector")
            {
                // two equal cars, one of them driven, and another player
                moving = Car("test_scout", "{00000000-0000-0000-0000-000000000001}", 100, 200);
                Car("test_scout", "{00000000-0000-0000-0000-000000000002}", 100, 300);
                Car("test_truck", "{00000000-0000-0000-0000-000000000003}", 130, 200);
                anna = Driver("Anna", "test_scout", "{00000000-0000-0000-0000-000000000001}", false);
                Driver("Bela", "test_truck", "{00000000-0000-0000-0000-000000000003}", true);
                route = List(Point(0, 0, true), Point(2, -1, true), Point(2.5f, 1, false));
                Table(0, "level_us_01_01", List(), "level_us_01_02", route);
                // the running game: the open task twice with the same object, and its towers
                IntPtr task = OpenTask("US_01_02_FOOD_TSK", 1, 3);
                liveCargo = lastCargo;
                Table(0, "US_01_02_FOOD_TSK", task); Table(0, "US_01_02_FOOD_TSK", task);
                // a loaded save: more open tasks, but one of them is finished by now
                Table(0, "US_02_04_LOGS_01_OBJ", OpenTask("US_02_04_LOGS_01_OBJ", 0, 1), "US_01_02_FOOD_TSK", OpenTask("US_01_02_FOOD_TSK", 0, 3));
                // the towers of the save, and those of the running game
                Table(0, "level_us_01_01", Towers("US_01_01_W8", Bool(false)), "level_ru_02_01_crop", Towers("WATCHPOINT_CLIFFSIDE_WEST", Bool(false)),
                         "level_us_02_01", Towers("US_02_01_WP_01", Bool(false), "US_02_01_WP_02", Bool(true)));
                Table(0, "level_us_01_01", Towers("US_01_01_W8", Bool(true)), "level_ru_02_01_crop", Towers("WATCHPOINT_CLIFFSIDE_WEST", Bool(false)),
                         "level_us_02_01", Towers("US_02_01_WP_01", Bool(false), "US_02_01_WP_02", Bool(true)));
            }
            if (line == "progress") { Marshal.WriteInt32(list, 24, 2); Marshal.WriteByte(shortNode, 32, 1); Marshal.WriteByte(longNode, 32, 1); }
            Console.WriteLine("ok"); Console.Out.Flush();
        }
    }
}
