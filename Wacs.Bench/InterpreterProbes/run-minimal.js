const fs = require('fs'), crypto = require('crypto'); let calls = 0; const script = process.argv[3] ? +process.argv[3] : -1;
const mod = new WebAssembly.Module(fs.readFileSync(process.argv[2]));
const inst = new WebAssembly.Instance(mod, { env: { clock_ms: () => { calls++; return script >= 0 ? calls * script : performance.now() | 0; } } });
const t = performance.now(); const r = inst.exports.run();
const hash = crypto.createHash('sha256').update(Buffer.from(inst.exports.memory.buffer)).digest('hex').slice(0, 16).toUpperCase();
console.log('node run()=' + r, 'wall_ms=' + ((performance.now() - t) | 0), 'clock_calls=' + calls, 'memhash=' + hash);
