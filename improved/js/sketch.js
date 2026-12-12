/*
 * Sketch generator.
 *
 * Templates mouse_bridge.ino from a handful of toggles. The same generator
 * can produce both the "COM control" firmware (serial command parser) and
 * the "Raw HID" firmware (WebHID control endpoint), and anything in between
 * — the user just picks checkboxes.
 */

function hexU16(s) {
  const n = typeof s === 'number' ? s : Number.parseInt(String(s).replace(/^0x/i, ''), 16);
  if (!Number.isFinite(n) || n < 0 || n > 0xffff) return 0;
  return n;
}

function cString(s) {
  // Arduino is fine with ASCII " … " literals; escape backslash and quote only.
  return '"' + String(s).replace(/\\/g, '\\\\').replace(/"/g, '\\"') + '"';
}

export function generateSketch(opts) {
  const {
    rawhid = true,
    serialCommands = true,
    serialDebug = false,
    passAllButtons = true,
    forwardWheel = true,
    vid = '0xCAFE',
    pid = '0x4002',
    manufacturer = 'Generic Gaming Mouse',
    product = 'Mouse Bridge',
    version = '2.0',
    clickHold = 15,
  } = opts || {};

  const VID = hexU16(vid);
  const PID = hexU16(pid);
  const CLICK_HOLD = Math.max(1, Math.min(200, Number(clickHold) || 15));
  const [MAJ, MIN] = String(version).split('.').map((n) => Number(n) || 0);

  const defines = [
    `#define FW_VERSION_MAJOR ${MAJ || 2}`,
    `#define FW_VERSION_MINOR ${MIN || 0}`,
    `#define USB_VID 0x${VID.toString(16).padStart(4, '0').toUpperCase()}`,
    `#define USB_PID 0x${PID.toString(16).padStart(4, '0').toUpperCase()}`,
    `#define USB_MANUFACTURER ${cString(manufacturer)}`,
    `#define USB_PRODUCT ${cString(product)}`,
    `#define CLICK_HOLD_MS ${CLICK_HOLD}`,
    rawhid         ? '#define ENABLE_RAWHID 1'         : '// #define ENABLE_RAWHID 0',
    serialCommands ? '#define ENABLE_SERIAL_COMMANDS 1' : '// #define ENABLE_SERIAL_COMMANDS 0',
    serialDebug    ? '#define ENABLE_SERIAL_DEBUG 1'    : '// #define ENABLE_SERIAL_DEBUG 0',
    passAllButtons ? '#define PASS_ALL_BUTTONS 1'       : '// #define PASS_ALL_BUTTONS 0',
    forwardWheel   ? '#define FORWARD_WHEEL 1'          : '// #define FORWARD_WHEEL 0',
  ].join('\n');

  // Build the sketch body. Keeping this as a single template string so the
  // user can read the generated source plainly in the preview pane.
  return `/*
 * mouse_bridge.ino  —  generated ${new Date().toISOString().slice(0, 19)}Z
 *
 * Arduino Leonardo + USB Host Shield 2.0 mouse bridge.
 * Options baked in:
 *   Raw-HID control channel   : ${rawhid ? 'ON' : 'off'}
 *   Serial command parser     : ${serialCommands ? 'ON' : 'off'}
 *   Serial debug echo         : ${serialDebug ? 'ON' : 'off'}
 *   Pass-through all buttons  : ${passAllButtons ? 'ON (L,R,M,X1,X2)' : 'off (L,R,M only)'}
 *   Forward scroll wheel      : ${forwardWheel ? 'ON' : 'off'}
 *   USB VID / PID             : 0x${VID.toString(16).padStart(4, '0')} / 0x${PID.toString(16).padStart(4, '0')}
 *   Manufacturer / Product    : ${manufacturer} / ${product}
 *   Firmware version          : ${MAJ}.${MIN}
 *
 * Install once in the Arduino IDE:
 *   - Library: "USB Host Shield Library 2.0" (Oleg Mazurov)
${rawhid ? '   - Library: "HID-Project" (NicoHood)\n' : ''}   - Board : Arduino Leonardo (ATmega32U4)
 *
 * Serial command protocol (when ENABLE_SERIAL_COMMANDS is on):
 *   Line-based, 115200 baud. Each line ends with \\n.
 *     MOVE <dx> <dy> [<wheel>]      signed ints
 *     CLICK <idx>                   0=L 1=R 2=M 3=X1 4=X2
 *     BTN <mask>                    hex or decimal, bitfield 0..31
 *     RESET
 *     PING                          board replies PONG <major>.<minor>
 *
 * Raw-HID protocol (when ENABLE_RAWHID is on): see rawhid.js in the uploader.
 */

${defines}

#include <hidboot.h>
#include <usbhub.h>
${rawhid ? '#include <HID-Project.h>  // provides RawHID and Mouse\n' : '#include <Mouse.h>\n'}
${serialCommands || serialDebug ? '' : '// Serial is still begun() so the 1200-baud touch (Arduino IDE / web uploader) works.\n'}

static const uint8_t  CLICK_BTN[5] = { MOUSE_LEFT, MOUSE_RIGHT, MOUSE_MIDDLE${rawhid ? ', MOUSE_PREV, MOUSE_NEXT' : ', MOUSE_LEFT, MOUSE_LEFT'} };

/* ---------------------------------------------------------- USB-host mouse */

class HostMouseEvents : public MouseReportParser {
 public:
  uint16_t attachedVid = 0, attachedPid = 0;
 protected:
  void OnMouseMove(MOUSEINFO *mi) override {
    const int8_t dx = (int8_t)constrain(mi->dX, -127, 127);
    const int8_t dy = (int8_t)constrain(mi->dY, -127, 127);
    const int8_t dz = ${forwardWheel ? '(int8_t)constrain(mi->dZ, -127, 127)' : '0'};
    Mouse.move(dx, dy, dz);
${serialDebug ? '    Serial.print("HOST "); Serial.print(dx); Serial.print(" "); Serial.print(dy); Serial.print(" "); Serial.println(dz);\n' : ''}  }
  void OnLeftButtonDown(MOUSEINFO *)   override { Mouse.press(MOUSE_LEFT); }
  void OnLeftButtonUp(MOUSEINFO *)     override { Mouse.release(MOUSE_LEFT); }
  void OnRightButtonDown(MOUSEINFO *)  override { Mouse.press(MOUSE_RIGHT); }
  void OnRightButtonUp(MOUSEINFO *)    override { Mouse.release(MOUSE_RIGHT); }
  void OnMiddleButtonDown(MOUSEINFO *) override { Mouse.press(MOUSE_MIDDLE); }
  void OnMiddleButtonUp(MOUSEINFO *)   override { Mouse.release(MOUSE_MIDDLE); }
};

USB         Usb;
USBHub      Hub(&Usb);
HIDBoot<USB_HID_PROTOCOL_MOUSE> HidMouse(&Usb);
HostMouseEvents hostEvents;

/* ---------------------------------------------------------- helpers */

static inline void chunkedMove(int16_t dx, int16_t dy, int8_t dw) {
  int16_t rx = dx, ry = dy;
  while (rx != 0 || ry != 0) {
    const int8_t sx = (int8_t)constrain(rx, -127, 127);
    const int8_t sy = (int8_t)constrain(ry, -127, 127);
    Mouse.move(sx, sy, dw);
    rx -= sx; ry -= sy; dw = 0;
  }
}

static inline void applyButtonMask(uint8_t mask) {
  Mouse.release(MOUSE_LEFT);
  Mouse.release(MOUSE_RIGHT);
  Mouse.release(MOUSE_MIDDLE);
${rawhid ? '  Mouse.release(MOUSE_PREV);\n  Mouse.release(MOUSE_NEXT);\n' : ''}  if (mask & 0x01) Mouse.press(MOUSE_LEFT);
  if (mask & 0x02) Mouse.press(MOUSE_RIGHT);
  if (mask & 0x04) Mouse.press(MOUSE_MIDDLE);
${rawhid ? '  if (mask & 0x08) Mouse.press(MOUSE_PREV);\n  if (mask & 0x10) Mouse.press(MOUSE_NEXT);\n' : ''}}

${serialCommands ? `
/* ---------------------------------------------------------- Serial command parser */

static char   cmdLine[96];
static size_t cmdLen = 0;

static long nextInt(char **p) {
  while (**p == ' ' || **p == '\\t') (*p)++;
  long v = strtol(*p, p, 0);
  return v;
}

static void handleLine(char *line) {
#if ENABLE_SERIAL_DEBUG
  Serial.print("CMD "); Serial.println(line);
#endif
  if (!strncmp(line, "MOVE", 4)) {
    char *p = line + 4;
    const int16_t dx = (int16_t)nextInt(&p);
    const int16_t dy = (int16_t)nextInt(&p);
    const int8_t  dw = (int8_t)nextInt(&p);
    chunkedMove(dx, dy, dw);
  } else if (!strncmp(line, "CLICK", 5)) {
    char *p = line + 5;
    const long idx = nextInt(&p);
    if (idx >= 0 && idx < 5) {
      Mouse.press(CLICK_BTN[idx]);
      delay(CLICK_HOLD_MS);
      Mouse.release(CLICK_BTN[idx]);
    }
  } else if (!strncmp(line, "BTN", 3)) {
    char *p = line + 3;
    applyButtonMask((uint8_t)(nextInt(&p) & 0x1f));
  } else if (!strncmp(line, "RESET", 5)) {
    Mouse.release(MOUSE_LEFT);
    Mouse.release(MOUSE_RIGHT);
    Mouse.release(MOUSE_MIDDLE);
  } else if (!strncmp(line, "PING", 4)) {
    Serial.print("PONG "); Serial.print(FW_VERSION_MAJOR);
    Serial.print('.'); Serial.println(FW_VERSION_MINOR);
  }
}

static void pollSerialCommands() {
  while (Serial.available() > 0) {
    const char c = (char)Serial.read();
    if (c == '\\r') continue;
    if (c == '\\n' || cmdLen >= sizeof(cmdLine) - 1) {
      cmdLine[cmdLen] = 0;
      if (cmdLen) handleLine(cmdLine);
      cmdLen = 0;
    } else {
      cmdLine[cmdLen++] = c;
    }
  }
}
` : ''}
${rawhid ? `
/* ---------------------------------------------------------- Raw-HID control */

static const size_t RAWHID_REPORT_SIZE = 64;
static uint8_t rawhidRxBuffer[RAWHID_REPORT_SIZE];
static uint8_t rawhidTxBuffer[RAWHID_REPORT_SIZE];

static inline int16_t readLE16(const uint8_t *p) { return (int16_t)(p[0] | (p[1] << 8)); }

static void rawReply(uint8_t code, const uint8_t *payload = nullptr, size_t len = 0) {
  memset(rawhidTxBuffer, 0, RAWHID_REPORT_SIZE);
  rawhidTxBuffer[0] = code;
  if (payload && len) memcpy(&rawhidTxBuffer[1], payload, min(len, RAWHID_REPORT_SIZE - 1));
  RawHID.write(rawhidTxBuffer, RAWHID_REPORT_SIZE);
}

static void handleRawHid(const uint8_t *buf) {
  switch (buf[0]) {
    case 0x01: chunkedMove(readLE16(&buf[1]), readLE16(&buf[3]), (int8_t)buf[5]); break;
    case 0x02: applyButtonMask(buf[1] & 0x1f); break;
    case 0x03: {
      const uint8_t idx = buf[1];
      const uint8_t hold = buf[2] ? buf[2] : CLICK_HOLD_MS;
      if (idx < 5) { Mouse.press(CLICK_BTN[idx]); delay(hold); Mouse.release(CLICK_BTN[idx]); }
      break;
    }
    case 0x04:
      chunkedMove(readLE16(&buf[1]), readLE16(&buf[3]), (int8_t)buf[5]);
      applyButtonMask(buf[6] & 0x1f);
      break;
    case 0x05: applyButtonMask(0); break;
    case 0x10: { const uint8_t p[2] = { FW_VERSION_MAJOR, FW_VERSION_MINOR }; rawReply(0x10, p, 2); break; }
    case 0x11: {
      uint8_t p[6];
      p[0] = (uint8_t)(hostEvents.attachedVid & 0xff);
      p[1] = (uint8_t)(hostEvents.attachedVid >> 8);
      p[2] = (uint8_t)(hostEvents.attachedPid & 0xff);
      p[3] = (uint8_t)(hostEvents.attachedPid >> 8);
      p[4] = 5;
      p[5] = 0;
      rawReply(0x11, p, 6);
      break;
    }
  }
}
` : ''}
/* ---------------------------------------------------------- setup / loop */

void setup() {
  Serial.begin(115200);   // kept for 1200-baud touch + optional debug
  Mouse.begin();
${rawhid ? '  RawHID.begin(rawhidRxBuffer, sizeof(rawhidRxBuffer));\n' : ''}
  if (Usb.Init() == -1) {
    pinMode(LED_BUILTIN, OUTPUT);
    while (true) { digitalWrite(LED_BUILTIN, HIGH); delay(100); digitalWrite(LED_BUILTIN, LOW); delay(100); }
  }
  HidMouse.SetReportParser(0, &hostEvents);
}

void loop() {
  Usb.Task();

  if (hostEvents.attachedVid == 0 && Usb.getUsbTaskState() == USB_STATE_RUNNING) {
    USB_DEVICE_DESCRIPTOR dev;
    if (Usb.getDevDescr(1, 0, sizeof(dev), (uint8_t *)&dev) == 0) {
      hostEvents.attachedVid = dev.idVendor;
      hostEvents.attachedPid = dev.idProduct;
    }
  }

${serialCommands ? '  pollSerialCommands();\n' : ''}${rawhid ? '  if (RawHID.available() >= (int)RAWHID_REPORT_SIZE) {\n    uint8_t buf[RAWHID_REPORT_SIZE];\n    RawHID.readBytes(buf, RAWHID_REPORT_SIZE);\n    handleRawHid(buf);\n  }\n' : ''}}
`;
}
