# Changelog

Versions follow [semantic versioning](https://semver.org): fixes raise the last number, new features the middle one.

## 1.3.0 - 2026-12-30

- The program has a name: LiveRunner
- English and Hungarian page, chosen by the browser's language, with a switch at the bottom
- Each of up to four players has a colour of their own
- A partner on another map no longer makes it search the whole memory every few seconds
- Starting it while an older version is running says so instead of opening the old map
- Copies of the game from other shops: saves are looked for in Documents, and the Steam name is not used

## 1.2.0 - 2026-12-30

- The way driven shows only its last 2 km and fades out; a button switches between that, all of it and nothing

## 1.1.0 - 2026-12-30

- Works in single player too: there the game names neither the player nor the map, so the map is told by the ground under the vehicles
- Much lighter on the game: memory that Windows has compressed or moved to the disk is no longer read again and again

## 1.0.1 - 2026-12-30

- You no longer vanish from the map in the garage: the page says so and shows you at the garage
- Your partner is no longer taken for you while you are in the garage
- `--name` for players whose name in the game is not the one Steam used last

## 1.0.0 - 2026-12-30

First public version.

- Live map in the browser: players, parked vehicles, tasks, cargo, upgrades, watchtowers and services
- Maps drawn from the installed game files, sharp when zoomed in
- The route planned on the game's map, and the way each player has driven
- List of what is nearby, with search and filters
- Command line tools and an MCP server for reading the progress
