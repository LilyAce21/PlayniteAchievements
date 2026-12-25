using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
        private IEnumerable<GameMenuItem> BlindTestMenuItems(IReadOnlyList<Guid> gameIds)
        {
            if (EstimationPersisted?.EstimatedValuesEnabled != true) yield break;

            var section = PluginGameMenuSection + "|Estimator blind test (export only)";
            yield return new GameMenuItem { Description = "Hide trophies", MenuSection = section, Action = a => RunBlindTest(gameIds, BlindTestMode.HideTrophies) };
            yield return new GameMenuItem { Description = "Hide Gamerscore", MenuSection = section, Action = a => RunBlindTest(gameIds, BlindTestMode.HideGamerscore) };
            yield return new GameMenuItem { Description = "Hide both", MenuSection = section, Action = a => RunBlindTest(gameIds, BlindTestMode.HideBoth) };
        }

        private void RunBlindTest(IReadOnlyList<Guid> gameIds, BlindTestMode mode)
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

            var scope = gameIds.Count == 1 ? "this game" : gameIds.Count + " games, one after another";
            if (!ConfirmMaintenance("Run a blind test on " + scope + "? Real values are hidden from the estimator, and the comparison is only saved to a file you choose. " +
                                    "Your achievement data is not changed. It uses Gemini requests" + (webSearch ? " and Tavily search credits." : "."))) return;

            var path = PlayniteApi.Dialogs.SaveFile("CSV file|*.csv");
            if (string.IsNullOrWhiteSpace(path)) return;

            ConfigureResearchStorage();
            var tested = 0;
            var skipped = 0;
            var failed = 0;
            var trophies = 0;
            var trophiesMatched = 0;
            var points = 0;
            var pointsMatched = 0;
            var totalError = 0.0;
            string lastMessage = null;
            string stopped = null;
            Exception failure = null;
            _estimationRunning = true;
            try
            {
                var client = new GeminiClient(EstimationHttp, EstimatedValuesConfig.ToClientOptions(() => EstimationPersisted), message => _logger?.Info(message));

                PlayniteApi.Dialogs.ActivateGlobalProgress(progress =>
                {
                    try
                    {
                        var host = NewEstimationHost((CacheManager)_cacheManager);
                        var library = (host.GetGameIds() ?? new List<Guid>()).Select(host.LoadSource).Where(g => g != null).ToList();
                        var csv = new StringBuilder();
                        var failuresInARow = 0;
                        progress.ProgressMaxValue = gameIds.Count;

                        foreach (var gameId in gameIds)
                        {
                            if (progress.CancelToken.IsCancellationRequested) break;

                            var real = host.LoadSource(gameId);
                            progress.Text = "Blind test " + (tested + skipped + failed + 1) + " of " + gameIds.Count + ": " + real?.Title;
                            progress.CurrentProgressValue = tested + skipped + failed;
                            if (!BlindTest.CanTest(real, mode))
                            {
                                skipped++;
                                _logger?.Info("[EstimatedValues] Blind test skipped " + real?.Title + ": not enough real values for this mode.");
                                continue;
                            }

                            var options = EstimatedValuesConfig.ToRunOptions(persisted);
                            if (webSearch)
                            {
                                var search = new TavilySearchClient(EstimationHttp, () => EstimatedValuesConfig.GetTavilyKey(EstimationPersisted), message => _logger?.Info(message));
                                options.EvidenceSource = new EvidenceGatherer(search, _searchUsage, EstimatedValuesConfig.ToEvidenceOptions(persisted), message => _logger?.Info(message));
                            }

                            if (options.UseCalibration) options.Calibration = BlindTest.Calibration(host, real, library);
                            var result = BlindTest.RunAsync(real, client, options, mode, progress.CancelToken).GetAwaiter().GetResult();
                            lastMessage = result.Run.Message;
                            _logger?.Info("[EstimatedValues] Blind test (" + mode + ") " + real.Title + ": " + lastMessage);

                            // A run Gemini could not answer would compare stand-in values, so it is left out of the file.
                            if (result.TrophiesCompared + result.PointsCompared == 0 || result.Run.Status == EstimationRunStatus.GeneratedWithFallback)
                            {
                                failed++;
                                if (++failuresInARow >= 3)
                                {
                                    stopped = "Stopped after three games in a row failed. " + lastMessage;
                                    break;
                                }

                                continue;
                            }

                            failuresInARow = 0;
                            tested++;
                            trophies += result.TrophiesCompared;
                            trophiesMatched += result.TrophiesMatched;
                            points += result.PointsCompared;
                            pointsMatched += result.PointsMatched;
                            totalError += result.PointsMeanError * result.PointsCompared;

                            // One file for all games, saved after each so a stop or a crash keeps what is done.
                            var rows = csv.Length == 0 ? result.Csv : result.Csv.Substring(result.Csv.IndexOf('\n') + 1);
                            csv.Append(rows);
                            File.WriteAllText(path, csv.ToString(), new UTF8Encoding(true));
                        }
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex) { failure = ex; }
                }, new GlobalProgressOptions("Running the estimator blind test…", true) { IsIndeterminate = gameIds.Count == 1 });
            }
            finally
            {
                _estimationRunning = false;
            }

            if (failure != null) _logger?.Error(failure, "[EstimatedValues] Blind test failed.");

            var text = tested == 0 ? "Nothing was compared, so no file was written." : "Saved " + tested + " game(s) to " + path;
            if (skipped > 0) text += "\n\nSkipped for lack of real values: " + skipped;
            if (failed > 0) text += "\nFailed: " + failed;
            if (trophies > 0) text += "\n\nTrophy grades matched: " + trophiesMatched + " of " + trophies;
            if (points > 0) text += "\n\nGamerscore matched exactly: " + pointsMatched + " of " + points + ", off by " + (totalError / points).ToString("0.0") + " G on average";
            if (gameIds.Count == 1 && !string.IsNullOrWhiteSpace(lastMessage)) text += "\n\n" + lastMessage;
            if (stopped != null) text += "\n\n" + stopped;
            if (failure != null) text += "\n\nStopped by an error: " + failure.Message;
            _logger?.Info("[EstimatedValues] Blind test (" + mode + ") finished: " + tested + " tested, " + skipped + " skipped, " + failed + " failed.");
            PlayniteApi.Dialogs.ShowMessage(text, PluginTitle);
        }
    }
}
