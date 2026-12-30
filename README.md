# SnowRunner live map

A live map for SnowRunner (Steam, Windows) that runs in your browser on your own PC. It shows where you and
your co-op partner are, the parked trucks and trailers, tasks, cargo, upgrades and watchtowers, the route you
planned on the game's map, and the way you have driven.

It is **read-only**: the game process is opened with query and read rights only, and saves are never changed.
Nothing is sent to the internet, and the page can only be opened from the same computer.

The page is in Hungarian; the command line tools print English.

## Use

You need Windows 10 or 11 and the Steam version of the game.

**Ready-made:** download `SnowRunnerTerkep.zip` from the [latest release](https://github.com/matyivagyok/snowrunner-live-map/releases/latest),
unpack it and double-click `SnowRunnerTerkep.exe`.

**From the sources:** the C# compiler that comes with Windows is enough:

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

Then start `Probe.exe` (the same program). It opens <http://localhost:8765/>. Start the game and load a map; the page finds it by itself.
Keep the black window open, closing it stops the map.

Map pictures are drawn from the game files you have installed. None of them are in this repository.

## Other commands

| Command | What it does |
|---|---|
| `Probe where` | players and vehicles with their coordinates |
| `Probe tasks` | tasks and their state |
| `Probe live` | progress of the running game |
| `Probe version` | the version, also shown at the bottom of the page |
| `Probe mcp` | MCP server over stdin/stdout, so that an AI assistant can read your progress |

## Tests

`build.ps1 -Test` builds the program, starts a small stand-in for the game and checks the program against it.

## Limits

- Tried on one PC, as a co-op guest and in single player. Hosting and other PCs are not well tested.
- A game update can change the memory layout and break it until the program is adapted.
- Only your own planned route is shown, not your partner's.
- The program is not signed, and it reads the memory of another program, so Windows or an antivirus may warn about it.

## Files

| File | Content |
|---|---|
| `Probe.cs` | memory scanner, saves, command line |
| `Connector.cs` | game data, live state, MCP server |
| `MapServer.cs` | local web server, map pictures, live feed |
| `Relief.cs` | draws the maps from the game's files |
| `map.html` | the page |
| `test/FakeGame.cs` | stand-in for the game used by the tests |

## Magyarul

Élő SnowRunner-térkép a böngészőben: hol vagytok, mi van a közelben, milyen küldetések, rakományok és fejlesztések
vannak a pályán, és merre vezet a beállított útvonalad. Csak olvassa a játékot, semmit nem ír bele, és semmit nem küld
az internetre. Töltsd le a `SnowRunnerTerkep.zip` fájlt a [kiadások](https://github.com/matyivagyok/snowrunner-live-map/releases/latest)
közül, csomagold ki, kattints duplán a `SnowRunnerTerkep.exe` fájlra, aztán tölts be egy pályát a játékban.

## Versions

See [CHANGELOG.md](CHANGELOG.md). The number itself is set in one place, `About.Version` in `Probe.cs`.

## License

[MIT](LICENSE). It covers the code here, not the game or anything drawn from its files.

Unofficial fan project, not affiliated with or endorsed by Saber Interactive or Focus Entertainment.
