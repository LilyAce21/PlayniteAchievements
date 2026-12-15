using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace PlayniteAchievements.Services.Notifications
{
    /// <summary>
    /// Saved SAN setups: every OfficialSan* setting (the themes, sounds and options of every tier, trophy
    /// mode, the Xbox / Aether / HDR options, ...) stored under a name so the user can switch themes and
    /// come back to an earlier setup.
    /// </summary>
    internal static class SanSettingsPresets
    {
        private const int FormatVersion = 1;

        public static string Directory(string pluginUserDataPath)
        {
            var dir = Path.Combine(pluginUserDataPath ?? string.Empty, "SanPresets");
            System.IO.Directory.CreateDirectory(dir);
            return dir;
        }

        private static IEnumerable<PropertyInfo> SettingProperties(Type type)
        {
            return type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.CanRead && p.CanWrite &&
                            p.GetIndexParameters().Length == 0 &&
                            p.Name.StartsWith("OfficialSan", StringComparison.Ordinal) &&
                            p.GetCustomAttribute<JsonIgnoreAttribute>() == null);
        }

        public static JObject Capture(object settings)
        {
            var data = new JObject();
            foreach (var property in SettingProperties(settings.GetType()))
            {
                var value = property.GetValue(settings);
                data[property.Name] = value == null ? JValue.CreateNull() : JToken.FromObject(value);
            }

            return data;
        }

        /// <summary>Puts a saved setup back. Settings the preset does not mention keep their current value.</summary>
        public static int Apply(object settings, JObject data)
        {
            var applied = 0;
            foreach (var property in SettingProperties(settings.GetType()))
            {
                if (!data.TryGetValue(property.Name, out var token) || token.Type == JTokenType.Null)
                {
                    continue;
                }

                try
                {
                    property.SetValue(settings, token.ToObject(property.PropertyType));
                    applied++;
                }
                catch
                {
                    // A value that no longer fits (a removed enum member, say) is skipped.
                }
            }

            return applied;
        }

        public static IReadOnlyList<string> List(string pluginUserDataPath)
        {
            return System.IO.Directory.EnumerateFiles(Directory(pluginUserDataPath), "*.json")
                .Select(Path.GetFileNameWithoutExtension)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static string FileFor(string pluginUserDataPath, string name)
        {
            var clean = new string((name ?? string.Empty).Where(c => !Path.GetInvalidFileNameChars().Contains(c)).ToArray()).Trim();
            if (clean.Length == 0)
            {
                throw new ArgumentException("A preset needs a name.");
            }

            return Path.Combine(Directory(pluginUserDataPath), clean + ".json");
        }

        public static void Save(string pluginUserDataPath, string name, object settings)
        {
            var file = new JObject
            {
                ["version"] = FormatVersion,
                ["name"] = name,
                ["savedUtc"] = DateTime.UtcNow.ToString("o"),
                ["settings"] = Capture(settings)
            };
            File.WriteAllText(FileFor(pluginUserDataPath, name), file.ToString(Formatting.Indented));
        }

        public static JObject Read(string pluginUserDataPath, string name)
        {
            var file = JObject.Parse(File.ReadAllText(FileFor(pluginUserDataPath, name)));
            return file["settings"] as JObject ?? new JObject();
        }

        public static void Delete(string pluginUserDataPath, string name)
        {
            var file = FileFor(pluginUserDataPath, name);
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }

        public static void Rename(string pluginUserDataPath, string oldName, string newName)
        {
            var target = FileFor(pluginUserDataPath, newName);
            if (File.Exists(target))
            {
                throw new IOException("A preset named '" + newName + "' already exists.");
            }

            var data = Read(pluginUserDataPath, oldName);
            File.WriteAllText(target, new JObject
            {
                ["version"] = FormatVersion,
                ["name"] = newName,
                ["savedUtc"] = DateTime.UtcNow.ToString("o"),
                ["settings"] = data
            }.ToString(Formatting.Indented));
            Delete(pluginUserDataPath, oldName);
        }

        public static void Export(string pluginUserDataPath, string name, string destination)
        {
            File.Copy(FileFor(pluginUserDataPath, name), destination, true);
        }

        /// <summary>Imports a preset file and returns the name it was saved under.</summary>
        public static string Import(string pluginUserDataPath, string source)
        {
            var parsed = JObject.Parse(File.ReadAllText(source));
            if (!(parsed["settings"] is JObject))
            {
                throw new InvalidDataException("That file is not a saved SAN preset.");
            }

            var name = (string)parsed["name"];
            if (string.IsNullOrWhiteSpace(name))
            {
                name = Path.GetFileNameWithoutExtension(source);
            }

            var taken = new HashSet<string>(List(pluginUserDataPath), StringComparer.OrdinalIgnoreCase);
            var final = name;
            for (var i = 2; taken.Contains(final); i++)
            {
                final = name + " (" + i + ")";
            }

            parsed["name"] = final;
            File.WriteAllText(FileFor(pluginUserDataPath, final), parsed.ToString(Formatting.Indented));
            return final;
        }
    }
}
