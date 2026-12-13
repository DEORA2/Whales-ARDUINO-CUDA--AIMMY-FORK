using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.IO.Ports;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Whales2.MouseMovementLibraries.SketchBuilder
{
    /// <summary>What a board plugged into the PC is, as far as the RP2350 setup page can tell without opening it.</summary>
    internal enum Rp2350State
    {
        /// <summary>An RP2350 in BOOT mode: 2E8A:000F with the "RP2350 Boot" interface or the RP2350 drive. Ready to flash.</summary>
        Boot,
        /// <summary>239A:CAFE with a COM port: what Whales firmware shows up as. Only INFO on the port proves it.</summary>
        Whales,
        /// <summary>Probably an RP2350 that can be rebooted from the PC (COM port or reset interface). Whales asks first.</summary>
        Other,
        /// <summary>Probably an RP2350, but no COM port and no reset interface: only the BOOT button gets it into BOOT mode.</summary>
        NeedsButton,
        /// <summary>An RP2040 in BOOT mode (2E8A:0003): not an RP2350, never flashed.</summary>
        BootRp2040
    }

    /// <param name="InstanceId">Windows' ID of the USB device (the composite parent), e.g. USB\VID_239A&amp;PID_CAFE\C866698C41FB17E4.</param>
    /// <param name="Serial">The USB serial number (the last part of InstanceId), or null when the device has none. An RP2350
    /// keeps the same one in BOOT mode and with its firmware running.</param>
    /// <param name="Rp2350Id">Its VID:PID belongs to an RP2350 board in the installed arduino-pico boards.txt.</param>
    /// <param name="Port">Its COM port, or null.</param>
    /// <param name="HasResetInterface">Has the Raspberry Pi reset interface (class FF/00/01): "picotool reboot -u -f" can reach it.</param>
    /// <param name="Product">The product name the device reports ("RP2350 Boot", "Pico 2", ...), or null.</param>
    internal sealed record UsbBoard(string InstanceId, string? Serial, int Vid, int Pid, Rp2350State State,
        bool Rp2350Id, string? Port, bool HasResetInterface, string? Product)
    {
        public string UsbId => $"{Vid:X4}:{Pid:X4}";

        /// <summary>The end of the serial number ("…17E4"), to tell boards apart in messages.</summary>
        public string ShortId => Serial is { Length: > 4 } s ? "…" + s[^4..] : Serial ?? UsbId;

        /// <summary>Whales can try to reboot it into BOOT mode (Whales firmware without asking, the others after asking).</summary>
        public bool CanReboot => State is Rp2350State.Whales or Rp2350State.Other;

        /// <summary>"Pico 2" in quotes, else the USB ID.</summary>
        public string Label => string.IsNullOrWhiteSpace(Product) ? $"USB {UsbId}" : $"\"{Product}\"";
    }

    /// <summary>
    /// Finds every board that is plugged in now and could be an RP2350, without opening any of them and without admin
    /// rights. Uses SetupAPI with DIGCF_PRESENT: the Enum registry also keeps boards that were unplugged long ago, so it
    /// is only read (for a COM port's name) once a device is known to be present. Every interface of a composite device
    /// (USB\VID_x&amp;PID_y&amp;MI_nn\...) is grouped with its parent (DEVPKEY_Device_Parent), and the device is classified
    /// by what its interfaces are, not by VID:PID alone: 2E8A:000F is both the RP2350 in BOOT mode and a Pico 2 sketch.
    /// Devices of other makers (an Arduino Leonardo, mice, hubs) are skipped before their COM port is even looked up.
    /// </summary>
    internal static class Rp2350Devices
    {
        public const int RaspberryPiVid = 0x2E8A, Rp2350BootPid = 0x000F, Rp2040BootPid = 0x0003;
        public const int AdafruitVid = 0x239A, TinyUsbPid = 0xCAFE;   // the Adafruit TinyUSB default, used by Whales firmware

        /// <summary>A device node: Windows' instance ID, its parent's, the product name it reports, its compatible IDs.</summary>
        internal sealed record UsbNode(string Id, string Parent, string? Product, string[] Compatible);

        /// <param name="rp2350Ids">VID &lt;&lt; 16 | PID of RP2350 boards (from boards.txt), or null.</param>
        public static List<UsbBoard> Scan(IReadOnlySet<int>? rp2350Ids)
        {
            HashSet<string>? presentPorts = null;
            return Classify(PresentDevices("USB"), PresentDevices("USBSTOR"), rp2350Ids, id =>
            {
                presentPorts ??= new HashSet<string>(SerialPort.GetPortNames(), StringComparer.OrdinalIgnoreCase);
                return PortOf(id, presentPorts);
            });
        }

        /// <summary>Sorts present USB and USBSTOR device nodes into boards (no system calls apart from <paramref name="portOf"/>).</summary>
        /// <param name="portOf">A present device node's COM port, or null.</param>
        internal static List<UsbBoard> Classify(IEnumerable<UsbNode> usb, IEnumerable<UsbNode> disks, IReadOnlySet<int>? rp2350Ids,
            Func<string, string?> portOf)
        {
            var boards = new List<UsbBoard>();

            // Each interface joins its composite parent; a device without interfaces is its own group
            var groups = new Dictionary<string, List<UsbNode>>(StringComparer.OrdinalIgnoreCase);
            var groupOfInterface = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var node in usb)
            {
                bool isInterface = HardwarePart(node.Id).Contains("&MI_", StringComparison.OrdinalIgnoreCase);
                string key = isInterface ? node.Parent : node.Id;
                if (key.Length == 0) continue;
                if (!groups.TryGetValue(key, out var list)) groups[key] = list = new List<UsbNode>();
                list.Add(node);
                if (isInterface) groupOfInterface[node.Id] = key;
            }

            // The BOOT drive: USBSTOR\Disk&Ven_RPI&Prod_RP2350..., whose parent is the mass storage interface
            var withRp2350Drive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var disk in disks)
            {
                if (!disk.Id.Contains("&PROD_RP2350", StringComparison.OrdinalIgnoreCase)) continue;
                if (groupOfInterface.TryGetValue(disk.Parent, out var group)) withRp2350Drive.Add(group);
                else if (groups.ContainsKey(disk.Parent)) withRp2350Drive.Add(disk.Parent);
            }

            foreach (var (id, nodes) in groups)
            {
                if (!TryVidPid(id, out int vid, out int pid)) continue;   // root hubs and the like

                bool tinyUsb = vid == AdafruitVid && pid == TinyUsbPid;
                bool rp2350Id = rp2350Ids?.Contains(vid << 16 | pid) == true;
                bool resetInterface = nodes.Any(n => HasClass(n, "Class_ff&SubClass_00&Prot_01"));
                string? product = nodes.FirstOrDefault(n => n.Id.Equals(id, StringComparison.OrdinalIgnoreCase))?.Product
                                  ?? nodes.Select(n => n.Product).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p));
                bool whalesName = product?.StartsWith("Whales", StringComparison.OrdinalIgnoreCase) == true;
                if (vid != RaspberryPiVid && !tinyUsb && !rp2350Id && !resetInterface && !whalesName) continue;

                string? port = nodes.Select(n => portOf(n.Id)).FirstOrDefault(p => p != null);

                Rp2350State state;
                if (vid == RaspberryPiVid && pid == Rp2350BootPid && port == null &&
                    (nodes.Any(n => n.Product?.Contains("RP2350 Boot", StringComparison.OrdinalIgnoreCase) == true) || withRp2350Drive.Contains(id)))
                    state = Rp2350State.Boot;
                else if (vid == RaspberryPiVid && pid == Rp2040BootPid && port == null)
                    state = Rp2350State.BootRp2040;
                else if (port != null && (tinyUsb || whalesName))
                    state = Rp2350State.Whales;
                else if ((port != null && (vid == RaspberryPiVid || rp2350Id)) || resetInterface)
                    state = Rp2350State.Other;
                else if (rp2350Id || tinyUsb)
                    state = Rp2350State.NeedsButton;
                else
                    continue;

                boards.Add(new UsbBoard(id, SerialOf(id), vid, pid, state, rp2350Id, port, resetInterface, product));
            }

            return boards.OrderBy(b => b.State).ThenBy(b => b.Port?.Length ?? int.MaxValue)
                         .ThenBy(b => b.Port, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>
        /// USB IDs (VID &lt;&lt; 16 | PID) of the RP2350 boards in an arduino-pico boards.txt: boards with
        /// "&lt;board&gt;.menu.arch.*.build.chip=rp2350..." and their "&lt;board&gt;.vid.N" / "&lt;board&gt;.pid.N". A sketch on the
        /// Pico SDK USB stack XORs the PID with 1, 2 and 4 for Keyboard, Mouse and Joystick (cores\rp2040\USB.cpp), so those
        /// variants count too.
        /// </summary>
        public static HashSet<int> ReadRp2350Ids(string boardsTxt)
        {
            var rp2350 = new HashSet<string>(StringComparer.Ordinal);
            var vids = new Dictionary<string, int>(StringComparer.Ordinal);   // "board.N" -> VID
            var pids = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var line in System.IO.File.ReadLines(boardsTxt))
            {
                int eq = line.IndexOf('=');
                if (eq <= 0 || line.StartsWith('#')) continue;
                string key = line[..eq].Trim(), value = line[(eq + 1)..].Trim();
                if (key.EndsWith(".build.chip", StringComparison.Ordinal))
                {
                    if (value.StartsWith("rp2350", StringComparison.OrdinalIgnoreCase)) rp2350.Add(key[..key.IndexOf('.')]);
                    continue;
                }
                var parts = key.Split('.');
                if (parts.Length != 3 || (parts[1] != "vid" && parts[1] != "pid")) continue;
                if (!value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ||
                    !int.TryParse(value[2..], System.Globalization.NumberStyles.HexNumber, null, out int number) || number is < 0 or > 0xFFFF) continue;
                (parts[1] == "vid" ? vids : pids)[parts[0] + "." + parts[2]] = number;
            }

            var ids = new HashSet<int>();
            foreach (var (boardAndIndex, vid) in vids)
            {
                if (!rp2350.Contains(boardAndIndex[..boardAndIndex.IndexOf('.')]) || !pids.TryGetValue(boardAndIndex, out int pid)) continue;
                for (int mask = 0; mask < 8; mask++) ids.Add(vid << 16 | (pid ^ mask));
            }
            return ids;
        }

        /// <summary>"VID_2E8A&amp;PID_000F" in USB\VID_2E8A&amp;PID_000F\C866698C41FB17E4.</summary>
        private static string HardwarePart(string instanceId)
        {
            var parts = instanceId.Split('\\');
            return parts.Length >= 2 ? parts[1] : "";
        }

        private static bool TryVidPid(string instanceId, out int vid, out int pid)
        {
            vid = pid = 0;
            var m = Regex.Match(HardwarePart(instanceId), @"^VID_([0-9A-F]{4})&PID_([0-9A-F]{4})", RegexOptions.IgnoreCase);
            if (!m.Success) return false;
            vid = Convert.ToInt32(m.Groups[1].Value, 16);
            pid = Convert.ToInt32(m.Groups[2].Value, 16);
            return true;
        }

        /// <summary>The serial number: the instance ID's last part. Windows makes one up with '&amp;' in it for a device without one.</summary>
        private static string? SerialOf(string instanceId)
        {
            string last = instanceId[(instanceId.LastIndexOf('\\') + 1)..];
            return last.Length == 0 || last.Contains('&') ? null : last;
        }

        private static bool HasClass(UsbNode node, string usbClass) =>
            node.Compatible.Any(c => c.Contains(usbClass, StringComparison.OrdinalIgnoreCase));

        /// <summary>A present device's COM port: PortName in its Device Parameters, if Windows lists that port right now.</summary>
        private static string? PortOf(string instanceId, HashSet<string> presentPorts)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{instanceId}\Device Parameters");
                return key?.GetValue("PortName") is string port && Regex.IsMatch(port, @"^COM\d+$", RegexOptions.IgnoreCase) && presentPorts.Contains(port)
                    ? port.ToUpperInvariant() : null;
            }
            catch
            {
                return null;
            }
        }

        #region SetupAPI

        private const uint DIGCF_PRESENT = 0x2, DIGCF_ALLCLASSES = 0x4;
        private const uint DEVPROP_TYPE_STRING = 0x12, DEVPROP_TYPE_STRING_LIST = 0x2012;
        private const int ERROR_INSUFFICIENT_BUFFER = 122;

        // devpkey.h
        private static readonly DEVPROPKEY DEVPKEY_Device_Parent = new(new Guid("4340a6c5-93fa-4706-972c-7b648008a5a7"), 8);
        private static readonly DEVPROPKEY DEVPKEY_Device_BusReportedDeviceDesc = new(new Guid("540b947e-8b40-45bc-a8a2-6a0b894cbda2"), 4);
        private static readonly DEVPROPKEY DEVPKEY_Device_CompatibleIds = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 4);

        /// <summary>Every device the given bus enumerator ("USB", "USBSTOR") has that is plugged in now.</summary>
        private static List<UsbNode> PresentDevices(string enumerator)
        {
            var nodes = new List<UsbNode>();
            IntPtr set = SetupDiGetClassDevsW(IntPtr.Zero, enumerator, IntPtr.Zero, DIGCF_PRESENT | DIGCF_ALLCLASSES);
            if (set == IntPtr.Zero || set == new IntPtr(-1)) return nodes;
            try
            {
                var info = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
                var buffer = new byte[2048];
                for (uint i = 0; i < 1024 && SetupDiEnumDeviceInfo(set, i, ref info); i++)
                {
                    string? id = InstanceId(set, ref info);
                    if (id == null) continue;
                    nodes.Add(new UsbNode(id,
                        Property(set, ref info, DEVPKEY_Device_Parent, ref buffer)?.FirstOrDefault() ?? "",
                        Property(set, ref info, DEVPKEY_Device_BusReportedDeviceDesc, ref buffer)?.FirstOrDefault(),
                        Property(set, ref info, DEVPKEY_Device_CompatibleIds, ref buffer) ?? Array.Empty<string>()));
                }
            }
            catch { }
            finally { SetupDiDestroyDeviceInfoList(set); }
            return nodes;
        }

        private static string? InstanceId(IntPtr set, ref SP_DEVINFO_DATA info)
        {
            var chars = new char[512];
            return SetupDiGetDeviceInstanceIdW(set, ref info, chars, chars.Length, out int required) && required > 0
                ? new string(chars, 0, Math.Min(required, chars.Length)).TrimEnd('\0') : null;
        }

        /// <summary>A string or string-list property, or null when the device doesn't have it.</summary>
        private static string[]? Property(IntPtr set, ref SP_DEVINFO_DATA info, DEVPROPKEY key, ref byte[] buffer)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (SetupDiGetDevicePropertyW(set, ref info, ref key, out uint type, buffer, (uint)buffer.Length, out uint size, 0))
                {
                    if (type != DEVPROP_TYPE_STRING && type != DEVPROP_TYPE_STRING_LIST) return null;
                    string text = Encoding.Unicode.GetString(buffer, 0, (int)Math.Min(size, (uint)buffer.Length));
                    var items = text.Split('\0', StringSplitOptions.RemoveEmptyEntries);
                    return items.Length > 0 ? items : null;
                }
                if (Marshal.GetLastWin32Error() != ERROR_INSUFFICIENT_BUFFER || size <= buffer.Length || size > 65536) return null;
                buffer = new byte[size];
            }
            return null;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVINFO_DATA { public uint cbSize; public Guid ClassGuid; public uint DevInst; public IntPtr Reserved; }

        [StructLayout(LayoutKind.Sequential)]
        private struct DEVPROPKEY
        {
            public Guid fmtid;
            public uint pid;
            public DEVPROPKEY(Guid fmtid, uint pid) { this.fmtid = fmtid; this.pid = pid; }
        }

        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr SetupDiGetClassDevsW(IntPtr classGuid, string enumerator, IntPtr hwndParent, uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint index, ref SP_DEVINFO_DATA info);

        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool SetupDiGetDeviceInstanceIdW(IntPtr set, ref SP_DEVINFO_DATA info, char[] id, int idSize, out int requiredSize);

        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool SetupDiGetDevicePropertyW(IntPtr set, ref SP_DEVINFO_DATA info, ref DEVPROPKEY key,
            out uint propertyType, byte[] buffer, uint bufferSize, out uint requiredSize, uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

        #endregion
    }
}
