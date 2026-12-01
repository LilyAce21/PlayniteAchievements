using System;
using System.Security.Cryptography;
using System.Text;

namespace PlayniteAchievements.Services.Estimation
{
    /// <summary>
    /// Protects the API keys stored in settings. New values are encrypted with Windows DPAPI for the current
    /// user, so the settings file (or a copy of it, a backup, a screenshot) holds nothing another account or
    /// another PC can read. The trade-off: a protected key does not travel with an exported or synced settings
    /// file, and must be typed again there. Older values (a light XOR "obf1:" mask, or a plain key pasted into
    /// the file) are still read, and are re-protected the next time the key is saved. Where DPAPI is not
    /// available, the light mask is used instead.
    /// </summary>
    public static class SecretObfuscator
    {
        private const string Prefix = "obf1:";
        private const string ProtectedPrefix = "dpapi1:";
        private static readonly byte[] Mask = Encoding.UTF8.GetBytes("PlayniteAchievements.EstimatedValues.v1");
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("PlayniteAchievements.EstimatedValues.dpapi.v1");

        /// <summary>True when the stored value is protected (DPAPI) rather than only masked or plain.</summary>
        public static bool IsProtected(string stored) =>
            (stored ?? string.Empty).Trim().StartsWith(ProtectedPrefix, StringComparison.Ordinal);

        public static string Obfuscate(string plain)
        {
            var trimmed = (plain ?? string.Empty).Trim();
            if (trimmed.Length == 0) return string.Empty;

            var bytes = Encoding.UTF8.GetBytes(trimmed);
            try
            {
                var protectedBytes = ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser);
                return ProtectedPrefix + Convert.ToBase64String(protectedBytes);
            }
            catch (Exception ex) when (ex is CryptographicException || ex is PlatformNotSupportedException || ex is NotSupportedException || ex is TypeLoadException)
            {
                return Mask64(bytes);
            }
        }

        /// <summary>The key as typed. A value without a known prefix is taken as a plain key pasted straight into the file.</summary>
        public static string Reveal(string stored)
        {
            var value = (stored ?? string.Empty).Trim();
            if (value.Length == 0) return string.Empty;

            if (value.StartsWith(ProtectedPrefix, StringComparison.Ordinal))
            {
                try
                {
                    var bytes = Convert.FromBase64String(value.Substring(ProtectedPrefix.Length));
                    return Encoding.UTF8.GetString(ProtectedData.Unprotect(bytes, Entropy, DataProtectionScope.CurrentUser));
                }
                catch (Exception ex) when (ex is FormatException || ex is CryptographicException || ex is PlatformNotSupportedException || ex is NotSupportedException || ex is TypeLoadException)
                {
                    // Saved by another Windows account or PC: it cannot be read here, so the key has to be entered again.
                    return string.Empty;
                }
            }

            if (!value.StartsWith(Prefix, StringComparison.Ordinal)) return value;

            try
            {
                var bytes = Convert.FromBase64String(value.Substring(Prefix.Length));
                for (var i = 0; i < bytes.Length; i++) bytes[i] ^= Mask[i % Mask.Length];
                return Encoding.UTF8.GetString(bytes);
            }
            catch (FormatException)
            {
                return string.Empty;
            }
        }

        private static string Mask64(byte[] bytes)
        {
            for (var i = 0; i < bytes.Length; i++) bytes[i] ^= Mask[i % Mask.Length];
            return Prefix + Convert.ToBase64String(bytes);
        }
    }
}
