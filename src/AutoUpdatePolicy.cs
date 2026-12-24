using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace BasaltLauncher
{
    internal enum AutoUpdateModelScope
    {
        /// <summary>Manual only: the model library is the sole place models update.</summary>
        Off = 0,
        /// <summary>Only the model the service is configured to serve.</summary>
        Selected = 1,
        /// <summary>Every installed model that has a newer file on Hugging Face.</summary>
        Installed = 2
    }

    /// <summary>
    /// What the unattended pass should do once a check has produced facts.
    /// The decision is a pure function of those facts so the whole policy is
    /// unit-testable without a UI, a service or a network.
    /// </summary>
    internal enum AutoUpdateAction
    {
        /// <summary>Nothing to do this pass.</summary>
        None = 0,
        /// <summary>Download the newest -ada engine package and swap it in.</summary>
        InstallEngine = 1,
        /// <summary>Download one installed model's newer weight file.</summary>
        DownloadModel = 2
    }

    /// <summary>
    /// The user-facing configuration of unattended updating. It is deliberately
    /// small: one switch for the whole feature, one scope for models, and one
    /// quiet-hours window. Everything is stored in control_prefs.ini so the
    /// machine keeps its settings across updates and reinstalls.
    /// </summary>
    internal sealed class AutoUpdatePolicy
    {
        internal const string EnabledKey = "auto_update";
        internal const string ModelScopeKey = "auto_update_model_scope";
        internal const string DownloadWindowKey = "auto_update_download_window";
        internal const string LastEngineCheckKey = "auto_update_last_engine_check";
        internal const string LastModelCheckKey = "auto_update_last_model_check";
        internal const string LastEngineTagKey = "auto_update_last_engine_tag";
        internal const string LastModelFileKey = "auto_update_last_model_file";
        internal const string AutoRestartKey = "auto_update_restart";

        internal bool Enabled;
        internal AutoUpdateModelScope ModelScope = AutoUpdateModelScope.Selected;
        /// <summary>Quiet hours (local clock). 22 means 22:00 local.</summary>
        internal int DownloadFromHour = 22;
        internal int DownloadToHour = 7;
        /// <summary>
        /// When true, an unattended engine update restarts the service after
        /// the swap, but a request in flight defers the restart until idle.
        /// When false the update stops the service and leaves it stopped.
        /// </summary>
        internal bool RestartAfterUpdate = true;

        internal static int DefaultDownloadFromHour { get { return 22; } }
        internal static int DefaultDownloadToHour { get { return 7; } }

        internal static AutoUpdatePolicy Load()
        {
            var policy = new AutoUpdatePolicy();
            string file = LauncherStorage.PrefsReadPath;
            policy.Enabled = ReadFlag(file, EnabledKey);
            policy.RestartAfterUpdate = !ReadFlag(file, AutoRestartKey, false);
            int scope;
            if (int.TryParse(LauncherStorage.ReadValue(file, ModelScopeKey),
                    NumberStyles.Integer, CultureInfo.InvariantCulture, out scope))
            {
                policy.ModelScope = (AutoUpdateModelScope)Math.Max(0,
                    Math.Min(2, scope));
            }
            policy.DownloadFromHour = ReadHour(file, DownloadWindowKey + "_from",
                DefaultDownloadFromHour);
            policy.DownloadToHour = ReadHour(file, DownloadWindowKey + "_to",
                DefaultDownloadToHour);
            return policy;
        }

        internal bool Save()
        {
            string file = LauncherStorage.PrefsWritePath;
            return LauncherStorage.UpdateValues(file, new[]
            {
                new KeyValuePair<string, string>(EnabledKey, Enabled ? "1" : "0"),
                new KeyValuePair<string, string>(ModelScopeKey,
                    ((int)ModelScope).ToString(CultureInfo.InvariantCulture)),
                new KeyValuePair<string, string>(DownloadWindowKey + "_from",
                    DownloadFromHour.ToString(CultureInfo.InvariantCulture)),
                new KeyValuePair<string, string>(DownloadWindowKey + "_to",
                    DownloadToHour.ToString(CultureInfo.InvariantCulture)),
                new KeyValuePair<string, string>(AutoRestartKey,
                    RestartAfterUpdate ? "1" : "0")
            });
        }

        /// <summary>
        /// True when a model download counts as "quiet" right now: inside the
        /// configured window, or outside the window when no window is set.
        /// </summary>
        internal bool InDownloadWindow(DateTime localNow)
        {
            int hour = localNow.Hour;
            if (DownloadFromHour == DownloadToHour)
            {
                return true;
            }
            if (DownloadFromHour < DownloadToHour)
            {
                return hour >= DownloadFromHour && hour < DownloadToHour;
            }
            // Window crosses midnight, e.g. 22 -> 7.
            return hour >= DownloadFromHour || hour < DownloadToHour;
        }

        private static bool ReadFlag(string file, string key, bool fallback = false)
        {
            string raw = LauncherStorage.ReadValue(file, key);
            if (string.IsNullOrWhiteSpace(raw)) return fallback;
            return raw == "1" || string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase);
        }

        private static int ReadHour(string file, string key, int fallback)
        {
            int value;
            if (int.TryParse(LauncherStorage.ReadValue(file, key),
                    NumberStyles.Integer, CultureInfo.InvariantCulture, out value) &&
                value >= 0 && value <= 23)
            {
                return value;
            }
            return fallback;
        }

        internal static string Describe(AutoUpdatePolicy policy)
        {
            if (policy == null || !policy.Enabled)
            {
                return "无人值守 关";
            }
            string scope = policy.ModelScope == AutoUpdateModelScope.Installed
                ? "全部已安装"
                : policy.ModelScope == AutoUpdateModelScope.Selected
                    ? "当前模型"
                    : "仅引擎";
            return "无人值守 " + scope;
        }
    }

    /// <summary>
    /// Turns the facts a check pass produced into one action for the
    /// unattended runner. Pure and side-effect free: no UI, no disk, no
    /// service. ControlForm calls this after every engine or catalog check and
    /// acts on the result.
    /// </summary>
    internal static class AutoUpdateDecision
    {
        internal static AutoUpdateAction ForEngine(
            AutoUpdatePolicy policy,
            bool checkSucceeded,
            bool updateAvailable,
            string latestTag,
            string localVersion)
        {
            if (policy == null || !policy.Enabled) return AutoUpdateAction.None;
            if (!checkSucceeded || !updateAvailable) return AutoUpdateAction.None;
            if (string.IsNullOrWhiteSpace(latestTag)) return AutoUpdateAction.None;
            // A locally unpacked engine with no build marker must not be
            // re-downloaded by a background pass; that decision stays with the
            // user (see BasaltUpdateChecker.MissingBuildMarkerOffer).
            if (BasaltUpdateChecker.MissingBuildMarkerOffer(latestTag, localVersion))
            {
                return AutoUpdateAction.None;
            }
            if (BasaltUpdateChecker.CompareVersions(latestTag, localVersion) <= 0)
            {
                return AutoUpdateAction.None;
            }
            return AutoUpdateAction.InstallEngine;
        }

        internal static AutoUpdateAction ForModel(
            AutoUpdatePolicy policy,
            bool checkSucceeded,
            bool selectedModelHasUpdate,
            int installedUpdateCount,
            bool inDownloadWindow,
            bool serviceIdle)
        {
            if (policy == null || !policy.Enabled) return AutoUpdateAction.None;
            if (policy.ModelScope == AutoUpdateModelScope.Off) return AutoUpdateAction.None;
            if (!checkSucceeded) return AutoUpdateAction.None;
            if (installedUpdateCount <= 0) return AutoUpdateAction.None;
            if (policy.ModelScope == AutoUpdateModelScope.Selected &&
                !selectedModelHasUpdate)
            {
                return AutoUpdateAction.None;
            }
            // A model download never competes with a running request: the
            // service keeps serving while the file lands, but a swap of the
            // file the service is reading only happens once it is idle.
            if (!serviceIdle) return AutoUpdateAction.None;
            if (!inDownloadWindow) return AutoUpdateAction.None;
            return AutoUpdateAction.DownloadModel;
        }
    }
}