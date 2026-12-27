# Outlines for the next PRs

Write each one only after the author answers the issue. Images are linked as
`https://raw.githubusercontent.com/AlexandreGLopes/Shaderless/pr-material/images/<file>`.
Each PR states the machine it was tested on (table in `ISSUE.md`).

## PR 2: Read ELDEN RING NIGHTREIGN on Linux
- File names matched without regard to case; native Oodle on Linux, downloaded on demand, pinned by SHA-256, needs AVX2 and BMI2.
- Result: 56,410 shaders indexed instead of "Unsupported game archive". The game still needs a recording.
- Tested on: AMD desktop.
- Image: `01-before-nightreign-fails.png`

## PR 3: Mesa cache for native Steam games
- Finds the Steam library that holds the game; compiles into its own folder; compare / Add to Game / Replace / Undo with backups.
- Check with a real driver: a small test program created 42 shaders without Add to Game and 0 with it. Undo restored identical files.
- Tested on: AMD desktop.
- Image: `03-cache-buttons-sample-data.png` (sample data, say so)

## PR 4: NVIDIA cache for native Steam games (on top of PR 3)
- Commits `2704197` (backup instead of delete) and `643fd99` (separate folder, NVDC format) in the fork. The first can go alone if PR 3 isn't accepted: it only changes `PrepareDriverCachesForWarmer`.
- **Problem:** the first compile of a game deletes the GLCache and vkd3d files the game built, without a backup (no runtime stamp yet counts as a runtime change). NIGHTREIGN: 311.8 MB to 42.78 MB.
- **Change:** compile into `compiled/<appid>/nvidiav1/GLCache`, with the game's GLCache read only as the dictionary donor. Compare keys per leaf folder. Add to Game writes new `shaderless_partN` files (the compiled `_NVDICT_` record first, records copied without recompressing, each part under the size limit) and never touches existing files; it refuses a different header and needs the Proton hook. Replace swaps the compiled pairs and keeps `steam_shader_cache`. Backups, Undo and recovery as in PR 3.
- **Measured on the laptop (RTX 4050 Laptop, 595.112.07, GE-Proton10-34), NIGHTREIGN:**
  - Same keys: 5,007 of 5,008 compiled entries were in the cache the game wrote by itself in 5 minutes of play; identical 32-byte header.
  - A part with a different dictionary is read: with only the compiled file as `shaderless_part1`, the game wrote 28 new entries instead of 5,035.
  - Full flow in the app: Recorded Only left the game's cache byte-identical; compare said `1 new, 5,007 already, 28 only in the game's` (and the compiled cache got the game's dictionary from the donor); Add to Game created `shaderless_part1`, which the game process received in `__GL_SHADER_DISK_CACHE_READ_ONLY_APP_NAME` and kept open; Undo with the game open was refused; Undo after closing restored identical hashes.
  - Add on copies of real files (1,000 of the game's keys, compiled file from another dictionary): a part with the 4,034 missing keys, records byte-identical to the compiled ones; a second Add did nothing.
- Not tested: a Proton without the hook; Flatpak, Heroic and Lutris (they only get the backup).
- Images: `08-nvidia-direct-compile-shrank-game-cache.png` (problem), `09-nvidia-compiled-not-applied-and-elden-ring.png` (result)

## PR 5: Stop, large-compile confirmation, tooltips, steady percentage
- Tested on: AMD desktop.
- Image: `07-window-ok-wayland.png` (shows a stopped compile)

## PR 6 (optional): Offline Record
- Three games: Lords of the Fallen (1501750), ELDEN RING (1245620), ELDEN RING NIGHTREIGN (2622380). Explicit confirmation every time, ban risk stated, nothing left in the game folder when EasyAntiCheat runs.
- Tested on: AMD desktop (Lords of the Fallen, 9 min, 17,433 pipelines; NIGHTREIGN, 5 min) and NVIDIA laptop (NIGHTREIGN, 6,889 pipelines; ELDEN RING, 2,754 pipelines). No EasyAntiCheat process was running during the sessions that were watched (Lords of the Fallen, ELDEN RING), where the game ran its own exe. After every session, the folder held no Shaderless file a few seconds after closing.
- Images: `02-offline-record-available.png`, `04-offline-record-dialog.png`, `05-offline-session-banner-sample-data.png` (sample data, say so), `09-nvidia-compiled-not-applied-and-elden-ring.png` (ELDEN RING with Offline Record)
