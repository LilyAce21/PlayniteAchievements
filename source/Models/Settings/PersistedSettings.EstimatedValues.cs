using PlayniteAchievements.Services.Estimation;

namespace PlayniteAchievements.Models.Settings
{
    /// <summary>
    /// Settings for generated (estimated) PSN trophy grades and Xbox Gamerscore. Off by default.
    /// Estimated values never replace native data; see ESTIMATED_VALUES_DESIGN.md.
    /// </summary>
    public partial class PersistedSettings
    {
        public bool EstimatedValuesEnabled { get; set; } = false;

        public bool EstimatedValuesGenerateTrophies { get; set; } = true;

        public bool EstimatedValuesGenerateGamerscore { get; set; } = true;

        /// <summary>
        /// Research every achievement with Google Search before scoring it, so the model understands what each one
        /// really is. Uses extra requests and Gemini's search grounding, which has its own quota.
        /// </summary>
        public bool EstimatedValuesResearchEnabled { get; set; } = true;

        /// <summary>Where research comes from: the plugin's own web search (works on a free key) or Gemini's Google Search (paid).</summary>
        public ResearchProvider EstimatedValuesResearchProvider { get; set; } = ResearchProvider.TavilyWebSearch;

        /// <summary>The Tavily API key for web search research, protected like the Gemini key. Use EstimatedValuesConfig to read or set it.</summary>
        public string EstimatedValuesTavilyKey { get; set; } = string.Empty;

        /// <summary>The most search credits to spend per month. Tavily's free plan includes 1,000; this keeps some in reserve.</summary>
        public int EstimatedValuesSearchCreditsPerMonth { get; set; } = 900;

        /// <summary>Targeted searches per game for achievements the guide pages did not cover (each costs one credit).</summary>
        public int EstimatedValuesSearchesPerGame { get; set; } = 10;

        /// <summary>
        /// The Gemini model used for the research step, or blank to use the main model. Google Search grounding is not
        /// available on the free tier for Gemini 3 models, so a free key may need a different model here.
        /// </summary>
        public string EstimatedValuesResearchModel { get; set; } = string.Empty;

        /// <summary>Achievements per research request. Smaller is more thorough and uses more requests.</summary>
        public int EstimatedValuesResearchBatchSize { get; set; } = 25;

        /// <summary>How strictly the PSN point budget shapes grades: strict (Native) or a strong guide (Value-based).</summary>
        public BudgetPreset EstimatedValuesBudgetPreset { get; set; } = BudgetPreset.Native;

        /// <summary>Top of the non-platinum trophy point band (1,050 in the user's native library; the band reaches 90 below it). Fitted from the user's native library.</summary>
        public int EstimatedValuesTrophyBudget
        {
            get => _estimatedValuesTrophyBudget;
            set
            {
                if (_estimatedValuesTrophyBudget == value) return;
                _estimatedValuesTrophyBudget = value;
                OnPropertyChanged(nameof(EstimatedValuesTrophyBudget)); // so "Fit from my library" updates the box
            }
        }

        private int _estimatedValuesTrophyBudget = 1050;

        /// <summary>Gemini model id. Stays configurable because lineups and quotas change.</summary>
        public string EstimatedValuesGeminiModel { get; set; } = "gemini-3.5-flash-lite";

        /// <summary>The Gemini API key, protected with Windows DPAPI (see <see cref="SecretObfuscator"/>). Use EstimatedValuesConfig to read or set it.</summary>
        public string EstimatedValuesGeminiKey { get; set; } = string.Empty;

        /// <summary>Minimum seconds between requests, for the free tier's per-minute limit.</summary>
        public int EstimatedValuesRequestIntervalSeconds { get; set; } = 8;
    }
}
