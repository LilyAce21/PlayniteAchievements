using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Windows;
using Playnite.SDK;
using Playnite.SDK.Plugins;
using PlayniteAchievements.Models.Settings;
using PlayniteAchievements.Services.Cache;
using PlayniteAchievements.Services.Estimation;

namespace PlayniteAchievements
{
    /// <summary>
    /// Actions for generated (estimated) trophy grades and Gamerscore: generate, regenerate and delete.
    /// Estimated values never replace native data; deleting them cannot touch anything native.
    /// </summary>
    public partial class PlayniteAchievementsPlugin
    {
        private static readonly HttpClient EstimationHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };

        private bool _estimationRunning;
        private SearchUsageTracker _searchUsage;
        private bool _researchCacheConfigured;

        /// <summary>
        /// Where research findings and the search credit count are saved: the plugin's own data folder. Findings are
        /// public facts about games; nothing about the player and no key is stored there.
        /// </summary>
        private void ConfigureResearchStorage()
        {
            if (_researchCacheConfigured) return;
            _researchCacheConfigured = true;

            var folder = Path.Combine(GetPluginUserDataPath(), "EstimatedValuesResearch");
            ResearchNotesCache.Configure(Path.Combine(folder, "notes"));
            _searchUsage = new SearchUsageTracker(Path.Combine(folder, "search-usage.json"));
        }

        private PersistedSettings EstimationPersisted => _settingsViewModel?.Settings?.Persisted;

        private static string PluginTitle => ResourceProvider.GetString("LOCPlayAch_Title_PluginName");

        /// <summary>
        /// Game menu entries for generating estimated values for the selected games. Only offered while the
        /// feature is switched on, so the menu stays uncluttered for everyone else.
        /// </summary>
        private IEnumerable<GameMenuItem> EstimatedValuesMenuItems(IReadOnlyList<Guid> gameIds)
        {
            if (EstimationPersisted?.EstimatedValuesEnabled != true || gameIds == null || gameIds.Count == 0)
            {
                yield break;
            }

            yield return new GameMenuItem
            {
                Description = "Generate estimated trophies and Gamerscore",
                MenuSection = PluginGameMenuSection,
                Action = a => GenerateEstimatedValues(gameIds, false)
            };

            yield return new GameMenuItem
            {
                Description = "Regenerate estimated trophies and Gamerscore",
                MenuSection = PluginGameMenuSection,
                Action = a => GenerateEstimatedValues(gameIds, true)
            };

            yield return new GameMenuItem
            {
                Description = "Retry missed research and regenerate estimated trophies and Gamerscore",
                MenuSection = PluginGameMenuSection,
                Action = a => GenerateEstimatedValues(gameIds, true, retryMissedResearch: true)
            };

            yield return new GameMenuItem
            {
                Description = "Delete saved research for estimated trophies and Gamerscore",
                MenuSection = PluginGameMenuSection,
                Action = a => ClearSavedResearchForGames(gameIds)
            };
        }

        /// <summary>Why a run cannot start, or null when it can.</summary>
        internal string GetEstimatedValuesProblem()
        {
            var persisted = EstimationPersisted;
            if (persisted == null) return "Settings are not available yet.";
            if (!persisted.EstimatedValuesEnabled) return "Turn on \"Generate estimated trophy grades and Gamerscore\" first.";
            if (!persisted.EstimatedValuesGenerateTrophies && !persisted.EstimatedValuesGenerateGamerscore) return "Turn on at least one of trophy grades or Gamerscore.";
            if (!EstimatedValuesConfig.HasApiKey(persisted)) return "Add a Gemini API key first. A free key is available from Google AI Studio.";
            if (!(_cacheManager is CacheManager)) return "The achievement cache is not ready yet.";
            return null;
        }

        /// <summary>
        /// Finds the games a library-wide action should touch, so the confirmation can name how many there are.
        /// Generate: games where at least one achievement still lacks a value being generated (native values never count as
        /// missing, and games already generated are skipped). Research retry: games that were researched before and still have
        /// an achievement needing values but no evidence; achievements with both native sets are never counted.
        /// </summary>
        private List<Guid> FindEstimationCandidates(bool researchRetry, out int missingAchievements)
        {
            var ids = new List<Guid>();
            var missing = 0;
            missingAchievements = 0;
            var cache = _cacheManager as CacheManager;
            if (cache == null || EstimationPersisted == null) return ids;

            ConfigureResearchStorage();
            var host = NewEstimationHost(cache);
            var all = host.GetGameIds();
            var options = EstimatedValuesConfig.ToRunOptions(EstimationPersisted);
            options.Regenerate = researchRetry;

            PlayniteApi.Dialogs.ActivateGlobalProgress(progress =>
            {
                progress.ProgressMaxValue = Math.Max(1, all.Count);
                var done = 0;
                foreach (var id in all)
                {
                    if (progress.CancelToken.IsCancellationRequested) break;
                    progress.CurrentProgressValue = ++done;
                    try
                    {
                        var plan = EstimationPlanner.Plan(host.LoadSource(id), options);
                        if (!researchRetry)
                        {
                            if (plan.NeedsAnything) ids.Add(id);
                            continue;
                        }

                        if (!ResearchNotesCache.HasSaved(id)) continue;
                        var notes = ResearchNotesCache.For(id);
                        var without = plan.TrophyTargets.Union(plan.PointsTargets, StringComparer.OrdinalIgnoreCase).Count(name => !notes.ContainsKey(name));
                        if (without > 0) { ids.Add(id); missing += without; }
                    }
                    catch (Exception ex)
                    {
                        _logger?.Warn(ex, "[EstimatedValues] Could not check a game while looking for missing data.");
                    }
                }
            }, new GlobalProgressOptions("Looking for games with missing trophy and Gamerscore data…", true) { Cancelable = true, IsIndeterminate = false });

            missingAchievements = missing;
            return ids;
        }

        /// <summary>Generates for every game that still has achievements lacking a trophy grade or Gamerscore value (native data is never touched).</summary>
        internal void GenerateForGamesWithMissingData()
        {
            var problem = GetEstimatedValuesProblem();
            if (problem != null)
            {
                PlayniteApi?.Dialogs?.ShowMessage(problem, PluginTitle, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var ids = FindEstimationCandidates(false, out _);
            if (ids.Count == 0)
            {
                PlayniteApi?.Dialogs?.ShowMessage("No games need generated values: every achievement already has native or generated trophy and Gamerscore data.",
                    PluginTitle, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            _logger?.Info("[EstimatedValues] " + ids.Count + " game(s) have achievements missing trophy or Gamerscore data.");
            GenerateEstimatedValues(ids, false);
        }

        /// <summary>Searches again for the missing evidence in every researched game, regenerating only where something new turns up.</summary>
        internal void RetryMissingResearchForAllGames()
        {
            var problem = GetEstimatedValuesProblem();
            if (problem != null)
            {
                PlayniteApi?.Dialogs?.ShowMessage(problem, PluginTitle, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (EstimationPersisted?.EstimatedValuesResearchEnabled != true)
            {
                PlayniteApi?.Dialogs?.ShowMessage("Turn on \"Research each achievement\" first: there is no research to retry otherwise.",
                    PluginTitle, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var ids = FindEstimationCandidates(true, out var missing);
            if (ids.Count == 0)
            {
                PlayniteApi?.Dialogs?.ShowMessage("No researched game has achievements without evidence that still need generated values.",
                    PluginTitle, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            _logger?.Info("[EstimatedValues] " + ids.Count + " researched game(s) have " + missing + " achievement(s) without evidence that need values.");
            GenerateEstimatedValues(ids, true, retryMissedResearch: true);
        }

        /// <summary>
        /// Generates estimated values for every game with cached achievements (or just the given games),
        /// with a cancelable progress window and a summary at the end. Earlier results are kept unless
        /// <paramref name="regenerate"/> is true.
        /// </summary>
        internal void GenerateEstimatedValues(IReadOnlyList<Guid> gameIds, bool regenerate, bool retryMissedResearch = false)
        {
            if (retryMissedResearch) regenerate = true;
            if (_estimationRunning)
            {
                PlayniteApi?.Dialogs?.ShowMessage("Generating estimated values is already running.", PluginTitle);
                return;
            }

            var problem = GetEstimatedValuesProblem();
            if (problem != null)
            {
                PlayniteApi?.Dialogs?.ShowMessage(problem, PluginTitle, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var persisted = EstimationPersisted;
            var cache = _cacheManager as CacheManager;
            if (cache == null) return;
            ConfigureResearchStorage();
            var webSearch = EstimatedValuesConfig.UsesWebSearchResearch(persisted);
            var scope = gameIds == null ? "every game" : gameIds.Count == 1 ? "this game" : gameIds.Count + " games";
            var prompt = retryMissedResearch
                ? "Search again for the achievements of " + scope + " that research found nothing for, then regenerate their estimated trophy grades and Gamerscore? " +
                  "Research already found is kept and reused, and a game is only regenerated if new evidence turns up; otherwise its values stay as they are. Each new search costs a search credit (" + (_searchUsage?.UsedThisMonth ?? 0) + " of " +
                  persisted.EstimatedValuesSearchCreditsPerMonth + " used this month, up to " + persisted.EstimatedValuesSearchesPerGame + " searches per game). " +
                  "Native, metadata and custom values are never changed."
                : regenerate
                ? "Regenerate estimated trophy grades and Gamerscore for " + scope + "? Existing generated values will be replaced" +
                  (persisted.EstimatedValuesResearchEnabled ? ". Research that was already saved is reused, so this spends no extra search credits" : string.Empty) +
                  ". Native, metadata and custom values are never changed."
                : "Generate estimated trophy grades and Gamerscore for " + scope + "? Public game information (achievement names, descriptions and any native values) is sent to Google's Gemini service" +
                  (webSearch
                      ? ". The game title and achievement names are also searched for on the web with Tavily to find guides, using search credits (" +
                        (_searchUsage?.UsedThisMonth ?? 0) + " of " + persisted.EstimatedValuesSearchCreditsPerMonth + " used this month)"
                      : persisted.EstimatedValuesResearchEnabled ? ", which also searches the web for the game and each achievement. This takes longer and uses more requests" : string.Empty) +
                  ". Nothing about your account, unlocks or dates is sent. Native values are never changed.";
            if (!ConfirmMaintenance(prompt)) return;

            EstimationLibrarySummary summary = null;
            Exception failure = null;
            _estimationRunning = true;
            try
            {
                cache.PurgeSupersededEstimates();

                var client = new GeminiClient(
                    EstimationHttp,
                    EstimatedValuesConfig.ToClientOptions(() => EstimationPersisted),
                    message => _logger?.Info(message));
                // Plugin-driven web search: the plugin searches, finds each achievement in the guide pages, and gives
                // Gemini what it found. It needs no Gemini search access, so it works on a free key.
                IEvidenceSource evidenceSource = null;
                if (webSearch)
                {
                    var search = new TavilySearchClient(
                        EstimationHttp,
                        () => EstimatedValuesConfig.GetTavilyKey(EstimationPersisted),
                        message => _logger?.Info(message));
                    evidenceSource = new EvidenceGatherer(
                        search, _searchUsage, EstimatedValuesConfig.ToEvidenceOptions(persisted), message => _logger?.Info(message));
                }

                var coordinator = new EstimationCoordinator(
                    NewEstimationHost(cache),
                    client,
                    () =>
                    {
                        var runOptions = EstimatedValuesConfig.ToRunOptions(EstimationPersisted);
                        runOptions.EvidenceSource = evidenceSource;
                        runOptions.OnlyRegenerateWithNewEvidence = retryMissedResearch;
                        return runOptions;
                    });

                var ids = gameIds ?? NewEstimationHost(cache).GetGameIds();
                if (retryMissedResearch)
                {
                    var retried = ResearchNotesCache.ClearMisses(ids);
                    _logger?.Info("[EstimatedValues] Will search again for missed achievements in " + retried + " game(s); found research is kept.");
                }

                _logger?.Info("[EstimatedValues] Starting: " + ids.Count + " game(s), regenerate=" + regenerate +
                              ", model=" + (persisted.EstimatedValuesGeminiModel ?? string.Empty).Trim() +
                              ", trophies=" + persisted.EstimatedValuesGenerateTrophies +
                              ", gamerscore=" + persisted.EstimatedValuesGenerateGamerscore +
                              ", research=" + persisted.EstimatedValuesResearchEnabled +
                              (persisted.EstimatedValuesResearchEnabled ? " via " + persisted.EstimatedValuesResearchProvider : string.Empty) +
                              (persisted.EstimatedValuesResearchEnabled && !webSearch && !string.IsNullOrWhiteSpace(persisted.EstimatedValuesResearchModel)
                                  ? " (model " + persisted.EstimatedValuesResearchModel.Trim() + ")" : string.Empty) +
                              ", preset=" + persisted.EstimatedValuesBudgetPreset + ".");
                var options = new GlobalProgressOptions("Generating estimated trophy grades and Gamerscore…", true)
                {
                    Cancelable = true,
                    IsIndeterminate = false
                };

                PlayniteApi.Dialogs.ActivateGlobalProgress(progress =>
                {
                    progress.ProgressMaxValue = Math.Max(1, ids.Count);
                    progress.CurrentProgressValue = 0;
                    var done = 0;
                    var reporter = new SyncProgress<EstimationGameSummary>(game =>
                    {
                        done++;
                        // Counts and status only: never the request, the response or the key.
                        _logger?.Info("[EstimatedValues] " + (string.IsNullOrWhiteSpace(game.Title) ? game.PlayniteGameId.ToString() : game.Title) +
                                      ": " + game.Status + ", " + game.ValuesStored + " value(s) stored" +
                                      (string.IsNullOrWhiteSpace(game.Message) ? string.Empty : " (" + game.Message + ")"));
                        var evidenceLine = game.DescribeEvidence(12, 10);
                        if (evidenceLine != null) _logger?.Info("[EstimatedValues] " + (string.IsNullOrWhiteSpace(game.Title) ? game.PlayniteGameId.ToString() : game.Title) + ": " + evidenceLine);
                        progress.CurrentProgressValue = done;
                        progress.Text = "Generating estimated values (" + done + " of " + ids.Count + ")" +
                                        (string.IsNullOrWhiteSpace(game.Title) ? string.Empty : ": " + game.Title);
                    });

                    try
                    {
                        summary = coordinator
                            .RunGamesAsync(ids.ToList(), regenerate, reporter, progress.CancelToken)
                            .GetAwaiter()
                            .GetResult();
                    }
                    catch (OperationCanceledException)
                    {
                        // Games finished before cancelling are kept.
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                    }
                }, options);
            }
            finally
            {
                _estimationRunning = false;
            }

            if (failure != null)
            {
                _logger?.Error(failure, "Generating estimated values failed.");
                PlayniteApi?.Dialogs?.ShowMessage(
                    string.Format(ResourceProvider.GetString("LOCPlayAch_Status_Failed"), failure.Message),
                    PluginTitle, MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            _logger?.Info("[EstimatedValues] Finished: " + (summary == null
                ? "cancelled."
                : summary.Generated + " generated, " + summary.GeneratedWithFallback + " from structure fallback, " + summary.WithoutResearch + " without research, " + summary.Skipped +
                  " skipped, " + summary.Failed + " failed, " + summary.ValuesStored + " value(s) stored" +
                  (summary.StoppedEarly ? "; stopped early: " + summary.StopReason : string.Empty) + "."));

            var creditNote = EstimatedValuesConfig.UsesWebSearchResearch(EstimationPersisted) && _searchUsage != null
                ? " Search credits used this month: " + _searchUsage.UsedThisMonth + " of " + EstimationPersisted.EstimatedValuesSearchCreditsPerMonth + "."
                : string.Empty;
            PlayniteApi?.Dialogs?.ShowMessage(DescribeSummary(summary) + creditNote, PluginTitle, MessageBoxButton.OK,
                summary != null && summary.StoppedEarly ? MessageBoxImage.Warning : MessageBoxImage.Information);
        }

        private static string DescribeSummary(EstimationLibrarySummary summary)
        {
            if (summary == null) return "Cancelled. Games finished before cancelling were kept.";

            var text = new StringBuilder();
            var generated = summary.Generated + summary.GeneratedWithFallback;
            text.Append("Generated estimated values for ").Append(generated).Append(generated == 1 ? " game" : " games")
                .Append(" (").Append(summary.ValuesStored).Append(" values). ");
            if (summary.Skipped > 0) text.Append(summary.Skipped).Append(" had nothing to generate or were kept from an earlier run. ");
            if (summary.WithoutResearch > 0)
            {
                text.Append(summary.WithoutResearch).Append(summary.WithoutResearch == 1 ? " game was" : " games were")
                    .Append(" scored without web research: ").Append(summary.ResearchSkippedReason).Append(" ");
            }

            if (summary.GeneratedWithFallback > 0)
            {
                text.Append(summary.GeneratedWithFallback).Append(summary.GeneratedWithFallback == 1 ? " game was" : " games were")
                    .Append(" estimated from list structure because Gemini's answer could not be used. ");
            }

            var withEvidence = summary.Results.Where(r => r.EvidenceTotal > 0).ToList();
            if (withEvidence.Count > 0)
            {
                text.AppendLine().AppendLine();
                foreach (var r in withEvidence.Take(5))
                {
                    text.Append(string.IsNullOrWhiteSpace(r.Title) ? "Game" : r.Title).Append(": ").AppendLine(r.DescribeEvidence(0, 5, includeNames: false));
                }

                if (withEvidence.Count > 5)
                {
                    text.Append("... and ").Append(withEvidence.Count - 5).AppendLine(" more games (see the log for each).");
                }
            }

            if (summary.StoppedEarly)
            {
                text.Append("Stopped early: ").Append(summary.StopReason).Append(" Games finished so far were kept; run again after fixing this.");
            }

            return text.ToString().Trim();
        }

        /// <summary>The estimation host, with access to the whole native lists the Exophase sources have saved.</summary>
        private CacheEstimationHost NewEstimationHost(CacheManager cache) =>
            new CacheEstimationHost(cache, () => MetadataLinks?.Snapshots);

        /// <summary>
        /// Looks at the user's own complete native PlayStation lists (their games' own PSN lists and the whole lists the
        /// Exophase PlayStation source has saved) and suggests the top of the trophy band they show. Nothing changes
        /// unless the user agrees.
        /// </summary>
        internal void FitTrophyBudgetFromLibrary()
        {
            var persisted = EstimationPersisted;
            var cache = _cacheManager as CacheManager;
            if (persisted == null || cache == null)
            {
                PlayniteApi?.Dialogs?.ShowMessage("The achievement cache is not ready yet.", PluginTitle);
                return;
            }

            CalibrationProfile profile = null;
            Exception failure = null;
            PlayniteApi.Dialogs.ActivateGlobalProgress(progress =>
            {
                progress.Text = "Reading your native trophy lists…";
                try
                {
                    profile = EstimationCoordinator.BuildCalibration(NewEstimationHost(cache));
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            }, new GlobalProgressOptions("Reading your native trophy lists…", false) { IsIndeterminate = true });

            if (failure != null)
            {
                _logger?.Error(failure, "Fitting the trophy budget failed.");
                PlayniteApi.Dialogs.ShowMessage(string.Format(ResourceProvider.GetString("LOCPlayAch_Status_Failed"), failure.Message), PluginTitle, MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            var counted = profile?.Lists.Count(l => l.Size >= 12) ?? 0;
            var left = new StringBuilder();
            if (profile != null && profile.NoPlatinumLists > 0) left.Append(profile.NoPlatinumLists).Append(" list(s) without a platinum and ");
            if (profile != null && profile.UnlabelledPackLists > 0) left.Append(profile.UnlabelledPackLists).Append(" list(s) with unlabelled DLC mixed in ");
            var leftOut = left.Length > 0 ? " (" + left.ToString().Trim() + " were left out)" : string.Empty;

            var suggested = profile?.SuggestedTrophyBudget;
            if (!suggested.HasValue)
            {
                PlayniteApi.Dialogs.ShowMessage(
                    "Not enough native trophy lists to fit a budget: found " + counted + " complete base lists with 12 or more trophies and a platinum" + leftOut + ", and at least " +
                    CalibrationProfile.MinListsForBand + " are needed. Complete lists come from your PSN, RPCS3, ShadPS4 and Vita3K games, and from the whole PlayStation lists the Exophase source " +
                    "saves; a game whose Exophase list has not been fetched since this feature was added fills in on its next refresh. The budget was left at " + persisted.EstimatedValuesTrophyBudget + ".",
                    PluginTitle, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var message = new StringBuilder();
            message.Append("Your ").Append(counted).Append(" complete native base lists").Append(leftOut)
                .Append(" add up to between ").Append(profile.BandLow).Append(" and ").Append(suggested.Value).Append(" points (not counting the platinum). ")
                .Append("Set the top of the trophy budget to ").Append(suggested.Value).Append(" (currently ").Append(persisted.EstimatedValuesTrophyBudget).Append(")?");
            if (profile.SuggestedPackBudget.HasValue)
            {
                message.Append("\n\nFor information: a DLC or update pack of 8 to 14 trophies usually adds up to about ").Append(profile.SuggestedPackBudget.Value)
                    .Append(" points in your library (from ").Append(profile.PackLists.Count(p => p.Size >= 8 && p.Size <= 14)).Append(" packs). Pack budgets use a fixed 195 for now.");
            }

            if (PlayniteApi.Dialogs.ShowMessage(message.ToString(), PluginTitle, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                persisted.EstimatedValuesTrophyBudget = suggested.Value;
            }
        }

        /// <summary>
        /// Writes the user's complete native PlayStation and Xbox lists to a CSV they choose (grade mix and points per
        /// list and per DLC or update pack), for studying how developers budget them. Reads only data already saved;
        /// nothing is sent anywhere. The file contains game titles.
        /// </summary>
        internal void ExportNativeStatistics()
        {
            var cache = _cacheManager as CacheManager;
            if (cache == null)
            {
                PlayniteApi?.Dialogs?.ShowMessage("The achievement cache is not ready yet.", PluginTitle);
                return;
            }

            var path = PlayniteApi.Dialogs.SaveFile("CSV file|*.csv");
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            List<NativeListRecord> records = null;
            var skipped = new List<NativeListSkip>();
            var skippedPath = Path.Combine(Path.GetDirectoryName(path) ?? string.Empty, Path.GetFileNameWithoutExtension(path) + "-skipped.csv");
            var achievementsPath = Path.Combine(Path.GetDirectoryName(path) ?? string.Empty, Path.GetFileNameWithoutExtension(path) + "-achievements.csv");
            Exception failure = null;
            PlayniteApi.Dialogs.ActivateGlobalProgress(progress =>
            {
                progress.Text = "Collecting your native trophy and Gamerscore lists…";
                try
                {
                    // Lists with values for only some achievements are included, marked Partial; the skipped file then holds only
                    // the lists with nothing to export. The calibration statistics are built separately and never use a partial list.
                    records = EstimationCoordinator.CollectNativeLists(NewEstimationHost(cache), skipped, includePartial: true);
                    // UTF-8 with a byte order mark, so a spreadsheet reads titles with accents correctly.
                    File.WriteAllText(path, NativeStatisticsExport.BuildCsv(records), new UTF8Encoding(true));
                    // Every native achievement with its title, description and tags next to the value the developer gave it.
                    File.WriteAllText(achievementsPath, NativeStatisticsExport.BuildAchievementsCsv(records), new UTF8Encoding(true));
                    if (skipped.Count > 0)
                    {
                        File.WriteAllText(skippedPath, NativeStatisticsExport.BuildSkippedCsv(skipped), new UTF8Encoding(true));
                    }
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            }, new GlobalProgressOptions("Collecting your native trophy and Gamerscore lists…", false) { IsIndeterminate = true });

            if (failure != null)
            {
                _logger?.Error(failure, "Exporting native statistics failed.");
                PlayniteApi.Dialogs.ShowMessage(string.Format(ResourceProvider.GetString("LOCPlayAch_Status_Failed"), failure.Message), PluginTitle, MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            var psn = records.Count(r => r.Platform == NativePlatform.PlayStation);
            var xbox = records.Count(r => r.Platform == NativePlatform.Xbox);
            var partial = records.Count(r => r.Partial);
            PlayniteApi.Dialogs.ShowMessage(
                "Exported " + psn + " PlayStation and " + xbox + " Xbox lists" + (partial > 0 ? " (" + partial + " of them partial: only achievements that have a value, marked in the ListStatus column)" : string.Empty) + " to " + path + ", and every achievement's title, description and tags next to its value to " + achievementsPath + ". The files stay on your computer and contain your game titles and achievement text." +
                (skipped.Count > 0
                    ? "\n\n" + skipped.Count + " saved list(s) have no values to export and are listed with the reason in " + skippedPath + "."
                    : string.Empty),
                PluginTitle, MessageBoxButton.OK, MessageBoxImage.Information);
        }

        /// <summary>
        /// Deletes every generated trophy grade and Gamerscore after confirmation. Native, metadata and
        /// custom data live in other tables and are not touched, so this is the roll-back for the feature.
        /// </summary>
        internal bool ClearEstimatedValues()
        {
            if (!ConfirmMaintenance(
                    "Delete all generated (estimated) trophy grades and Gamerscore for every game? " +
                    "Native, metadata and custom values are not touched. Totals update to match."))
            {
                return false;
            }

            long cleared = 0;
            var ok = RunMaintenance(() => cleared = (_cacheManager as CacheManager)?.ClearEstimatedValues() ?? 0, "clear estimated values");
            if (ok)
            {
                PlayniteApi?.Dialogs?.ShowMessage(
                    (cleared > 0 ? "Deleted generated values for " + cleared + " achievements." : "There were no generated values to delete.") +
                    " Saved web research was kept, so generating again costs no search credits. Use \"Delete saved research\" to remove it too.",
                    PluginTitle, MessageBoxButton.OK, MessageBoxImage.Information);
            }

            return ok;
        }

        /// <summary>
        /// Deletes the saved web research (the guide findings kept per game) after confirmation. Generated trophy grades and
        /// Gamerscore are not touched. The next generation researches again and spends search credits; the credit count for
        /// the month is not reset, because the credits were really spent.
        /// </summary>
        internal void ClearSavedResearch()
        {
            ConfigureResearchStorage();
            var games = ResearchNotesCache.SavedGameCount();
            if (games == 0)
            {
                PlayniteApi?.Dialogs?.ShowMessage("There is no saved research to delete.", PluginTitle, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (!ConfirmMaintenance(
                    "Delete the saved web research for " + games + " game" + (games == 1 ? string.Empty : "s") + "? " +
                    "Generated trophy grades and Gamerscore are not touched, but generating or regenerating again will research " +
                    "from scratch and spend search credits."))
            {
                return;
            }

            var ok = RunMaintenance(() => ResearchNotesCache.ClearAll(), "clear saved research");
            if (ok)
            {
                _logger?.Info("[EstimatedValues] Deleted saved research for " + games + " game(s).");
                PlayniteApi?.Dialogs?.ShowMessage("Deleted saved research for " + games + " game" + (games == 1 ? string.Empty : "s") + ".",
                    PluginTitle, MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        /// <summary>
        /// Deletes the saved web research of just the given games after confirmation. Their generated grades and Gamerscore
        /// are not touched; the next generate or regenerate for these games researches again and spends search credits.
        /// </summary>
        internal void ClearSavedResearchForGames(IReadOnlyList<Guid> gameIds)
        {
            if (gameIds == null || gameIds.Count == 0) return;

            ConfigureResearchStorage();
            var withResearch = gameIds.Distinct().Count(id => ResearchNotesCache.HasSaved(id) || ResearchNotesCache.HasSaved(BlindTest.ResearchId(id)));
            var scope = gameIds.Count == 1 ? "this game" : gameIds.Count + " selected games";
            if (withResearch == 0)
            {
                PlayniteApi?.Dialogs?.ShowMessage("There is no saved research for " + scope + ".", PluginTitle, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (!ConfirmMaintenance(
                    "Delete the saved web research for " + scope + (gameIds.Count > 1 ? " (" + withResearch + " of them have any)" : string.Empty) + "? " +
                    "Generated trophy grades and Gamerscore are not touched, but generating or regenerating " +
                    (gameIds.Count == 1 ? "this game" : "these games") + " again will research from scratch and spend search credits."))
            {
                return;
            }

            var cleared = 0;
            var ok = RunMaintenance(() => { cleared = withResearch;
                ResearchNotesCache.ClearGames(gameIds.Concat(gameIds.Select(BlindTest.ResearchId))); }, "clear saved research for selected games");
            if (ok)
            {
                _logger?.Info("[EstimatedValues] Deleted saved research for " + cleared + " selected game(s).");
                PlayniteApi?.Dialogs?.ShowMessage("Deleted saved research for " + cleared + " game" + (cleared == 1 ? string.Empty : "s") + ".",
                    PluginTitle, MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        /// <summary>Reports progress on the calling thread, in order, without queueing.</summary>
        private sealed class SyncProgress<T> : IProgress<T>
        {
            private readonly Action<T> _action;
            public SyncProgress(Action<T> action) { _action = action; }
            public void Report(T value) => _action(value);
        }
    }
}
