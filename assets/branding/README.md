# BTHaven brand assets

The initial mark is an original, editable SVG set for the open-source project:

- `bthaven-mark.svg` — square app/repository mark;
- `bthaven-horizontal.svg` — README and website lockup;
- `bthaven-icon.svg` — simplified icon source for future Windows packaging.

The visual language combines a Bluetooth glyph with a protected harbor/orbit: the computer is the local haven where devices and audio routes meet. Colors are intentionally close to Windows blue while remaining project-owned.

## App icon

`bthaven-app-icon.png` is the master artwork for the packaged app icon (tray, taskbar, title bar, MSIX tiles). A plain white background around the rounded tile is fine; the corners are made transparent when the assets are generated. After replacing it, run:

```text
python tools/render_brand_assets.py
```

which rewrites `src/BTHaven.App/Assets/` (`AppIcon.ico` with 16-256 px sizes, the Square/Store/Lock tiles, the wide tile and the splash). Without the master file the script falls back to the original drawn mark; `--procedural` forces that, and `--icon`/`--out` use another source or folder.

