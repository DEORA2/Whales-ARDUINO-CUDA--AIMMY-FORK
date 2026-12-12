using Newtonsoft.Json;
using Other;
using System.IO;
using MessageBox = System.Windows.MessageBox;

namespace Class
{
    internal class SaveDictionary
    {
        // Ensure all required directories exist at startup
        public static void EnsureDirectoriesExist()
        {
            var requiredDirectories = new[]
            {
                "bin",
                "bin\\configs",
                "bin\\labels",
                "bin\\models"
            };

            foreach (var dir in requiredDirectories)
            {
                if (!Directory.Exists(dir))
                {
                    try
                    {
                        Directory.CreateDirectory(dir);
                    }
                    catch (Exception ex)
                    {
                        LogManager.Log(LogManager.LogLevel.Error, $"Failed to create directory {dir}: {ex.Message}", true);
                    }
                }
            }
        }
        public static void WriteJSON(Dictionary<string, dynamic> dictionary, string path = "bin\\configs\\Default.cfg", string SuggestedModel = "", string ExtraStrings = "")
        {
            try
            {
                // Ensure the directory exists
                string? directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                var SavedJSONSettings = new Dictionary<string, dynamic>(dictionary);
                if (!string.IsNullOrEmpty(SuggestedModel) && SavedJSONSettings.ContainsKey("Suggested Model"))
                {
                    SavedJSONSettings["Suggested Model"] = SuggestedModel + ".onnx" + ExtraStrings;
                }

                string json = JsonConvert.SerializeObject(SavedJSONSettings, Formatting.Indented);
                File.WriteAllText(path, json);
            }
            catch (Exception ex)
            {
                // Only show error if it's not a directory creation issue
                MessageBox.Show($"Error writing JSON, please note:\n{ex}");
            }
        }

        /// <summary>The loaded value in the type of the setting's current value: a number given as text is parsed (invariant
        /// culture), "true"/"false" text becomes a bool, anything becomes text for a text setting. False when it can't be
        /// converted, so the setting keeps its value.</summary>
        internal static (bool ok, object? value) MatchType(object? current, object? loaded)
        {
            if (loaded == null) return (false, null);
            if (current == null) return (true, loaded);
            static bool IsNumber(object o) => o is int or long or float or double or decimal or short or byte;
            if (IsNumber(current))
            {
                if (IsNumber(loaded)) return (true, loaded);
                return loaded is string text && double.TryParse(text, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double number) && double.IsFinite(number)
                    ? (true, number) : (false, null);
            }
            if (current is bool)
            {
                if (loaded is bool) return (true, loaded);
                return loaded is string text && bool.TryParse(text, out bool flag) ? (true, flag) : (false, null);
            }
            if (current is string)
                return loaded is string or bool || IsNumber(loaded)
                    ? (true, loaded as string ?? Convert.ToString(loaded, System.Globalization.CultureInfo.InvariantCulture))
                    : (false, null);
            return (true, loaded);
        }

        public static void LoadJSON(Dictionary<string, dynamic> dictionary, string path = "bin\\configs\\Default.cfg", bool strict = true)
        {
            try
            {
                // Ensure the directory exists before checking for the file
                string? directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                if (!File.Exists(path))
                {
                    WriteJSON(dictionary, path);
                    return;
                }

                var configuration = JsonConvert.DeserializeObject<Dictionary<string, dynamic>>(File.ReadAllText(path));
                if (configuration == null) return;

                foreach (var (key, value) in configuration)
                {
                    if (dictionary.ContainsKey(key))
                    {
                        // A config edited by hand or made elsewhere can hold the wrong type ("640" for a number). The
                        // settings are read with casts (the aim loop too), so convert it, or keep the default
                        var (ok, converted) = MatchType((object?)dictionary[key], (object?)value);
                        if (ok) dictionary[key] = converted!;
                    }
                    else if (!strict)
                    {
                        dictionary.Add(key, value);
                    }
                }
            }
            catch (Exception ex)
            {
                // If there's an error loading, try to recreate the file with defaults
                try
                {
                    WriteJSON(dictionary, path);
                }
                catch
                {
                    // Only show error if we can't even create a default file
                    MessageBox.Show("Error loading JSON, please note:\n" + ex.ToString());
                }
            }
        }
    }
}