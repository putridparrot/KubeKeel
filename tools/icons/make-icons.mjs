// Renders the KubeKeel app icon SVG to PNGs and packs them into a Windows .ico (PNG-compressed entries,
// supported since Windows Vista). Also writes previews of the mark for checking it by eye.
//   cd tools/icons && npm install && npm run icons
import { Resvg } from "@resvg/resvg-js";
import { readFileSync, writeFileSync, mkdirSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

const here = dirname(fileURLToPath(import.meta.url));
const root = join(here, "..", "..");
const desktop = join(root, "src", "KubeKeel.Desktop");
const appIcon = join(desktop, "appicon.svg");
const mark = join(root, "src", "KubeKeel.UI", "wwwroot", "img", "KubeKeel.svg");

const render = (file, size) => new Resvg(readFileSync(file), { fitTo: { mode: "width", value: size } }).render().asPng();

const sizes = [16, 24, 32, 48, 64, 128, 256];
const images = sizes.map(size => ({ size, png: render(appIcon, size) }));

// ICONDIR (6 bytes) + one ICONDIRENTRY (16 bytes) per image, then the PNG data
const header = Buffer.alloc(6 + 16 * images.length);
header.writeUInt16LE(0, 0);             // reserved
header.writeUInt16LE(1, 2);             // type: icon
header.writeUInt16LE(images.length, 4);
let offset = header.length;
images.forEach(({ size, png }, i) => {
    const entry = 6 + 16 * i;
    header.writeUInt8(size >= 256 ? 0 : size, entry);     // width (0 means 256)
    header.writeUInt8(size >= 256 ? 0 : size, entry + 1); // height
    header.writeUInt8(0, entry + 2);                      // palette size
    header.writeUInt8(0, entry + 3);                      // reserved
    header.writeUInt16LE(1, entry + 4);                   // colour planes
    header.writeUInt16LE(32, entry + 6);                  // bits per pixel
    header.writeUInt32LE(png.length, entry + 8);
    header.writeUInt32LE(offset, entry + 12);
    offset += png.length;
});

writeFileSync(join(desktop, "appicon.ico"), Buffer.concat([header, ...images.map(i => i.png)]));
writeFileSync(join(desktop, "appicon.png"), images.at(-1).png);

// the Microsoft Store package's logos (tools/packaging/msix): square ones, plus the wide tile with the icon centred
const assets = join(root, "tools", "packaging", "msix", "Assets");
mkdirSync(assets, { recursive: true });
const centred = (width, height, size) => {
    const icon = render(appIcon, size).toString("base64");
    const svg = `<svg xmlns="http://www.w3.org/2000/svg" width="${width}" height="${height}" viewBox="0 0 ${width} ${height}">` +
        `<image x="${(width - size) / 2}" y="${(height - size) / 2}" width="${size}" height="${size}" href="data:image/png;base64,${icon}"/></svg>`;
    return new Resvg(svg).render().asPng();
};
const store = {
    "StoreLogo.png": render(appIcon, 50),
    "Square44x44Logo.png": render(appIcon, 44),
    "Square150x150Logo.png": render(appIcon, 150),
    "Wide310x150Logo.png": centred(310, 150, 120),
    // the taskbar and Start menu use these without a tile behind them ("unplated"), at each size Windows asks for
    ...Object.fromEntries([16, 24, 32, 48, 256].map(size =>
        [`Square44x44Logo.targetsize-${size}_altform-unplated.png`, render(appIcon, size)]))
};
for (const [name, png] of Object.entries(store)) {
    writeFileSync(join(assets, name), png);
}

// previews (not committed): the mark and the icon at a few sizes, to check how they read when small
const previews = join(here, "preview");
mkdirSync(previews, { recursive: true });
for (const size of [16, 32, 64, 256]) {
    writeFileSync(join(previews, `appicon-${size}.png`), render(appIcon, size));
    writeFileSync(join(previews, `mark-${size}.png`), render(mark, size));
}

console.log(`appicon.ico (${sizes.join(", ")}px) and appicon.png written to ${desktop}`);
