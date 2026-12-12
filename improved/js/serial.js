/* Shared Web Serial byte-level plumbing. */

export const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

export const showBytes = (bytes) =>
  bytes && bytes.length
    ? bytes.map((b) => '0x' + b.toString(16).padStart(2, '0')).join(' ')
    : 'nothing';

/** One opened serial port with buffered, timeout-aware reads. */
export class SerialLine {
  constructor(port) {
    this.port = port;
    this.reader = null;
    this.writer = null;
    this.buffer = [];
    this.pending = null;
    this.ended = false;
  }

  async open(baudRate) {
    try {
      await this.port.open({
        baudRate,
        dataBits: 8,
        stopBits: 1,
        parity: 'none',
        bufferSize: 1024,
        flowControl: 'none',
      });
    } catch (err) {
      if (err && err.name === 'InvalidStateError') {
        throw new Error('The port is already open — close the Arduino IDE Serial Monitor and retry.');
      }
      if (err && err.name === 'NetworkError') {
        throw new Error(
          'The board is not answering: check the USB cable (data, not charge-only), then try again.',
        );
      }
      throw err;
    }
    this.reader = this.port.readable.getReader();
    this.writer = this.port.writable.getWriter();
  }

  async write(bytes) {
    if (!this.writer) throw new Error('Serial port is not open.');
    await this.writer.write(Uint8Array.from(bytes));
  }

  async _fill(timeout) {
    if (this.buffer.length) return true;
    if (this.ended) return false;
    if (!this.pending) {
      this.pending = this.reader
        .read()
        .then((result) => {
          this.pending = null;
          if (result.done) {
            this.ended = true;
            return;
          }
          const value = result.value || [];
          for (let i = 0; i < value.length; i++) this.buffer.push(value[i]);
        })
        .catch(() => {
          this.pending = null;
          this.ended = true;
        });
    }
    if (this.buffer.length) return true;
    await Promise.race([this.pending, sleep(Math.max(timeout, 1))]);
    return this.buffer.length > 0;
  }

  async readBytes(count, timeout = 1000) {
    const out = [];
    const deadline = performance.now() + timeout;
    while (out.length < count) {
      const left = deadline - performance.now();
      if (left <= 0) break;
      if (!(await this._fill(left))) break;
      while (this.buffer.length && out.length < count) out.push(this.buffer.shift());
    }
    return out;
  }

  /** Throw away anything the board sent while we were not listening. */
  async drain(ms = 80) {
    this.buffer.length = 0;
    const deadline = performance.now() + ms;
    while (performance.now() < deadline) {
      const chunk = await this.readBytes(1, 15);
      if (!chunk.length) break;
    }
    this.buffer.length = 0;
  }

  async close() {
    this.ended = true;
    try {
      if (this.reader) await this.reader.cancel();
    } catch {}
    try {
      if (this.reader) this.reader.releaseLock();
    } catch {}
    try {
      if (this.writer) this.writer.releaseLock();
    } catch {}
    this.reader = null;
    this.writer = null;
    try {
      await this.port.close();
    } catch {}
  }
}

/**
 * The "1200 baud touch" that Leonardo/Micro boards use to jump into their
 * bootloader: open the sketch port at 1200 baud, drop DTR, then close.
 * The board re-enumerates on a new port as Caterina.
 */
export async function touch1200(port, log = () => {}) {
  const line = new SerialLine(port);
  await line.open(1200);
  try {
    log('Opened the sketch port at 1200 baud; dropping DTR…');
    await sleep(150);
    try {
      await port.setSignals({ dataTerminalReady: false, requestToSend: false });
    } catch {}
    await sleep(250);
  } finally {
    await line.close();
  }
}
