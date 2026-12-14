// Verifies a cherrystudio.sqlite written by the C# tools using real SQLite
// (node:sqlite). Opens read-write so the WAL frames the writer produced are
// applied by SQLite's own recovery code, then checks:
//   1. PRAGMA integrity_check == ok
//   2. every index over user_provider / user_model holds exactly one entry
//      per table row (full-scan count vs INDEXED-BY count per index)
//   3. exact-match index lookups agree with full-scan counts
// Usage: node tests/verify-cherry-db.js <path-to-cherrystudio.sqlite>
const { DatabaseSync } = require('node:sqlite');

const dbPath = process.argv[2];
if (!dbPath) {
  console.error('usage: node tests/verify-cherry-db.js <db>');
  process.exit(2);
}

const db = new DatabaseSync(dbPath); // read-write: applies + checkpoints WAL
let failures = 0;
const fail = (msg) => { console.log('FAIL ' + msg); failures++; };
const ok = (msg) => { console.log('OK   ' + msg); };

// 1. integrity
const integrity = db.prepare('PRAGMA integrity_check').all();
const integrityText = integrity.map((r) => Object.values(r)[0]).join('; ');
if (integrity.length === 1 && integrityText === 'ok') {
  ok('integrity_check: ok');
} else {
  fail('integrity_check: ' + integrityText);
}

const tables = ['user_provider', 'user_model'];
const counts = {};
for (const t of tables) {
  try {
    const row = db.prepare('SELECT count(*) AS c FROM "' + t + '"').get();
    counts[t] = Number(row.c);
    ok('COUNT ' + t + ' = ' + counts[t]);
  } catch (e) {
    fail('COUNT ' + t + ': ' + e.message);
    counts[t] = -1;
  }
}

// 2. index agreement: full-scan count vs INDEXED-BY count per index
const indexes = db.prepare(
  "SELECT name, tbl_name FROM sqlite_master WHERE type='index' " +
  "AND tbl_name IN ('user_provider','user_model') ORDER BY tbl_name, name"
).all();
for (const idx of indexes) {
  const t = idx.tbl_name;
  const name = idx.name;
  try {
    const viaIndex = db.prepare(
      'SELECT count(*) AS c FROM "' + t + '" INDEXED BY "' + name + '"'
    ).get();
    const viaIndexCount = Number(viaIndex.c);
    if (viaIndexCount === counts[t]) {
      ok('INDEX ' + name + ' (' + t + '): ' + viaIndexCount + ' = rows');
    } else {
      fail('INDEX ' + name + ' (' + t + '): ' + viaIndexCount +
        ' entries vs ' + counts[t] + ' rows');
    }
  } catch (e) {
    fail('INDEX ' + name + ': ' + e.message);
  }
}

// 3. exact-match lookups: PK via the autoindex (whenever rows exist), and
// provider_id via an explicit index (skipped when the database only has
// autoindexes, as the mini fixture does).
const pid = '171be41b-a7ff-4b90-813e-b09ad9064d91';
try {
  const first = db.prepare('SELECT id FROM user_model LIMIT 1').get();
  if (!first) {
    ok('LOOKUP pk: user_model empty, skipped');
  } else {
    const id = first.id;
    const scan = db.prepare(
      'SELECT count(*) AS c FROM user_model WHERE id = ?'
    ).get(id);
    const lookup = db.prepare(
      'SELECT count(*) AS c FROM user_model INDEXED BY ' +
      '"sqlite_autoindex_user_model_1" WHERE id = ?'
    ).get(id);
    if (Number(scan.c) === Number(lookup.c) && Number(scan.c) === 1) {
      ok('LOOKUP pk: 1 (scan == autoindex lookup)');
    } else {
      fail('LOOKUP pk: scan ' + Number(scan.c) + ' vs autoindex ' +
        Number(lookup.c));
    }
  }
} catch (e) {
  fail('LOOKUP pk: ' + e.message);
}
try {
  const candidates = db.prepare(
    "SELECT name FROM sqlite_master WHERE type='index' AND tbl_name='user_model' " +
    "AND sql IS NOT NULL AND sql LIKE '%provider_id%'"
  ).all();
  if (candidates.length === 0) {
    ok('LOOKUP provider_id: no explicit index in this database, skipped');
  } else {
    const scan = db.prepare(
      'SELECT count(*) AS c FROM user_model WHERE provider_id = ?'
    ).get(pid);
    const lookup = db.prepare(
      'SELECT count(*) AS c FROM user_model INDEXED BY "' + candidates[0].name +
      '" WHERE provider_id = ?'
    ).get(pid);
    if (Number(scan.c) === Number(lookup.c)) {
      ok('LOOKUP provider_id=' + pid.slice(0, 8) + ': ' + Number(scan.c) +
        ' (scan == ' + candidates[0].name + ' lookup)');
    } else {
      fail('LOOKUP provider_id=' + pid.slice(0, 8) + ': scan ' +
        Number(scan.c) + ' vs index ' + Number(lookup.c));
    }
  }
} catch (e) {
  fail('LOOKUP provider_id: ' + e.message);
}

db.close();
console.log(failures === 0 ? 'VERIFY PASS' : 'VERIFY FAIL (' + failures + ')');
process.exit(failures === 0 ? 0 : 1);