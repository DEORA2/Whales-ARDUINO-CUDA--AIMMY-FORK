/* Intel HEX parser — turns a .hex produced by the Arduino IDE into a flat
   binary image padded with 0xFF, ready to be written page by page. */

export function parseIntelHex(text) {
  if (typeof text !== 'string' || text.trim() === '') {
    throw new Error('The firmware file is empty.');
  }

  const chunks = [];
  let upper = 0;
  let records = 0;
  let sawEof = false;

  const lines = text.split(/\r?\n/);
  for (let i = 0; i < lines.length; i++) {
    const line = lines[i].trim();
    if (!line) continue;
    if (sawEof) break;
    if (line[0] !== ':') {
      const looksLikeHtml = /^</.test(line);
      throw new Error(
        looksLikeHtml
          ? 'That file is an HTML page, not a .hex file (the download probably failed).'
          : `Line ${i + 1} does not start with ":", so this is not Intel HEX.`,
      );
    }

    const digits = line.slice(1);
    if (digits.length % 2 !== 0) throw new Error(`Line ${i + 1} has an odd number of hex digits.`);

    const bytes = [];
    for (let p = 0; p < digits.length; p += 2) {
      const value = Number.parseInt(digits.slice(p, p + 2), 16);
      if (Number.isNaN(value)) throw new Error(`Line ${i + 1} contains a non-hex character.`);
      bytes.push(value);
    }

    if (bytes.length < 5) throw new Error(`Line ${i + 1} is too short to be a record.`);

    const count = bytes[0];
    if (bytes.length !== count + 5) {
      throw new Error(`Line ${i + 1} declares ${count} data bytes but carries ${bytes.length - 5}.`);
    }

    let sum = 0;
    for (const b of bytes) sum = (sum + b) & 0xff;
    if (sum !== 0) throw new Error(`Line ${i + 1} has a bad checksum.`);

    const offset = (bytes[1] << 8) | bytes[2];
    const type = bytes[3];
    const data = bytes.slice(4, 4 + count);

    switch (type) {
      case 0x00:
        if (count > 0) {
          chunks.push({ addr: upper + offset, data });
          records++;
        }
        break;
      case 0x01:
        sawEof = true;
        break;
      case 0x02:
        if (data.length < 2) throw new Error(`Line ${i + 1} has a truncated segment address.`);
        upper = ((data[0] << 8) | data[1]) << 4;
        break;
      case 0x04:
        if (data.length < 2) throw new Error(`Line ${i + 1} has a truncated linear address.`);
        upper = ((data[0] << 8) | data[1]) << 16;
        break;
      case 0x03:
      case 0x05:
        break; // start address records — not needed for flashing
      default:
        break; // ignore anything else
    }
  }

  if (!records) throw new Error('No data records found in this .hex file.');

  let first = Infinity;
  let last = 0;
  for (const chunk of chunks) {
    first = Math.min(first, chunk.addr);
    last = Math.max(last, chunk.addr + chunk.data.length);
  }

  const bytes = new Uint8Array(last).fill(0xff);
  for (const chunk of chunks) bytes.set(chunk.data, chunk.addr);

  return {
    bytes,
    size: last,
    records,
    minAddress: first,
  };
}
