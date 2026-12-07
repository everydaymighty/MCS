// Each test file gets its own throwaway packs folder (set before requiring src/).
const fs = require('fs');
const os = require('os');
const path = require('path');

const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'mcserver-test-'));
process.env.MCSERVER_PACKS_DIR = path.join(tmp, 'packs');
fs.mkdirSync(process.env.MCSERVER_PACKS_DIR, { recursive: true });
process.env.MCSERVER_DATA_DIR = tmp; // downloaded Java would go here

/** Build a zip with entry names used verbatim (even "../" ones). */
function makeZip(entries) {
  const AdmZip = require('adm-zip');
  const zip = new AdmZip();
  let i = 0;
  for (const [name, content] of Object.entries(entries)) {
    // addFile() cleans up "../" names, so add under a temp name and rename.
    const tmpName = `__entry${i++}`;
    zip.addFile(tmpName, Buffer.from(content));
    zip.getEntry(tmpName).entryName = name;
  }
  return new AdmZip(zip.toBuffer()); // re-read so lookups by the real names work
}

module.exports = { tmp, PACKS: process.env.MCSERVER_PACKS_DIR, makeZip };
