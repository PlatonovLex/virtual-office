import { createServer } from 'node:http';
import { readFile, stat } from 'node:fs/promises';
import { fileURLToPath } from 'node:url';
import { resolve, relative, isAbsolute, extname } from 'node:path';

const root = fileURLToPath(new URL('./frontend/', import.meta.url));
const types = { '.html': 'text/html; charset=utf-8', '.js': 'text/javascript; charset=utf-8', '.mjs': 'text/javascript; charset=utf-8', '.css': 'text/css; charset=utf-8', '.png': 'image/png', '.svg': 'image/svg+xml', '.json': 'application/json; charset=utf-8' };
const server = createServer(async (req, res) => {
  res.setHeader('Cache-Control', 'no-store');
  res.setHeader('X-Content-Type-Options', 'nosniff');
  if (!['GET', 'HEAD'].includes(req.method)) { res.writeHead(405); return res.end(); }
  try {
    const pathname = decodeURIComponent(new URL(req.url, 'http://127.0.0.1').pathname);
    // Never emulate a real office API from the static preview.
    if (pathname.startsWith('/api/') || pathname.startsWith('/hubs/')) { res.writeHead(404, {'Content-Type': 'application/json'}); return res.end(JSON.stringify({ error: 'Static demo: backend is not running here.' })); }
    const file = resolve(root, '.' + (pathname === '/' ? '/index.html' : pathname));
    const rel = relative(root, file);
    if (rel.startsWith('..') || isAbsolute(rel)) { res.writeHead(403); return res.end(); }
    if (!(await stat(file)).isFile()) { res.writeHead(404); return res.end(); }
    const body = req.method === 'HEAD' ? undefined : await readFile(file);
    res.writeHead(200, { 'Content-Type': types[extname(file)] || 'application/octet-stream' });
    res.end(body);
  } catch (err) {
    res.writeHead(err instanceof URIError ? 400 : 404);
    res.end('Not found');
  }
});
server.listen(4177, '127.0.0.1', () => console.log('Virtual Office static DEMO: http://127.0.0.1:4177 (Ctrl+C to stop)'));
