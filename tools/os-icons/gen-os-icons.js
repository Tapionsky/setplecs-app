// Generates Themes/OsIcons.xaml from the Simple Icons SVGs (CC0; licenses per icon as indicated).
// Normalizes the SVG path syntax (joined numbers, compact arc flags) to the format accepted by WPF.
const fs = require("fs"), p = require("path");
const [, , pkgDir, outFile] = process.argv;

const ICONS = [
  ["ubuntu", "Ubuntu"], ["debian", "Debian"], ["redhat", "Red Hat"], ["rockylinux", "Rocky Linux"], ["almalinux", "AlmaLinux"],
  ["centos", "CentOS"], ["opensuse", "openSUSE"], ["suse", "SUSE"], ["alpinelinux", "Alpine Linux"], ["raspberrypi", "Raspberry Pi"],
  ["linux", "Linux"], ["freebsd", "FreeBSD"], ["apple", "Apple"], ["fortinet", "Fortinet"], ["cisco", "Cisco"],
  ["mikrotik", "MikroTik"], ["huawei", "Huawei"], ["proxmox", "Proxmox"], ["archlinux", "Arch Linux"],
  ["linuxmint", "Linux Mint"], ["kalilinux", "Kali Linux"],
];

function tokenize(d) {
  const out = []; let i = 0; let cmd = null; let argIdx = 0;
  const isCmd = c => /[MmLlHhVvCcSsQqTtAaZz]/.test(c);
  const num = () => {
    const m = /^[+-]?(\d+\.?\d*|\.\d+)([eE][+-]?\d+)?/.exec(d.slice(i));
    if (!m) throw new Error("number expected at " + i + ": " + d.slice(i, i + 20));
    i += m[0].length; return m[0];
  };
  while (i < d.length) {
    const c = d[i];
    if (/[\s,]/.test(c)) { i++; continue; }
    if (isCmd(c)) { cmd = c; out.push(c); i++; argIdx = 0; continue; }
    if (cmd === null) throw new Error("path without a command");
    // Arc flags (4th and 5th arguments): a single 0/1 digit, they may be joined.
    if ((cmd === "a" || cmd === "A") && (argIdx % 7 === 3 || argIdx % 7 === 4)) {
      if (d[i] !== "0" && d[i] !== "1") throw new Error("invalid arc flag at " + i);
      out.push(d[i]); i++; argIdx++; continue;
    }
    out.push(num()); argIdx++;
  }
  return out.join(" ");
}

function forDarkTheme(hex) {
  const c = [0, 2, 4].map(i => parseInt(hex.slice(i, i + 2), 16) / 255);
  const lin = v => v <= 0.03928 ? v / 12.92 : Math.pow((v + 0.055) / 1.055, 2.4);
  const L = 0.2126 * lin(c[0]) + 0.7152 * lin(c[1]) + 0.0722 * lin(c[2]);
  if (L >= 0.12) return hex;
  const ivory = [0xF3, 0xEE, 0xE6].map(v => v / 255);
  const t = 0.72;
  return c.map((v, i) => Math.round((v * (1 - t) + ivory[i] * t) * 255).toString(16).padStart(2, "0")).join("").toUpperCase();
}
const data = JSON.parse(fs.readFileSync(p.join(pkgDir, "data", "simple-icons.json"), "utf8"));
const list = Array.isArray(data) ? data : data.icons;
const lines = [
  '<ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"',
  '                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">',
  "    <!-- Operating system logos (24×24, filled). Generated from Simple Icons " + JSON.parse(fs.readFileSync(p.join(pkgDir, "package.json"), "utf8")).version + " (CC0).",
  "         Debian: CC-BY-SA-3.0; Rocky Linux: CC-BY-SA-4.0. Trademarks belong to their owners; they are used only to identify the system.",
  "         Windows: Setplecs' own icon (Simple Icons does not include Microsoft logos). See THIRD-PARTY-NOTICES.txt. -->",
];
for (const [slug, title] of ICONS) {
  const svg = fs.readFileSync(p.join(pkgDir, "icons", slug + ".svg"), "utf8");
  const d = /\sd="([^"]+)"/.exec(svg)[1];
  const e = list.find(x => x.title === title);
  lines.push(`    <Geometry x:Key="Os.${slug}">F1 ${tokenize(d)}</Geometry>`);
  lines.push(`    <Color x:Key="OsColor.${slug}">#${forDarkTheme(e.hex)}</Color>`);
}
// Windows: four panes, our own drawing.
lines.push('    <Geometry x:Key="Os.windows">F1 M 1.5 1.5 L 11 1.5 L 11 11 L 1.5 11 Z M 13 1.5 L 22.5 1.5 L 22.5 11 L 13 11 Z M 1.5 13 L 11 13 L 11 22.5 L 1.5 22.5 Z M 13 13 L 22.5 13 L 22.5 22.5 L 13 22.5 Z</Geometry>');
lines.push('    <Color x:Key="OsColor.windows">#0078D4</Color>');
lines.push("</ResourceDictionary>");
fs.writeFileSync(outFile, lines.join("\r\n") + "\r\n", "utf8");
console.log("icons: " + (ICONS.length + 1));
