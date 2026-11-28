# YunYun Chart Forge ✦ DOKIDOKI Edition

**BREAKING: local otaku never hand-charts a song again. Fans say the Denpa has never been stronger.**

Hiii, Denpa Receivers!! Feed me a song folder and I spit out a custom track for **Yunyun Syndrome!? Rhythm Psychosis**, loaded through [YunYunLoader](https://github.com/EBro912/YunYunLoader). Everything happens on YOUR PC. No cloud, no subscription, no mysterious satellites. (Probably.) The one exception: the **USDB** download tab goes online, only when you ask.

> 90% of the world believes this conspiracy theory: charting by hand is how They keep you from going outside.

## ✦ Starter gear (required, srsly)

- Windows 10 or 11, plus the .NET 10 SDK to build me
- [FFmpeg](https://ffmpeg.org): `ffmpeg` and `ffprobe` have to be on your `PATH`
- To actually play: the game, BepInEx 5 and YunYunLoader

## ✦ Wake me up

```powershell
dotnet run -c Release --project src/ChartForge.App
```

Want a copy that runs without the .NET runtime? (FFmpeg is still needed, no cheat codes for that one.)

```powershell
dotnet publish src/ChartForge.App -c Release -r win-x64 --self-contained -o dist
```

## ✦ Send your Denpa (6 steps, even a wannabe can do it)

1. **Pick your oshi song.** Drag its folder onto the window, press **Open folder**, or press **USDB** to download one (see below).
2. **Check my homework.** Files are on the left. If I mixed one up, change its role in the drop-down. Fix the song details too.
3. **Analyse**, choose a mode (Balanced, Vocal-focused or Instrumental-focused), then **Generate**. You get Easy, Normal, Hard and Expert all at once. BOOST!!
4. **Vibe check.** Press Space, watch the preview, nudge notes on the timeline. The **Review** list tells on the spots I'm not sure about.
5. **Export.** The folder picker opens on the game's `Songs` folder if I can find it. Drop the ZIP there as is.
6. **Restart the game** and find your song under the "Mod" filter. PERFECT or bust.

Bare minimum is one audio file. For the good stuff, bring `vocals` and `instrumental` stems and an UltraStar `.txt` (or `.lrc`) lyric file.

## ✦ USDB (instant otaku collection)

Press **USDB** (`Ctrl+U`). Two tabs, pick your poison.

### Download from USDB

Search [usdb.animux.de](https://usdb.animux.de) and pull a song straight in, no extra app needed.

1. Get `yt-dlp` once (it fetches the audio), then restart Chart Forge:

```powershell
winget install yt-dlp.yt-dlp
```

2. Log in with your USDB account. Your password goes to USDB and nowhere else, and I don't save it. You log in again after restarting.
3. Search by artist, title or both. Pick a song and press **Download and import**.

You get the chart, audio, cover and background in their own folder, saved to `Music\ChartForge Songs` unless you choose another with **Save to…**. Song has a dead or missing source? Paste a YouTube link in the **video link** box.

No music video and no stems: the game can't use the video, and USDB doesn't provide stems. I never overwrite a folder that's already there.

⚠ Brand new, so expect rough edges. If USDB changes its pages, search will break until I'm updated.

### My library

Already hoarding songs with [USDB Syncer](https://github.com/bohning/usdb_syncer)? This tab is still here. Type a few letters, hit Enter. Done!!

- I find the library from USDB Syncer's own settings. If I can't, press **Library folder…** once and I'll remember.
- Each song's `.usdb` file tells me exactly which audio, chart and art are which.
- Only songs with both a chart and audio show up. Folders holding several songs are left out.
- `· stems` means vocals or instrumental stems are there. Without them it still works, but timing and holds are weaker.
- I only read your library. Your hoard is safe.

## ✦ Editing (touch grass later)

| I want to… | Do this |
|---|---|
| Add a tap | double-click a lane, or `S` `D` `K` `L` at the playhead |
| Move it | drag, or arrow keys |
| Stretch a hold or rush | drag its right end |
| Make it a tap / hold / rush | `T` / `H` / `R` |
| Grab several | Ctrl+click |
| Delete, undo, redo | `Del`, `Ctrl+Z`, `Ctrl+Y` |
| Zoom, scroll | Ctrl+wheel, wheel |
| Redo just one part | Shift-drag on the ruler or waveform, then **Regenerate range** |

White outline = you touched it, so regenerating leaves it alone. Yellow outline = I'm not so sure about this one…
Heads up: a note you **deleted** can come back if you regenerate that range.

Your original files are never modified. Not even a little. Projects live in `%LOCALAPPDATA%\YunYunChartForge`.

## ✦ Lyrics behind the notes (optional, very emotional)

If your song has timed lyrics, the package carries a `lyrics.json`. The game and YunYunLoader ignore it. A tiny extra plugin makes the words slam in behind the notes, PERFECT-style, while the song plays.

```powershell
dotnet build src/ChartForge.Lyrics -c Release
```

Copy `src/ChartForge.Lyrics/bin/Release/netstandard2.1/ChartForge.Lyrics.dll` into the game's `BepInEx/plugins` folder and restart. (The build expects the game in the default Steam location; otherwise add `-p:GameDir="..."`.) Opacity, size and timing are in `BepInEx/config/ChartForge.Lyrics.cfg`. Delete the DLL to make it stop.

⚠ This one is brand new and hasn't been proven in-game yet.

## ✦ What I can't do (yet… don't @ me)

- No separating vocals out of a song, and no writing down lyrics by listening.
- 4/4 time only.
- Charts are made from the music and checked by rules, not by a no-lifer with great taste. Play them and fix what feels off!


## ✦ Tests (proof I'm not a wannabe)

```powershell
dotnet run --project tests/ChartForge.Tests
```

Add `-- tempo` to run only the tests with that word in their name. Full run on a real song:

```powershell
dotnet run -c Release --project tests/ChartForge.Tests -- e2e "Audioslave - Like A Stone" out
```

---

**PSA from your friendly neighbourhood Receiver:** only chart songs you have the right to use, and don't pass copyrighted audio around. A fan project, not affiliated with the game's creators.

*Send Denpa responsibly. ✦*
