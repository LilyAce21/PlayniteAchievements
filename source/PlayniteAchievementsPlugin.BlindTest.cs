using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Windows;
using Playnite.SDK;
using Playnite.SDK.Plugins;
using PlayniteAchievements.Services.Cache;
using PlayniteAchievements.Services.Estimation;

namespace PlayniteAchievements
{
    /// <summary>The estimator's blind test: estimates hidden real values and writes the comparison to a file.</summary>
    public partial class PlayniteAchievementsPlugin
    {
        private IEnumerable<GameMenuItem> BlindTestMenuItems(Guid gameId)
        {
            if (EstimationPersisted?.EstimatedValuesEnabled != true) yield break;

            var section = PluginGameMenuSection + "|Estimator blind test (export only)";
            yield return new GameMenuItem { Description = "Hide trophies", MenuSection = section, Action = a => RunBlindTest(gameId, BlindTestMode.HideTrophies) };
            yield return new GameMenuItem { Description = "Hide Gamerscore", MenuSection = section, Action = a => RunBlindTest(gameId, BlindTestMode.HideGamerscore) };
            yield return new GameMenuItem { Description = "Hide both", MenuSection = section, Action = a => RunBlindTest(gameId, BlindTestMode.HideBoth) };
        }

        private void RunBlindTest(Guid gameId, BlindTestMode mode)
        {
            var problem = _estimationRunning ? "Generating estimated values is already running."
                : !EstimatedValuesConfig.HasApiKey(EstimationPersisted) ? "Add a Gemini API key first."
                : !(_cacheManager is CacheManager) ? "The achievement cache is not ready yet." : null;
            var persisted = EstimationPersisted;
            var webSearch = problem == null && EstimatedValuesConfig.UsesWebSearchResearch(persisted);
            if (problem == null && persisted.EstimatedValuesResearchEnabled && !webSearch)
            {
                problem = "The blind test can only filter real values out of Tavily research. Set the research provider to Tavily first.";
            }

            if (problem != null)
            {
                PlayniteApi.Dialogs.ShowMessage(problem, PluginTitle);
                return;
            }

            if (!ConfirmMaintenance("Run a blind test on this game? Real values are hidden from the estimator, and the comparison is only saved to a file you choose. " +
                                    "Your achievement data is not changed. It uses Gemini requests" + (webSearch ? " and Tavily search credits." : "."))) return;

            var path = PlayniteApi.Dialogs.SaveFile("CSV file|*.csv");
            if (string.IsNullOrWhiteSpace(path)) return;

            ConfigureResearchStorage();
            BlindTestResult result = null;
            Exception failure = null;
            _estimationRunning = true;
            try
            {
                var client = new GeminiClient(EstimationHttp, EstimatedValuesConfig.ToClientOptions(() => EstimationPersisted), message => _logger?.Info(message)) { AskEffort = true };
                var options = EstimatedValuesConfig.ToRunOptions(persisted);
                if (webSearch)
                {
                    var search = new TavilySearchClient(EstimationHttp, () => EstimatedValuesConfig.GetTavilyKey(EstimationPersisted), message => _logger?.Info(message));
                    options.EvidenceSource = new EvidenceGatherer(search, _searchUsage, EstimatedValuesConfig.ToEvidenceOptions(persisted), message => _logger?.Info(message));
                }

                PlayniteApi.Dialogs.ActivateGlobalProgress(progress =>
                {
                    try
                    {
                        var host = NewEstimationHost((CacheManager)_cacheManager);
                        var real = host.LoadSource(gameId);
                        if (real?.Achievements == null || real.Achievements.Count == 0) throw new InvalidOperationException("No achievement data for this game.");
                        if (options.UseCalibration) options.Calibration = BlindTest.Calibration(host, real);
                        result = BlindTest.RunAsync(real, client, options, mode, progress.CancelToken).GetAwaiter().GetResult();
                        if (result.TrophiesCompared + result.PointsCompared > 0)
                        {
                            File.WriteAllText(path, result.Csv, new UTF8Encoding(true));
                        }
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex) { failure = ex; }
                }, new GlobalProgressOptions("Running the estimator blind test…", true) { IsIndeterminate = true });
            }
            finally
            {
                _estimationRunning = false;
            }

            if (failure != null)
            {
                _logger?.Error(failure, "[EstimatedValues] Blind test failed.");
                PlayniteApi.Dialogs.ShowMessage(failure.Message, PluginTitle, MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            if (result == null) return;
            var text = result.TrophiesCompared + result.PointsCompared == 0
                ? "Nothing to compare, so no file was written. " + (result.Run.Message ?? "This game has no real values on the hidden side.")
                : "Saved to " + path +
                  (result.TrophiesCompared > 0 ? "\n\nTrophy grades matched: " + result.TrophiesMatched + " of " + result.TrophiesCompared : string.Empty) +
                  (result.PointsCompared > 0 ? "\n\nGamerscore matched exactly: " + result.PointsMatched + " of " + result.PointsCompared +
                                               ", off by " + result.PointsMeanError.ToString("0.0") + " G on average" : string.Empty) +
                  (string.IsNullOrWhiteSpace(result.Run.Message) ? string.Empty : "\n\n" + result.Run.Message) +
                  (string.IsNullOrWhiteSpace(result.Run.ResearchSkippedReason) ? string.Empty : "\n\nRan without research: " + result.Run.ResearchSkippedReason) +
                  (result.Run.Status == EstimationRunStatus.GeneratedWithFallback ? "\n\nGemini's answer was partly unusable, so don't judge the engine by this run." : string.Empty);
            _logger?.Info("[EstimatedValues] Blind test (" + mode + "): " + result.Run.Message);
            _logger?.Info("[EstimatedValues] Blind test (" + mode + "): trophies " + result.TrophiesMatched + "/" + result.TrophiesCompared +
                          ", Gamerscore " + result.PointsMatched + "/" + result.PointsCompared + ".");
            PlayniteApi.Dialogs.ShowMessage(text, PluginTitle);
        }
    }
}
