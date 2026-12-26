<!-- Draft for cyberps96/Shaderless. Post it before any PR. Fill in the [laptop] line first. -->
# Title: AMD test report (RADV, Steam) + changes I'd like to contribute

Hi! Thanks for Shaderless. You asked for AMD testers, so here are my results, plus some changes I made along the way.

## AMD results

RADV GFX1200, Mesa 25.2.8, Steam (native) on Zorin OS, GNOME on Wayland.

| Game | Compiled with Recorded Only | Already in the game's Steam cache |
|---|---|---|
| Lords of the Fallen | 26,864 shaders | 26,864 |
| ELDEN RING NIGHTREIGN | 8,253 shaders | 8,253 |

Compiling works, but it gave these two games nothing new: Steam's cache already had every shader. I haven't measured stutter.

[laptop: GPU, driver, distro and results]

## Problems I found in v0.3.0-beta

1. **The window can stop updating on GNOME Wayland (AMD).** Minimize and restore it during a compile: the app keeps working, but the window stays on its last frame. It happened with `GDK_BACKEND=x11` and not with native Wayland, same steps.
2. **NIGHTREIGN fails with "Unsupported game archive".** Its file names differ in case from the expected ones, and its archives need the native Oodle library, which was only loaded on Windows.
3. **On AMD, the compiled cache can go to the wrong Steam library.** My games are on a second drive, and the cache was written under `~/.local/share/Steam`, where the game doesn't read it.

![NIGHTREIGN failing in v0.3.0-beta](https://raw.githubusercontent.com/AlexandreGLopes/Shaderless/pr-material/images/01-before-nightreign-fails.png)

## What I changed

Everything is in [my fork](https://github.com/AlexandreGLopes/Shaderless). I can send it as separate PRs, in this order:

1. Window fix: native Wayland when there is no NVIDIA GPU
2. FromSoftware file names and Oodle on Linux
3. Mesa: find the right Steam library, compile into a separate folder, then compare / add / replace / undo
4. Stop button, a confirmation for very large compiles, tooltips
5. Optional: offline recording for two EasyAntiCheat games. It carries a **ban risk**, so I understand if you don't want it.

Which of these would you accept?
