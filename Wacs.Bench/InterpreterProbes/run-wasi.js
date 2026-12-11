const { WASI } = require('node:wasi'); const fs = require('fs');
const wasi = new WASI({ version: 'preview1', args: ['coremark'], env: {}, returnOnExit: true });
const mod = new WebAssembly.Module(fs.readFileSync(process.argv[2]));
const inst = new WebAssembly.Instance(mod, { wasi_snapshot_preview1: wasi.wasiImport });
const t = Date.now(); let code;
try { code = wasi.start(inst); } catch (e) { console.error('trap', e); }
console.error('exit', code, 'ms', Date.now() - t);
if (process.argv[3]) {
  const c = []; for (let i = 0; ; i++) { const g = inst.exports['__c' + i]; if (!g) break; c.push(g.value.toString()); }
  fs.writeFileSync(process.argv[3], JSON.stringify(c));
}
