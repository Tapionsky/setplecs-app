// Generates the Setplecs brand assets from design/ (run: npm install && node make-assets.mjs).
// - logo-light.png: original horizontal logo with the name in ivory (variant for a graphite background).
// - logo-dark.png: original logo, cropped (for light backgrounds: installer, documentation).
// - symbol.png: symbol on its own.
// - setplecs.ico / icon-256.png: desktop icon cropped from the brand sheet.
import fs from 'fs'; import path from 'path'; import { PNG } from 'pngjs';
const root = path.resolve(import.meta.dirname, '../..');
const out = path.join(root, 'src/Setplecs.App/Assets/brand');
fs.mkdirSync(out, { recursive: true });
const read = f => PNG.sync.read(fs.readFileSync(path.join(root, 'design', f)));
const IVORY = [0xF3, 0xEE, 0xE6];

function bbox(img, pred, x0=0, y0=0, x1=img.width, y1=img.height) {
  let minX=1e9,minY=1e9,maxX=-1,maxY=-1;
  for (let y=y0;y<y1;y++) for (let x=x0;x<x1;x++) { const i=(y*img.width+x)*4;
    if (pred(img.data[i],img.data[i+1],img.data[i+2],img.data[i+3],x,y)) { if(x<minX)minX=x; if(x>maxX)maxX=x; if(y<minY)minY=y; if(y>maxY)maxY=y; } }
  return {x:minX,y:minY,w:maxX-minX+1,h:maxY-minY+1};
}
function crop(img, b, pad=0) {
  const w=b.w+2*pad, h=b.h+2*pad, o=new PNG({width:w,height:h});
  o.data.fill(0);
  for (let y=0;y<b.h;y++) for (let x=0;x<b.w;x++) {
    const si=((b.y+y)*img.width+(b.x+x))*4, di=((y+pad)*w+(x+pad))*4;
    img.data.copy(o.data, di, si, si+4);
  }
  return o;
}
// Area reduction with premultiplied alpha (no halo artifacts).
function resize(img, W, H) {
  const o=new PNG({width:W,height:H}); const sx=img.width/W, sy=img.height/H;
  for (let Y=0;Y<H;Y++) for (let X=0;X<W;X++) {
    let r=0,g=0,b=0,a=0,n=0;
    const xa=Math.floor(X*sx), xb=Math.max(xa+1,Math.floor((X+1)*sx)), ya=Math.floor(Y*sy), yb=Math.max(ya+1,Math.floor((Y+1)*sy));
    for (let y=ya;y<yb;y++) for (let x=xa;x<xb;x++) { const i=(y*img.width+x)*4, al=img.data[i+3]/255;
      r+=img.data[i]*al; g+=img.data[i+1]*al; b+=img.data[i+2]*al; a+=al; n++; }
    const i=(Y*W+X)*4;
    o.data[i]=a?r/a:0; o.data[i+1]=a?g/a:0; o.data[i+2]=a?b/a:0; o.data[i+3]=Math.round(255*a/n);
  }
  return o;
}
const isRed = (r,g,b) => r > 140 && r - g > 70 && r - b > 70;
const write = (img, f) => { fs.writeFileSync(path.join(out, f), PNG.sync.write(img)); console.log('→', f, img.width+'x'+img.height); };

// Logo: clean the scan noise (isolated pixels with low alpha) and crop to the content.
const logo = read('setplecs-logo.png');
for (let i=0;i<logo.data.length;i+=4) if (logo.data[i+3] < 40) logo.data[i+3]=0;
const lb = bbox(logo, (r,g,b,a) => a > 128);
const logoC = crop(logo, lb, 8);
const H = 120, W = Math.round(logoC.width * H / logoC.height);
write(resize(logoC, W, H), 'logo-dark.png');
const light = new PNG({width:logoC.width,height:logoC.height}); logoC.data.copy(light.data);
for (let i=0;i<light.data.length;i+=4) {
  const [r,g,b]=[light.data[i],light.data[i+1],light.data[i+2]];
  if (light.data[i+3] && !isRed(r,g,b)) { light.data[i]=IVORY[0]; light.data[i+1]=IVORY[1]; light.data[i+2]=IVORY[2]; }
}
write(resize(light, W, H), 'logo-light.png');

// Symbol: red columns to the left of the first empty gap.
const sb = bbox(logoC, (r,g,b,a) => a>128 && isRed(r,g,b));
const sym = crop(logoC, sb, 4);
write(resize(sym, Math.round(sym.width*128/sym.height), 128), 'symbol.png');

// Desktop icon: rounded graphite square from the brand sheet.
const sheet = read('brand-and-icon.png');
const ib = bbox(sheet, (r,g,b) => r<60 && g<60 && b<70, 0, 420, 520, 850);
const side = Math.max(ib.w, ib.h);
const icon = crop(sheet, {x:ib.x - Math.floor((side-ib.w)/2), y:ib.y - Math.floor((side-ib.h)/2), w:side, h:side}, 0);
const BEIGE=[251,240,227];
for (let i=0;i<icon.data.length;i+=4) {
  const d=Math.hypot(icon.data[i]-BEIGE[0],icon.data[i+1]-BEIGE[1],icon.data[i+2]-BEIGE[2]);
  const a=Math.min(1, d/90);
  icon.data[i+3]=Math.round(255*a);
  if (a>0 && a<1) { for (let c=0;c<3;c++) icon.data[i+c]=Math.max(0,Math.min(255,(icon.data[i+c]-BEIGE[c]*(1-a))/a)); }
}
const sizes=[256,128,64,48,32,24,16];
const pngs=sizes.map(s=>PNG.sync.write(resize(icon,s,s)));
fs.writeFileSync(path.join(out,'icon-256.png'), pngs[0]);
// ICO with embedded PNG images (supported since Windows Vista).
const header=Buffer.alloc(6); header.writeUInt16LE(0,0); header.writeUInt16LE(1,2); header.writeUInt16LE(sizes.length,4);
const dir=Buffer.alloc(16*sizes.length); let offset=6+dir.length;
sizes.forEach((s,k)=>{ const e=k*16; dir[e]=s>=256?0:s; dir[e+1]=s>=256?0:s; dir[e+2]=0; dir[e+3]=0;
  dir.writeUInt16LE(1,e+4); dir.writeUInt16LE(32,e+6); dir.writeUInt32LE(pngs[k].length,e+8); dir.writeUInt32LE(offset,e+12); offset+=pngs[k].length; });
fs.writeFileSync(path.join(out,'setplecs.ico'), Buffer.concat([header,dir,...pngs]));
console.log('→ setplecs.ico', sizes.join(','), 'from crop', ib);
