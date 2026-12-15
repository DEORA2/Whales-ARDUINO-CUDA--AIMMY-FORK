using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace Whales2.Other.PhoneRemote
{
    /// <summary>
    /// This PC's phone remote pairing: the secret a paired phone keeps, the 6-digit PIN for pairing by hand, how many
    /// wrong PINs it has had, and the port. Per PC and never in configs or share codes. Stored in
    /// %LOCALAPPDATA%\Whales\phone-remote.json.
    /// </summary>
    internal static class PhoneRemoteSettings
    {
        public const int DefaultPort = 47827;
        /// <summary>Wrong PINs allowed before pairing by PIN stops until a new PIN (1 in 100,000 per PIN).</summary>
        public const int PinTriesTotal = 10;
        /// <summary>How long typing the PIN works after the pairing card was opened.</summary>
        public static readonly TimeSpan PairingWindow = TimeSpan.FromMinutes(10);

        private static readonly object Gate = new();
        private static string _token = "", _pin = "";
        private static int _port = DefaultPort, _pinFailures;
        private static DateTime _pairingOpenUntilUtc = DateTime.MinValue;

        /// <summary>Where the pairing is saved. Settable so tests can use a scratch file.</summary>
        internal static string FilePath { get; set; } =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Whales", "phone-remote.json");

        static PhoneRemoteSettings() => Load();

        /// <summary>The secret paired phones send with every request (43 characters, base64url of 32 random bytes).</summary>
        public static string Token { get { lock (Gate) return _token; } }

        /// <summary>Six digits for pairing by typing the address instead of scanning the code.</summary>
        public static string Pin { get { lock (Gate) return _pin; } }

        /// <summary>The port the remote tries first. Never moved by a one-time conflict, so a phone's saved address
        /// keeps working (a different port can be set in the file).</summary>
        public static int Port { get { lock (Gate) return _port; } }

        /// <summary>Wrong PINs since this PIN was made (kept across restarts).</summary>
        public static int PinFailures { get { lock (Gate) return _pinFailures; } }

        public static void RecordPinFailure()
        {
            lock (Gate) _pinFailures++;
            Save();
        }

        /// <summary>Typing the PIN only works for a while after the pairing card was opened (a phone that scans the
        /// code never needs the PIN).</summary>
        public static bool PairingOpen { get { lock (Gate) return DateTime.UtcNow < _pairingOpenUntilUtc; } }

        public static void OpenPairing()
        {
            lock (Gate) _pairingOpenUntilUtc = DateTime.UtcNow + PairingWindow;
        }

        /// <summary>A new secret and PIN: every paired phone has to pair again.</summary>
        public static void Renew()
        {
            lock (Gate)
            {
                _token = NewToken();
                _pin = NewPin();
                _pinFailures = 0;
            }
            Save();
        }

        private static string NewToken() =>
            Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private static string NewPin() => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

        private static bool IsValidToken(string? token) =>
            token is { Length: 43 } && token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

        private static bool IsValidPin(string? pin) => pin is { Length: 6 } && pin.All(char.IsAsciiDigit);

        private static void Load()
        {
            bool save = false;
            lock (Gate)
            {
                try
                {
                    if (File.Exists(FilePath))
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(FilePath));
                        var root = doc.RootElement;
                        if (root.TryGetProperty("token", out var token)) _token = token.GetString() ?? "";
                        if (root.TryGetProperty("pin", out var pin)) _pin = pin.GetString() ?? "";
                        if (root.TryGetProperty("port", out var port) && port.TryGetInt32(out int p) && p is >= 1024 and <= 65535) _port = p;
                        if (root.TryGetProperty("pinFailures", out var failures) && failures.TryGetInt32(out int f) && f >= 0) _pinFailures = f;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
                {
                    // A damaged file only costs a new pairing
                }

                if (!IsValidToken(_token)) { _token = NewToken(); save = true; }
                if (!IsValidPin(_pin)) { _pin = NewPin(); _pinFailures = 0; save = true; }
            }
            if (save) Save();
        }

        private static void Save()
        {
            string json;
            lock (Gate)
                json = JsonSerializer.Serialize(new { token = _token, pin = _pin, pinFailures = _pinFailures, port = _port });

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                string temp = FilePath + ".tmp";
                File.WriteAllText(temp, json);
                File.Move(temp, FilePath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Pairing then lasts until Whales closes
            }
        }
    }
}
