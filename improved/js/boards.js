/* Board knowledge: USB vendor/product IDs (which also tell us which bootloader
   protocol a port will speak) and AVR chip signatures read from the bootloader. */

export const USB_FILTERS = [
  { usbVendorId: 0x2341 }, // Arduino SA
  { usbVendorId: 0x2a03 }, // Arduino (arduino.org)
  { usbVendorId: 0x1a86 }, // WCH CH340 / CH341 clones
  { usbVendorId: 0x10c4 }, // Silicon Labs CP210x clones
  { usbVendorId: 0x0403 }, // FTDI (Duemilanove, older clones)
  { usbVendorId: 0x1b4f }, // SparkFun
  { usbVendorId: 0x239a }, // Adafruit
  { usbVendorId: 0xcafe }, // this project's firmware (custom VID, see mouse_bridge.ino)
];

const VENDORS = {
  0x2341: 'Arduino SA',
  0x2a03: 'Arduino (arduino.org)',
  0x1a86: 'WCH',
  0x10c4: 'Silicon Labs',
  0x0403: 'FTDI',
  0x067b: 'Prolific',
  0x1b4f: 'SparkFun',
  0x239a: 'Adafruit',
  0x16c0: 'Van Ooijen (Teensy)',
  0x03eb: 'Atmel',
  0x0483: 'STMicroelectronics',
  0xcafe: 'Generic Gaming Mouse',
};

/* Leonardo/Micro expose themselves as the sketch (0x8036 / 0x8037) and, while
   Caterina is running, as the bootloader (0x0036 / 0x0037). */
const LEONARDO_CHIP = [0x1e, 0x95, 0x87]; // ATmega32U4

const PRODUCTS = {
  // Our own firmware advertises VID 0xCAFE / PID 0x4001 ("Generic Gaming Mouse",
  // see mouse_bridge.ino) and still runs the Caterina bootloader, so it flashes
  // over AVR109 exactly like a stock Leonardo.
  'cafe:4001': { board: 'Arduino Leonardo', bridge: 'ATmega32U4 (native USB)', protocol: 'avr109', chip: LEONARDO_CHIP },
  '2341:8036': { board: 'Arduino Leonardo', bridge: 'ATmega32U4 (native USB)', protocol: 'avr109', chip: LEONARDO_CHIP },
  '2341:0036': { board: 'Arduino Leonardo bootloader', bridge: 'ATmega32U4 (native USB)', protocol: 'avr109', bootloader: true, chip: LEONARDO_CHIP },
  '2a03:8036': { board: 'Arduino Leonardo (arduino.org)', bridge: 'ATmega32U4 (native USB)', protocol: 'avr109', chip: LEONARDO_CHIP },
  '2a03:0036': { board: 'Arduino Leonardo bootloader (arduino.org)', bridge: 'ATmega32U4 (native USB)', protocol: 'avr109', bootloader: true, chip: LEONARDO_CHIP },
  '2341:8037': { board: 'Arduino Micro', bridge: 'ATmega32U4 (native USB)', protocol: 'avr109', chip: LEONARDO_CHIP },
  '2341:0037': { board: 'Arduino Micro bootloader', bridge: 'ATmega32U4 (native USB)', protocol: 'avr109', bootloader: true, chip: LEONARDO_CHIP },
  '2a03:8037': { board: 'Arduino Micro (arduino.org)', bridge: 'ATmega32U4 (native USB)', protocol: 'avr109', chip: LEONARDO_CHIP },
  '2a03:0037': { board: 'Arduino Micro bootloader (arduino.org)', bridge: 'ATmega32U4 (native USB)', protocol: 'avr109', bootloader: true, chip: LEONARDO_CHIP },

  '2341:0043': { board: 'Arduino Uno R3', bridge: 'ATmega16U2', protocol: 'stk500v1' },
  '2341:0001': { board: 'Arduino Uno', bridge: 'ATmega8U2', protocol: 'stk500v1' },
  '2a03:0043': { board: 'Arduino Uno R3 (arduino.org)', bridge: 'ATmega16U2', protocol: 'stk500v1' },
  '2a03:0001': { board: 'Arduino Uno (arduino.org)', bridge: 'ATmega8U2', protocol: 'stk500v1' },
  '2341:0010': {
    board: 'Arduino Mega 2560',
    bridge: 'ATmega8U2',
    protocol: null,
    reason: 'Mega 2560 runs the STK500v2 bootloader, which this page does not speak.',
  },
  '2341:0042': {
    board: 'Arduino Mega 2560 R3',
    bridge: 'ATmega16U2',
    protocol: null,
    reason: 'Mega 2560 runs the STK500v2 bootloader, which this page does not speak.',
  },
  '1a86:7523': { board: 'CH340 USB serial (Uno/Nano clone)', bridge: 'CH340', protocol: 'stk500v1' },
  '1a86:5523': { board: 'CH341 USB serial', bridge: 'CH341', protocol: 'stk500v1' },
  '10c4:ea60': { board: 'CP210x USB serial (clone boards)', bridge: 'CP2102/CP2104', protocol: 'stk500v1' },
  '0403:6001': { board: 'FTDI FT232R USB serial', bridge: 'FT232R', protocol: 'stk500v1' },
  '0403:6015': { board: 'FTDI FT231X USB serial', bridge: 'FT231X', protocol: 'stk500v1' },
  '16c0:0483': {
    board: 'Teensy / HalfKay board',
    bridge: 'ATmega32U4 (native USB)',
    protocol: null,
    reason: 'Teensy uses the HalfKay bootloader, which this page does not speak.',
  },
};

const hex4 = (n) => '0x' + n.toString(16).padStart(4, '0');

/** Describe Web Serial port info: {usbVendorId, usbProductId}. */
export function identifyUsb(info = {}) {
  const { usbVendorId, usbProductId } = info || {};

  if (usbVendorId == null) {
    return {
      label: 'Serial port',
      vendor: 'unknown vendor',
      bridge: 'no USB IDs exposed',
      ids: '—',
      protocol: 'stk500v1',
      bootloader: false,
      chipSignature: null,
      supported: true,
      reason: null,
    };
  }

  // Four hex digits on both halves: product IDs like 0x0036 (Caterina) and
  // 0x0483 would otherwise stringify as "36" / "483" and never match PRODUCTS.
  const key = `${hex4(usbVendorId).slice(2)}:${usbProductId != null ? hex4(usbProductId).slice(2) : '0000'}`;
  const match = PRODUCTS[key];
  const vendor = VENDORS[usbVendorId] || 'USB vendor';
  const supported = match ? match.protocol !== null : true;

  return {
    label: match ? match.board : `${vendor} device`,
    vendor,
    bridge: match ? match.bridge : 'USB serial',
    ids: `${hex4(usbVendorId)}:${usbProductId != null ? hex4(usbProductId) : '????'}`,
    protocol: match ? match.protocol : 'stk500v1',
    bootloader: Boolean(match && match.bootloader),
    chipSignature: match && match.chip ? match.chip.slice() : null,
    supported,
    reason: match && match.reason ? match.reason : null,
  };
}

/* AVR device signatures (the three bytes the bootloader reports). */
const CHIPS = {
  '1e:95:87': {
    name: 'ATmega32U4',
    pageSize: 128,
    flash: 28672, // 28 KB; the 4 KB Caterina bootloader is not overwritable
    note: 'Leonardo, Micro',
    protocol: 'avr109',
  },
  '1e:96:82': {
    name: 'ATmega16U4',
    pageSize: 128,
    flash: 14336,
    note: 'older 32U4-class boards',
    protocol: 'avr109',
  },
  '1e:95:0f': { name: 'ATmega328P', pageSize: 128, flash: 32256, note: 'Uno R3, Nano, Pro Mini' },
  '1e:95:14': { name: 'ATmega328', pageSize: 128, flash: 30720, note: 'Duemilanove, older Uno' },
  '1e:95:16': { name: 'ATmega328PB', pageSize: 128, flash: 32256, note: 'some clone boards' },
  '1e:94:06': { name: 'ATmega168', pageSize: 128, flash: 14336, note: 'old Diecimila / Nano' },
  '1e:94:0a': { name: 'ATmega168PA', pageSize: 128, flash: 14336, note: 'old Nano clones' },
  '1e:93:07': { name: 'ATmega8', pageSize: 64, flash: 7680, note: 'very old boards (19200 baud)' },
  '1e:98:01': {
    name: 'ATmega2560',
    pageSize: 256,
    flash: 253952,
    note: 'Mega 2560',
    supported: false,
    reason: 'ATmega2560 boards boot STK500v2, which this page does not speak.',
  },
};

/** Map a 3-byte signature to chip details. Unknown signatures are not flasheable. */
export function lookupSignature(signature) {
  if (!signature || signature.length !== 3) return null;
  const key = signature.map((b) => b.toString(16).padStart(2, '0')).join(':');
  const chip = CHIPS[key];
  if (!chip) {
    return {
      id: key,
      name: 'Unknown AVR',
      pageSize: 128,
      flash: 0,
      note: `signature ${key}`,
      supported: false,
      reason: `The chip signature ${key} is not in the supported list, so its page size is unknown.`,
    };
  }
  return {
    id: key,
    name: chip.name,
    pageSize: chip.pageSize,
    flash: chip.flash,
    note: chip.note,
    supported: chip.supported !== false,
    reason: chip.reason || null,
  };
}
