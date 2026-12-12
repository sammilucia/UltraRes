# UltraRes

Elegantly, automatically changes the display based on what exe's are running. Currently controls:
- Resolution
- Refresh rate
- HDR On/Off
- Color profile

A popup at the bottom of the screen shows what changed:

<img width="2559" height="1599" alt="Screenshot 2026-03-21 012744" src="https://github.com/user-attachments/assets/06ed154b-0587-4fc1-bfbe-b5329b428d74" />

## Quick changes

Right-click the tray icon to change the res / refresh / HDR / color profile:

<img width="453" height="276" alt="Screenshot 2026-03-21 015913" src="https://github.com/user-attachments/assets/ee30f762-24d0-49b6-b421-e43cfbdb628f" />

## Settings

Double-click the tray icon to open settings (or right-click > Settings).

You can add as many resolutions and refresh rates as your PC has.

After each option, type the exe names you'd like to use that setting (comma separated).

Type 'default' to specify what to use when those exes _aren't_ running. E.g:

<img width="728" height="1028" alt="image" src="https://github.com/user-attachments/assets/7295a6e5-37ef-4003-afaf-d44e6c9a8738" />

## Launching games through UltraRes (scaling)

UltraRes can run a game on a virtual display at a different resolution and scale it onto your monitor, a bit like gamescope:

- **Downscale**: render above native for supersampling (like DLDSR, but you choose the filter and sharpening)
- **FSR 1 / Lanczos**: render below native and upscale
- **Pixel-perfect**: render at half resolution and scale each pixel to an exact 2×2 block, for pixel-art games

To scale a game, start it through UltraRes. In Steam, open the game's **Properties → Launch Options** and enter:

```
"C:\Program Files\UltraRes\UltraRes.exe" %command%
```

Without options, UltraRes uses the game's **Scaling Overlay** profile from Settings, matched by exe name. If the game has no profile, it runs normally. Options override the profile:

| Option | Meaning |
| --- | --- |
| `-w`, `--width` / `-h`, `--height` | Render resolution (both required) |
| `-m`, `--mode` | `downscale`, `fsr1`, `lanczos-up` or `pixel-perfect` |
| `-f`, `--factor` | `1.78a`, `2.25a` or `4.0a`: render area relative to native |
| `-s`, `--sharpen` | `0`–`100` |

For example, render at 1280×720 and upscale with FSR:

```
"C:\Program Files\UltraRes\UltraRes.exe" -w 1280 -h 720 -m fsr1 %command%
```

This works for other launchers and shortcuts too: `UltraRes.exe [options] path\to\game.exe [game arguments]`.

While the game runs:
- The virtual display is the primary display, so the game opens on it in both borderless and exclusive fullscreen. Your monitor shows the scaled image.
- While the game has focus, the cursor is kept on the virtual display, so you can see and use it in the scaled image. Alt-Tab works as usual. Click the scaled image to return to the game.
- Your resolution, HDR and color profile settings for the game still apply to your physical monitor.

When the game and every process it started have exited, your displays go back to how they were. If UltraRes isn't running when you launch a game, it starts itself.

Requires the UltraRes virtual display driver. The virtual display is SDR only.

## Installing

Download the installer and run.
