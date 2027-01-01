using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace PlayniteAchievements.Services.Notifications
{
    /// <summary>One .san theme in the library.</summary>
    internal sealed class SanLibraryTheme
    {
        public string Path { get; set; }
        public string Family { get; set; }
        public string Label { get; set; }
        public bool BuiltIn { get; set; }
    }

    /// <summary>
    /// The themes a notification slot can pick from: the ones packaged with the extension (grouped by
    /// family) and the ones the user has imported. A theme that is picked or imported is copied into the
    /// plugin's own data folder, so a slot keeps working when the original file is moved or deleted and
    /// when the extension updates.
    /// </summary>
    internal static class SanThemeLibrary
    {
        private const string ImportedFamily = "Imported";

        public static string BuiltInDirectory()
        {
            var assemblyDir = System.IO.Path.GetDirectoryName(typeof(SanThemeLibrary).Assembly.Location) ?? string.Empty;
            return System.IO.Path.Combine(assemblyDir, "Resources", "Tools", "OfficialSan", "themes");
        }

        public static string UserDirectory(string pluginUserDataPath)
        {
            var dir = System.IO.Path.Combine(pluginUserDataPath ?? string.Empty, "SanThemes");
            Directory.CreateDirectory(dir);
            return dir;
        }

        public static IReadOnlyList<SanLibraryTheme> List(string pluginUserDataPath)
        {
            var result = new List<SanLibraryTheme>();
            var builtIn = BuiltInDirectory();
            if (Directory.Exists(builtIn))
            {
                foreach (var file in Directory.EnumerateFiles(builtIn, "*.san").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    var (family, label) = DescribeBuiltIn(System.IO.Path.GetFileNameWithoutExtension(file));
                    result.Add(new SanLibraryTheme { Path = file, Family = family, Label = label, BuiltIn = true });
                }
            }

            var user = UserDirectory(pluginUserDataPath);
            foreach (var file in Directory.EnumerateFiles(user, "*.san").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(new SanLibraryTheme
                {
                    Path = file,
                    Family = ImportedFamily,
                    Label = System.IO.Path.GetFileNameWithoutExtension(file),
                    BuiltIn = false
                });
            }

            return result;
        }

        /// <summary>The slot path for a library theme: built-ins are copied into the user's folder first.</summary>
        public static string Use(SanLibraryTheme theme, string pluginUserDataPath)
        {
            if (theme == null)
            {
                return string.Empty;
            }

            if (!theme.BuiltIn)
            {
                return theme.Path;
            }

            var target = System.IO.Path.Combine(UserDirectory(pluginUserDataPath), "Built-in");
            Directory.CreateDirectory(target);
            var copy = System.IO.Path.Combine(target, System.IO.Path.GetFileName(theme.Path));
            CopyIfChanged(theme.Path, copy);
            return copy;
        }

        /// <summary>
        /// Brings a slot's copy of a packaged theme up to date with the installed one, so theme updates
        /// reach slots without picking the theme again. Any other path is left alone.
        /// </summary>
        public static void RefreshBuiltInCopy(string path)
        {
            try
            {
                var folder = System.IO.Path.GetDirectoryName(path ?? string.Empty);
                if (!string.Equals(System.IO.Path.GetFileName(folder), "Built-in", StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(folder)), "SanThemes", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                var packaged = System.IO.Path.Combine(BuiltInDirectory(), System.IO.Path.GetFileName(path));
                if (File.Exists(packaged))
                {
                    CopyIfChanged(packaged, path);
                }
            }
            catch (IOException)
            {
                // The old copy stays usable; the next notification tries again.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        private static void CopyIfChanged(string source, string target)
        {
            if (!File.Exists(target) || new FileInfo(target).Length != new FileInfo(source).Length ||
                !File.ReadAllBytes(target).SequenceEqual(File.ReadAllBytes(source)))
            {
                File.Copy(source, target, true);
            }
        }

        /// <summary>Copies a .san the user picked into the library and returns the copy.</summary>
        public static string Import(string sourcePath, string pluginUserDataPath)
        {
            var dir = UserDirectory(pluginUserDataPath);
            var name = System.IO.Path.GetFileNameWithoutExtension(sourcePath);
            var target = System.IO.Path.Combine(dir, name + ".san");

            // Picking a file that is already in the library keeps using it.
            if (string.Equals(System.IO.Path.GetFullPath(sourcePath), System.IO.Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
            {
                return target;
            }

            // The same file imported twice reuses its copy; a different theme with the same name gets a number.
            var counter = 1;
            while (File.Exists(target))
            {
                if (new FileInfo(target).Length == new FileInfo(sourcePath).Length &&
                    File.ReadAllBytes(target).SequenceEqual(File.ReadAllBytes(sourcePath)))
                {
                    return target;
                }

                counter++;
                target = System.IO.Path.Combine(dir, name + " (" + counter + ").san");
            }

            File.Copy(sourcePath, target, false);
            return target;
        }

        private static (string family, string label) DescribeBuiltIn(string name)
        {
            if (name.StartsWith("PS5_Style_", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("PS5_capstone_", StringComparison.OrdinalIgnoreCase))
            {
                var rest = name.StartsWith("PS5_Style_", StringComparison.OrdinalIgnoreCase)
                    ? name.Substring("PS5_Style_".Length)
                    : "Capstone " + name.Substring("PS5_capstone_".Length);
                rest = rest.Replace("_Glass", string.Empty).Replace("_", " ").Trim();
                return ("PS5 Glass", rest);
            }

            var cut = name.LastIndexOf('_');
            if (cut <= 0)
            {
                return (name.Replace('_', ' '), name.Replace('_', ' '));
            }

            var family = name.Substring(0, cut).Replace('_', ' ');
            var variant = name.Substring(cut + 1);
            switch (variant.ToLowerInvariant())
            {
                case "main": variant = "Main"; break;
                case "rare": variant = "Rare"; break;
                case "plat": variant = "Platinum / completion"; break;
                case "ultrarare": variant = "Ultra Rare"; break;
                default: variant = char.ToUpperInvariant(variant[0]) + variant.Substring(1); break;
            }

            return (family, variant);
        }
    }
}
