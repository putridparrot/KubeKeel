# Icons

The sources are SVG:

- `src/KubePilot.UI/wwwroot/img/kubepilot.svg`: the mark (header, loading screen, favicon)
- `src/KubePilot.Desktop/appicon.svg`: the app icon (the mark in white on a blue tile)

The Desktop project's `appicon.ico` (Windows) and `appicon.png` (Linux/macOS window icon) are generated from
`appicon.svg`. After changing it:

```
cd tools/icons
npm install
npm run icons
```

`preview/` gets PNGs of both at 16–256px, for checking how they read at small sizes (not committed).
