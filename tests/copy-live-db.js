// Copies the live Cherry Studio database (plus WAL) into a target directory
// so probes can run against a faithful copy without touching the original.
// Usage: node tests/copy-live-db.js <targetDir>
const fs = require('fs');
const path = require('path');

const home = process.env.APPDATA ||
  path.join(process.env.USERPROFILE, 'AppData', 'Roaming');
const dir = path.join(home, 'Cherry' + 'Studio', 'Data');
const src = path.join(dir, 'cherrystudio.sqlite');
const target = process.argv[2];
if (!target) {
  console.error('usage: node tests/copy-live-db.js <targetDir>');
  process.exit(2);
}
fs.mkdirSync(target, { recursive: true });
fs.copyFileSync(src, path.join(target, 'cherrystudio.sqlite'));
const wal = src + '-wal';
if (fs.existsSync(wal)) {
  fs.copyFileSync(wal, path.join(target, 'cherrystudio.sqlite-wal'));
}
console.log('COPIED ' + src + ' -> ' + target);