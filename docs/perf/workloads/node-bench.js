const { performance } = require('perf_hooks');
const crypto = require('crypto'), zlib = require('zlib');
function t(name, f) { const s = performance.now(); f(); console.log(`${name}: ${((performance.now() - s) / 1000).toFixed(2)} s`); }
t('fib(27)', () => { const fib = n => n < 2 ? n : fib(n - 1) + fib(n - 2); fib(27); });
t('array sort 200k', () => { const a = Array.from({ length: 200000 }, (_, i) => (i * 7919) % 200003); a.sort((x, y) => x - y); });
t('Map/string 200k', () => { const m = new Map(); for (let i = 0; i < 200000; i++) m.set('k' + i, i); let s = 0; for (const [k, v] of m) s += k.length + v; });
t('JSON 2MB x5', () => { const o = Array.from({ length: 20000 }, (_, i) => ({ id: i, name: 'n' + i, tags: ['a', 'b'], v: i / 3 })); for (let i = 0; i < 5; i++) JSON.parse(JSON.stringify(o)); });
t('regex 50k', () => { const re = /(\w+)@(\w+)\.com/; let c = 0; for (let i = 0; i < 50000; i++) if (re.test('user' + i + '@host.com')) c++; });
const buf = crypto.randomBytes(8 << 20);
t('sha256 8MiB', () => crypto.createHash('sha256').update(buf).digest());
t('aes-256-gcm 8MiB', () => { const c = crypto.createCipheriv('aes-256-gcm', crypto.randomBytes(32), crypto.randomBytes(12)); c.update(buf); c.final(); });
const text = Buffer.from('lorem ipsum dolor sit amet '.repeat(80000));
t('gzip 2MB', () => zlib.gzipSync(text));
