using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Windows;
using System.Windows.Data;
using Newtonsoft.Json.Linq;

namespace PlayniteAchievements.Views.Converters
{
    /// <summary>
    /// Visible when at least one of the given .san theme paths uses one of the presets named in the converter
    /// parameter (comma separated). Used to show a preset's own options only while a selected theme needs them.
    /// </summary>
    public sealed class SanPresetVisibilityConverter : IMultiValueConverter
    {
        private static readonly ConcurrentDictionary<string, (DateTime stamp, string preset)> Cache =
            new ConcurrentDictionary<string, (DateTime, string)>(StringComparer.OrdinalIgnoreCase);

        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
        {
            var wanted = ((parameter as string) ?? string.Empty)
                .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Trim().ToLowerInvariant())
                .ToArray();
            if (values == null || wanted.Length == 0)
            {
                return Visibility.Collapsed;
            }

            foreach (var value in values)
            {
                var preset = PresetOf(value as string);
                if (preset != null && wanted.Contains(preset))
                {
                    return Visibility.Visible;
                }
            }

            return Visibility.Collapsed;
        }

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        {
            throw new NotSupportedException();
        }

        /// <summary>The preset a .san theme is built on, read from its usertheme.json (cached per file version).</summary>
        internal static string PresetOf(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            try
            {
                if (!File.Exists(path))
                {
                    return null;
                }

                var stamp = File.GetLastWriteTimeUtc(path);
                if (Cache.TryGetValue(path, out var cached) && cached.stamp == stamp)
                {
                    return cached.preset;
                }

                string preset = null;
                using (var zip = ZipFile.OpenRead(path))
                {
                    var entry = zip.GetEntry("usertheme.json");
                    if (entry != null)
                    {
                        using (var reader = new StreamReader(entry.Open()))
                        {
                            var json = JObject.Parse(reader.ReadToEnd());
                            preset = ((string)json["customisation"]?["preset"] ?? string.Empty).Trim().ToLowerInvariant();
                        }
                    }
                }

                Cache[path] = (stamp, preset);
                return preset;
            }
            catch
            {
                return null;
            }
        }
    }
}
