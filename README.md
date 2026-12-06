# Background Autosave for Cities: Skylines II

<img src="BackgroundAutosave-logo.png" alt="White floppy disk with a circular save arrow on a navy background" width="120">

Background Autosave reduces the longest interruptions during periodic saves. The mod lets Cities: Skylines II capture a consistent city snapshot at its normal serialization point, then spreads compression and disk writes across subsequent frames.

[Install from Paradox Mods](https://mods.paradoxplaza.com/mods/168878/Windows) · [Download the Windows ZIP](https://github.com/goncalofrankefranco/background-autosave-cs2/releases/tag/v1.2.1)

## Installation and compatibility

- **Paradox Mods**. Subscribe, enable Background Autosave in your active playset, and restart the game.
- **Manual install**. Close the game and extract the release ZIP into `%USERPROFILE%\AppData\LocalLow\Colossal Order\Cities Skylines II\Mods`. The result should include `Mods\BackgroundAutosave\BackgroundAutosave.dll` and `0Harmony.dll` side by side. Use one install method per PC.
- **Game builds**. The autosave patch targets the Windows Xbox PC build of **1.6.4f1**. The game uses its original autosave on other binaries, including **1.7.0**. Release **1.2.1** packages the same mod code as **1.2**.
- **Multiplayer**. Install the same version by the same method on the host and each client. Keep the host's game autosave enabled and **Ignore Mod Compatibility Checks** off. The multiplayer integration was developed against **CS2 Multiplayer Mod 0.1.7.4**.

## How it works

The mod intercepts the periodic autosave path. It completes the dependencies for each buffer before handing it to the game's native compression and write jobs. A per-frame submission budget limits how much work starts in one update. A 256 MiB soft threshold on completed buffers lets the stock writer drain the queue if the backlog grows. Buffers still being filled can take memory above that threshold.

The save task stays open until the native writer closes the stream. The game still manages `.cok` packaging, save previews, rotation, and retention. The initial snapshot can still cause a visible hitch in large cities.

Separately, the mod registers its own name with CS2 Multiplayer Mod and leaves the peer manifest checks active. On the tested multiplayer binary, it extends the silence timeout for an established connection from 10 to 30 seconds. That gives short stalls more time to recover and can delay detection of an unresponsive player by up to 20 seconds. Joins, reconnects, and desync recovery can still require a full city transfer.

## Measured results

Two local runs used the same city. Each compared consecutive stock and modified autosaves after a warmup.

| Run | Longest stock main-loop gap | Longest gap with mod | Reduction |
| --- | ---: | ---: | ---: |
| 1 | 775 ms | 662 ms | 15% |
| 2 | 820 ms | 765 ms | 7% |

Total save time was about 1.5–1.7 seconds in both modes. The game reloaded the autosave at the captured simulation tick and resumed. The multiplayer mod was loaded during these runs with zero remote players connected. A separate offline test used the real multiplayer session handler to verify recovery after 20 seconds of silence, expiry after 30 seconds, and the existing handshake and world-load timeouts.

## Build and verify

Run these commands in PowerShell on Windows with Cities: Skylines II installed.

```powershell
.\Build.ps1
powershell.exe -NoProfile -File .\CheckTimeout.ps1
```

`Build.ps1` uses the installed game assemblies and downloads hash-checked copies of Roslyn and Harmony from NuGet. It produces `BackgroundAutosave.zip`. Use `-GameDir` when the game is installed elsewhere. The timeout check requires the tested CS2 Multiplayer Mod 0.1.7.4 DLL. Pass `-MultiplayerDll` to point to a saved copy of that version.

For the optional save round-trip check, run `.\Build.ps1 -BuildCheck`. The test DLL is written to `%TEMP%\BackgroundAutosaveBuild\Check`. With the game closed and the player mod installed, place the test DLL in its own `Mods\BackgroundAutosaveCheck` folder, create an empty `%TEMP%\BackgroundAutosave.run-once` file, and launch to the main menu. The check reads a local manual save and writes the test autosave into a transient database. It returns to the menu and reports to `%TEMP%\BackgroundAutosave.check.txt`. Remove the check folder when finished.

For troubleshooting, open `Logs\BackgroundAutosave.log` in the game's user-data directory. The recorded buffer submission time measures wall time across frames.

The downloadable package includes Harmony 2.3.3 under its [MIT license](Harmony-LICENSE.txt).
