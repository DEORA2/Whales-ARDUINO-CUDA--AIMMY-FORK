/* AVR109 / Caterina client — the protocol an Arduino Leonardo or Micro
   bootloader speaks over its own USB CDC port, after a 1200-baud touch.

   Commands verified against ArduinoCore-avr bootloaders/caterina/Caterina.c:
     'a' -> 'Y'                              auto address increment
     'b' -> 'Y' <page hi> <page lo>          block/page size
     's' -> sig3 sig2 sig1                   signature, reversed
     'V' -> two ASCII digits                 bootloader version
     'P' -> '\r'                             enter programming mode
     'A' <word hi> <word lo> -> '\r'         set address (word, big endian)
     'B' <len hi> <len lo> 'F' <data> -> '\r' write one flash page
     'L' -> '\r'                             leave programming mode
*/

import { SerialLine, sleep, showBytes } from './serial.js';

const CH = {
  autoIncrement: 0x61, // a
  blockSize: 0x62, // b
  signature: 0x73, // s
  version: 0x56, // V
  enterProgMode: 0x50, // P
  setAddress: 0x41, // A
  writeBlock: 0x42, // B
  leaveProgMode: 0x4c, // L
};

const CR = 0x0d;
const YES = 0x59;

export class Avr109Flasher {
  constructor({ log = () => {}, onProgress = () => {} } = {}) {
    this.log = log;
    this.onProgress = onProgress;
    this.line = null;
    this.port = null;
  }

  async open(port, baudRate = 57600) {
    // Caterina ignores the baud rate (it is USB CDC), but a valid line coding
    // has to be supplied before the port can be opened.
    const line = new SerialLine(port);
    await line.open(baudRate);
    this.line = line;
    this.port = port;
    await line.drain(80);
  }

  async _expect(bytes, label, { timeout = 1500, replyLength = 1 } = {}) {
    const line = this._requireLine();
    await line.write(bytes);
    const reply = await line.readBytes(replyLength, timeout);
    if (!reply.length) {
      throw new Error(`${label}: the bootloader did not answer. It only stays up for about 8 seconds.`);
    }
    if (reply[0] === 0x3f) {
      throw new Error(`${label}: the bootloader rejected the command ("?").`);
    }
    if (reply[0] !== CR) {
      throw new Error(`${label}: unexpected reply ${showBytes(reply)}.`);
    }
    return reply;
  }

  /** Handshake + chip details. Throws if this port is not a Caterina bootloader. */
  async identify() {
    const line = this._requireLine();

    await line.write([CH.autoIncrement]);
    const autoIncrement = await line.readBytes(1, 1500);
    if (!autoIncrement.length) {
      throw new Error(
        'This port is not answering as an AVR109 bootloader. On a Leonardo the bootloader stays up for ' +
          'about 8 seconds after the reset, so click Upload again to retry.',
      );
    }
    if (autoIncrement[0] !== YES) {
      throw new Error(`Not an AVR109 bootloader (reply to "a" was ${showBytes(autoIncrement)}).`);
    }

    await line.write([CH.blockSize]);
    const block = await line.readBytes(3, 1500);
    const pageSize = block.length === 3 && block[0] === YES ? (block[1] << 8) | block[2] : 0;

    await line.write([CH.signature]);
    const sig = await line.readBytes(3, 1500);
    // The bootloader sends SIG3, SIG2, SIG1 — reverse into the usual order.
    const signature = sig.length === 3 ? [sig[2], sig[1], sig[0]] : null;

    await line.write([CH.version]);
    const version = await line.readBytes(2, 800);
    const versionText =
      version.length === 2 && version.every((b) => b >= 0x30 && b <= 0x39)
        ? `${String.fromCharCode(version[0])}.${String.fromCharCode(version[1])}`
        : null;

    return {
      pageSize,
      signature,
      version: versionText,
      autoIncrement: true,
    };
  }

  /** Write a parsed firmware image ({bytes}) page by page. */
  async upload(firmware, { pageSize = 128, maxApp = 28672 } = {}) {
    const line = this._requireLine();
    const size = pageSize || 128;
    const { bytes } = firmware;

    if (maxApp && bytes.length > maxApp) {
      throw new Error(
        `The .hex is ${bytes.length.toLocaleString()} bytes but only ${maxApp.toLocaleString()} bytes of ` +
          'flash are usable on this chip. If the Arduino IDE exported two files, pick the one without ' +
          '"with_bootloader" in its name.',
      );
    }

    const total = Math.ceil(bytes.length / size) * size;
    const image = new Uint8Array(total).fill(0xff);
    image.set(bytes);

    await this._expect([CH.enterProgMode], 'Entering programming mode');

    for (let addr = 0; addr < total; addr += size) {
      const word = addr >> 1;
      await this._expect([CH.setAddress, (word >> 8) & 0xff, word & 0xff], `Set address ${addr}`);

      const chunk = image.subarray(addr, addr + size);
      const packet = new Uint8Array(4 + chunk.length);
      packet[0] = CH.writeBlock;
      packet[1] = (chunk.length >> 8) & 0xff;
      packet[2] = chunk.length & 0xff;
      packet[3] = 0x46; // 'F' — flash
      packet.set(chunk, 4);

      await this._expect(packet, `Write page at byte ${addr}`, { timeout: 3000 });
      this.onProgress(addr + size, total);
    }

    // Leave programming mode; the bootloader starts the sketch after its timeout.
    try {
      await this._expect([CH.leaveProgMode], 'Leaving programming mode', { timeout: 600 });
    } catch {
      /* the board may already be restarting */
    }
    await sleep(200);

    return { bytes: bytes.length, pages: total / size, padded: total, pageSize: size };
  }

  async close() {
    const line = this.line;
    this.line = null;
    this.port = null;
    if (line) await line.close();
  }

  _requireLine() {
    if (!this.line) throw new Error('The bootloader port is not open.');
    return this.line;
  }
}
