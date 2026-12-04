<p align="center">
  <picture>
    <img alt="YARG" src="./Images/Banner.png" width="100%">
  </picture>
</p>

# YARG (LAN Multiplayer Fork)

Fork of [YARG](https://github.com/YARC-Official/YARG) (`v0.15.0`, branch `lan-multiplayer`) adding local network multiplayer, shared playlists, and a few gameplay tweaks. Built for cross-platform LAN sessions between Linux and Windows PCs.

## LAN Multiplayer

Everything lives behind a **LAN** button placed right below Quickplay on the main menu. The game always boots offline, so it never tries to host or connect on startup.

### Joining and hosting

When someone hosts a room, the host broadcasts a UDP beacon once per second on port `7777` (global broadcast plus each active IPv4 subnet's broadcast address). Other PCs on the same network pick it up automatically and show `Join <name>'s room (<IP>)` in the LAN menu. If broadcasts don't go through on your network, `Join by IP...` is still there and remembers the last IP used.

Before hosting or joining for the first time, the game asks for a nickname (saved in `PlayerPrefs` under `LanNickname`, editable anytime in the LAN menu). That name is what shows up in the room list and in setlist notifications.

While you're in a room, the main menu changes slightly:
- `Quickplay` becomes `Return to Lobby`, with a player icon and live count of how many PCs are in the song list or difficulty select.
- `LAN` becomes `Exit Online` to leave or close the room.

### How sync works

Netplay runs on a TCP star topology (default port `7777`, `NoDelay` on): clients talk to the host, and the host relays to everyone else.

Every PC simulates the full band locally. Remote players spawn as replay-style players fed by `GameInput` events streamed over TCP as they happen. Since every machine runs the same deterministic engine on the same inputs, band score, star power, happiness, and fail states stay the same on every PC. The host's `No Fail` setting is pushed to clients before each song, and song speed is locked to `1.0x`.

A few things keep timing tight across machines:
- Remote highways render `80 ms` behind local time so incoming hits land on the strike line instead of snapping late.
- Each PC sends its current input time every frame, and remote engines never judge past what the owning PC has actually reached. A late packet won't turn into a false miss on another machine.
- On connect (and again before every song to compensate for clock drift), clients send 5 `Ping`/`Pong` packets handled directly on the socket reader thread using `Stopwatch.GetTimestamp`, keeping the shortest round-trip sample to compute the host clock offset. Once everyone finishes loading, the host picks a start time 3 seconds ahead and all PCs wait for that timestamp before starting playback.

### Shared controls and disconnects

Pause, restart, skip, and quit are synced across all PCs in the room, and pausing is blocked while a song is still waiting to start.

If anyone backs out during difficulty select, loading, or gameplay, nobody gets stuck waiting. Everyone returns to the menus cleanly and the playlist pauses while keeping the remaining songs in the queue. If the host closes the room or drops out, the room closes for all clients, the setlist clears, and everyone returns to the main menu.

## Shared Playlists (Setlists)

Entering a LAN room drops you straight into the music library. Instead of starting solo songs, clicking tracks builds a shared setlist for the whole room.

### Common-song filter

When clients connect, they send the hashes of their song library to the host. The host intersects every connected library and broadcasts the common set back:
- Only songs installed on every connected PC appear in the library and in Recommended Songs.
- If someone joins without a song that's already sitting in the setlist, that song is removed from the queue automatically.

### Editing and playing a setlist

Anyone in the room can add songs, remove any entry with the trash button next to it, or start the playlist.

- Clicking a song adds it to the queue and opens the setlist modal only for the person who clicked it (or refreshes it if you already had it open). Everyone else gets a toast (`<nickname> added <Song> - <Artist>`) so nobody gets interrupted while scrolling the library.
- Press **Yellow** (`LAN Setlist` / `Setlist LAN`) from the music library anytime to open the queue without adding a song.
- The modal lists the queued tracks in order with **Start playlist** (green) and **Add more songs** (blue) side by side.
- Songs play back-to-back. When one ends, the host automatically moves to the next track; players still looking at the score screen enter difficulty select as soon as they leave it, and a toast shows what's coming up after the current song.
- While playing a LAN playlist with tracks left, the pause menu enables **Skip / Next Song**, skipping the current song for everyone and moving straight to the next one.

## Gameplay Tweaks

- **Static Vocals modifier:** Added `Static Vocals` (`Vocal Estático` in pt-BR) directly in the vocals modifier list alongside the global setting. Phrases stay fixed on screen (Guitar Hero / Rock Band style) instead of scrolling, and it doesn't count as an engine-changing modifier on the score card.
- **10% wider hit window on drums and keys:** Non-guitar track players (drums, keys, pro keys) use `HitWindow.Scale *= 1.1` for judging only (note visuals stay the same), giving a slightly looser arcade feel. Five-fret guitar and bass keep the preset's original hit window.

## Building

Requires Unity `6000.3.5f2`, Git LFS, and the .NET SDK (for NuGet restore).

```bash
git clone -b lan-multiplayer --recursive https://github.com/Gustavo-lu/YARG-Lan-Multiplayer.git
```

### Windows

Run `build-windows.bat`. It pulls Git LFS assets, updates submodules, restores NuGet packages, builds Addressables and the Win64 player in Unity batchmode, and zips everything into `Build/YARG-LAN.zip`. Set `UNITY_EXE` beforehand if Unity is not in the default install folder.

### CLI builds (Windows and Linux)

`Assets/Editor/Build/CommandLineBuild.cs` provides two batchmode entry points:
- `Editor.Build.CommandLineBuild.BuildWindows` (`Build/YARG-LAN/YARG.exe`)
- `Editor.Build.CommandLineBuild.BuildLinux` (`Build/YARG-LAN-Linux/YARG.x86_64`)

Both switch the active Unity build target before building Addressables so the asset bundles and shaders match the target OS. Pass `-scriptsOnly` to recompile only C# scripts into an existing build without rebuilding Addressables:

```bash
Unity -batchmode -quit -projectPath . -buildTarget Linux64 \
  -executeMethod Editor.Build.CommandLineBuild.BuildLinux -scriptsOnly
```

### Linux controller permissions

To use HID instruments (PS3, Wii, etc.) on Linux without `sudo`, install `hidapi` and `libudev`, then create `/etc/udev/rules.d/69-hid.rules` (must sort before `73-seat-late.rules`):

```udev
KERNEL=="hidraw*", TAG+="uaccess"
```

For the Xbox 360 Wireless Receiver, add `/etc/udev/rules.d/99-yarg-libusb.rules`:

```udev
SUBSYSTEM=="usb", ATTR{idVendor}=="045e", ATTR{idProduct}=="0291", MODE="0666"
SUBSYSTEM=="usb", ATTR{idVendor}=="045e", ATTR{idProduct}=="02a9", MODE="0666"
SUBSYSTEM=="usb", ATTR{idVendor}=="045e", ATTR{idProduct}=="0719", MODE="0666"
```

Reboot to apply the rules.

## Upstream and License

Fork of [YARC-Official/YARG](https://github.com/YARC-Official/YARG). Check the upstream repo for full credits, external library licenses, and general documentation.

YARG does not include or endorse pirated assets or copyrighted music.

Licensed under the [GNU Lesser General Public License v3.0](https://www.gnu.org/licenses/lgpl-3.0.en.html) (or later). See [`LICENSE`](LICENSE).
