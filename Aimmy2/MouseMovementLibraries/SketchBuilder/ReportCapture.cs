using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO.Ports;

namespace Whales2.MouseMovementLibraries.SketchBuilder
{
    /// <summary>One HID report from the mouse on the USB Host Shield, and the endpoint (interface) it came from
    /// (-1 = not known: an older report logger that doesn't print it).</summary>
    internal readonly record struct HidReport(int Endpoint, byte[] Data);

    /// <summary>
    /// Reads the report logger's output over the COM port: each line of hex bytes, "E1: 01 00 05 00 ..." (E1 = the
    /// endpoint it came from; older loggers print the bytes only), becomes one report. Other lines (e.g. "USB Host
    /// Shield ready...") are passed on as status text. Events are raised on the serial port's thread.
    /// </summary>
    internal sealed class ReportCapture : IDisposable
    {
        private readonly SerialPort _port;
        private readonly object _lock = new();
        private string _pending = "";

        public event Action<HidReport>? ReportReceived;
        public event Action<string>? StatusLine;

        public string PortName => _port.PortName;

        public ReportCapture(string portName)
        {
            _port = new SerialPort(portName, 115200)
            {
                // The logger waits for the PC to open the port (DTR) before it starts
                DtrEnable = true,
                RtsEnable = true,
                NewLine = "\n",
                ReadTimeout = 500
            };
            _port.DataReceived += OnData;
        }

        public void Open() => _port.Open();

        private void OnData(object sender, SerialDataReceivedEventArgs e)
        {
            string chunk;
            try { chunk = _port.ReadExisting(); }
            catch { return; }

            List<string> lines = new();
            lock (_lock)
            {
                _pending += chunk;
                int nl;
                while ((nl = _pending.IndexOf('\n')) >= 0)
                {
                    lines.Add(_pending[..nl].Trim());
                    _pending = _pending[(nl + 1)..];
                }
                if (_pending.Length > 4096) _pending = ""; // not our logger
            }

            foreach (var line in lines)
            {
                if (line.Length == 0) continue;
                var report = ParseReport(line);
                if (report != null) ReportReceived?.Invoke(report.Value);
                else StatusLine?.Invoke(line);
            }
        }

        /// <summary>"E1: 01 0A FF" -> endpoint 1, {0x01, 0x0A, 0xFF}; "01 0A FF" -> endpoint -1. Null if it isn't a report.</summary>
        internal static HidReport? ParseReport(string line)
        {
            int endpoint = -1;
            if (line.Length > 2 && line[0] == 'E')
            {
                int colon = line.IndexOf(':');
                if (colon < 2 || colon > 3 || !int.TryParse(line.AsSpan(1, colon - 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out endpoint))
                    return null;
                line = line[(colon + 1)..];
            }
            var bytes = ParseHex(line);
            return bytes == null ? null : new HidReport(endpoint, bytes);
        }

        /// <summary>"01 0A FF" -> {0x01, 0x0A, 0xFF}; null if the line isn't only hex byte pairs.</summary>
        internal static byte[]? ParseHex(string line)
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0 || parts.Length > 64) return null;
            var bytes = new byte[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                if (parts[i].Length != 2 || !byte.TryParse(parts[i], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bytes[i]))
                    return null;
            }
            return bytes;
        }

        public void Dispose()
        {
            _port.DataReceived -= OnData;
            try { if (_port.IsOpen) _port.Close(); } catch { }
            _port.Dispose();
        }
    }
}
