using Whales2.Class;
using Class;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using MouseMovementLibraries.ArduinoSupport;
using Whales2.MouseMovementLibraries.HidDeviceSupport;

namespace InputLogic
{
    internal class MouseManager
    {
        private static readonly double ScreenWidth = WinAPICaller.ScreenWidth;
        private static readonly double ScreenHeight = WinAPICaller.ScreenHeight;

        private static ArduinoInput? arduinoInput;


        private static DateTime LastClickTime = DateTime.MinValue;
        private static bool isSpraying = false;

        private static double previousX = 0;
        private static double previousY = 0;
        public static double smoothingFactor = 0.5;
        public static bool IsEMASmoothingEnabled = false;
        public static HidMouseDevice? HidDevice = null;
        public static ArduinoHidDevice? ArduinoHid = null;

        public static bool IsArduinoConnected => arduinoInput != null;

        /// <summary>Opens the Arduino on a COM port. Returns false (after showing the error, unless told not to) when it fails.</summary>
        public static bool InitArduino(string comPort, bool showErrors = true)
        {
            try
            {
                CloseArduino();
                arduinoInput = new ArduinoInput(comPort);
                return true;
            }
            catch (Exception ex)
            {
                if (showErrors) System.Windows.MessageBox.Show($"Failed to connect to {comPort}:\n{ex.Message}", "Arduino Error");
                return false;
            }
        }

        /// <summary>Closes the Arduino's COM port. Never throws (a board that was just unplugged can make closing fail).</summary>
        public static void CloseArduino()
        {
            try { arduinoInput?.Close(); } catch { }
            finally { arduinoInput = null; }
        }

        /// <summary>Nudges the cursor right and back twice through the selected device, to check it works.</summary>
        public static async Task SendTestMoveAsync()
        {
            for (int i = 0; i < 2; i++)
            {
                SendRawMove(60, 0);
                await Task.Delay(180);
                SendRawMove(-60, 0);
                await Task.Delay(180);
            }
        }

        /// <summary>The Raw HID connection, if it's the board the device type means: an Arduino Leonardo for "Arduino
        /// (Raw HID)", an RP2350 for "RP2350 (Raw HID)". Null otherwise, so moves never go to the other board.</summary>
        private static ArduinoHidDevice? RawHidFor(string? method) => method switch
        {
            "Arduino (Raw HID)" when ArduinoHid?.Board == RawHidBoard.Leonardo => ArduinoHid,
            "RP2350 (Raw HID)" when ArduinoHid?.Board == RawHidBoard.Rp2350 => ArduinoHid,
            _ => null
        };

        private static void SendRawMove(int x, int y)
        {
            string? method = Dictionary.dropdownState["Mouse Movement Method"]?.ToString();
            switch (method)
            {
                case "RP2350":
                    HidDevice?.SendMove(x, y);
                    break;
                case "Arduino (Raw HID)":
                case "RP2350 (Raw HID)":
                    RawHidFor(method)?.SendMove(x, y);
                    break;
                default:
                    arduinoInput?.SendMouseMove(x, y);
                    break;
            }
        }

        private static readonly Random MouseRandom = new();

        private static double EmaSmoothing(double previousValue, double currentValue, double smoothingFactor) => (currentValue * smoothingFactor) + (previousValue * (1 - smoothingFactor));

        // Cleanup
        private static (Action down, Action up) GetMouseActions()
        {
            string mouseMovementMethod = Dictionary.dropdownState["Mouse Movement Method"];
            Action mouseDownAction;
            Action mouseUpAction;

            switch (mouseMovementMethod)
            {
                case "RP2350":
                    mouseDownAction = () => HidDevice?.SendClick(0x01, 1);  // bit0 = left, state 1 = press
                    mouseUpAction   = () => HidDevice?.SendClick(0x01, 0);
                    break;
                case "Arduino (Raw HID)":
                case "RP2350 (Raw HID)":
                    mouseDownAction = () => RawHidFor(mouseMovementMethod)?.SendButtons(ArduinoHidDevice.BTN_LEFT);
                    mouseUpAction   = () => RawHidFor(mouseMovementMethod)?.SendButtons(0);
                    break;
                default:
                    mouseDownAction = () => arduinoInput?.SendMouseCommand(0, 0, 1);
                    mouseUpAction   = () => arduinoInput?.SendMouseCommand(0, 0, 0);
                    break;
            }

            return (mouseDownAction, mouseUpAction);
        }

        public static async Task DoTriggerClick(RectangleF? detectionBox = null)
        {
            // there was a toggle for this, but i realized if it was off, it would never stop spraying. - T
            if (!(InputBindingManager.IsHoldingBinding("Aim Keybind") || InputBindingManager.IsHoldingBinding("Second Aim Keybind")))
            {
                ResetSprayState();
                return;
            }


            if (Dictionary.toggleState["Spray Mode"])
            {
                if (Dictionary.toggleState["Cursor Check"])
                {
                    Point mousePos = WinAPICaller.GetCursorPosition();

                    if (detectionBox.HasValue && !detectionBox.Value.Contains(mousePos.X, mousePos.Y))
                    {
                        if (isSpraying) ReleaseMouseButton();
                        return;
                    }
                }

                if (!isSpraying) HoldMouseButton();
                return;
            }

            // Single click logic if spray mode off
            int timeSinceLastClick = (int)(DateTime.UtcNow - LastClickTime).TotalMilliseconds;
            int triggerDelayMilliseconds = (int)(Dictionary.sliderSettings["Auto Trigger Delay"] * 1000);
            const int clickDelayMilliseconds = 20;

            if (timeSinceLastClick < triggerDelayMilliseconds && LastClickTime != DateTime.MinValue)
            {
                return;
            }

            var (mouseDown, mouseUp) = GetMouseActions();

            mouseDown.Invoke();
            await Task.Delay(clickDelayMilliseconds);
            mouseUp.Invoke();

            LastClickTime = DateTime.UtcNow;
        }

        #region Spray Mode Methods
        public static void HoldMouseButton()
        {
            if (isSpraying) return;

            var (mouseDown, _) = GetMouseActions();
            mouseDown.Invoke();
            isSpraying = true;
        }

        public static void ReleaseMouseButton()
        {
            if (!isSpraying) return;

            var (_, mouseUp) = GetMouseActions();
            mouseUp.Invoke();
            isSpraying = false;
        }

        public static void ResetSprayState()
        {
            if (isSpraying)
            {
                ReleaseMouseButton();
            }
        }
        #endregion

        // A gap longer than this means aim was released or the target was lost; stale
        // EMA / remainder from the previous engagement must not kick the
        // first move of the next one.
        private const double AIM_STATE_RESET_SECONDS = 0.1;
        // There is no lead from the box's frame-to-frame motion: that motion is mostly box wobble and our own
        // aim's swing (moves show up a couple of frames late), and leading on it fed the shake on target.
        // Bounding-box centers wobble by about a pixel frame to frame; errors this small
        // are noise, and chasing them is what makes the crosshair chatter on target.
        private const double AIM_DEADZONE_PIXELS = 1.0;
        private const double MAX_MOVE_PIXELS = 150;

        private static long _lastAimTick;

        /// <summary>Aim units (what AIManager hands over) per real screen pixel, x and y: screen size / model size.
        /// Set by AIManager each frame; the on-target ease is measured in real pixels.</summary>
        public static double AimUnitsPerPixelX = 1, AimUnitsPerPixelY = 1;
        // Sub-pixel carry: the device only takes whole pixels, so the fraction of each
        // move is kept and added to the next one instead of being truncated away.
        private static double _remainderX;
        private static double _remainderY;

        private static void ResetAimState()
        {
            _remainderX = 0;
            _remainderY = 0;
            previousX = 0;
            previousY = 0;
            PathController.Reset();
        }

        // Follows the selected movement path when a target is picked up, then tracks it
        private static readonly AimPathController PathController = new(Environment.TickCount);
        // Frame time assumed for the first frame after a reset (there is no previous frame to measure)
        private const double FIRST_FRAME_SECONDS = 1.0 / 144.0;

        /// <summary>
        /// A frame where the target is briefly not visible (sticky aim is holding on to it): send nothing,
        /// but keep the aim state alive so tracking continues smoothly when it is seen again.
        /// </summary>
        public static void CoastFrame()
        {
            // Only an engagement still going: a tick left over from an earlier one must age out, so the next
            // real move resets the aim state instead of carrying on with the old route, smoothing and remainder
            long now = Stopwatch.GetTimestamp();
            if (_lastAimTick != 0 && now - _lastAimTick <= (long)(AIM_STATE_RESET_SECONDS * Stopwatch.Frequency))
                _lastAimTick = now;
        }

        public static void MoveCrosshair(int detectedX, int detectedY)
        {
            long nowTick = Stopwatch.GetTimestamp();
            double dt = _lastAimTick == 0
                ? double.MaxValue
                : (nowTick - _lastAimTick) / (double)Stopwatch.Frequency;
            _lastAimTick = nowTick;

            if (dt <= 0 || dt > AIM_STATE_RESET_SECONDS)
                ResetAimState();

            double errorX = detectedX - ScreenWidth / 2.0;
            double errorY = detectedY - ScreenHeight / 2.0;
            if (Math.Abs(errorX) < AIM_DEADZONE_PIXELS) errorX = 0;
            if (Math.Abs(errorY) < AIM_DEADZONE_PIXELS) errorY = 0;
            (errorX, errorY) = AimPathController.EaseOnTarget(errorX, errorY, AimUnitsPerPixelX, AimUnitsPerPixelY);

            double frameSeconds = dt <= 0 || dt > AIM_STATE_RESET_SECONDS ? FIRST_FRAME_SECONDS : dt;
            double sensitivity = Convert.ToDouble(Dictionary.sliderSettings["Mouse Sensitivity (+/-)"]);
            string path = (string)(Dictionary.dropdownState["Movement Path"]?.ToString() ?? PathShapes.Classic);

            var (moveX, moveY) = PathController.NextMove(errorX, errorY, frameSeconds, sensitivity, path);

            if (IsEMASmoothingEnabled)
            {
                moveX = EmaSmoothing(previousX, moveX, smoothingFactor);
                moveY = EmaSmoothing(previousY, moveY, smoothingFactor);
            }
            // EMA state is the smoothed path output itself, before clamping, aspect
            // scaling and jitter, so each frame blends like-for-like values.
            previousX = moveX;
            previousY = moveY;

            moveX = Math.Clamp(moveX, -MAX_MOVE_PIXELS, MAX_MOVE_PIXELS);
            moveY = Math.Clamp(moveY, -MAX_MOVE_PIXELS, MAX_MOVE_PIXELS);
            moveY /= ScreenWidth / ScreenHeight;

            double totalX = moveX + _remainderX;
            double totalY = moveY + _remainderY;
            int sendX = (int)Math.Truncate(totalX);
            int sendY = (int)Math.Truncate(totalY);
            _remainderX = totalX - sendX;
            _remainderY = totalY - sendY;

            int mouseJitter = (int)Dictionary.sliderSettings["Mouse Jitter"];
            if (mouseJitter > 0)
            {
                sendX += MouseRandom.Next(-mouseJitter, mouseJitter + 1);
                sendY += MouseRandom.Next(-mouseJitter, mouseJitter + 1);
            }

            if (sendX != 0 || sendY != 0)
            {
                string? method = Dictionary.dropdownState["Mouse Movement Method"]?.ToString();
                switch (method)
                {
                    case "RP2350":
                        HidDevice?.SendMove(sendX, sendY);
                        break;

                    case "Arduino (Raw HID)":
                    case "RP2350 (Raw HID)":
                        RawHidFor(method)?.SendMove(sendX, sendY);
                        break;

                    case "Arduino":
                    default:
                        arduinoInput?.SendMouseMove(sendX, sendY);
                        break;
                }
            }

            if (!Dictionary.toggleState["Auto Trigger"])
            {
                ResetSprayState();
            }
        }
    }
}