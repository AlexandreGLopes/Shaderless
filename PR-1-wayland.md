<!-- Draft. Base: cyberps96/Shaderless main. The branch must hold ONLY this fix. -->
# Title: Use native Wayland when there is no NVIDIA GPU, so the window doesn't freeze

## Problem

On GNOME Wayland with an AMD GPU (WebKitGTK 2.52), minimizing and restoring the window during a compile can leave it stuck on its last frame. The compile goes on and the buttons still work, but nothing is redrawn. Reloading the page or minimizing again doesn't help.

![Window stuck at 5% while the compile continues](https://raw.githubusercontent.com/AlexandreGLopes/Shaderless/pr-material/images/06-window-frozen-x11.png)

## Change

- The app picks the GDK backend at startup: `wayland,x11` on a Wayland session without an NVIDIA GPU, `x11` everywhere else (as today). Hybrid laptops with an NVIDIA GPU stay on `x11`.
- `SHADERLESS_WINDOW_BACKEND=x11|wayland` overrides it.
- The value isn't passed on to Steam or to games started from the app.
- `run-gui.sh` no longer exports `GDK_BACKEND`.

## Testing

- AMD desktop (Radeon RX 9060 XT, Mesa 25.2.8, Zorin OS 18.2, GNOME 46 Wayland, WebKitGTK 2.52.6), same steps on the real app: it froze with `x11`, and didn't with native Wayland.
- NVIDIA hybrid laptop (Intel UHD + RTX 4050 Laptop, driver 595.112.07, Zorin OS 18.2, GNOME 46 Wayland, WebKitGTK 2.52.6): the app logs `Window backend: x11 (NVIDIA GPU)` and keeps the current behavior. The window opened and worked through several compiles; I didn't try the minimize steps there.
- Unit tests for the choice, the NVIDIA detection and the child environment.
- I don't know what exactly triggers this in WebKitGTK. NVIDIA and X11 sessions may still freeze.

🤖 Generated with [Claude Code](https://claude.com/claude-code)
