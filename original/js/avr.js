/* STK500v1 ("arduino" programmer) client for optiboot boards (Uno, Nano,
   Pro Mini), speaking to the bootloader over the board's USB-serial chip.

   Same conversation avrdude has:
     reset (DTR pulse) -> GET_SYNC -> READ_SIGN -> ENTER_PROGMODE
     -> LOAD_ADDRESS + PROG_PAGE per 128-byte page -> LEAVE_PROGMODE
*/

import { SerialLine, sleep, showBytes } from './serial.js';

export const STK = {
  GET_SYNC: 0x30,
  ENTER_PROGMODE: 0x50,
  LEAVE_PROGMODE: 0x51,
  LOAD_ADDRESS: 0x55,
  PROG_PAGE: 0x64,
  READ_SIGN: 0x75,
  EOP: 0x20,
  INSYNC: 0x14,
  OK: 0x10,
};

export const BAUD_CANDIDATES = [115200, 57600, 38400, 19200, 9600];

export class AvrFlasher {
  constructor({ log = () => {}, onProgress = () => {} } = {}) {
    this.log = log;
    this.onProgress = onProgress;
    this.line = null;
    this.baud = null;
  }

  get isOpen() {
    return Boolean(this.line);
  }

  /**
   * Reset the board and find the baud rate its bootloader answers on.
   * Returns the working baud rate.
   */
  async connect(port, baudRates = BAUD_CANDIDATES) {
    if (this.line) throw new Error('A port is already open.');
    let lastProblem = null;

    for (const baud of baudRates) {
      const line = new SerialLine(port);
      await line.open(baud);
      try {
        await line.pulseReset();
        if (await this._sync(line)) {
          this.line = line;
          this.baud = baud;
          return baud;
        }
        lastProblem = `no sync at ${baud} baud`;
      } catch (err) {
        lastProblem = err.message;
      }
      await line.close();
      await sleep(150);
    }

    throw new Error(
      `The bootloader never answered (${lastProblem || 'unknown error'}). ` +
        'Check the board is connected and close anything else using the port. ' +
        'If this is a Leonardo or Micro, its bootloader speaks a different protocol — ' +
        'select its port again so it is detected as AVR109.',
    );
  }

  async _sync(line) {
    for (let attempt = 1; attempt <= 5; attempt++) {
      await line.write([STK.GET_SYNC, STK.EOP]);
      const reply = await line.readBytes(2, 300);
      if (reply[0] === STK.INSYNC && reply[1] === STK.OK) return true;
      if (reply.length) this.log(`sync ${attempt}: got ${showBytes(reply)}`, 'debug');
      await sleep(60);
    }
    return false;
  }

  async readSignature() {
    const line = this._requireLine();
    await line.drain(40);
    await line.write([STK.READ_SIGN, STK.EOP]);
    const reply = await line.readBytes(5, 900);
    if (reply.length === 5 && reply[0] === STK.INSYNC && reply[4] === STK.OK) {
      return [reply[1], reply[2], reply[3]];
    }
    throw new Error(`Could not read the chip signature (bootloader replied ${showBytes(reply)}).`);
  }

  async _simple(command, label, { tolerant = false } = {}) {
    const line = this._requireLine();
    await line.write([command, STK.EOP]);
    const reply = await line.readBytes(2, 1200);
    const ok = reply[0] === STK.INSYNC && reply[1] === STK.OK;
    if (!ok && !tolerant) {
      throw new Error(`${label} was rejected by the bootloader (${showBytes(reply)}).`);
    }
    return ok;
  }

  async _loadAddress(byteAddress) {
    const line = this._requireLine();
    const word = byteAddress >> 1;
    await line.write([STK.LOAD_ADDRESS, (word >> 8) & 0xff, word & 0xff, STK.EOP]);
    const reply = await line.readBytes(2, 600);
    // Strict STK500 replies INSYNC+OK; a silent bootloader is fine to continue.
    if (reply.length === 2 && !(reply[0] === STK.INSYNC && reply[1] === STK.OK)) {
      throw new Error(`Setting the write address failed (${showBytes(reply)}).`);
    }
  }

  async _writePage(data, byteAddress) {
    const line = this._requireLine();
    const packet = new Uint8Array(data.length + 5);
    packet[0] = STK.PROG_PAGE;
    packet[1] = (data.length >> 8) & 0xff;
    packet[2] = data.length & 0xff;
    packet[3] = 0x46; // 'F' — flash
    packet.set(data, 4);
    packet[packet.length - 1] = STK.EOP;

    await line.write(packet);
    const reply = await line.readBytes(2, 2500);
    if (!(reply[0] === STK.INSYNC && reply[1] === STK.OK)) {
      throw new Error(
        `Writing the page at byte ${byteAddress} failed (${showBytes(reply)}). ` +
          'The board may have dropped into its sketch — try uploading again.',
      );
    }
  }

  /** Write a parsed firmware image ({bytes}) using the chip's page size. */
  async upload(firmware, chip) {
    const pageSize = chip.pageSize || 128;
    const { bytes } = firmware;

    if (chip.flash && bytes.length > chip.flash) {
      throw new Error(
        `The .hex is ${bytes.length} bytes but ${chip.name} only has ${chip.flash} bytes of flash.`,
      );
    }

    const total = Math.ceil(bytes.length / pageSize) * pageSize;
    const image = new Uint8Array(total).fill(0xff);
    image.set(bytes);

    await this._simple(STK.ENTER_PROGMODE, 'Entering programming mode', { tolerant: true });

    for (let addr = 0; addr < total; addr += pageSize) {
      await this._loadAddress(addr);
      await this._writePage(image.subarray(addr, addr + pageSize), addr);
      this.onProgress(addr + pageSize, total);
    }

    await this._simple(STK.LEAVE_PROGMODE, 'Leaving programming mode', { tolerant: true });
    await sleep(150);

    return { bytes: bytes.length, pages: total / pageSize, padded: total, baud: this.baud };
  }

  async close() {
    const line = this.line;
    this.line = null;
    this.baud = null;
    if (line) await line.close();
  }

  _requireLine() {
    if (!this.line) throw new Error('The serial port is not open.');
    return this.line;
  }
}
