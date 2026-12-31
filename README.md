# LiveRunner

An unofficial live map for SnowRunner (Steam, Windows) that runs in your browser on your own PC. It shows where you and
your co-op partners are (up to four players), the parked trucks and trailers, tasks, cargo, upgrades and watchtowers, the route you
planned on the game's map, and the way you have driven.

It is **read-only**: the game process is opened with query and read rights only, and saves are never changed.
Nothing is sent to the internet, and the page can only be opened from the same computer.

The page is in English and Hungarian: it follows your browser, and there is a switch at the bottom right.
Names of places, tasks and trucks are the English ones from the game.

![Two players on Imandra, with the planned route in white and the way driven in each player's colour](docs/1-co-op-route-trail.jpg)

| An open task: what is still missing and where to get it | An upgrade: what it does and which truck it fits |
|---|---|
| ![An open task with one of two metal beams delivered](docs/2-task-missing-cargo.jpg) | ![The card of an active suspension upgrade](docs/3-upgrade.jpg) |

The map, places and tasks in the pictures are the real ones from the game; the players and their progress are an example.

## Use

You need Windows 10 or 11 and the Steam version of the game.

**Ready-made:** download `LiveRunner.zip` from the [latest release](https://github.com/matyivagyok/snowrunner-live-map/releases/latest),
unpack it and double-click `LiveRunner.exe`.

**From the sources:** the C# compiler that comes with Windows is enough:

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

Then start `Probe.exe` (the same program). It opens <http://localhost:8765/>. Start the game and load a map; the page finds it by itself.
Keep the black window open, closing it stops the map.

Map pictures are drawn from the game files you have installed. They are not in this repository, apart from what the screenshots above show.

### If something is wrong

- **Windows shows a blue "protected your PC" window.** The program is not signed. Run it only if you trust where you got it from,
  or build it yourself from these sources. Do not switch off your antivirus for it.
- **You are not on the map.** Get into a truck and wait up to half a minute. If your name in the game is not the one Steam used last,
  start the program from a command line with `--name "Your name"`.
- **Updating:** close the old black window first, and unpack the new version into a new folder.

### Ask an AI assistant

While the map runs, an assistant that speaks MCP can read your progress, the open tasks and where everybody is.
The address is `http://localhost:8765/mcp`; the black window shows it too. It is read-only, and only programs on the same computer can reach it.

Google Antigravity, in its `mcp_config.json` (agent panel, "..." > MCP Servers > Manage MCP Servers > View raw config):

```json
{ "mcpServers": { "snowrunner": { "serverUrl": "http://localhost:8765/mcp" } } }
```

Claude Code: `claude mcp add --transport http snowrunner http://localhost:8765/mcp`

An assistant that can only start programs by itself can run `LiveRunner.exe mcp` instead; then the map need not run.

## Other commands

| Command | What it does |
|---|---|
| `Probe where` | players and vehicles with their coordinates |
| `Probe tasks` | tasks and their state |
| `Probe live` | progress of the running game |
| `Probe version` | the version, also shown at the bottom of the page |
| `Probe mcp` | MCP server over stdin/stdout, for assistants that start it themselves |

## Tests

`build.ps1 -Test` builds the program, starts a small stand-in for the game and checks the program against it.

## Limits

- Tried with the real game on two PCs only: in single player and in co-op with two players. Four players at once were
  tried only with the stand-in game of the tests. Hosting is little tested.
- Made for the Steam version. Copies from other shops may work, but nobody has tried them.
- A game update can change the memory layout and break it until the program is adapted.
- Only your own planned route is shown: the game does not send the routes of the others.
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

LiveRunner: élő SnowRunner-térkép a böngészőben: hol vagytok, mi van a közelben, milyen küldetések, rakományok és fejlesztések
vannak a pályán, és merre vezet a beállított útvonalad. Csak olvassa a játékot, semmit nem ír bele, és semmit nem küld
az internetre. Töltsd le a `LiveRunner.zip` fájlt a [kiadások](https://github.com/matyivagyok/snowrunner-live-map/releases/latest)
közül, csomagold ki, kattints duplán a `LiveRunner.exe` fájlra, aztán tölts be egy pályát a játékban.

## Versions

See [CHANGELOG.md](CHANGELOG.md). The number itself is set in one place, `About.Version` in `Probe.cs`.

## License

[MIT](LICENSE). It covers the code here, not the game or anything drawn from its files.

Unofficial fan project, not affiliated with or endorsed by Saber Interactive or Focus Entertainment.
