(function createStateStore(io, encode) {
  // Single writer. Inactive slot is fully checked before publishing its manifest.
  const chunkSize = 20000, maxParts = 32;
  const manifestName = name => name + ".manifest";
  const partName = (name, slot, i) => name + ".part-" + slot + "-" + i;
  const hash = text => encode.sha256(encode.utf8(text));
  async function manifest(name) {
    const raw = await io.read(manifestName(name));
    if (raw === null) return null;
    const m = JSON.parse(raw);
    if (m?.version !== 1 || !["a","b"].includes(m.slot) ||
        !Number.isSafeInteger(m.length) || m.length < 0 ||
        !Array.isArray(m.parts) || m.parts.length < 1 || m.parts.length > maxParts ||
        !/^[a-f0-9]{64}$/.test(m.hash) ||
        m.parts.some(p => !Number.isSafeInteger(p.length) || p.length < 0 || p.length > chunkSize || !/^[a-f0-9]{64}$/.test(p.hash)))
      throw Error("invalid state manifest");
    return m;
  }
  async function read(name) {
    const m = await manifest(name);
    if (!m) return io.read(name);
    let text = "";
    for (let i = 0; i < m.parts.length; i++) {
      const p = await io.read(partName(name,m.slot,i));
      if (typeof p !== "string" || p.length !== m.parts[i].length || hash(p) !== m.parts[i].hash)
        throw Error("state part missing or invalid");
      text += p;
    }
    if (text.length !== m.length || hash(text) !== m.hash) throw Error("state checksum mismatch");
    return text;
  }
  async function write(name, text) {
    if (typeof text !== "string") throw Error("state must be text");
    const prev = await manifest(name);
    if (prev && prev.hash === hash(text) && await read(name) === text) return;
    const parts = [];
    let offset = 0;
    do {
      let end = Math.min(text.length, offset + chunkSize);
      // Never cut between the two UTF-16 code units of an astral character.
      if (end < text.length && /[\uD800-\uDBFF]/.test(text[end-1]) && /[\uDC00-\uDFFF]/.test(text[end])) end--;
      const part = text.slice(offset,end);
      parts.push(part);
      offset = end;
      if (parts.length > maxParts) throw Error("state exceeds bounded partition capacity");
    } while (offset < text.length);
    const slot = prev?.slot === "a" ? "b" : "a";
    const m = {version:1,slot,length:text.length,hash:hash(text),parts:parts.map(p=>({length:p.length,hash:hash(p)}))};
    for (let i=0;i<parts.length;i++) {
      const key = partName(name,slot,i);
      await io.write(key,parts[i]);
      if (await io.read(key) !== parts[i]) throw Error("state part write not confirmed");
    }
    // A concurrent writer must never silently overwrite a newer manifest.
    const latest = await manifest(name);
    if (JSON.stringify(latest)!==JSON.stringify(prev)) throw Error("state manifest changed");
    await io.write(manifestName(name),JSON.stringify(m));
    if (await read(name)!==text) throw Error("state manifest write not confirmed");
  }
  return {read,write};
})
