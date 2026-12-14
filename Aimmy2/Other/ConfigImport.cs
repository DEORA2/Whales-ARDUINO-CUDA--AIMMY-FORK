using InputLogic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Globalization;
using System.IO;
using Whales2.AILogic;

namespace Whales2.Other
{
    internal enum SettingKind { Number, Text }

    /// <summary>
    /// What a downloaded config may set: the kind of every setting a config can hold (from the app's own settings),
    /// and for dropdowns with a fixed list, the values the app offers.
    /// </summary>
    internal sealed record ConfigImportRules(
        IReadOnlyDictionary<string, SettingKind> Keys,
        IReadOnlyDictionary<string, IReadOnlyCollection<string>> Choices);

    /// <summary>The config as it will be saved (<see cref="Json"/>), or why it can't be used (<see cref="Error"/>).</summary>
    internal sealed record ConfigImportResult(string? Json, int Kept, IReadOnlyList<string> Removed, string? Error);

    /// <summary>
    /// Cleans a config from the Aimmy repository before it is saved to bin\configs. Settings
    /// that belong to this PC (mouse device, board, port, capture method, display) are removed so loading a shared
    /// config can't switch off the user's mouse output, unknown keys are dropped, and every value gets the type the
    /// app expects (numbers for sliders, text for dropdowns). Text settings with their own format (exclusion zones,
    /// the custom path) are read and written back with the app's own code instead of being cut to length.
    /// </summary>
    internal static class ConfigImport
    {
        public static readonly IReadOnlySet<string> DeviceKeys = new HashSet<string>(StringComparer.Ordinal)
        {
            "Mouse Movement Method",
            "Sketch Board Port",
            "Sketch Control",
            "RP2350 Control",
            "RP2350 Board",
            "RP2350 Host Pin",
            "Screen Capture Method",
            // Added to the slider settings at run time by the display picker
            "SelectedDisplay",
        };

        public const string ImageSizeKey = "Image Size";
        public const string ScanSizeKey = "Scan Size";
        public const string SameAsModel = "Same as the model";
        // The Image size dropdown's range (MainWindow.Pages.cs ImageSizes): 160 to 1024 in steps of 32
        public const int MinImageSize = 160;
        public const int MaxImageSize = 1024;
        public const int MaxTextLength = 200;

        public const string ExclusionZonesKey = "Exclusion Zones";
        public const string CustomPathKey = "Custom Path";
        // Longest text read for a setting with its own format: 32 zones as the app writes them take about 900 characters
        public const int MaxFormattedTextLength = 4096;

        /// <summary>
        /// Rules from the app's settings: slider settings are numbers (except text ones like "Suggested Model"),
        /// dropdown settings are text. <paramref name="choices"/> lists the values of fixed-list dropdowns.
        /// </summary>
        public static ConfigImportRules RulesFrom(
            IReadOnlyDictionary<string, object> sliders,
            IReadOnlyDictionary<string, object> dropdowns,
            IReadOnlyDictionary<string, IReadOnlyCollection<string>>? choices = null)
        {
            var keys = new Dictionary<string, SettingKind>(StringComparer.Ordinal);
            foreach (var (key, value) in sliders)
            {
                if (DeviceKeys.Contains(key)) continue;
                // The formatted settings stay text even if a loaded config put something else in them
                if (value is string || key is ExclusionZonesKey or CustomPathKey) keys[key] = SettingKind.Text;
                else if (IsNumber(value)) keys[key] = SettingKind.Number;
            }
            foreach (var key in dropdowns.Keys)
            {
                if (!DeviceKeys.Contains(key)) keys[key] = SettingKind.Text;
            }

            var lists = new Dictionary<string, IReadOnlyCollection<string>>(StringComparer.Ordinal);
            if (choices != null)
                foreach (var (key, values) in choices)
                    if (keys.TryGetValue(key, out var kind) && kind == SettingKind.Text && values.Count > 0)
                        lists[key] = values;

            return new ConfigImportRules(keys, lists);
        }

        public static ConfigImportResult Sanitize(string json, ConfigImportRules rules)
        {
            var removed = new List<string>();
            if (string.IsNullOrWhiteSpace(json)) return Fail("The config file is empty.");
            if (json.Length > DownloadRules.MaxConfigBytes) return Fail("The config file is too big to be a Whales config.");

            JObject source;
            try
            {
                using var reader = new JsonTextReader(new StringReader(json))
                {
                    DateParseHandling = DateParseHandling.None,
                    FloatParseHandling = FloatParseHandling.Double,
                    MaxDepth = 16,
                };
                var token = JToken.ReadFrom(reader);
                if (token is not JObject obj) return Fail("The config file isn't a list of settings.");
                // Anything after the object means it isn't one JSON document
                if (reader.Read() && reader.TokenType != JsonToken.Comment) return Fail("The config file isn't valid JSON.");
                source = obj;
            }
            catch (JsonException)
            {
                return Fail("The config file isn't valid JSON.");
            }

            var result = new JObject();
            foreach (var property in source.Properties())
            {
                string key = property.Name;
                if (DeviceKeys.Contains(key))
                {
                    removed.Add($"{key} (a setting for this PC's own device)");
                    continue;
                }
                if (!rules.Keys.TryGetValue(key, out var kind))
                {
                    removed.Add($"{key} (not a Whales setting)");
                    continue;
                }

                JToken? value = kind == SettingKind.Number ? AsNumber(property.Value) : AsText(key, property.Value, rules);
                if (value == null)
                {
                    removed.Add($"{key} (value doesn't fit)");
                    continue;
                }
                result[key] = value;
            }

            if (!result.HasValues) return Fail("The config has no settings Whales can use.");
            return new ConfigImportResult(result.ToString(Formatting.Indented), result.Count, removed, null);

            ConfigImportResult Fail(string error) => new(null, 0, removed, error);
        }

        private static JToken? AsNumber(JToken value)
        {
            double number;
            switch (value.Type)
            {
                case JTokenType.Integer:
                case JTokenType.Float:
                    // A whole number beyond long's range is read as a BigInteger, which Value<double>() can't convert
                    number = value is JValue { Value: System.Numerics.BigInteger big } ? (double)big : value.Value<double>();
                    break;
                case JTokenType.String:
                    if (!double.TryParse(value.Value<string>(), NumberStyles.Float, CultureInfo.InvariantCulture, out number)) return null;
                    break;
                default:
                    return null;
            }
            return double.IsFinite(number) ? new JValue(number) : null;
        }

        private static JToken? AsText(string key, JToken value, ConfigImportRules rules)
        {
            string? text = value.Type switch
            {
                JTokenType.String => value.Value<string>(),
                JTokenType.Integer => value is JValue { Value: System.Numerics.BigInteger big }
                    ? big.ToString(CultureInfo.InvariantCulture)
                    : value.Value<long>().ToString(CultureInfo.InvariantCulture),
                JTokenType.Float when value.Value<double>() is var d && double.IsFinite(d) && d == Math.Floor(d) && Math.Abs(d) < 1e15
                    => ((long)d).ToString(CultureInfo.InvariantCulture),
                _ => null,
            };
            if (text == null) return null;
            if (key == ExclusionZonesKey) return ZonesText(text);
            if (key == CustomPathKey) return CustomPathText(text);
            text = DownloadRules.Clean(text, MaxTextLength);

            if (key == ScanSizeKey)
            {
                // "Same as the model", or a size from the same list as Image size
                if (string.Equals(text, SameAsModel, StringComparison.OrdinalIgnoreCase)) return new JValue(SameAsModel);
                if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int scan) ||
                    scan < MinImageSize || scan > MaxImageSize || scan % 32 != 0)
                    return null;
                return new JValue(scan.ToString(CultureInfo.InvariantCulture));
            }

            if (key == ImageSizeKey)
            {
                if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int size) ||
                    size < MinImageSize || size > MaxImageSize || size % 32 != 0)
                    return null;
                return new JValue(size.ToString(CultureInfo.InvariantCulture));
            }

            if (rules.Choices.TryGetValue(key, out var allowed))
            {
                // The app's own spelling, whatever the case in the file
                string? match = allowed.FirstOrDefault(a => string.Equals(a, text, StringComparison.OrdinalIgnoreCase));
                return match == null ? null : new JValue(match);
            }
            return new JValue(text);
        }

        /// <summary>
        /// The zones as the app writes them: clamped to the display, at most <see cref="ExclusionZones.MaxZones"/>, with
        /// unreadable entries left out (the app skips them when it loads a config too). Empty text means no zones.
        /// Null when there is text but not one readable zone in it.
        /// </summary>
        private static JToken? ZonesText(string text)
        {
            if (text.Length > MaxFormattedTextLength) return null;
            if (string.IsNullOrWhiteSpace(text)) return new JValue("");
            var zones = ExclusionZones.Parse(text);
            return zones.Length == 0 ? null : new JValue(ExclusionZones.Format(zones));
        }

        /// <summary>
        /// The custom path as the app writes it, clamped to its ranges. Null unless the text is "x1,y1,x2,y2" with an
        /// optional bow and side, all numbers (the app would quietly fall back to its default path otherwise).
        /// </summary>
        private static JToken? CustomPathText(string text)
        {
            if (text.Length > MaxFormattedTextLength) return null;
            var parts = text.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length is < 4 or > 6) return null;
            foreach (string part in parts)
            {
                if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) || !double.IsFinite(value))
                    return null;
            }
            return new JValue(CustomPath.Parse(text).Format());
        }

        private static bool IsNumber(object? value) =>
            value is int or long or double or float or decimal or short or byte or uint or ulong;
    }
}
