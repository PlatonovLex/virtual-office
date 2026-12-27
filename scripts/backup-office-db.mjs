// Consistent online backup of just the explicitly named Virtual Office SQLite file.
import { DatabaseSync, backup } from 'node:sqlite';
import { resolve, dirname, basename } from 'node:path';
import { existsSync } from 'node:fs';
const [source, destination] = process.argv.slice(2).map(resolvePath => resolve(resolvePath));
if (!source || !destination || basename(source) !== 'virtual-office.db' ||
    dirname(source) !== dirname(destination) || !/^backup-before-managed-[a-f0-9]{32}\.db$/.test(basename(destination)) ||
    !existsSync(source) || existsSync(destination)) throw new Error('Refusing unexpected backup paths');
const src = new DatabaseSync(source, { readOnly: true });
try { await backup(src, destination); } finally { src.close(); }
const check = new DatabaseSync(destination, { readOnly: true });
try {
    if (check.prepare('PRAGMA integrity_check').get().integrity_check !== 'ok' ||
        check.prepare('PRAGMA foreign_key_check').all().length) throw new Error('Backup failed integrity checks');
    console.log('Verified online SQLite backup: ' + basename(destination));
} finally { check.close(); }
