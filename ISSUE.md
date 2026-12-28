<!-- Draft for cyberps96/Shaderless. Post it before any PR. -->
# Title: AMD and NVIDIA test report (Steam) + changes I'd like to contribute

Hi! Thanks for Shaderless. You asked for AMD testers, so here are my results from an AMD desktop and an NVIDIA laptop, plus some changes I made along the way.

## Test machines

| | Desktop | Laptop |
|---|---|---|
| Model | Custom build, ASRock A520M-HVS | Acer Nitro ANV15-51 |
| CPU | AMD Ryzen 5 5500X3D (12 threads) | Intel Core i7-13620H (16 threads) |
| RAM | 32 GB | 32 GB |
| GPU | AMD Radeon RX 9060 XT 16 GB (RADV GFX1200) | NVIDIA GeForce RTX 4050 Laptop (hybrid with Intel UHD, PRIME offload) |
| Driver | Mesa 25.2.8 (RADV) | NVIDIA 595.112.07 (Intel: Mesa 25.2.8) |
| OS | Zorin OS 18.2, GNOME 46 on Wayland, kernel 7.0.0 | Zorin OS 18.2, GNOME 46 on Wayland, kernel 7.0.0 |
| WebKitGTK | 2.52.6 | 2.52.6 |
| Steam / Proton | native Steam, Proton 11.0 (Lords of the Fallen) and GE-Proton10-34 (NIGHTREIGN) | native Steam, GE-Proton10-34 |

## AMD results (desktop)

| Game | Compiled with Recorded Only | Already in the game's Steam cache |
|---|---|---|
| Lords of the Fallen | 26,864 shaders | 26,864 |
| ELDEN RING NIGHTREIGN | 8,253 shaders | 8,253 |

Compiling works, but it gave these two games nothing new: Steam's cache already had every shader. I haven't measured stutter.

## NVIDIA results (laptop)

ELDEN RING NIGHTREIGN, 6,889 recorded pipelines, Recorded Only:
- The compiled NVIDIA cache keys match the game's: after deleting the cache and playing 5 minutes normally, 5,007 of the 5,008 compiled entries showed up in the cache the game wrote by itself. The 32-byte header was identical.
- A compiled file placed as an extra `shaderless_partN` (via your Proton hook) is read by the driver even when its zstd dictionary differs from the game's file: in the same 5 minutes the game then wrote only 28 new entries instead of 5,035.

ELDEN RING (1245620): offline recording works the same way as NIGHTREIGN (2,754 pipelines in a first short session). Compiled: 232 new shaders, 2,660 already in the game's cache.

## Problems I found in v0.3.0-beta

1. **The window can stop updating on GNOME Wayland (AMD).** Minimize and restore it during a compile: the app keeps working, but the window stays on its last frame. It happened with `GDK_BACKEND=x11` and not with native Wayland, same steps.
2. **NIGHTREIGN fails with "Unsupported game archive".** Its file names differ in case from the expected ones, and its archives need the native Oodle library, which was only loaded on Windows.
3. **On AMD, the compiled cache can go to the wrong Steam library.** My games are on a second drive, and the cache was written under `~/.local/share/Steam`, where the game doesn't read it.
4. **On NVIDIA, the first compile of a game deletes the cache the game built, with no backup.** With no `shaderless_runtime.stamp` yet, `PrepareDriverCachesForWarmer` treats the runtime as changed and deletes the GLCache `.bin`/`.toc` files and the vkd3d cache. On NIGHTREIGN the card went from 311.8 MB to 42.78 MB, and everything the game had compiled outside the recording was lost.
5. **The library scan can hang at startup (race).** `Photino::Show` saves the SIGCHLD handler, creates the WebKit window and restores what it saved. If .NET installs its own handler in between (it does so with the first process it starts, here `vulkaninfo`), it gets lost, `WaitForExitAsync` never returns and the game list never loads. I didn't hit it in 40 launches of the unmodified v0.3.0-beta, but delaying the startup detection by 60–85 ms made it hang in 10 of 12. My fork, which has the same startup scan, hung on its own until I fixed it.

![NIGHTREIGN failing in v0.3.0-beta](https://raw.githubusercontent.com/AlexandreGLopes/Shaderless/pr-material/images/01-before-nightreign-fails.png)

![NVIDIA: the game's cache before and after the first compile](https://raw.githubusercontent.com/AlexandreGLopes/Shaderless/pr-material/images/08-nvidia-direct-compile-shrank-game-cache.png)

## What I changed

Everything is in [my fork](https://github.com/AlexandreGLopes/Shaderless). I can send it as separate PRs, in this order:

1. Window fix: native Wayland when there is no NVIDIA GPU
2. FromSoftware file names and Oodle on Linux
3. Mesa: find the right Steam library, compile into a separate folder, then compare / add / replace / undo
4. NVIDIA: the same separate folder and compare / add / replace / undo, and a backup instead of a delete when a compile resets the game's cache
5. Stop button, a confirmation for very large compiles, tooltips
6. Optional: offline recording for three EasyAntiCheat games (Lords of the Fallen, ELDEN RING, ELDEN RING NIGHTREIGN). It carries a **ban risk**, so I understand if you don't want it. A follow-up could allow it, behind an option that is off by default, for any game whose `EasyAntiCheat/settings.json` names its exe.
7. Startup scan hang: keep .NET's SIGCHLD handler when the window is created. Small and independent of the others, so it can go in at any point.

![Compiled, not applied: compare, Add to Game and Replace on NVIDIA](https://raw.githubusercontent.com/AlexandreGLopes/Shaderless/pr-material/images/09-nvidia-compiled-not-applied-and-elden-ring.png)

Which of these would you accept?
