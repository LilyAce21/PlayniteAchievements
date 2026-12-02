using System;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace PlayniteAchievements.Services.Estimation
{
    /// <summary>
    /// Some games ship their achievement text as a small JSON object (Papers, Please:
    /// <c>{"english": "Antegria Token", "token": "NEW_ACHIEVEMENT_2_0_NAME"}</c>), and a few leave an internal
    /// placeholder where a name should be. Searching the web or asking a model with that text finds nothing, and every
    /// failed search costs a credit, so the readable text is taken out first.
    /// </summary>
    public static class AchievementText
    {
        private static readonly string[] PreferredKeys = { "english", "en", "en-us", "en_us", "default", "text", "name" };
        private static readonly string[] IdentifierKeys = { "token", "key", "id", "name_id", "loc_key" };
        private static readonly Regex Placeholder = new Regex(@"^[A-Z][A-Z0-9]*(?:_[A-Z0-9]+){2,}$", RegexOptions.Compiled);

        /// <summary>The readable text: a JSON object's English (or first readable) value, otherwise the text unchanged.</summary>
        public static string Clean(string value)
        {
            var trimmed = value?.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed[0] != '{') return value;

            try
            {
                var obj = JObject.Parse(trimmed);
                var strings = obj.Properties().Where(p => p.Value.Type == JTokenType.String && !string.IsNullOrWhiteSpace((string)p.Value)).ToList();

                foreach (var key in PreferredKeys)
                {
                    var hit = strings.FirstOrDefault(p => string.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase));
                    if (hit != null) return ((string)hit.Value).Trim();
                }

                var other = strings.FirstOrDefault(p =>
                    !IdentifierKeys.Contains(p.Name, StringComparer.OrdinalIgnoreCase) && !LooksLikePlaceholder((string)p.Value));
                return other != null ? ((string)other.Value).Trim() : value;
            }
            catch (JsonException)
            {
                return value;
            }
        }

        /// <summary>An internal identifier standing where a name should be (NEW_ACHIEVEMENT_2_0_NAME), which no search can find.</summary>
        public static bool LooksLikePlaceholder(string value)
        {
            var trimmed = value?.Trim();
            return !string.IsNullOrEmpty(trimmed) && Placeholder.IsMatch(trimmed);
        }

        /// <summary>False for text that is empty, a placeholder or still a JSON object, so it is not worth a paid search.</summary>
        public static bool IsSearchable(string name)
        {
            var trimmed = name?.Trim();
            return !string.IsNullOrEmpty(trimmed) && trimmed[0] != '{' && !LooksLikePlaceholder(trimmed);
        }
    }

    /// <summary>
    /// Remembers that a model's daily quota is used up until Google says it resets, so the next run stops before it
    /// spends search credits on research it could not use.
    /// </summary>
    public static class GeminiQuotaGate
    {
        private static readonly object Sync = new object();
        private static readonly System.Collections.Generic.Dictionary<string, DateTime> BlockedUntil =
            new System.Collections.Generic.Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        public static void Block(string model, DateTime untilUtc)
        {
            if (string.IsNullOrWhiteSpace(model)) return;
            lock (Sync) BlockedUntil[model.Trim()] = untilUtc;
        }

        /// <summary>When the block ends, or null when the model is not blocked at <paramref name="nowUtc"/>.</summary>
        public static DateTime? CheckBlocked(string model, DateTime nowUtc)
        {
            if (string.IsNullOrWhiteSpace(model)) return null;
            lock (Sync)
            {
                if (!BlockedUntil.TryGetValue(model.Trim(), out var until)) return null;
                if (until <= nowUtc) { BlockedUntil.Remove(model.Trim()); return null; }
                return until;
            }
        }

        public static void Clear(string model)
        {
            if (string.IsNullOrWhiteSpace(model)) return;
            lock (Sync) BlockedUntil.Remove(model.Trim());
        }
    }

    /// <summary>A scoring client that knows when it cannot be used today.</summary>
    public interface IQuotaGatedClient
    {
        /// <summary>When the client's daily quota is back, or null when it can be used now.</summary>
        DateTime? QuotaBlockedUntilUtc();
    }
}
