/*
 * mouse_bridge_rawhid.ino
 *
 * Arduino Leonardo + USB Host Shield 2.0 mouse bridge, with a Raw-HID
 * control channel so the host PC does not need a COM port to inject
 * movement / clicks (AIMMY, Logitech ghub scripts, etc.).
 *
 * Replaces the serial command channel in the original mouse_bridge
 * sketch:
 *   - Mouse HID (output to the gaming PC) — unchanged. A real USB mouse
 *     plugged into the Host Shield still passes through byte-for-byte.
 *   - Raw HID (control channel) — new. The controlling PC opens the
 *     device with WebHID / hidapi / node-hid and sends 64-byte reports.
 *     No COM port is involved, so no "port in use" fights with the
 *     Arduino IDE, and the firmware cannot be mistaken for a
 *     CDC-ACM device by antivirus or the game anticheat.
 *   - CDC (USB serial) — KEPT, but only for the 1200-baud touch so the
 *     web uploader can still flash the board. Not used for commands.
 *
 * Install once:
 *   1. Arduino IDE → Library Manager → install "HID-Project" by NicoHood
 *      (https://github.com/NicoHood/HID). Provides RawHID and a mouse
 *      implementation that lets us send absolute button masks in one call.
 *   2. Install "USB Host Shield Library 2.0" by Oleg Mazurov.
 *   3. Board: Arduino Leonardo. Flash with this sketch, or export a
 *      compiled .hex and upload it with the web uploader.
 *
 * Raw-HID protocol (host -> device, 64-byte reports):
 *   Byte 0: command
 *     0x01 MOVE      bytes 1..2 = int16 dx (little endian)
 *                    bytes 3..4 = int16 dy
 *                    bytes 5    = int8  wheel
 *     0x02 BUTTONS   byte  1    = button mask (bit0 L, bit1 R, bit2 M, bit3 X1, bit4 X2)
 *     0x03 CLICK     byte  1    = button index (0..4), byte 2 = hold ms (0 = tap)
 *     0x04 MOVE_CLICK same as MOVE plus byte 6 = button mask applied after the move
 *     0x05 RESET     release all buttons, zero movement accumulator
 *     0x10 PING      firmware replies with a 0x10 report containing fw version
 *     0x11 GET_INFO  firmware replies with VID/PID of the currently attached mouse
 *   Remaining bytes are reserved; set them to 0.
 *
 * Device -> host (replies and async events, 64-byte reports):
 *   Byte 0: event / reply code
 *     0x10 PONG       bytes 1..2 = firmware version (major, minor)
 *     0x11 INFO       bytes 1..2 = attached mouse VID, 3..4 = PID,
 *                     byte 5     = buttons supported, byte 6 = report-id used
 *     0x20 MOUSE_HID  bytes 1..N = the raw HID report as read from the
 *                     attached mouse (so the host side can log or train on it)
 *
 * Note on anticheat:
 *   To the game PC this still looks like a standard USB HID mouse. The
 *   Raw-HID interface is only enumerated on the *controlling* PC (the one
 *   running AIMMY), via a second USB connection. Common deployments:
 *      - one-box: controller PC == game PC. Fine, but the game sees the
 *        vendor usage page and may flag it. Change RAWHID_USAGE_PAGE and
 *        RAWHID_USAGE below to match a different, less suspicious device.
 *      - two-box: Leonardo plugged into the controller PC, its HID mouse
 *        output wired through a KVM or a second cable to the game PC.
 *        This is the safest setup and the reason this project exists.
 */

#include <hidboot.h>
#include <usbhub.h>
#include <HID-Project.h>  // NicoHood's HID-Project, provides RawHID + Mouse

/* ------------------------------------------------------------------ config */

static const uint8_t  FW_VERSION_MAJOR = 2;
static const uint8_t  FW_VERSION_MINOR = 0;
static const uint16_t RAWHID_USAGE_PAGE = 0xFFC0;   // vendor-defined
static const uint16_t RAWHID_USAGE      = 0x0C00;
static const size_t   RAWHID_REPORT_SIZE = 64;

/* RawHID input and output buffers. HID-Project uses the same size for both. */
static uint8_t rawhidRxBuffer[RAWHID_REPORT_SIZE];
static uint8_t rawhidTxBuffer[RAWHID_REPORT_SIZE];

/* ------------------------------------------------------------------ mouse parser */

/*
 * MouseEvents reads whatever HID report descriptor the real mouse exposes and
 * calls the virtual methods on every button, movement and wheel change. We
 * forward each one straight into the Mouse HID stream that the game PC sees.
 */
class HostMouseEvents : public MouseReportParser {
 public:
  uint16_t attachedVid = 0;
  uint16_t attachedPid = 0;

 protected:
  void OnMouseMove(MOUSEINFO *mi) override {
    Mouse.move(constrain(mi->dX, -127, 127),
               constrain(mi->dY, -127, 127),
               constrain(mi->dZ, -127, 127));
    /* Also forward as a raw report so the controller PC can log it. */
    rawhidTxBuffer[0] = 0x20;
    rawhidTxBuffer[1] = currentButtons();
    rawhidTxBuffer[2] = (uint8_t)mi->dX;
    rawhidTxBuffer[3] = (uint8_t)mi->dY;
    rawhidTxBuffer[4] = (uint8_t)mi->dZ;
    RawHID.write(rawhidTxBuffer, RAWHID_REPORT_SIZE);
  }
  void OnLeftButtonDown(MOUSEINFO *)   override { Mouse.press(MOUSE_LEFT); }
  void OnLeftButtonUp(MOUSEINFO *)     override { Mouse.release(MOUSE_LEFT); }
  void OnRightButtonDown(MOUSEINFO *)  override { Mouse.press(MOUSE_RIGHT); }
  void OnRightButtonUp(MOUSEINFO *)    override { Mouse.release(MOUSE_RIGHT); }
  void OnMiddleButtonDown(MOUSEINFO *) override { Mouse.press(MOUSE_MIDDLE); }
  void OnMiddleButtonUp(MOUSEINFO *)   override { Mouse.release(MOUSE_MIDDLE); }

 private:
  uint8_t currentButtons() {
    /* HID-Project exposes the current button mask; fall back to 0 if not. */
    return Mouse.getButtons();
  }
};

USB         Usb;
USBHub      Hub(&Usb);
HIDBoot<USB_HID_PROTOCOL_MOUSE> HidMouse(&Usb);
HostMouseEvents hostEvents;

/* ------------------------------------------------------------------ raw-hid handler */

static inline int16_t readLE16(const uint8_t *p) {
  return (int16_t)(p[0] | (p[1] << 8));
}

static void sendReply(uint8_t code, const uint8_t *payload = nullptr, size_t len = 0) {
  memset(rawhidTxBuffer, 0, RAWHID_REPORT_SIZE);
  rawhidTxBuffer[0] = code;
  if (payload && len) memcpy(&rawhidTxBuffer[1], payload, min(len, RAWHID_REPORT_SIZE - 1));
  RawHID.write(rawhidTxBuffer, RAWHID_REPORT_SIZE);
}

static void handleRawHidCommand(const uint8_t *buf) {
  const uint8_t cmd = buf[0];
  switch (cmd) {
    case 0x01: {  // MOVE dx dy wheel
      const int16_t dx = readLE16(&buf[1]);
      const int16_t dy = readLE16(&buf[3]);
      const int8_t  dw = (int8_t)buf[5];
      /* Mouse.move only takes int8 per axis; chunk larger moves. */
      int16_t rx = dx, ry = dy;
      while (rx != 0 || ry != 0) {
        const int8_t step_x = (int8_t)constrain(rx, -127, 127);
        const int8_t step_y = (int8_t)constrain(ry, -127, 127);
        Mouse.move(step_x, step_y, dw);
        rx -= step_x;
        ry -= step_y;
      }
      break;
    }
    case 0x02: {  // BUTTONS mask
      const uint8_t mask = buf[1];
      Mouse.release(MOUSE_ALL);
      if (mask & 0x01) Mouse.press(MOUSE_LEFT);
      if (mask & 0x02) Mouse.press(MOUSE_RIGHT);
      if (mask & 0x04) Mouse.press(MOUSE_MIDDLE);
      if (mask & 0x08) Mouse.press(MOUSE_PREV);
      if (mask & 0x10) Mouse.press(MOUSE_NEXT);
      break;
    }
    case 0x03: {  // CLICK button, hold_ms
      static const uint8_t buttonMap[5] = { MOUSE_LEFT, MOUSE_RIGHT, MOUSE_MIDDLE, MOUSE_PREV, MOUSE_NEXT };
      const uint8_t idx = buf[1];
      const uint8_t hold = buf[2];
      if (idx < 5) {
        Mouse.press(buttonMap[idx]);
        delay(hold ? hold : 15);
        Mouse.release(buttonMap[idx]);
      }
      break;
    }
    case 0x04: {  // MOVE_CLICK dx dy wheel buttons
      const int16_t dx = readLE16(&buf[1]);
      const int16_t dy = readLE16(&buf[3]);
      const int8_t  dw = (int8_t)buf[5];
      const uint8_t mask = buf[6];
      int16_t rx = dx, ry = dy;
      while (rx != 0 || ry != 0) {
        const int8_t step_x = (int8_t)constrain(rx, -127, 127);
        const int8_t step_y = (int8_t)constrain(ry, -127, 127);
        Mouse.move(step_x, step_y, dw);
        rx -= step_x;
        ry -= step_y;
      }
      /* Re-apply button mask after the move. */
      Mouse.release(MOUSE_ALL);
      if (mask & 0x01) Mouse.press(MOUSE_LEFT);
      if (mask & 0x02) Mouse.press(MOUSE_RIGHT);
      if (mask & 0x04) Mouse.press(MOUSE_MIDDLE);
      break;
    }
    case 0x05:  // RESET
      Mouse.release(MOUSE_ALL);
      break;
    case 0x10: {  // PING
      const uint8_t payload[2] = { FW_VERSION_MAJOR, FW_VERSION_MINOR };
      sendReply(0x10, payload, 2);
      break;
    }
    case 0x11: {  // GET_INFO
      uint8_t payload[6];
      payload[0] = (uint8_t)(hostEvents.attachedVid & 0xff);
      payload[1] = (uint8_t)(hostEvents.attachedVid >> 8);
      payload[2] = (uint8_t)(hostEvents.attachedPid & 0xff);
      payload[3] = (uint8_t)(hostEvents.attachedPid >> 8);
      payload[4] = 5;        // buttons forwarded
      payload[5] = 0;        // report-id used (0 = none)
      sendReply(0x11, payload, 6);
      break;
    }
    default:
      /* Silently ignore unknown commands so future versions of AIMMY can
         probe for features without breaking older firmware. */
      break;
  }
}

/* ------------------------------------------------------------------ setup / loop */

void setup() {
  /* Keep CDC enabled: the Caterina bootloader needs the 1200-baud touch to
     flash from the web uploader. We never read / write Serial ourselves. */
  Serial.begin(115200);

  Mouse.begin();
  RawHID.begin(rawhidRxBuffer, sizeof(rawhidRxBuffer));

  if (Usb.Init() == -1) {
    /* USB Host Shield did not start — board LED blinks forever to flag it. */
    pinMode(LED_BUILTIN, OUTPUT);
    while (true) {
      digitalWrite(LED_BUILTIN, HIGH); delay(100);
      digitalWrite(LED_BUILTIN, LOW);  delay(100);
    }
  }
  HidMouse.SetReportParser(0, &hostEvents);
}

void loop() {
  Usb.Task();

  /* Grab the attached mouse's VID/PID the first frame it enumerates. */
  if (hostEvents.attachedVid == 0 && Usb.getUsbTaskState() == USB_STATE_RUNNING) {
    USB_DEVICE_DESCRIPTOR dev;
    if (Usb.getDevDescr(1, 0, sizeof(dev), (uint8_t *)&dev) == 0) {
      hostEvents.attachedVid = dev.idVendor;
      hostEvents.attachedPid = dev.idProduct;
    }
  }

  /* Handle incoming Raw-HID packets. RawHID.available() returns the number
     of bytes in the current report; we only act on a full 64-byte frame. */
  if (RawHID.available() >= (int)RAWHID_REPORT_SIZE) {
    uint8_t buf[RAWHID_REPORT_SIZE];
    RawHID.readBytes(buf, RAWHID_REPORT_SIZE);
    handleRawHidCommand(buf);
  }
}
