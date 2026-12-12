/*
 * WebHID client for the mouse_bridge_rawhid firmware.
 *
 * Browsers with WebHID (Chrome / Edge / Opera on desktop) can open the
 * device directly — no COM port, no driver. This is the whole point of the
 * Raw-HID firmware: AIMMY, a web demo, or a custom tool can all talk to
 * the Leonardo without fighting the Arduino IDE for the serial port.
 *
 * Firmware protocol — host → device (64-byte reports):
 *   byte 0 = command
 *     0x01 MOVE       int16 dx, int16 dy, int8 wheel
 *     0x02 BUTTONS    uint8 mask (bit0 L, bit1 R, bit2 M, bit3 X1, bit4 X2)
 *     0x03 CLICK      uint8 button idx (0..4), uint8 hold ms
 *     0x04 MOVE_CLICK dx, dy, wheel, button mask
 *     0x05 RESET
 *     0x10 PING
 *     0x11 GET_INFO
 *
 * Device → host (64-byte reports):
 *   byte 0 = event / reply code
 *     0x10 PONG       uint8 fw major, uint8 fw minor
 *     0x11 INFO       u16 attached vid, u16 attached pid, u8 buttons, u8 report id
 *     0x20 MOUSE_HID  raw forward of the attached mouse's report
 */

export const RAWHID_FILTERS = [
  { vendorId: 0xcafe, productId: 0x4002, usagePage: 0xffc0, usage: 0x0c00 },
];

export class RawHidMouse {
  constructor(device) {
    this.device = device;
    this._listeners = new Set();
    this._onInput = this._onInput.bind(this);
    this.device.addEventListener('inputreport', this._onInput);
  }

  static supported() {
    return typeof navigator !== 'undefined' && 'hid' in navigator;
  }

  /** Prompts the user to pick the controller device and opens it. */
  static async request() {
    if (!RawHidMouse.supported()) throw new Error('WebHID is not available in this browser.');
    const devices = await navigator.hid.requestDevice({ filters: RAWHID_FILTERS });
    if (!devices.length) return null;
    const device = devices[0];
    if (!device.opened) await device.open();
    return new RawHidMouse(device);
  }

  /** Reconnect without a user gesture if the page was granted access before. */
  static async reconnect() {
    if (!RawHidMouse.supported()) return null;
    const devices = await navigator.hid.getDevices();
    const found = devices.find((d) =>
      d.collections.some((c) => c.usagePage === 0xffc0 && c.usage === 0x0c00),
    );
    if (!found) return null;
    if (!found.opened) await found.open();
    return new RawHidMouse(found);
  }

  async close() {
    try { this.device.removeEventListener('inputreport', this._onInput); } catch {}
    try { await this.device.close(); } catch {}
  }

  onReport(fn) {
    this._listeners.add(fn);
    return () => this._listeners.delete(fn);
  }

  _onInput(event) {
    const view = event.data; // DataView, 64 bytes
    const code = view.getUint8(0);
    for (const fn of this._listeners) {
      try { fn({ code, data: view, reportId: event.reportId }); } catch {}
    }
  }

  async _send(cmd, fill) {
    const buf = new Uint8Array(64);
    buf[0] = cmd;
    if (fill) fill(buf);
    // Report ID 0 — the firmware uses the first HID collection without a
    // report ID, so sendReport's first arg is 0 and the whole 64 bytes go on the wire.
    await this.device.sendReport(0, buf);
  }

  move(dx, dy, wheel = 0) {
    return this._send(0x01, (b) => {
      b[1] = dx & 0xff; b[2] = (dx >> 8) & 0xff;
      b[3] = dy & 0xff; b[4] = (dy >> 8) & 0xff;
      b[5] = wheel & 0xff;
    });
  }

  setButtons(mask) {
    return this._send(0x02, (b) => { b[1] = mask & 0x1f; });
  }

  click(buttonIdx, holdMs = 15) {
    return this._send(0x03, (b) => { b[1] = buttonIdx & 0xff; b[2] = holdMs & 0xff; });
  }

  moveClick(dx, dy, wheel, buttonMask) {
    return this._send(0x04, (b) => {
      b[1] = dx & 0xff; b[2] = (dx >> 8) & 0xff;
      b[3] = dy & 0xff; b[4] = (dy >> 8) & 0xff;
      b[5] = wheel & 0xff;
      b[6] = buttonMask & 0x1f;
    });
  }

  reset() { return this._send(0x05); }

  async ping() {
    return new Promise(async (resolve, reject) => {
      const timer = setTimeout(() => { off(); reject(new Error('ping timeout')); }, 800);
      const off = this.onReport(({ code, data }) => {
        if (code !== 0x10) return;
        clearTimeout(timer);
        off();
        resolve({ major: data.getUint8(1), minor: data.getUint8(2) });
      });
      try { await this._send(0x10); }
      catch (err) { clearTimeout(timer); off(); reject(err); }
    });
  }

  async getInfo() {
    return new Promise(async (resolve, reject) => {
      const timer = setTimeout(() => { off(); reject(new Error('get-info timeout')); }, 800);
      const off = this.onReport(({ code, data }) => {
        if (code !== 0x11) return;
        clearTimeout(timer);
        off();
        resolve({
          vid: data.getUint16(1, true),
          pid: data.getUint16(3, true),
          buttons: data.getUint8(5),
          reportId: data.getUint8(6),
        });
      });
      try { await this._send(0x11); }
      catch (err) { clearTimeout(timer); off(); reject(err); }
    });
  }
}
