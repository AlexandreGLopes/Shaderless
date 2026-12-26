# Outlines for the next PRs

Write each one only after the author answers the issue. Images are linked as
`https://raw.githubusercontent.com/AlexandreGLopes/Shaderless/pr-material/images/<file>`.

## PR 2: Read ELDEN RING NIGHTREIGN on Linux
- File names matched without regard to case; native Oodle on Linux, downloaded on demand, pinned by SHA-256, needs AVX2 and BMI2.
- Result: 56,410 shaders indexed instead of "Unsupported game archive". The game still needs a recording.
- Image: `01-before-nightreign-fails.png`

## PR 3: Mesa cache for native Steam games
- Finds the Steam library that holds the game; compiles into its own folder; compare / Add to Game / Replace / Undo with backups.
- Check with a real driver: a small test program created 42 shaders without Add to Game and 0 with it. Undo restored identical files.
- Image: `03-cache-buttons-sample-data.png` (sample data, say so)

## PR 4: Stop, large-compile confirmation, tooltips, steady percentage
- Image: `07-window-ok-wayland.png` (shows a stopped compile)

## PR 5 (optional): Offline Record
- Two games only, explicit confirmation every time, ban risk stated, nothing left in the game folder when EasyAntiCheat runs.
- Images: `02-offline-record-available.png`, `04-offline-record-dialog.png`, `05-offline-session-banner-sample-data.png` (sample data, say so)
