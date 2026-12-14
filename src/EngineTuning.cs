using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace BasaltLauncher
{
    internal sealed class EngineTuning
    {
        public string Kv = "int8";
        public int VramReserveMib = 1024;
        public int RamReserveMib = 2048;
        public int Spec = 8;
        public int SuffixDraft = 3;
        public string Prefill = "auto";
        public int MaxRunning = 1;
        public int PrefillCpuSharePercent;
        public bool SupportsPrefillCpuShare;
        public bool KvResidentAuto = true;
        public int KvResidentTokens = -1;
        public string Drafter = "";
        public bool SupportsDrafterChoice;
        public int DraftExperts;
        public int DefaultDraftExperts;
        public bool SupportsDraftExperts;
        public int MtpMaxT;
        public bool SupportsMtpMaxT;
        public int MtpWindow = 32768;
        public bool SupportsMtpWindow;
        public bool SupportsExpertCache;
        public bool ResidentExperts = true;
        public int AdaptSwaps = 96;
        public int ResidentBudgetGib;
        public bool SupportsPleIo;
        public string PleIo = "direct";
        public bool SupportsPleInflight;
        public int PleInflight = 256;
        public int PoolWorkers = -1;
        public int ConversationSlots = -1;
        public int ConversationMinFreeMib = -1;
        public int ConversationCacheMib;
        public int ConversationCacheDiskMib;
        public bool SupportsConversationCache;
        // Reasoning strength knobs the Python server serves as MODEL_OPTIONS
        // (serve/config.py). They are server-side config keys, not engine
        // binary flags, so --help never documents them and the config schema
        // is the authoritative source of their availability.
        public bool SupportsReasoningEffort;
        // "" = the key is absent and the engine template decides.
        public string ReasoningEffort = "";
        public bool SupportsThinkingLoopTokens;
        // -1 = not chosen (omit the key); 0 = never; a number = the repeat cap.
        public int ThinkingLoopTokens = 256;
        public bool SupportsThinkingMaxCodeblocks;
        public int ThinkingMaxCodeblocks;
        public bool SupportsReasoningBudgetTokens;
        // -1 = not chosen (omit). 0 = unlimited. A number is a hard budget.
        // The default is a concrete 8192-token cap: with no budget the model
        // lets its thinking context grow without bound, which inflates the
        // context and drops decode to 30-60 tok/s. 8192 keeps long runs fast
        // without starving deep reasoning; the dropdown still offers
        // -1 (follow engine) and 0 (unlimited) for those who want them.
        public int ReasoningBudgetTokens = 8192;
        public bool SupportsAnswerRoom;
        // "" = not chosen (omit). "auto" or a number string.
        public string AnswerRoom = "";
        // True when the reasoning knobs above are available — they are part
        // of the config schema served by the Python server, so this is always
        // true in every documented build and the tuning dialog always shows
        // the card. It is a field like every other Supports* flag so an
        // EngineTuningForm instance can still override it.
        public bool SupportsReasoningStrength
        {
            get
            {
                return SupportsReasoningEffort || SupportsThinkingLoopTokens ||
                    SupportsThinkingMaxCodeblocks || SupportsReasoningBudgetTokens ||
                    SupportsAnswerRoom;
            }
        }
        public BasaltModelInfo ModelInfo;
        public string ModelAlias;
        public int MaxRunningLimit = 64;
        public int DefaultSpecValue;
        public int DefaultSuffixValue;
        public int DefaultVramReserveMib = 1024;
        public int MinKvResidentTokens;

        public bool SupportsAdvancedSpec
        {
            get
            {
                return SupportsDrafterChoice || SupportsDraftExperts ||
                    SupportsMtpMaxT || SupportsMtpWindow;
            }
        }

        public bool SupportsAdvancedTuning
        {
            get
            {
                return SupportsAdvancedSpec || SupportsExpertCache || SupportsPleIo ||
                    SupportsConversationCache;
            }
        }

        internal static bool IsDrafterChoice(string value)
        {
            return string.Equals(value, "dflash2", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "mtp", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "dmtp", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsDraftExpertsChoice(int value)
        {
            return value == 0 || value == 32 || value == 64 || value == 96 || value == 128;
        }

        public static int LoadAutoStopMinutes()
        {
            string raw = LauncherStorage.ReadValue(LauncherStorage.PrefsReadPath, "auto_stop_minutes");
            int minutes;
            if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out minutes))
            {
                return 0;
            }
            return Math.Max(0, Math.Min(10080, minutes));
        }

        public static void SaveAutoStopMinutes(int minutes)
        {
            int value = Math.Max(0, Math.Min(10080, minutes));
            if (!LauncherStorage.WriteValue(LauncherStorage.PrefsWritePath,
                    "auto_stop_minutes", value.ToString(CultureInfo.InvariantCulture)))
            {
                throw new IOException("无法保存自动停止设置，请检查控制台目录写入权限。");
            }
        }

        public static void SaveKvResidentMode(bool auto)
        {
            if (!LauncherStorage.WriteValue(LauncherStorage.PrefsWritePath,
                    "kv_resident_mode", auto ? "auto" : "fixed"))
            {
                throw new IOException("无法保存 KV 驻留设置，请检查控制台目录写入权限。");
            }
        }

        public static bool LoadLongContextMode()
        {
            string raw = LauncherStorage.ReadValue(LauncherStorage.PrefsReadPath, "long_context");
            return raw == "1" || string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase);
        }

        public static void SaveLongContextMode(bool enabled)
        {
            if (!LauncherStorage.WriteValue(LauncherStorage.PrefsWritePath,
                    "long_context", enabled ? "1" : "0"))
            {
                throw new IOException("无法保存长上下文设置，请检查控制台目录写入权限。");
            }
        }

        // The fixed token count cannot be inferred from a capped preset (the
        // 512K default and the 1M preset intentionally hold different values),
        // so keep the user's selected maximum beside the mode. The key is
        // scoped to the runtime folder, model and effective alias: the same
        // file under two aliases is a different tuning identity.
        private static string EffectiveAlias(string root, BasaltModelInfo info, string alias)
        {
            string text = (alias ?? "").Trim();
            if (text.Length > 0) return text;
            string modelPath = info != null && !string.IsNullOrWhiteSpace(info.Path)
                ? Path.GetFullPath(info.Path) : "";
            try
            {
                string config = FindConfigForModel(root, modelPath, null);
                if (config != null)
                {
                    var doc = LauncherConfig.Read(config);
                    var model = SelectModel(root, doc["models"] as IList, modelPath, null);
                    if (model != null)
                    {
                        string found = ModelIdentity.AliasOf(model, root);
                        if (!string.IsNullOrWhiteSpace(found)) return found;
                    }
                }
            }
            catch
            {
            }
            return modelPath.Length > 0 ? Path.GetFileNameWithoutExtension(modelPath) : "";
        }

        internal static string KvResidentScope(string root, BasaltModelInfo info, string alias)
        {
            string model = info != null && !string.IsNullOrWhiteSpace(info.Path)
                ? Path.GetFullPath(info.Path) : "";
            string rootPath = "";
            try
            {
                rootPath = string.IsNullOrWhiteSpace(root)
                    ? "" : Path.GetFullPath(root).TrimEnd('\\');
            }
            catch
            {
            }
            string scope = rootPath.ToLowerInvariant() + "|" +
                model.ToLowerInvariant() + "|" +
                EffectiveAlias(root, info, alias).ToLowerInvariant();
            return HashScope(scope);
        }

        internal static string LegacyKvResidentScope(string root, BasaltModelInfo info)
        {
            string model = info != null && !string.IsNullOrWhiteSpace(info.Path)
                ? Path.GetFullPath(info.Path) : "";
            string rootPath = "";
            try
            {
                rootPath = string.IsNullOrWhiteSpace(root)
                    ? "" : Path.GetFullPath(root).TrimEnd('\\');
            }
            catch
            {
            }
            return HashScope(rootPath.ToLowerInvariant() + "|" + model.ToLowerInvariant());
        }

        private static string HashScope(string scope)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(scope));
                var text = new StringBuilder(16);
                for (int i = 0; i < 8; i++) text.Append(hash[i].ToString("x2"));
                return text.ToString();
            }
        }

        public static void SaveKvResidentSelection(string root, BasaltModelInfo info,
            bool auto, int tokens)
        {
            SaveKvResidentSelection(root, info, null, auto, tokens);
        }

        public static void SaveKvResidentSelection(string root, BasaltModelInfo info,
            string alias, bool auto, int tokens)
        {
            string scope = KvResidentScope(root, info, alias);
            var updates = new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>("kv_resident_mode_" + scope,
                    auto ? "auto" : "fixed"),
                new KeyValuePair<string, string>("kv_resident_fixed_tokens_" + scope,
                    (auto ? -1 : Math.Max(0, tokens)).ToString(CultureInfo.InvariantCulture)),
                // Keep the old global value for builds that predate the scoped key.
                new KeyValuePair<string, string>("kv_resident_mode", auto ? "auto" : "fixed")
            };
            if (!LauncherStorage.UpdateValues(LauncherStorage.PrefsWritePath, updates))
            {
                throw new IOException("无法保存 KV 驻留设置，请检查控制台目录写入权限。");
            }
        }

        private static bool ReadSavedKvResident(string root, BasaltModelInfo info,
            string alias, out bool auto, out int tokens)
        {
            auto = true;
            tokens = -1;
            string scope = KvResidentScope(root, info, alias);
            string mode = LauncherStorage.ReadValue(LauncherStorage.PrefsReadPath,
                "kv_resident_mode_" + scope).Trim();
            if (string.Equals(mode, "auto", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (string.Equals(mode, "fixed", StringComparison.OrdinalIgnoreCase))
            {
                string raw = LauncherStorage.ReadValue(LauncherStorage.PrefsReadPath,
                    "kv_resident_fixed_tokens_" + scope).Trim();
                int parsed;
                if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture,
                        out parsed) || parsed < 0)
                {
                    // The mode is scoped but the value is missing (for example a
                    // hand-edited prefs file); fall back to the preset's value.
                    return false;
                }
                auto = false;
                tokens = parsed;
                return true;
            }

            // One-time compatibility with the path-only key written by older
            // builds. The old value can be adopted only when every preset that
            // mentions this file uses the same alias; with two aliases there is
            // no way to tell which one owned the old value.
            if (!CanAdoptLegacyKvResident(root, info, alias))
            {
                return false;
            }
            string legacyScope = LegacyKvResidentScope(root, info);
            string legacyMode = LauncherStorage.ReadValue(LauncherStorage.PrefsReadPath,
                "kv_resident_mode_" + legacyScope).Trim();
            if (string.Equals(legacyMode, "auto", StringComparison.OrdinalIgnoreCase))
            {
                MigrateLegacyKvResident(root, info, alias, true, -1);
                return true;
            }
            if (!string.Equals(legacyMode, "fixed", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            string legacyRaw = LauncherStorage.ReadValue(LauncherStorage.PrefsReadPath,
                "kv_resident_fixed_tokens_" + legacyScope).Trim();
            int legacyTokens;
            if (!int.TryParse(legacyRaw, NumberStyles.Integer, CultureInfo.InvariantCulture,
                    out legacyTokens) || legacyTokens < 0)
            {
                return false;
            }
            auto = false;
            tokens = legacyTokens;
            MigrateLegacyKvResident(root, info, alias, false, legacyTokens);
            return true;
        }

        private static void MigrateLegacyKvResident(string root, BasaltModelInfo info,
            string alias, bool auto, int tokens)
        {
            string scope = KvResidentScope(root, info, alias);
            try
            {
                LauncherStorage.UpdateValues(LauncherStorage.PrefsWritePath,
                    new[]
                    {
                        new KeyValuePair<string, string>("kv_resident_mode_" + scope,
                            auto ? "auto" : "fixed"),
                        new KeyValuePair<string, string>(
                            "kv_resident_fixed_tokens_" + scope,
                            (auto ? -1 : Math.Max(0, tokens)).ToString(
                                CultureInfo.InvariantCulture))
                    });
            }
            catch
            {
                // Reading the old value still works for this session; the next
                // explicit save writes the alias-scoped key.
            }
        }

        private static bool CanAdoptLegacyKvResident(string root, BasaltModelInfo info,
            string alias)
        {
            string target = info != null && !string.IsNullOrWhiteSpace(info.Path)
                ? Path.GetFullPath(info.Path) : "";
            if (target.Length == 0) return false;
            var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string name in SetupWizardForm.ContextConfigs)
            {
                string path = Path.Combine(root, name);
                if (!File.Exists(path)) continue;
                try
                {
                    var doc = LauncherConfig.Read(path);
                    var models = doc["models"] as IList;
                    if (models == null) continue;
                    foreach (object item in models)
                    {
                        var entry = item as Dictionary<string, object>;
                        if (entry == null) continue;
                        object configured;
                        if (!entry.TryGetValue("model", out configured)) continue;
                        string full = Path.GetFullPath(Path.Combine(root,
                            Convert.ToString(configured).Replace('/', '\\')));
                        if (!string.Equals(full, target, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        aliases.Add(ModelIdentity.AliasOf(entry, root));
                    }
                }
                catch
                {
                    // A malformed preset cannot prove ownership of the old key.
                }
            }
            if (aliases.Count == 0)
            {
                // No preset can prove that the old path-level value belongs to
                // this alias; leave it unread rather than guess.
                return false;
            }
            if (aliases.Count > 1)
            {
                return false;
            }
            foreach (string found in aliases)
            {
                if (!string.Equals(found, EffectiveAlias(root, info, alias),
                        StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
            return true;
        }

        private static bool CanAdoptLegacyGlobalKvResident(string root, BasaltModelInfo info,
            string alias)
        {
            // The old global mode has no model identity. Adopt it only when the
            // presets contain exactly one model under exactly one alias.
            string target = info != null && !string.IsNullOrWhiteSpace(info.Path)
                ? Path.GetFullPath(info.Path) : "";
            if (target.Length == 0) return false;
            var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var models = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string name in SetupWizardForm.ContextConfigs)
            {
                string path = Path.Combine(root, name);
                if (!File.Exists(path)) continue;
                try
                {
                    var doc = LauncherConfig.Read(path);
                    var list = doc["models"] as IList;
                    if (list == null) continue;
                    foreach (object item in list)
                    {
                        var entry = item as Dictionary<string, object>;
                        if (entry == null) continue;
                        object configured;
                        if (!entry.TryGetValue("model", out configured)) continue;
                        string full = Path.GetFullPath(Path.Combine(root,
                            Convert.ToString(configured).Replace('/', '\\')));
                        models.Add(full);
                        aliases.Add(ModelIdentity.AliasOf(entry, root));
                    }
                }
                catch
                {
                    return false;
                }
            }
            return models.Count == 1 && aliases.Count == 1 &&
                models.Contains(target) &&
                aliases.Contains(EffectiveAlias(root, info, alias));
        }

        private static void ApplySavedKvResident(EngineTuning tuning, string root)
        {
            if (tuning == null)
            {
                return;
            }
            bool auto;
            int tokens;
            if (!ReadSavedKvResident(root, tuning.ModelInfo, tuning.ModelAlias,
                    out auto, out tokens))
            {
                return;
            }
            tuning.KvResidentAuto = auto;
            tuning.KvResidentTokens = auto ? -1 : Math.Max(0, tokens);
            if (!auto && tuning.KvResidentTokens > 0 &&
                tuning.MinKvResidentTokens > 0 &&
                tuning.KvResidentTokens < tuning.MinKvResidentTokens)
            {
                tuning.KvResidentTokens = tuning.MinKvResidentTokens;
            }
            // This is the user's fixed upper bound, not the value written to a
            // particular capped preset. Keep it even when it is longer than the
            // selected preset's context; Save applies the per-preset cap.
        }

        public int ResolveKvResidentTokens(string kv)
        {
            if (KvResidentAuto)
            {
                return GpuMemory.RecommendKvResidentTokens(kv);
            }
            return Math.Max(0, KvResidentTokens);
        }

        public static EngineTuning Load(string root, string modelPath = null)
        {
            return Load(root, modelPath, null);
        }

        public static EngineTuning Load(string root, string modelPath, string alias)
        {
            var tuning = new EngineTuning();
            tuning.ModelAlias = alias;
            string path = FindConfigForModel(root, modelPath, alias);
            if (path == null)
            {
                // No preset for this model yet. Use its own capabilities and
                // defaults without creating or replacing any config: the
                // dialog may still be cancelled.
                var defaults = CreateDefaults(root, modelPath, alias);
                ApplySavedKvResident(defaults, root);
                return defaults;
            }
            var doc = LauncherConfig.Read(path);
            var engine = LauncherConfig.Section(doc, "engine");
            var model = SelectModel(root, doc["models"] as IList, modelPath, alias);
            if (model == null)
            {
                var defaults = CreateDefaults(root, modelPath, alias);
                ApplySavedKvResident(defaults, root);
                return defaults;
            }
            BasaltModelInfo modelInfo = BasaltModelInspector.Inspect(
                string.IsNullOrWhiteSpace(modelPath)
                    ? ResolveModel(root, Convert.ToString(model["model"]))
                    : modelPath);
            if (string.IsNullOrWhiteSpace(tuning.ModelAlias))
            {
                tuning.ModelAlias = ModelIdentity.AliasOf(model, root);
            }
            tuning.ModelAlias = EffectiveAlias(root, modelInfo, tuning.ModelAlias);
            tuning.ModelInfo = modelInfo;
            tuning.MaxRunningLimit = BasaltModelInspector.MaxRunning(modelInfo);
            tuning.DefaultSpecValue = BasaltModelInspector.DefaultSpec(modelInfo);
            tuning.DefaultSuffixValue = BasaltModelInspector.DefaultSuffix(modelInfo);
            tuning.DefaultVramReserveMib = BasaltModelInspector.DefaultVramReserve(modelInfo);
            tuning.MinKvResidentTokens = BasaltModelInspector.MinKvResident(modelInfo);
            tuning.SupportsPrefillCpuShare = BasaltModelInspector.SupportsPrefillCpuShare(modelInfo);
            tuning.SupportsDrafterChoice = BasaltModelInspector.SupportsDrafterChoice(modelInfo);
            tuning.SupportsDraftExperts = BasaltModelInspector.SupportsDraftExperts(modelInfo);
            tuning.DefaultDraftExperts = BasaltModelInspector.DefaultDraftExperts(modelInfo);
            tuning.DraftExperts = tuning.DefaultDraftExperts;
            tuning.SupportsMtpMaxT = BasaltModelInspector.SupportsMtpMaxT(modelInfo);
            tuning.SupportsMtpWindow = BasaltModelInspector.SupportsMtpWindow(modelInfo);
            tuning.MtpWindow = 32768;
            tuning.SupportsExpertCache = BasaltModelInspector.SupportsExpertResidency(modelInfo);
            tuning.SupportsPleIo = BasaltModelInspector.SupportsPleIo(modelInfo);
            tuning.SupportsPleInflight = BasaltModelInspector.SupportsPleInflight(modelInfo);
            tuning.SupportsConversationCache = modelInfo != null && modelInfo.Valid;
            var effective = new Dictionary<string, object>(engine);
            foreach (var pair in model) effective[pair.Key] = pair.Value;
            // Reasoning strength knobs are MODEL_OPTIONS of the Python server,
            // not engine binary flags, so the installed engine's --help never
            // documents them. Read the saved values from the effective dict
            // (model entry wins over the engine section).
            ReadReasoningStrength(tuning, root, effective);
            bool savedAuto;
            int savedTokens;
            bool hasSavedMode = ReadSavedKvResident(root, modelInfo,
                tuning.ModelAlias, out savedAuto, out savedTokens);
            string residentMode = hasSavedMode
                ? (savedAuto ? "auto" : "fixed")
                : "";
            if (!hasSavedMode)
            {
                // Global mode is the pre-scope format. It has no model or alias
                // identity, so adopt it only while the presets contain exactly
                // one model under one alias. Otherwise a second alias would
                // inherit the first alias's choice.
                string legacyGlobal = LauncherStorage.ReadValue(
                    LauncherStorage.PrefsReadPath, "kv_resident_mode").Trim();
                if (legacyGlobal.Length > 0 &&
                    CanAdoptLegacyGlobalKvResident(root, modelInfo, tuning.ModelAlias))
                {
                    residentMode = legacyGlobal;
                }
            }
            object residentValue;
            bool hasResident = effective.TryGetValue("kv-resident", out residentValue);
            if (string.Equals(residentMode, "auto", StringComparison.OrdinalIgnoreCase))
            {
                tuning.KvResidentAuto = true;
                tuning.KvResidentTokens = -1;
            }
            else if (string.Equals(residentMode, "fixed", StringComparison.OrdinalIgnoreCase))
            {
                tuning.KvResidentAuto = false;
                if (hasSavedMode)
                {
                    // The scoped value is the user's selected maximum. Do not
                    // replace it with the default preset's already-capped one.
                    tuning.KvResidentTokens = Math.Max(0, savedTokens);
                }
                else
                {
                    // Older builds only recorded the mode. Recover the
                    // largest value written across this model's presets so a
                    // previously saved 1M choice is not read back as 512K.
                    int inferred = InferResidentTokens(root, modelPath, alias);
                    if (inferred > 0)
                    {
                        tuning.KvResidentTokens = inferred;
                    }
                    else if (hasResident)
                    {
                        tuning.KvResidentTokens = ReadInt(effective, "kv-resident",
                            0, 0, int.MaxValue);
                    }
                    else
                    {
                        tuning.KvResidentTokens = 0;
                    }
                }
            }
            else
            {
                // No saved mode: leave the config exactly as the engine would
                // read it. A missing kv-resident means the engine default, 0.
                tuning.KvResidentAuto = false;
                tuning.KvResidentTokens = hasResident
                    ? ReadInt(effective, "kv-resident", 0, 0, int.MaxValue) : 0;
            }
            if (tuning.KvResidentTokens > 0 && tuning.MinKvResidentTokens > 0 &&
                tuning.KvResidentTokens < tuning.MinKvResidentTokens)
            {
                tuning.KvResidentTokens = tuning.MinKvResidentTokens;
            }
            if (!hasSavedMode && tuning.KvResidentTokens > 0 && modelInfo != null &&
                modelInfo.ContextLength > 0 &&
                tuning.KvResidentTokens > modelInfo.ContextLength)
            {
                // Only a value inferred from an existing preset is capped here;
                // the explicit fixed preference remains the user's ceiling and
                // is capped separately for each preset when saved.
                tuning.KvResidentTokens = (int)Math.Min(int.MaxValue,
                    modelInfo.ContextLength);
            }
            object value;
            if (effective.TryGetValue("kv", out value))
            {
                tuning.Kv = Convert.ToString(value);
            }
            else
            {
                string configuredModelPath = ResolveModel(root,
                    Convert.ToString(((IDictionary)model)["model"]));
                string fallback = BasaltModelInspector.DefaultKv(
                    BasaltModelInspector.Inspect(configuredModelPath));
                if (!string.IsNullOrWhiteSpace(fallback)) tuning.Kv = fallback;
            }
            string[] supportedKv = BasaltModelInspector.SupportedKvValues(modelInfo);
            if (string.IsNullOrWhiteSpace(tuning.Kv) ||
                Array.FindIndex(supportedKv, x => string.Equals(x, tuning.Kv,
                    StringComparison.OrdinalIgnoreCase)) < 0)
            {
                string fallback = BasaltModelInspector.DefaultKv(modelInfo);
                tuning.Kv = !string.IsNullOrWhiteSpace(fallback) &&
                    Array.FindIndex(supportedKv, x => string.Equals(x, fallback,
                        StringComparison.OrdinalIgnoreCase)) >= 0
                    ? fallback
                    : supportedKv[0];
            }
            if (effective.TryGetValue("prefill", out value) &&
                BasaltModelInspector.SupportsPrefill(modelInfo))
            {
                tuning.Prefill = Convert.ToString(value);
            }
            if (effective.TryGetValue("vram-reserve-mib", out value))
            {
                tuning.VramReserveMib = Convert.ToInt32(value);
            }
            else
            {
                tuning.VramReserveMib = tuning.DefaultVramReserveMib;
            }
            if (effective.TryGetValue("ram-reserve-mib", out value)) tuning.RamReserveMib = Convert.ToInt32(value);
            else tuning.RamReserveMib = BasaltModelInspector.DefaultRamReserve(modelInfo);
            if (effective.TryGetValue("spec", out value) && modelInfo != null && modelInfo.HasDrafter)
            {
                tuning.Spec = Convert.ToInt32(value);
            }
            else
            {
                // No explicit spec means the engine chooses its own drafter
                // plan. Keep this distinct from an explicit user "off" (0).
                tuning.Spec = modelInfo != null && modelInfo.HasDrafter ? -1 : tuning.DefaultSpecValue;
            }
            int maxSpec = BasaltModelInspector.MaxSpec(modelInfo);
            if (tuning.Spec >= 0)
            {
                tuning.Spec = maxSpec > 0 ? Math.Max(0, Math.Min(maxSpec, tuning.Spec)) : 0;
            }
            if (effective.TryGetValue("suffix-draft", out value) &&
                BasaltModelInspector.SupportsSuffixDraft(modelInfo))
            {
                tuning.SuffixDraft = Convert.ToInt32(value);
            }
            else
            {
                tuning.SuffixDraft = tuning.DefaultSuffixValue;
            }
            if (tuning.Spec < 0)
            {
                // Following the engine means not sending a suffix override.
                tuning.SuffixDraft = 0;
            }
            if (tuning.SupportsDrafterChoice && effective.TryGetValue("drafter", out value))
            {
                string drafter = Convert.ToString(value);
                if (IsDrafterChoice(drafter)) tuning.Drafter = drafter;
            }
            if (tuning.SupportsDraftExperts &&
                effective.TryGetValue("draft-experts", out value))
            {
                int experts;
                if (int.TryParse(Convert.ToString(value), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out experts) &&
                    IsDraftExpertsChoice(experts))
                {
                    tuning.DraftExperts = experts;
                }
            }
            if (tuning.SupportsMtpMaxT &&
                effective.TryGetValue("mtp-max-t", out value))
            {
                int maxT;
                if (int.TryParse(Convert.ToString(value), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out maxT))
                {
                    tuning.MtpMaxT = Math.Max(0, Math.Min(16, maxT));
                }
            }
            if (tuning.SupportsMtpWindow &&
                effective.TryGetValue("mtp-window", out value))
            {
                int window;
                if (int.TryParse(Convert.ToString(value), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out window) && window >= 0)
                {
                    tuning.MtpWindow = Math.Min(1048576, window);
                }
            }
            if (tuning.SupportsExpertCache)
            {
                object expertResidentValue;
                bool hasExpertResident = effective.TryGetValue("resident-experts",
                    out expertResidentValue);
                object cpuValue;
                bool residentCpu = effective.TryGetValue("resident-cpu-experts", out cpuValue) &&
                    ReadBool(cpuValue, false);
                object mmapValue;
                bool mmap = effective.TryGetValue("mmap-experts", out mmapValue) &&
                    ReadBool(mmapValue, false);
                if (hasExpertResident)
                {
                    // An explicit true is the strongest signal: a resident
                    // config may also carry mmap-experts=true because the
                    // resident mode itself maps the file first.
                    tuning.ResidentExperts = ReadBool(expertResidentValue, true);
                }
                else if (residentCpu)
                {
                    tuning.ResidentExperts = true;
                }
                else
                {
                    // Missing resident-experts is the engine default only when
                    // no explicit file-mapping opt-out is present.
                    tuning.ResidentExperts = !mmap;
                }
                tuning.AdaptSwaps = ReadInt(effective, "adapt-swaps", 96, 0, 4096);
                tuning.ResidentBudgetGib = ReadInt(effective, "resident-budget-gib", 0, 0, 1024);
            }
            else
            {
                tuning.ResidentExperts = false;
                tuning.AdaptSwaps = 0;
                tuning.ResidentBudgetGib = 0;
            }
            if (tuning.SupportsPleIo)
            {
                tuning.PleIo = "direct";
                if (effective.TryGetValue("ple-io", out value))
                {
                    string text = Convert.ToString(value).Trim().ToLowerInvariant();
                    if (text == "ram") tuning.PleIo = "ram";
                    else if (text == "direct") tuning.PleIo = "direct";
                }
            }
            else
            {
                tuning.PleIo = "direct";
            }
            tuning.PleInflight = tuning.SupportsPleInflight
                ? ReadInt(effective, "ple-inflight", 256, 1, 4096)
                : 0;
            tuning.PoolWorkers = ReadInt(effective, "pool-workers", -1, -1, int.MaxValue);
            tuning.ConversationSlots = ReadInt(effective, "conversation-cache-slots", -1, -1, int.MaxValue);
            tuning.ConversationMinFreeMib = ReadInt(effective, "conversation-cache-min-free-mib", -1, -1, int.MaxValue);
            tuning.ConversationCacheMib = tuning.SupportsConversationCache
                ? ReadInt(effective, "conversation-cache-mib", 0, 0, 1048576)
                : 0;
            tuning.ConversationCacheDiskMib = tuning.SupportsConversationCache
                ? ReadInt(effective, "conversation-cache-disk-mib", 0, 0, 1048576)
                : 0;
            // Every other knob is read from the effective dict (the model
            // entry wins, the engine section fills the gap). max-running
            // alone read the model entry only, so a value that lived in the
            // engine section — the shape ApplyModelProfile leaves behind when
            // it removes the engine-level key — was invisible here and the
            // field fell back to the default 1. Read the same dict.
            if (effective.TryGetValue("max-running", out value))
            {
                int maxRunning;
                if (int.TryParse(Convert.ToString(value), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out maxRunning))
                {
                    tuning.MaxRunning = Math.Max(1, Math.Min(tuning.MaxRunningLimit, maxRunning));
                }
            }
            if (effective.TryGetValue("prefill-cpu-share", out value) &&
                tuning.SupportsPrefillCpuShare)
            {
                double share;
                if (double.TryParse(Convert.ToString(value), NumberStyles.Float,
                        CultureInfo.InvariantCulture, out share))
                {
                    // The engine uses 0..1. Older hand-written configs may use
                    // a percentage; accepting both avoids turning 0.6 into 60.
                    double percent = share <= 1.0001 ? share * 100.0 : share;
                    tuning.PrefillCpuSharePercent = Math.Max(0,
                        Math.Min(100, (int)Math.Round(percent)));
                }
            }
            else if (tuning.SupportsPrefillCpuShare)
            {
                // The engine's own default: CPU computes 60% of the streamed
                // prompt experts. A missing field must not silently mean 0.
                tuning.PrefillCpuSharePercent = 60;
            }
            else
            {
                tuning.PrefillCpuSharePercent = 0;
            }
            // reasoning-effort / thinking-loop-tokens / thinking-max-codeblocks
            // / reasoning-budget-tokens / answer-room were read above from the
            // effective dict before it was merged with the model entry.
            return tuning;
        }

        // Reasoning strength keys are MODEL_OPTIONS of the Python server's
        // config schema. The values themselves come from the effective dict
        // (model entry wins over the engine section), which the caller
        // assembles right after this.
        internal static void ReadReasoningStrength(EngineTuning tuning, string root,
            Dictionary<string, object> effective)
        {
            // These knobs are served by the Python server (serve/config.py)
            // and are NOT flags of the engine binary, so the engine's --help
            // never documents them — even on a server build that fully
            // supports them. The old probe treated their absence from --help
            // as "unsupported": the installed engine lists --max-context (an
            // engine flag), so helpAvailable stayed true, and since none of
            // the five reasoning keys ever appear in --help, the whole card
            // was hidden on every real install. The config schema is the
            // authoritative source here: these keys exist in every documented
            // build, so support is assumed and the card always shows. A
            // positive engine --help entry can only confirm a knob; it can
            // never contradict the schema. The values themselves come from
            // the effective dict (model entry wins over the engine section).
            bool schemaSupported = true;
            tuning.SupportsReasoningEffort = schemaSupported;
            tuning.SupportsThinkingLoopTokens = schemaSupported;
            tuning.SupportsThinkingMaxCodeblocks = schemaSupported;
            tuning.SupportsReasoningBudgetTokens = schemaSupported;
            tuning.SupportsAnswerRoom = schemaSupported;
            if (tuning.SupportsReasoningEffort)
            {
                object value;
                if (effective != null && effective.TryGetValue("reasoning-effort", out value))
                {
                    string text = Convert.ToString(value).Trim().ToLowerInvariant();
                    if (IsReasoningEffortChoice(text)) tuning.ReasoningEffort = text;
                }
            }
            if (tuning.SupportsThinkingLoopTokens)
            {
                object value;
                if (effective != null && effective.TryGetValue("thinking-loop-tokens", out value))
                {
                    int parsed;
                    if (int.TryParse(Convert.ToString(value), NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out parsed))
                    {
                        tuning.ThinkingLoopTokens = Math.Max(0, Math.Min(65536, parsed));
                    }
                }
            }
            if (tuning.SupportsThinkingMaxCodeblocks)
            {
                tuning.ThinkingMaxCodeblocks = effective != null &&
                    effective.ContainsKey("thinking-max-codeblocks")
                    ? ReadInt(effective, "thinking-max-codeblocks", 0, 0, 4096)
                    : 0;
            }
            if (tuning.SupportsReasoningBudgetTokens)
            {
                object value;
                if (effective != null && effective.TryGetValue("reasoning-budget-tokens", out value))
                {
                    int parsed;
                    if (int.TryParse(Convert.ToString(value), NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out parsed))
                    {
                        tuning.ReasoningBudgetTokens = Math.Max(0, parsed);
                    }
                }
            }
            if (tuning.SupportsAnswerRoom)
            {
                object value;
                if (effective != null && effective.TryGetValue("answer-room", out value))
                {
                    string text = Convert.ToString(value).Trim().ToLowerInvariant();
                    int parsed;
                    if (text == "auto" ||
                        (int.TryParse(text, NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out parsed) && parsed >= 0))
                    {
                        tuning.AnswerRoom = text;
                    }
                }
            }
        }

        // "" = not chosen (omit); "auto" = the engine sentinel; a number
        // string is a fixed token reservation. Anything else is normalized
        // to "" so a hand-edited config can never write a bad value.
        internal static string NormalizeAnswerRoom(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "";
            string text = value.Trim().ToLowerInvariant();
            if (text == "auto") return "auto";
            int parsed;
            if (int.TryParse(text, NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out parsed) && parsed >= 0)
            {
                return parsed.ToString(CultureInfo.InvariantCulture);
            }
            return "";
        }

        internal static bool IsReasoningEffortChoice(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            string text = value.Trim().ToLowerInvariant();
            return text == "none" || text == "low" || text == "medium" ||
                text == "high" || text == "xhigh" || text == "max";
        }

        private static string NormalizePrefillValue(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return "auto";
            }
            string text = value.Trim();
            if (string.Equals(text, "auto", StringComparison.OrdinalIgnoreCase))
            {
                return "auto";
            }
            if (text.StartsWith("auto:", StringComparison.OrdinalIgnoreCase))
            {
                int ceiling;
                if (int.TryParse(text.Substring(5).Trim(), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out ceiling) && ceiling > 0)
                {
                    return "auto:" + ceiling.ToString(CultureInfo.InvariantCulture);
                }
            }
            int fixedValue;
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture,
                    out fixedValue) && fixedValue > 0)
            {
                return fixedValue.ToString(CultureInfo.InvariantCulture);
            }
            return "auto";
        }

        private static int ReadInt(Dictionary<string, object> values, string key,
            int fallback, int minimum, int maximum)
        {
            object value;
            if (values == null || !values.TryGetValue(key, out value))
            {
                return fallback;
            }
            int parsed;
            if (!int.TryParse(Convert.ToString(value), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out parsed))
            {
                return fallback;
            }
            return Math.Max(minimum, Math.Min(maximum, parsed));
        }

        private static bool ReadBool(object value, bool fallback)
        {            if (value == null)
            {
                return fallback;
            }
            string text = Convert.ToString(value).Trim();
            bool parsed;
            if (bool.TryParse(text, out parsed))
            {
                return parsed;
            }
            if (text == "1" ||
                string.Equals(text, "yes", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(text, "on", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (text == "0" ||
                string.Equals(text, "no", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(text, "off", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            return fallback;
        }

        public static EngineTuning CreateDefaults(string root, string modelPath = null)
        {
            return CreateDefaults(root, modelPath, null);
        }

        public static EngineTuning CreateDefaults(string root, string modelPath, string alias)
        {
            var tuning = new EngineTuning();
            tuning.ModelAlias = alias;
            if (string.IsNullOrWhiteSpace(modelPath))
            {
                string path = FindConfig(root);
                if (path == null)
                {
                    return tuning;
                }
                var doc = LauncherConfig.Read(path);
                var models = (IList)doc["models"];
                if (models == null || models.Count == 0)
                {
                    return tuning;
                }
                var model = (Dictionary<string, object>)models[0];
                modelPath = ResolveModel(root, Convert.ToString(model["model"]));
                if (string.IsNullOrWhiteSpace(alias))
                {
                    tuning.ModelAlias = ModelIdentity.AliasOf(model, root);
                }
            }
            if (string.IsNullOrWhiteSpace(modelPath))
            {
                return tuning;
            }
            BasaltModelInfo info = BasaltModelInspector.Inspect(modelPath);
            tuning.ModelAlias = EffectiveAlias(root, info, tuning.ModelAlias);
            tuning.ModelInfo = info;
            tuning.MaxRunningLimit = BasaltModelInspector.MaxRunning(info);
            tuning.DefaultSpecValue = BasaltModelInspector.DefaultSpec(info);
            tuning.DefaultSuffixValue = BasaltModelInspector.DefaultSuffix(info);
            tuning.DefaultVramReserveMib = BasaltModelInspector.DefaultVramReserve(info);
            tuning.MinKvResidentTokens = BasaltModelInspector.MinKvResident(info);
            tuning.VramReserveMib = tuning.DefaultVramReserveMib;
            tuning.RamReserveMib = BasaltModelInspector.DefaultRamReserve(info);
            tuning.Spec = info != null && info.Valid && info.HasDrafter ? -1 : 0;
            tuning.SuffixDraft = tuning.Spec < 0 ? 0 : tuning.DefaultSuffixValue;
            tuning.SupportsDrafterChoice = BasaltModelInspector.SupportsDrafterChoice(info);
            tuning.SupportsDraftExperts = BasaltModelInspector.SupportsDraftExperts(info);
            tuning.DefaultDraftExperts = BasaltModelInspector.DefaultDraftExperts(info);
            tuning.DraftExperts = tuning.DefaultDraftExperts;
            tuning.SupportsMtpMaxT = BasaltModelInspector.SupportsMtpMaxT(info);
            tuning.SupportsMtpWindow = BasaltModelInspector.SupportsMtpWindow(info);
            tuning.Drafter = "";
            tuning.MtpMaxT = 0;
            tuning.MtpWindow = 32768;
            tuning.SupportsExpertCache = BasaltModelInspector.SupportsExpertResidency(info);
            tuning.ResidentExperts = tuning.SupportsExpertCache;
            tuning.AdaptSwaps = tuning.SupportsExpertCache ? 96 : 0;
            tuning.ResidentBudgetGib = 0;
            tuning.SupportsPleIo = BasaltModelInspector.SupportsPleIo(info);
            tuning.PleIo = "direct";
            tuning.SupportsPleInflight = BasaltModelInspector.SupportsPleInflight(info);
            tuning.PleInflight = tuning.SupportsPleInflight ? 256 : 0;
            tuning.SupportsConversationCache = info != null && info.Valid;
            tuning.ConversationCacheMib = 0;
            tuning.ConversationCacheDiskMib = 0;
            // Reasoning strength defaults: no effort key (template decides),
            // engine-default loop cap, no code-block cap, a concrete 8192
            // thinking budget (not "follow engine"), "auto" answer room.
            // The knobs are config-schema keys served by the Python server,
            // so the support flags default to true.
            tuning.SupportsReasoningEffort = true;
            tuning.SupportsThinkingLoopTokens = true;
            tuning.SupportsThinkingMaxCodeblocks = true;
            tuning.SupportsReasoningBudgetTokens = true;
            tuning.SupportsAnswerRoom = true;
            tuning.ReasoningEffort = "";
            tuning.ThinkingLoopTokens = 256;
            tuning.ThinkingMaxCodeblocks = 0;
            tuning.ReasoningBudgetTokens = 8192;
            tuning.AnswerRoom = "";
            if (info != null && info.Valid)
            {
                string kv = BasaltModelInspector.DefaultKv(info);
                string[] supportedKv = BasaltModelInspector.SupportedKvValues(info);
                if (string.IsNullOrWhiteSpace(kv) ||
                    Array.FindIndex(supportedKv, x => string.Equals(x, kv,
                        StringComparison.OrdinalIgnoreCase)) < 0)
                {
                    kv = supportedKv[0];
                }
                tuning.Kv = kv;
                tuning.MaxRunning = 1;
                tuning.SupportsPrefillCpuShare = BasaltModelInspector.SupportsPrefillCpuShare(info);
                tuning.PrefillCpuSharePercent = tuning.SupportsPrefillCpuShare ? 60 : 0;
            }
            // Reset should return to the recommended adaptive KV window, not
            // disable streaming and force every KV page into VRAM.
            tuning.KvResidentAuto = true;
            tuning.KvResidentTokens = -1;
            return tuning;
        }

        internal static bool SupportsPoolWorkers(BasaltModelInfo info, string root)
        {
            return BasaltModelInspector.IsKnownArchitecture(info) && info.HasExperts &&
                EngineCapabilities.SupportsFlag(root, "pool-workers");
        }

        public int Save(string root)
        {
            return Save(root, null, ModelAlias);
        }

        public int Save(string root, string modelPath)
        {
            return Save(root, modelPath, null);
        }

        public int Save(string root, string modelPath, string alias)
        {
            string prefillText = NormalizePrefillValue(Prefill);
            int prefillValue;
            object prefill = prefillText.StartsWith("auto", StringComparison.OrdinalIgnoreCase)
                ? (object)prefillText
                : int.TryParse(prefillText, NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out prefillValue)
                    ? (object)prefillValue
                    : "auto";
            string precision = Kv;
            var previous = new Dictionary<string, string>();
            var pending = new Dictionary<string, string>();
            string targetPath = string.IsNullOrWhiteSpace(modelPath)
                ? null
                : Path.GetFullPath(modelPath);

            foreach (string name in SetupWizardForm.ContextConfigs)
            {
                string path = Path.Combine(root, name);
                if (!File.Exists(path)) continue;
                var doc = LauncherConfig.Read(path);
                var models = doc["models"] as IList;
                if (models == null || models.Count == 0) continue;
                var selected = targetPath == null
                    ? (models.Count == 1 ? models[0] as Dictionary<string, object> : null)
                    : ModelIdentity.Find(models, root, targetPath, alias);
                if (selected == null)
                {
                    // This preset has no entry for the selected model. Skip it
                    // instead of falling back to the first, unrelated model.
                    continue;
                }

                string entryModelPath = ResolveModel(root, Convert.ToString(selected["model"]));
                BasaltModelInfo info = BasaltModelInspector.Inspect(entryModelPath);
                bool known = BasaltModelInspector.IsKnownArchitecture(info);
                var engine = LauncherConfig.Section(doc, "engine");
                var target = new TuningTarget(engine, selected, models);

                target.Set("vram-reserve-mib", VramReserveMib);
                target.Set("ram-reserve-mib", RamReserveMib);
                target.SetOptional("conversation-cache-mib", ConversationCacheMib);
                target.SetOptional("conversation-cache-disk-mib", ConversationCacheDiskMib);
                if (SupportsPoolWorkers(info, root))
                    target.Set("pool-workers", PoolWorkers > 0 ? (object)PoolWorkers : null);
                if (info != null && info.Valid && EngineCapabilities.SupportsFlag(root, "conversation-cache-slots"))
                    target.Set("conversation-cache-slots", ConversationSlots  >= 0 ? (object)ConversationSlots : null);
                if (info != null && info.Valid && EngineCapabilities.SupportsFlag(root, "conversation-cache-min-free-mib"))
                    target.Set("conversation-cache-min-free-mib", ConversationMinFreeMib  >= 0 ? (object)ConversationMinFreeMib : null);

                // Reasoning strength: the config schema is authoritative —
                // these keys are MODEL_OPTIONS in every documented build and
                // are served by the Python server, so the engine binary's
                // --help never lists them. The old probe treated their
                // absence from --help as "unsupported" and silently dropped
                // every key on save, which is how a real install lost the
                // whole card. Support is therefore assumed and the current
                // value always written (empty = remove the key), so a first
                // save is never silently lost. This mirrors the reader
                // (ReadReasoningStrength), so write and read stay in lockstep.
                if (!string.IsNullOrEmpty(ReasoningEffort) &&
                    IsReasoningEffortChoice(ReasoningEffort))
                    target.Set("reasoning-effort", (object)ReasoningEffort);
                else
                    target.Set("reasoning-effort", null);

                if (ThinkingLoopTokens >= 0)
                    target.Set("thinking-loop-tokens",
                        (object)Math.Max(0, Math.Min(65536, ThinkingLoopTokens)));
                else
                    target.Set("thinking-loop-tokens", null);

                if (ThinkingMaxCodeblocks > 0)
                    target.Set("thinking-max-codeblocks",
                        (object)Math.Max(0, Math.Min(4096, ThinkingMaxCodeblocks)));
                else
                    target.Set("thinking-max-codeblocks", null);

                if (ReasoningBudgetTokens >= 0)
                    target.Set("reasoning-budget-tokens",
                        (object)Math.Max(0, ReasoningBudgetTokens));
                else
                    target.Set("reasoning-budget-tokens", null);

                string room = NormalizeAnswerRoom(AnswerRoom);
                if (room.Length > 0) target.Set("answer-room", (object)room);
                else target.Set("answer-room", null);

                string modelKv = precision;
                if (known && !BasaltModelInspector.SupportsKv(info, modelKv))
                {
                    modelKv = BasaltModelInspector.DefaultKv(info);
                }
                bool prefillSupported = known && BasaltModelInspector.SupportsPrefill(info);
                if (known)
                {
                    if (!info.HasExperts)
                    {
                        target.Set("mmap-experts", null);
                        RemoveExpertCacheKeys(target);
                    }
                    if (!prefillSupported)
                    {
                        target.Set("prefill", null);
                        target.Set("prefill-cpu-share", null);
                    }
                    if (!BasaltModelInspector.SupportsPleIo(info))
                    {
                        target.Set("ple-io", null);
                        target.Set("ple-inflight", null);
                    }
                }
                if (known && string.IsNullOrWhiteSpace(BasaltModelInspector.DefaultKv(info)))
                {
                    // This dialect has no KV selector (GLM-5.3): remove it
                    // rather than writing a value the engine will not use.
                    target.SetEntryOnly("kv", null);
                    modelKv = null;
                }
                else if (!string.IsNullOrWhiteSpace(modelKv))
                {
                    // Keep the entry-level value authoritative; an old
                    // top-level kv must not survive and mask it.
                    target.SetEntryOnly("kv", modelKv);
                }

                if (info != null && info.Valid && info.HasDrafter)
                {
                    int maxSpec = BasaltModelInspector.MaxSpec(info);
                    int spec = Spec < 0 ? -1 :
                        (maxSpec > 0 ? Math.Max(0, Math.Min(maxSpec, Spec)) : 0);
                    if (spec < 0)
                    {
                        // Follow the engine: omit both keys instead of
                        // writing an explicit zero, which means "off".
                        target.Set("spec", null);
                        target.Set("suffix-draft", null);
                    }
                    else
                    {
                        target.Set("spec", spec);
                        if (BasaltModelInspector.SupportsSuffixDraft(info))
                        {
                            target.Set("suffix-draft", Math.Max(0, SuffixDraft));
                        }
                        else
                        {
                            target.Set("suffix-draft", null);
                        }
                    }
                }
                else
                {
                    target.Set("spec", null);
                    target.Set("suffix-draft", null);
                }

                if (known)
                {
                    if (BasaltModelInspector.SupportsDrafterChoice(info) &&
                        !string.IsNullOrWhiteSpace(Drafter) &&
                        IsDrafterChoice(Drafter) &&
                        BasaltModelInspector.HasDrafter(info, Drafter))
                    {
                        target.Set("drafter", Drafter.Trim().ToLowerInvariant());
                    }
                    else
                    {
                        target.Set("drafter", null);
                    }
                    if (BasaltModelInspector.SupportsDraftExperts(info))
                    {
                        int draftExperts = IsDraftExpertsChoice(DraftExperts)
                            ? DraftExperts
                            : BasaltModelInspector.DefaultDraftExperts(info);
                        target.Set("draft-experts", draftExperts);
                    }
                    else
                    {
                        target.Set("draft-experts", null);
                    }
                    if (BasaltModelInspector.SupportsMtpMaxT(info))
                    {
                        // 0 is a legal value ("follow --spec"), not "unset":
                        // keep the key so a later save does not erase it.
                        target.Set("mtp-max-t", Math.Max(0, Math.Min(16, MtpMaxT)));
                    }
                    else
                    {
                        target.Set("mtp-max-t", null);
                    }
                    if (BasaltModelInspector.SupportsMtpWindow(info))
                    {
                        target.Set("mtp-window", Math.Max(0, Math.Min(1048576, MtpWindow)));
                    }
                    else
                    {
                        target.Set("mtp-window", null);
                    }
                    if (BasaltModelInspector.SupportsExpertResidency(info))
                    {
                        if (ResidentExperts)
                        {
                            target.Set("resident-experts", true);
                            target.Set("mmap-experts", null);
                            target.Set("adapt-swaps", Math.Max(0, Math.Min(4096, AdaptSwaps)));
                            if (ResidentBudgetGib > 0)
                            {
                                target.Set("resident-budget-gib",
                                    Math.Max(0, Math.Min(1024, ResidentBudgetGib)));
                            }
                            else
                            {
                                target.Set("resident-budget-gib", null);
                            }
                        }
                        else
                        {
                            // resident-experts=false alone is parsed as "no
                            // flag"; mmap-experts is the explicit opt-out.
                            target.Set("resident-experts", false);
                            target.Set("mmap-experts", true);
                            target.Set("resident-cpu-experts", null);
                            target.Set("adapt-swaps", null);
                            target.Set("resident-budget-gib", null);
                        }
                    }
                    else
                    {
                        RemoveExpertCacheKeys(target);
                    }
                    if (BasaltModelInspector.SupportsPleIo(info))
                    {
                        target.Set("ple-io", string.Equals(PleIo, "ram",
                            StringComparison.OrdinalIgnoreCase) ? "ram" : "direct");
                        if (!string.Equals(PleIo, "ram", StringComparison.OrdinalIgnoreCase) &&
                            BasaltModelInspector.SupportsPleInflight(info))
                        {
                            target.Set("ple-inflight", Math.Max(1, Math.Min(4096, PleInflight)));
                        }
                        else
                        {
                            target.Set("ple-inflight", null);
                        }
                    }
                    else
                    {
                        target.Set("ple-io", null);
                        target.Set("ple-inflight", null);
                    }
                }

                bool canResident = BasaltModelInspector.CanUseKvResident(info, modelKv);
                int resident = canResident ? ResolveKvResidentTokens(modelKv) : 0;
                int minimum = BasaltModelInspector.MinKvResident(info);
                long cap = ContextCap(name, selected);
                if (resident > 0 && cap > 0)
                {
                    resident = (int)Math.Min((long)resident, cap);
                }
                // qwen4exp needs a resident budget of at least MinKvResident
                // (20480) even when the preset context is smaller: an 8 GB Ada
                // card runs an 8K context with a 20K paged cache. Flooring
                // after the cap keeps the flag instead of dropping it.
                if (resident > 0 && minimum > 0) resident = Math.Max(resident, minimum);
                if (canResident && resident > 0)
                {
                    target.Set("kv-resident", resident);
                }
                else
                {
                    target.Set("kv-resident", null);
                }

                if (prefillSupported)
                {
                    target.Set("prefill", prefill);
                    if (BasaltModelInspector.SupportsPrefillCpuShare(info))
                    {
                        object share = PrefillCpuSharePercent <= 0
                            ? (object)0
                            : Math.Round(PrefillCpuSharePercent / 100.0, 2);
                        target.Set("prefill-cpu-share", share);
                    }
                    else
                    {
                        target.Set("prefill-cpu-share", null);
                    }
                }
                else if (known)
                {
                    target.Set("prefill", null);
                    target.Set("prefill-cpu-share", null);
                }

                int limit = BasaltModelInspector.MaxRunning(info);
                if (limit <= 1)
                {
                    target.Set("max-running", null);
                }
                else
                {
                    target.Set("max-running", Math.Max(1, Math.Min(limit, MaxRunning)));
                }

                target.Verify();
                pending[path] = LauncherConfig.Serialize(doc);
                previous[path] = File.ReadAllText(path);
            }

            var written = new List<string>();
            try
            {
                foreach (var pair in pending)
                {
                    // Include the file before writing: a failed WriteAllText
                    // may already have truncated it, and that file needs the
                    // same byte-for-byte rollback as the earlier ones.
                    written.Add(pair.Key);
                    LauncherConfig.Write(pair.Key, pair.Value);
                }
            }
            catch
            {
                foreach (string path in written) LauncherConfig.Write(path, previous[path]);
                throw;
            }
            if (written.Count > 0)
            {
                try
                {
                    if (ModelInfo != null && ModelInfo.Valid)
                    {
                        SaveKvResidentSelection(root, ModelInfo,
                            EffectiveAlias(root, ModelInfo, ModelAlias),
                            KvResidentAuto, KvResidentTokens);
                    }
                    else
                    {
                        SaveKvResidentMode(KvResidentAuto);
                    }
                }
                catch
                {
                    // Preferences and presets are two stores. If the scoped
                    // preference cannot be written, put the presets back so a
                    // failed save does not leave half of the change active.
                    foreach (string path in written) LauncherConfig.Write(path, previous[path]);
                    throw;
                }
            }
            return written.Count;
        }

        private static void RemoveExpertCacheKeys(TuningTarget target)
        {
            target.Set("mmap-experts", null);
            target.Set("resident-experts", null);
            target.Set("resident-cpu-experts", null);
            target.Set("adapt-swaps", null);
            target.Set("peer-adapt-swaps", null);
            target.Set("resident-budget-gib", null);
        }

        /// <summary>
        /// Applies one tuning value to one model entry. A single-model preset
        /// keeps the flat "engine" shape older builds wrote. A preset that
        /// holds several models gets an entry-level override, and removing a
        /// value pushes the inherited engine value down into the other entries
        /// first, so their effective settings stay byte-for-byte the same.
        /// </summary>
        private sealed class TuningTarget
        {
            internal readonly Dictionary<string, object> Engine;
            private readonly Dictionary<string, object> selected;
            private readonly List<Dictionary<string, object>> others =
                new List<Dictionary<string, object>>();
            private readonly List<string> touched = new List<string>();
            private readonly Dictionary<string, List<object>> before =
                new Dictionary<string, List<object>>(StringComparer.OrdinalIgnoreCase);

            internal bool IsMulti { get; private set; }

            internal TuningTarget(Dictionary<string, object> engine,
                Dictionary<string, object> selected, IList models)
            {
                Engine = engine;
                this.selected = selected;
                IsMulti = models != null && models.Count > 1;
                if (models != null)
                {
                    foreach (object item in models)
                    {
                        var entry = item as Dictionary<string, object>;
                        if (entry != null && !ReferenceEquals(entry, selected))
                        {
                            others.Add(entry);
                        }
                    }
                }
            }

            internal void Set(string key, object value)
            {
                Snapshot(key);
                if (!IsMulti)
                {
                    if (value == null)
                    {
                        Engine.Remove(key);
                        selected.Remove(key);
                    }
                    else
                    {
                        Engine[key] = value;
                        if (selected.ContainsKey(key))
                        {
                            selected[key] = value;
                        }
                    }
                    return;
                }
                if (value == null)
                {
                    object inherited;
                    if (Engine.TryGetValue(key, out inherited))
                    {
                        foreach (Dictionary<string, object> other in others)
                        {
                            if (!other.ContainsKey(key)) other[key] = inherited;
                        }
                        Engine.Remove(key);
                    }
                    selected.Remove(key);
                }
                else
                {
                    selected[key] = value;
                }
            }

            internal void SetOptional(string key, int value)
            {
                Set(key, value > 0 ? (object)value : null);
            }

            internal void SetEntryOnly(string key, object value)
            {
                Snapshot(key);
                object inherited;
                if (Engine.TryGetValue(key, out inherited))
                {
                    foreach (Dictionary<string, object> other in others)
                    {
                        if (!other.ContainsKey(key)) other[key] = inherited;
                    }
                    Engine.Remove(key);
                }
                if (value == null) selected.Remove(key);
                else selected[key] = value;
            }

            internal void Verify()
            {
                if (!IsMulti) return;
                foreach (string key in touched)
                {
                    List<object> snapshots = before[key];
                    for (int i = 0; i < others.Count && i < snapshots.Count; i++)
                    {
                        object current = Effective(others[i], key);
                        if (!SameValue(snapshots[i], current))
                        {
                            throw new InvalidOperationException(
                                "保存会改变其它模型的 " + key + "，已取消本次保存。");
                        }
                    }
                }
            }

            private void Snapshot(string key)
            {
                if (string.IsNullOrEmpty(key) || before.ContainsKey(key)) return;
                touched.Add(key);
                var values = new List<object>();
                foreach (Dictionary<string, object> other in others)
                {
                    values.Add(Effective(other, key));
                }
                before[key] = values;
            }

            private object Effective(Dictionary<string, object> entry, string key)
            {
                object value;
                if (entry.TryGetValue(key, out value)) return value;
                if (Engine.TryGetValue(key, out value)) return value;
                return null;
            }
        }

        private static bool SameValue(object left, object right)
        {
            if (left == null && right == null) return true;
            if (left == null || right == null) return false;
            return string.Equals(
                Convert.ToString(left, CultureInfo.InvariantCulture),
                Convert.ToString(right, CultureInfo.InvariantCulture),
                StringComparison.OrdinalIgnoreCase);
        }

        private static string ResolveModel(string root, string model)
        {
            if (string.IsNullOrWhiteSpace(model)) return null;
            try
            {
                return Path.GetFullPath(Path.Combine(root, model));
            }
            catch
            {
                return model;
            }
        }

        private static long ContextCap(string configName, Dictionary<string, object> model)
        {
            object value;
            if (model != null && model.TryGetValue("max-context", out value))
            {
                long parsed;
                if (long.TryParse(Convert.ToString(value), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out parsed) && parsed > 0)
                {
                    return parsed;
                }
            }
            return SetupWizardForm.ContextTokensForConfig(configName);
        }

        private static int InferResidentTokens(string root, string modelPath, string alias)
        {
            int maximum = 0;
            if (string.IsNullOrWhiteSpace(root))
            {
                return maximum;
            }
            for (int i = 0; i < SetupWizardForm.ContextConfigs.Length; i++)
            {
                string path = Path.Combine(root, SetupWizardForm.ContextConfigs[i]);
                if (!File.Exists(path))
                {
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(modelPath) &&
                    !ConfigUsesModel(root, path, modelPath, alias))
                {
                    continue;
                }
                try
                {
                    var doc = LauncherConfig.Read(path);
                    var engine = LauncherConfig.Section(doc, "engine");
                    var model = SelectModel(root, doc["models"] as IList, modelPath, alias);
                    var effective = new Dictionary<string, object>(engine);
                    if (model != null)
                    {
                        foreach (var pair in model) effective[pair.Key] = pair.Value;
                    }
                    int value = ReadInt(effective, "kv-resident", 0, 0, int.MaxValue);
                    if (value > maximum) maximum = value;
                }
                catch
                {
                }
            }
            return maximum;
        }

        private static string FindConfigForModel(string root, string modelPath, string alias)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                return null;
            }
            if (string.IsNullOrWhiteSpace(modelPath))
            {
                return FindConfig(root);
            }
            string preferred = Path.Combine(root, "basalt_config.json");
            if (File.Exists(preferred) && ConfigUsesModel(root, preferred, modelPath, alias))
            {
                return preferred;
            }
            for (int i = 0; i < SetupWizardForm.ContextConfigs.Length; i++)
            {
                string path = Path.Combine(root, SetupWizardForm.ContextConfigs[i]);
                if (File.Exists(path) && ConfigUsesModel(root, path, modelPath, alias))
                {
                    return path;
                }
            }
            return null;
        }

        private static Dictionary<string, object> SelectModel(string root, IList models,
            string modelPath, string alias)
        {
            if (models == null || models.Count == 0)
            {
                return null;
            }
            if (string.IsNullOrWhiteSpace(modelPath))
            {
                return models[0] as Dictionary<string, object>;
            }
            var found = ModelIdentity.Find(models, root, modelPath, alias);
            // Without an alias, legacy configs without alias fields still
            // match by path. ModelIdentity handles the per-entry alias check.
            return found;
        }

        private static bool ConfigUsesModel(string root, string configPath, string modelPath,
            string alias)
        {
            try
            {
                var doc = LauncherConfig.Read(configPath);
                var models = doc["models"] as IList;
                if (models == null)
                {
                    return false;
                }
                return ModelIdentity.Find(models, root, modelPath, alias) != null;
            }
            catch
            {
            }
            return false;
        }

        private static string FindConfig(string root)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                return null;
            }
            string preferred = Path.Combine(root, "basalt_config.json");
            if (File.Exists(preferred))
            {
                return preferred;
            }
            for (int i = 0; i < SetupWizardForm.ContextConfigs.Length; i++)
            {
                string path = Path.Combine(root, SetupWizardForm.ContextConfigs[i]);
                if (File.Exists(path))
                {
                    return path;
                }
            }
            return null;
        }

    }

    /// <summary>
    /// Windows power-plan switching for the guided tuning presets. Plan GUIDs
    /// differ per machine (OEM plans like "beast mode"), so enumerate at run
    /// time and match by name, falling back to the built-in GUIDs.
    /// </summary>
    internal static class PowerPlan
    {
        internal const string Balanced = "381b4222-f694-41f0-9685-ff5bb260df2e";
        internal const string HighPerformance = "8c5e7fda-b8ef-4839-80c2-4bf687e6f530";
        internal const string PowerSaver = "a1841308-3541-4fab-bc81-f71556f20b4a";

        // Test hook: when set, Run() executes this command instead of
        // powercfg.exe so the button-repair logic can be verified without
        // touching the machine's real plans.
        internal static Func<string, int, string> RunnerOverride;

        private static string Run(string args, int timeoutMs)
        {
            if (RunnerOverride != null) return RunnerOverride(args, timeoutMs);
            try
            {
                var psi = new ProcessStartInfo(
                    Path.Combine(Environment.SystemDirectory, "powercfg.exe"), args)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (var p = Process.Start(psi))
                {
                    if (p == null) return "";
                    if (!p.WaitForExit(timeoutMs))
                    {
                        try { p.Kill(); } catch { }
                        return "";
                    }
                    return p.StandardOutput.ReadToEnd() ?? "";
                }
            }
            catch
            {
                return "";
            }
        }

        internal static string ActiveGuid()
        {
            string text = Run("/getactivescheme", 3000);
            Match m = Regex.Match(text,
                "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
            return m.Success ? m.Value.ToLowerInvariant() : "";
        }

        internal static string ActiveName()
        {
            string text = Run("/getactivescheme", 3000);
            int open = text.IndexOf('(');
            int close = text.LastIndexOf(')');
            if (open >= 0 && close > open) return text.Substring(open + 1, close - open - 1).Trim();
            return "";
        }

        private static List<KeyValuePair<string, string>> ListPlans()
        {
            var byName = new List<KeyValuePair<string, string>>();
            foreach (Match line in Regex.Matches(Run("/list", 3000),
                "GUID:\\s*([0-9a-fA-F\\-]{36})\\s*\\(([^)]*)\\)"))
            {
                byName.Add(new KeyValuePair<string, string>(
                    line.Groups[2].Value.Trim(),
                    line.Groups[1].Value.ToLowerInvariant()));
            }
            return byName;
        }

        // Maps the Windows power tier to the plan keywords used by Apply and
        // by the CPU-power dropdown alignment. Shared so both can never drift.
        // Tier 0 = 100W+ (beast/high), 1 = 65W high, 2 = 45W balanced,
        // 3 = 20W saver. 65W shares the high-performance keyword set, so on a
        // machine without a distinct "65W/高性能" plan it aligns to the same
        // plan as 100W (the best available match).
        internal static string[] TierKeywords(int tier)
        {
            if (tier == 0) return new[] { "野兽", "高性能", "最佳性能", "卓越性能", "高表现", "performance", "high" };
            if (tier == 1) return new[] { "65W", "高性能", "高表现", "最佳性能", "performance", "high" };
            if (tier == 2) return new[] { "均衡模式", "平衡", "balanced" };
            return new[] { "节能", "低功耗", "省电", "power saver" };
        }

        // kind: 0 = balanced, 1 = high performance, 2 = power saver
        internal static bool Apply(int kind, out string name)
        {
            name = "";
            string target = "";
            var byName = ListPlans();
            Func<string[], string> pick = keys =>
            {
                foreach (string key in keys)
                {
                    foreach (var kv in byName)
                    {
                        if (kv.Key.IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0)
                            return kv.Value;
                    }
                }
                return "";
            };
            if (kind == 1)
            {
                target = pick(TierKeywords(0));
                if (string.IsNullOrEmpty(target)) target = HighPerformance;
            }
            else if (kind == 2)
            {
                target = pick(TierKeywords(3));
                if (string.IsNullOrEmpty(target)) target = PowerSaver;
            }
            else
            {
                target = pick(TierKeywords(2));
                if (string.IsNullOrEmpty(target)) target = Balanced;
            }
            if (string.IsNullOrEmpty(target)) return false;
            // Capture the user's button preferences BEFORE switching so a plan
            // whose button settings were reset (or never carried them) cannot
            // silently change what the power button does.
            string restoreJson = CaptureButtonState();
            Run("/setactive " + target, 3000);
            foreach (var kv in byName)
            {
                if (string.Equals(kv.Value, target, StringComparison.OrdinalIgnoreCase))
                {
                    name = kv.Key;
                    break;
                }
            }
            if (string.IsNullOrEmpty(name)) name = ActiveName();
            RestoreButtonState(target, restoreJson);
            return true;
        }

        // ---- power-button preference keeper -------------------------------
        // Windows stores button actions per plan. When the control panel
        // switches the active plan, the new plan's OWN button settings take
        // effect: an OEM plan (e.g. the Lenovo "野兽模式" template) that never
        // had the user's edits will run the power button as 睡眠 even though
        // the Settings app shows 关闭屏幕 for the plan the user configured.
        // The fix remembers the user's button/LID choices on every switch and
        // re-applies them to the plan that just became active.

        // SUB_BUTTONS setting GUIDs whose values must survive a plan switch.
        internal const string ButtonsSubgroup =
            "4f971e89-eebd-4455-a8de-9e59040e7347";
        private static readonly string[] ButtonSettingGuids =
        {
            // Physical power button (PBUTTONACTION)
            "7f6fbc7d-0b45-45a4-9a18-1ffa283d4c61",
            // Sleep button (SBUTTONACTION)
            "96996bc0-ad50-47ec-923b-6f41874dd9eb",
            // Start-menu power button (UIBUTTONACTION)
            "a7066653-8d6c-40a8-910e-a1f54b84c7e5",
            // Lid close action (LIDACTION)
            "7648efa3-dd9c-4e3e-b566-50f929386280"
        };

        private const string ButtonStateKey = "power_buttons";

        // Reads the AC/DC index of every tracked button setting on the
        // currently active plan and serialises it as a JSON object
        // {"<scheme>|<setting>": "<ac>,<dc>", ...}. Returns "" when nothing
        // readable exists so the caller can skip the restore.
        internal static string CaptureButtonState()
        {
            string active = ActiveGuid();
            if (string.IsNullOrEmpty(active)) return "";
            var doc = new Dictionary<string, string>();
            foreach (string setting in ButtonSettingGuids)
            {
                string text = Run("/query " + active + " " + ButtonsSubgroup + " " + setting, 3000);
                int ac = ReadSettingIndex(text, "交流");
                int dc = ReadSettingIndex(text, "直流");
                if (ac < 0 && dc < 0) continue;   // setting absent on this plan
                doc[active + "|" + setting] =
                    (ac < 0 ? 0 : ac).ToString(CultureInfo.InvariantCulture) + "," +
                    (dc < 0 ? ac : dc).ToString(CultureInfo.InvariantCulture);
            }
            if (doc.Count == 0) return "";
            return new System.Web.Script.Serialization.JavaScriptSerializer()
                .Serialize(doc);
        }

        // Parses "当前交流电源设置索引: 0x00000000" style lines. The label is
        // matched on the Chinese powercfg output; the English fallback keys
        // on "AC/DC" + "Index". Returns -1 when absent.
        private static int ReadSettingIndex(string text, string label)
        {
            if (string.IsNullOrEmpty(text)) return -1;
            foreach (string line in text.Split('\n'))
            {
                string trimmed = line.Trim();
                int at = trimmed.IndexOf(label, StringComparison.Ordinal);
                if (at < 0) continue;
                int colon = trimmed.IndexOf(':', at);
                if (colon < 0) continue;
                string value = trimmed.Substring(colon + 1).Trim();
                int parsed;
                if (int.TryParse(value, NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out parsed))
                    return parsed;
                if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(value.Substring(2), NumberStyles.HexNumber,
                        CultureInfo.InvariantCulture, out parsed))
                    return parsed;
            }
            return -1;
        }

        // Persists the user's button choices and re-applies them to the plan
        // that just became active:
        //  1. Merge the captured values into the stored preference (the
        //     freshest reading of the plan the user last configured wins).
        //  2. If the NEW plan has its own recorded values, re-apply those;
        //     otherwise re-apply the freshest captured values so the machine
        //     keeps behaving the way the user configured, whatever plan the
        //     control panel happens to activate.
        // Never throws: a failed restore must not block the switch.
        private static void RestoreButtonState(string targetGuid, string capturedJson)
        {
            try
            {
                var captured = DeserializeButtonState(capturedJson);
                var stored = DeserializeButtonState(LauncherStorage.ReadValue(
                    LauncherStorage.PrefsReadPath, ButtonStateKey));
                foreach (var pair in captured)
                    stored[pair.Key] = pair.Value;
                if (stored.Count > 0)
                {
                    LauncherStorage.UpdateValues(LauncherStorage.PrefsWritePath,
                        new[] { new KeyValuePair<string, string>(ButtonStateKey,
                            new System.Web.Script.Serialization.JavaScriptSerializer()
                                .Serialize(stored)) });
                }
                Dictionary<string, string> apply = null;
                foreach (var pair in stored)
                {
                    string[] head = pair.Key.Split('|');
                    if (head.Length == 2 &&
                        string.Equals(head[0], targetGuid, StringComparison.OrdinalIgnoreCase))
                    {
                        apply = stored;
                        break;
                    }
                }
                if (apply == null) apply = stored;
                if (apply == null || apply.Count == 0) return;
                foreach (var pair in apply)
                {
                    string[] head = pair.Key.Split('|');
                    if (head.Length != 2) continue;
                    string setting = head[1];
                    string[] indexes = (pair.Value ?? "").Split(',');
                    if (indexes.Length != 2) continue;
                    int ac, dc;
                    if (!int.TryParse(indexes[0], NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out ac)) continue;
                    if (!int.TryParse(indexes[1], NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out dc)) continue;
                    Run("/setacvalueindex " + targetGuid + " " + ButtonsSubgroup +
                        " " + setting + " " + ac.ToString(CultureInfo.InvariantCulture), 3000);
                    Run("/setdcvalueindex " + targetGuid + " " + ButtonsSubgroup +
                        " " + setting + " " + dc.ToString(CultureInfo.InvariantCulture), 3000);
                }
                Run("/setactive " + targetGuid, 3000);
            }
            catch
            {
            }
        }

        private static Dictionary<string, string> DeserializeButtonState(string json)
        {
            var result = new Dictionary<string, string>();
            if (string.IsNullOrWhiteSpace(json)) return result;
            try
            {
                var doc = new System.Web.Script.Serialization.JavaScriptSerializer()
                    .Deserialize<Dictionary<string, string>>(json);
                if (doc != null)
                    foreach (var pair in doc)
                        if (!string.IsNullOrWhiteSpace(pair.Key))
                            result[pair.Key] = pair.Value ?? "";
            }
            catch
            {
                result.Clear();
            }
            return result;
        }

        // One-shot migration: for users upgrading from a build without the
        // keeper, seed the preference from the CURRENTLY active plan's button
        // settings so their configured actions survive the next switch.
        internal static void EnsureButtonPreferenceSeeded()
        {
            try
            {
                string existing = LauncherStorage.ReadValue(
                    LauncherStorage.PrefsReadPath, ButtonStateKey);
                if (!string.IsNullOrWhiteSpace(existing)) return;
                string captured = CaptureButtonState();
                if (string.IsNullOrEmpty(captured)) return;
                LauncherStorage.UpdateValues(LauncherStorage.PrefsWritePath,
                    new[] { new KeyValuePair<string, string>(ButtonStateKey, captured) });
            }
            catch
            {
            }
        }

        // Detects which CPU-power dropdown tier matches the currently active
        // Windows power plan, so the guided UI can align with reality instead
        // of showing a stale default. Returns -1 when the active plan cannot
        // be matched to any tier (or powercfg is unavailable).
        internal static int ActiveTier()
        {
            string active = ActiveGuid();
            if (string.IsNullOrEmpty(active)) return -1;
            foreach (var plan in ListPlans())
            {
                if (!string.Equals(plan.Value, active, StringComparison.OrdinalIgnoreCase))
                    continue;
                string name = plan.Key ?? "";
                // Tiers are checked best-match-first so a "野兽/高性能" plan
                // never resolves to the weaker 65W tier it also contains.
                for (int tier = 0; tier <= 3; tier++)
                {
                    foreach (string key in TierKeywords(tier))
                    {
                        if (name.IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0)
                            return tier;
                    }
                }
            }
            return -1;
        }
    }

    /// <summary>
    /// A guided tuning preset: one goal plus the machine's CPU power budget
    /// maps to a complete set of engine parameters.
    /// </summary>
    internal sealed class TuningPreset
    {
        public string Name;
        public string Kv;
        public int ResidentCells;       // 0 = auto
        public int Spec;                // -1 = follow engine
        public int SuffixDraft;
        public string Prefill;          // "auto" or fixed chunk
        public int MaxRunning;
        public int VramReserveMib;
        public int RamReserveMib;
        public bool ResidentExperts;
        public int AdaptSwaps;
        public string PleIo;
        public int CpuShare100W;
        public bool LongContext;
        public int ContextTokens;
        public string Hint;
        // Reasoning strength paired with the preset. "" = the key is left out
        // (the engine template decides). The reasoning goal raises effort and
        // caps the thinking loop; performance and balanced keep the template.
        public string ReasoningEffort = "";
        public int ThinkingLoopTokens = -1;
    }

    internal sealed class EngineTuningForm : ScaledForm
    {
        private static readonly string[] KvOrder =
            { "int8", "fp16", "fp8", "nvfp4", "q4_0", "k8v4", "k8v5" };
        private static readonly int[] ResidentFixed =
            { 16384, 20480, 32768, 65536, 131072, 262144, 524288, 1048576 };
        private static readonly string[] PrefillBaseValues =
            { "auto", "auto:8192", "auto:16384", "auto:32768",
              "8192", "16384", "32768" };

        private readonly string root;
        private readonly string modelPath;
        private readonly string modelAlias;
        private readonly Action ensureConfigs;
        // The configuration this dialog opened with, kept so OpenAdvanced can
        // detect the adaptive goal for the guided tab (presetTouched alone
        // lost it whenever the user never re-picked the goal).
        private EngineTuning lastTuning;
        private readonly BasaltModelInfo modelInfo;
        private readonly bool supportsSpec;
        private readonly bool supportsPrefill;
        private readonly bool supportsPrefillCpuShare;
        private readonly bool supportsAdvancedSpec;
        private readonly bool supportsExpertCache;
        private readonly bool supportsPleIo;
        private readonly bool supportsPleInflight;
        private readonly bool supportsConversationCache;
        private readonly int maxRunningLimit;
        private readonly string[] kvLabels;
        private readonly string[] kvValues;
        private readonly string[] prefillValues;
        private readonly string[] residentLabels;
        private readonly int[] residentValues;
        private readonly string[] specLabels;
        private readonly int[] specValues;
        private readonly int[] suffixValues;
        private readonly SetupSelect kvSelect;
        private readonly SetupSelect residentSelect;
        private readonly Label residentDetailLabel;
        private readonly SetupInput vramInput;
        private readonly SetupInput ramInput;
        private readonly Label memoryGuardLabel;
        private readonly Label memorySuggestionLabel;
        // Hover tips for the two guard-advice labels. The labels stay short
        // (AutoEllipsis) so the card keeps its clean fixed layout; the full
        // explanation and the full suggestion list are reachable by hovering.
        // The tip text is wrapped to a fixed width so the popup stays readable
        // instead of one long strip.
        private readonly ToolTip memoryGuardTip;
        private readonly ToolTip memorySuggestionTip;
        private readonly SetupSelect specSelect;
        private readonly FlatButton advancedButton;
        private readonly SetupSelect prefillSelect;
        private readonly Label prefillDetailLabel;
        private readonly SetupInput prefillCpuShareInput;
        private int poolWorkers;
        private int conversationSlots;
        private int conversationMinFreeMib;
        private readonly SetupInput maxRunningInput;
        // The static range hint next to the max-running input. Kept as a
        // field so it can show the value the engine ACTUALLY runs with
        // ("saved 2 -> 1") instead of only the allowed range.
        private readonly Label maxRunningHintLabel;
        // The max-running value as it was on open, before any preset or
        // reset pass could overwrite it. ApplyPreset and ResetDefaults use it
        // to warn when they silently pull the field back to 1 (or the
        // recommended default), so the user never wonders where the number
        // they typed went.
        private int initialMaxRunning;
        private readonly Label statusLabel;
        private readonly SetupSelect presetSelect;
        private readonly SetupSelect cpuPowerSelect;
        private readonly Label presetHintLabel;
        private int presetIndex = -1;
        // True once the user actively picks a goal or power tier. Opening the
        // dialog only ALIGNS the dropdowns to reality (saved config / current
        // power plan) without setting these, so merely opening the dialog does
        // not silently re-apply a preset on Save.
        private bool presetTouched = false;
        // Defaults to the tier matching the machine's current Windows power
        // plan (detected at construction), so the dropdown reflects reality
        // instead of a stale hard-coded tier.
        private int cpuPowerIndex;
        // True once the user picks a goal/power tier. Save applies the power
        // plan too, so they do not have to click "Apply power plan" first.
        private bool powerPlanPending = false;
        // Set by ApplyPreset so the caller (wizard) can move the global context
        // chip to the preset's target. -1 means the preset did not pick one.
        private int requestedContextIndex = -1;
        private int kvIndex;
        private int residentIndex;
        private int specIndex;
        private int prefillIndex;
        private string drafter = "";
        private int draftExperts;
        private int mtpMaxT;
        private int mtpWindow = 32768;
        private bool residentExperts = true;
        private int adaptSwaps = 96;
        private int residentBudgetGib;
        private string pleIo = "direct";
        private int pleInflight = 256;
        private int conversationCacheMib;
        private int conversationCacheDiskMib;
        // Reasoning strength mirrored from EngineTuning so Save writes the
        // user's picks. "default"/"" effort means the engine template decides.
        private bool supportsReasoningEffort;
        private string reasoningEffort = "";
        private bool supportsThinkingLoopTokens;
        private int thinkingLoopTokens = 256;
        private bool supportsThinkingMaxCodeblocks;
        private int thinkingMaxCodeblocks;
        private bool supportsReasoningBudgetTokens;
        private int reasoningBudgetTokens = 8192;
        private bool supportsAnswerRoom;
        private string answerRoom = "";
        private CardPanel reasoningCard;
        private SetupSelect reasoningEffortSelect;
        private SetupSelect thinkingLoopSelect;
        private SetupSelect thinkingBlocksSelect;
        private SetupSelect reasoningBudgetSelect;
        private SetupSelect answerRoomSelect;
        private string[] answerRoomValues;
        private int answerRoomIndex;
        // Dropdown candidate sets and the picked index for each reasoning
        // knob. Built by BuildReasoningCard; ApplyPreset mutates the index
        // plus the mirrored value and refreshes the select's text.
        private string[] reasoningEffortValues;
        private int reasoningEffortIndex;
        private int[] thinkingLoopValues;
        private int thinkingLoopIndex;
        private int[] thinkingBlocksValues;
        private int thinkingBlocksIndex;
        private int[] reasoningBudgetValues;
        private int reasoningBudgetIndex;
        private OptionPopup activePopup;

        /// <summary>
        /// The context preset index a guided preset wants the main control to
        /// switch to. The wizard reads this after a successful save so the
        /// context chip and the generated config agree with the chosen goal.
        /// </summary>
        public int RequestedContextIndex { get { return requestedContextIndex; } }

        /// <summary>Power plan name applied on save, or null if none/failed.</summary>
        public string AppliedPowerPlan { get; private set; }

        public EngineTuningForm(string root, Action ensureConfigs = null)
            : this(root, null, ensureConfigs, null)
        {
        }

        public EngineTuningForm(string root, string modelPath, Action ensureConfigs = null)
            : this(root, modelPath, ensureConfigs, null)
        {
        }

        public EngineTuningForm(string root, string modelPath, Action ensureConfigs,
            string modelAlias)
        {
            this.root = root;
            this.modelPath = modelPath;
            this.modelAlias = modelAlias;
            this.ensureConfigs = ensureConfigs;
            Text = UiLanguage.T("性能调优", "Performance tuning");
            ClientSize = new Size(680, 566);
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            BackColor = Color.FromArgb(12, 16, 22);
            ForeColor = Color.FromArgb(235, 239, 244);
            Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
            AutoScaleMode = AutoScaleMode.None;
            DoubleBuffered = true;

            try
            {
                Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            }
            catch
            {
            }

            var accent = new Panel();
            accent.Dock = DockStyle.Top;
            accent.Height = 3;
            accent.BackColor = Color.FromArgb(240, 166, 58);
            Controls.Add(accent);

            AddLabel(this, UiLanguage.T("性能调优", "Performance tuning"),
                18, 8, 400, 30, 15.5F, Color.FromArgb(246, 248, 251), true);
            AddLabel(this,
                UiLanguage.T("显存、解码、预填充和并发分组；保存后下次启动生效。",
                    "Memory, decode, prompt and concurrency; applied on the next start."),
                22, 38, 640, 18, 7.4F, Color.FromArgb(126, 139, 153), false);

            // Guided presets: goal x CPU power budget -> all parameters below.
            var guideCard = new CardPanel();
            guideCard.Location = new Point(18, 60);
            guideCard.Size = new Size(640, 96);
            guideCard.BackColor = Color.FromArgb(24, 27, 33);
            guideCard.BorderColor = Color.FromArgb(112, 240, 166, 58);
            guideCard.Radius = 14;
            Controls.Add(guideCard);

            AddLabel(guideCard, UiLanguage.T("① 优化目标", "① Goal"),
                14, 8, 100, 16, 8.6F, Color.FromArgb(240, 166, 58), true);
            presetSelect = new SetupSelect();
            presetSelect.Location = new Point(14, 28);
            // 194px so the longest preset label fits without clipping; the
            // dropdown uses EndEllipsis as a safety net on narrow DPI scales.
            presetSelect.Size = new Size(194, 30);
            presetSelect.Font = new Font("Microsoft YaHei UI", 8.6F, FontStyle.Regular, GraphicsUnit.Point);
            presetSelect.Text = UiLanguage.T("当前设置", "Current settings");
            presetSelect.Cursor = Cursors.Hand;
            presetSelect.MouseUp += delegate(object sender, MouseEventArgs args)
            {
                if (args.Button == MouseButtons.Left)
                {
                    ShowChoiceMenu(presetSelect, PresetLabels(),
                        delegate(int i)
                        {
                            presetIndex = i;
                            presetTouched = true;
                            powerPlanPending = true;
                            presetSelect.Text = PresetLabels()[i];
                            ApplyPreset();
                        });
                }
            };
            guideCard.Controls.Add(presetSelect);

            AddLabel(guideCard, UiLanguage.T("② CPU 功耗档位（联动电源模式）",
                    "② CPU power tier (switches power plan)"),
                222, 8, 300, 16, 8.6F, Color.FromArgb(240, 166, 58), true);
            cpuPowerSelect = new SetupSelect();
            cpuPowerSelect.Location = new Point(222, 28);
            // 194px so the longest power-tier label fits without clipping;
            // EndEllipsis in SetupSelect.OnPaint is the safety net.
            cpuPowerSelect.Size = new Size(194, 30);
            cpuPowerSelect.Font = new Font("Microsoft YaHei UI", 8.6F, FontStyle.Regular, GraphicsUnit.Point);
            cpuPowerSelect.Text = CpuPowerLabel(cpuPowerIndex);
            cpuPowerSelect.Cursor = Cursors.Hand;
            cpuPowerSelect.MouseUp += delegate(object sender, MouseEventArgs args)
            {
                if (args.Button == MouseButtons.Left)
                {
                    ShowChoiceMenu(cpuPowerSelect, CpuPowerLabels(),
                        delegate(int i)
                        {
                            cpuPowerIndex = i;
                            powerPlanPending = true;
                            if (presetIndex >= 0) presetTouched = true;
                            cpuPowerSelect.Text = CpuPowerLabel(i);
                            ApplyPreset();
                        });
                }
            };
            guideCard.Controls.Add(cpuPowerSelect);

            var applyPlan = new FlatButton();
            applyPlan.Text = UiLanguage.T("应用电源模式", "Apply power plan");
            applyPlan.Location = new Point(430, 28);
            applyPlan.Size = new Size(196, 30);
            applyPlan.Font = new Font("Microsoft YaHei UI", 8.4F, FontStyle.Regular, GraphicsUnit.Point);
            applyPlan.NormalBack = Color.FromArgb(30, 36, 43);
            applyPlan.HoverBack = Color.FromArgb(47, 48, 46);
            applyPlan.PressedBack = Color.FromArgb(25, 31, 37);
            applyPlan.BorderColor = Color.FromArgb(112, 240, 166, 58);
            applyPlan.ForeColor = Color.FromArgb(244, 178, 79);
            applyPlan.Cursor = Cursors.Hand;
            applyPlan.Click += delegate { ApplyPowerPlanOnly(); };
            guideCard.Controls.Add(applyPlan);

            presetHintLabel = AddLabel(guideCard,
                UiLanguage.T("选好目标和功耗后自动填入全部参数；电源模式需点“应用电源模式”切换。",
                    "Pick a goal and power tier to fill all parameters; click Apply power plan to switch the plan."),
                14, 65, 612, 26, 7.2F, Color.FromArgb(126, 139, 153), false);

            var memoryCard = new CardPanel();
            memoryCard.Location = new Point(18, 164);
            memoryCard.Size = new Size(314, 380);
            memoryCard.BackColor = Color.FromArgb(19, 25, 33);
            memoryCard.BorderColor = Color.FromArgb(40, 51, 63);
            memoryCard.Radius = 14;
            Controls.Add(memoryCard);

            var speedCard = new CardPanel();
            speedCard.Location = new Point(344, 164);
            speedCard.Size = new Size(314, 380);
            speedCard.BackColor = Color.FromArgb(19, 25, 33);
            speedCard.BorderColor = Color.FromArgb(40, 51, 63);
            speedCard.Radius = 14;
            Controls.Add(speedCard);

            AddLabel(memoryCard, UiLanguage.T("显存与上下文", "Memory & context"),
                14, 6, 286, 20, 9.4F, Color.FromArgb(240, 166, 58), true);
            AddLabel(speedCard, UiLanguage.T("速度与并发", "Speed & concurrency"),
                14, 6, 286, 20, 9.4F, Color.FromArgb(240, 166, 58), true);

            var tuning = EngineTuning.Load(root, modelPath, modelAlias);
            modelInfo = tuning.ModelInfo;
            supportsSpec = modelInfo != null && modelInfo.Valid && modelInfo.HasDrafter;
            supportsPrefill = BasaltModelInspector.SupportsPrefill(modelInfo);
            supportsPrefillCpuShare = BasaltModelInspector.SupportsPrefillCpuShare(modelInfo);
            supportsAdvancedSpec = tuning.SupportsAdvancedSpec;
            supportsExpertCache = tuning.SupportsExpertCache;
            supportsPleIo = tuning.SupportsPleIo;
            supportsPleInflight = tuning.SupportsPleInflight;
            supportsConversationCache = tuning.SupportsConversationCache;
            maxRunningLimit = BasaltModelInspector.MaxRunning(modelInfo);
            kvValues = BuildKvValues(modelInfo);
            kvLabels = BuildKvLabels(kvValues);
            prefillValues = BuildPrefillValues(tuning.Prefill);
            residentValues = BuildResidentValues(modelInfo);
            residentValues = WithSelectedResident(residentValues, tuning);
            residentLabels = BuildResidentLabels(residentValues);
            var specValuesList = new List<int>();
            var suffixValuesList = new List<int>();
            var specLabelsList = new List<string>();
            BuildSpecOptions(tuning, modelInfo, specValuesList, suffixValuesList, specLabelsList);
            specValues = specValuesList.ToArray();
            suffixValues = suffixValuesList.ToArray();
            specLabels = specLabelsList.ToArray();
            kvIndex = IndexOf(kvValues, tuning.Kv);
            residentIndex = IndexOfResident(tuning.KvResidentTokens, tuning.KvResidentAuto);
            specIndex = IndexOfSpec(tuning.Spec, tuning.SuffixDraft);
            prefillIndex = IndexOfPrefill(tuning.Prefill);
            drafter = tuning.Drafter ?? "";
            draftExperts = tuning.DraftExperts;
            mtpMaxT = tuning.MtpMaxT;
            mtpWindow = tuning.MtpWindow;
            residentExperts = tuning.ResidentExperts;
            adaptSwaps = tuning.AdaptSwaps;
            residentBudgetGib = tuning.ResidentBudgetGib;
            pleIo = tuning.PleIo ?? "direct";
            pleInflight = tuning.PleInflight;
            conversationCacheMib = tuning.ConversationCacheMib;
            conversationCacheDiskMib = tuning.ConversationCacheDiskMib;
            poolWorkers = tuning.PoolWorkers;
            conversationSlots = tuning.ConversationSlots;
            conversationMinFreeMib = tuning.ConversationMinFreeMib;
            supportsReasoningEffort = tuning.SupportsReasoningEffort;
            reasoningEffort = tuning.ReasoningEffort ?? "";
            supportsThinkingLoopTokens = tuning.SupportsThinkingLoopTokens;
            thinkingLoopTokens = tuning.ThinkingLoopTokens;
            supportsThinkingMaxCodeblocks = tuning.SupportsThinkingMaxCodeblocks;
            thinkingMaxCodeblocks = tuning.ThinkingMaxCodeblocks;
            supportsReasoningBudgetTokens = tuning.SupportsReasoningBudgetTokens;
            reasoningBudgetTokens = tuning.ReasoningBudgetTokens;
            supportsAnswerRoom = tuning.SupportsAnswerRoom;
            answerRoom = tuning.AnswerRoom ?? "";
            // The reasoning-strength card pushes every footer control below
            // it, so the window grows by 96px when at least one thinking knob
            // is present. The memory card grew by 64px for the guard-explain
            // labels, which shifts every footer control down by the same
            // amount. Setting ClientSize here (after tuning loads) is what
            // keeps the footer buttons inside the client area.
            ClientSize = new Size(680, tuning.SupportsReasoningStrength ? 750 : 654);

            AddLabel(memoryCard, UiLanguage.T("KV 精度", "KV precision"),
                14, 40, 214, 16, 9.2F, Color.FromArgb(226, 233, 241), true);
            kvSelect = new SetupSelect();
            kvSelect.Location = new Point(14, 62);
            kvSelect.Size = new Size(132, 30);
            kvSelect.Font = new Font("Microsoft YaHei UI", 8.6F, FontStyle.Regular, GraphicsUnit.Point);
            kvSelect.Text = KvLabel(kvIndex);
            kvSelect.Enabled = kvValues.Length > 1;
            kvSelect.Cursor = kvSelect.Enabled ? Cursors.Hand : Cursors.Default;
            kvSelect.MouseUp += delegate(object sender, MouseEventArgs args)
            {
                if (args.Button == MouseButtons.Left && kvSelect.Enabled)
                {
                    ShowChoiceMenu(kvSelect, kvLabels,
                        delegate(int i)
                        {
                            kvIndex = i;
                            kvSelect.Text = KvLabel(i);
                            UpdateKvResidentUi();
                        });
                }
            };
            memoryCard.Controls.Add(kvSelect);
            AddLabel(memoryCard, UiLanguage.T("质量 / 显存取舍", "Quality vs VRAM"),
                154, 63, 146, 30, 6.8F, Color.FromArgb(106, 119, 133), false);

            AddLabel(memoryCard, UiLanguage.T("KV 驻留", "KV resident"),
                14, 102, 214, 16, 9.2F, Color.FromArgb(226, 233, 241), true);
            residentSelect = new SetupSelect();
            residentSelect.Location = new Point(14, 124);
            residentSelect.Size = new Size(132, 30);
            residentSelect.Font = new Font("Microsoft YaHei UI", 8.6F, FontStyle.Regular, GraphicsUnit.Point);
            residentSelect.Text = ResidentDisplayLabel(residentIndex);
            residentSelect.MouseUp += delegate(object sender, MouseEventArgs args)
            {
                if (args.Button != MouseButtons.Left || !residentSelect.Enabled)
                {
                    return;
                }
                ShowChoiceMenu(residentSelect, ResidentLabelsForMenu(),
                    delegate(int i)
                    {
                        residentIndex = i;
                        residentSelect.Text = ResidentDisplayLabel(i);
                        UpdateResidentDetail();
                    });
            };
            memoryCard.Controls.Add(residentSelect);
            residentDetailLabel = AddLabel(memoryCard, "", 154, 125, 146, 30, 6.8F,
                Color.FromArgb(106, 119, 133), false);

            AddLabel(memoryCard, UiLanguage.T("显存预留 (MiB)", "VRAM reserve (MiB)"),
                14, 164, 214, 16, 9.2F, Color.FromArgb(226, 233, 241), true);
            vramInput = new SetupInput();
            vramInput.Location = new Point(14, 186);
            vramInput.Size = new Size(132, 30);
            vramInput.Font = new Font("Microsoft YaHei UI", 8.8F, FontStyle.Regular, GraphicsUnit.Point);
            vramInput.Text = tuning.VramReserveMib.ToString(CultureInfo.InvariantCulture);
            memoryCard.Controls.Add(vramInput);
            AddLabel(memoryCard, UiLanguage.T("Windows 下限 256；越低越偏向专家缓存",
                "Windows floor 256; lower favors expert cache"),
                154, 187, 146, 30, 6.8F, Color.FromArgb(106, 119, 133), false);

            AddLabel(memoryCard, UiLanguage.T("内存预留 (MiB)", "RAM reserve (MiB)"),
                14, 226, 214, 16, 9.2F, Color.FromArgb(226, 233, 241), true);
            ramInput = new SetupInput();
            ramInput.Location = new Point(14, 248);
            ramInput.Size = new Size(132, 30);
            ramInput.Font = new Font("Microsoft YaHei UI", 8.8F, FontStyle.Regular, GraphicsUnit.Point);
            ramInput.Text = tuning.RamReserveMib.ToString(CultureInfo.InvariantCulture);
            LastRamReserveMib = tuning.RamReserveMib;
            memoryCard.Controls.Add(ramInput);
            AddLabel(memoryCard, UiLanguage.T("软底线，可临时借用", "Soft floor, borrowable"),
                154, 249, 146, 30, 6.8F, Color.FromArgb(106, 119, 133), false);

            // The reserve is a soft floor the engine borrows against, not an
            // exit: below it conversations park to disk and a request waits
            // up to 30 s; only under the hard floor does a request stop. The
            // labels below explain that in one line and list the concrete
            // levers (trim, disk tier, reserve tuning, page file) that keep
            // the model up. Refreshed on every reserve edit so the advice
            // tracks the number the user is typing.
            memoryGuardLabel = AddLabel(memoryCard, "", 14, 288, 286, 30,
                6.9F, Color.FromArgb(126, 139, 153), false);
            memorySuggestionLabel = AddLabel(memoryCard, "", 14, 322, 286, 44,
                6.9F, Color.FromArgb(106, 119, 133), false);
            memoryGuardTip = new ToolTip();
            memorySuggestionTip = new ToolTip();
            ramInput.TextChanged += delegate { UpdateMemoryGuardAdvice(); };
            UpdateMemoryGuardAdvice();

            AddLabel(speedCard, UiLanguage.T("投机解码", "Speculative decoding"),
                14, 40, 214, 16, 9.2F, Color.FromArgb(226, 233, 241), true);
            specSelect = new SetupSelect();
            specSelect.Location = new Point(14, 62);
            specSelect.Size = new Size(132, 30);
            specSelect.Font = new Font("Microsoft YaHei UI", 8.6F, FontStyle.Regular, GraphicsUnit.Point);
            specSelect.Text = SpecLabel(specIndex);
            specSelect.Enabled = supportsSpec;
            specSelect.Cursor = supportsSpec ? Cursors.Hand : Cursors.Default;
            specSelect.MouseUp += delegate(object sender, MouseEventArgs args)
            {
                if (args.Button == MouseButtons.Left && specSelect.Enabled)
                {
                    ShowChoiceMenu(specSelect, specLabels,
                        delegate(int i)
                        {
                            specIndex = i;
                            specSelect.Text = SpecLabel(i);
                        });
                }
            };
            speedCard.Controls.Add(specSelect);
            AddLabel(speedCard, UiLanguage.T("解码吞吐 / 验证开销", "Decode / verification"),
                154, 63, 146, 30, 6.8F, Color.FromArgb(106, 119, 133), false);
            advancedButton = MakeButton(UiLanguage.T("高级 ›", "Advanced ›"),
                588, 10, 72, 26, false);
            advancedButton.ShowFocusCue = false;
            advancedButton.Font = new Font("Microsoft YaHei UI", 8.4F,
                FontStyle.Regular, GraphicsUnit.Point);
            advancedButton.ForeColor = Color.FromArgb(244, 178, 79);
            advancedButton.NormalBack = Color.FromArgb(30, 36, 43);
            advancedButton.HoverBack = Color.FromArgb(47, 48, 46);
            advancedButton.PressedBack = Color.FromArgb(25, 31, 37);
            advancedButton.BorderColor = Color.FromArgb(112, 240, 166, 58);
            advancedButton.Visible = modelInfo != null && modelInfo.Valid &&
                tuning.SupportsAdvancedTuning;
            advancedButton.Cursor = Cursors.Hand;
            advancedButton.Click += delegate
            {
                OpenAdvanced();
            };
            Controls.Add(advancedButton);

            AddLabel(speedCard, UiLanguage.T("Prefill 分块", "Prefill chunk"),
                14, 102, 214, 16, 9.2F, Color.FromArgb(226, 233, 241), true);
            prefillSelect = new SetupSelect();
            prefillSelect.Location = new Point(14, 124);
            prefillSelect.Size = new Size(132, 30);
            prefillSelect.Font = new Font("Microsoft YaHei UI", 8.6F, FontStyle.Regular, GraphicsUnit.Point);
            prefillSelect.Text = PrefillLabel(prefillIndex);
            prefillSelect.Enabled = supportsPrefill;
            prefillSelect.Cursor = supportsPrefill ? Cursors.Hand : Cursors.Default;
            prefillSelect.MouseUp += delegate(object sender, MouseEventArgs args)
            {
                if (args.Button == MouseButtons.Left && prefillSelect.Enabled)
                {
                    ShowChoiceMenu(prefillSelect, PrefillLabelsForMenu(),
                        delegate(int i)
                        {
                            prefillIndex = i;
                            prefillSelect.Text = PrefillLabel(i);
                            UpdatePrefillDetail();
                        });
                }
            };
            speedCard.Controls.Add(prefillSelect);
            prefillDetailLabel = AddLabel(speedCard, "", 154, 125, 146, 30, 6.8F,
                Color.FromArgb(106, 119, 133), false);
            UpdatePrefillDetail();

            string shareTitle = UiLanguage.T("预填充 CPU 分担 (%)", "Prefill CPU share (%)");
            AddLabel(speedCard, shareTitle, 14, 164, 214, 16,
                9.2F, Color.FromArgb(226, 233, 241), true);
            prefillCpuShareInput = new SetupInput
            {
                Location = new Point(14, 186),
                Size = new Size(132, 30),
                Font = new Font("Microsoft YaHei UI", 8.8F, FontStyle.Regular, GraphicsUnit.Point),
                AccessibleName = shareTitle,
                Enabled = supportsPrefillCpuShare,
                Text = supportsPrefillCpuShare
                    ? tuning.PrefillCpuSharePercent.ToString(CultureInfo.InvariantCulture) : ""
            };
            speedCard.Controls.Add(prefillCpuShareInput);
            AddLabel(speedCard, supportsPrefillCpuShare
                    ? UiLanguage.T("0–100；0 = 全 GPU", "0–100; 0 = all GPU")
                    : UiLanguage.T("当前模型不支持", "Unsupported by this model"),
                154, 187, 146, 30, 6.8F, Color.FromArgb(106, 119, 133), false);

            AddLabel(speedCard, UiLanguage.T("最大并发", "Max running"),
                14, 226, 214, 16, 9.2F, Color.FromArgb(226, 233, 241), true);
            maxRunningInput = new SetupInput();
            maxRunningInput.Location = new Point(14, 248);
            maxRunningInput.Size = new Size(132, 30);
            maxRunningInput.Font = new Font("Microsoft YaHei UI", 8.8F, FontStyle.Regular, GraphicsUnit.Point);
            maxRunningInput.Text = tuning.MaxRunning.ToString(CultureInfo.InvariantCulture);
            maxRunningInput.Enabled = maxRunningLimit > 1;
            speedCard.Controls.Add(maxRunningInput);
            initialMaxRunning = tuning.MaxRunning;
            maxRunningHintLabel = AddLabel(speedCard, "", 154, 249, 146, 30,
                6.8F, Color.FromArgb(106, 119, 133), false);
            // SetupInput.OnTextChanged is a protected override that does not
            // raise Control.TextChanged, so the handler must sit on the input
            // itself (same pattern as ramInput above), not on the label.
            maxRunningInput.TextChanged += delegate { UpdateMaxRunningHint(); };
            UpdateMaxRunningHint();

            UpdateKvResidentUi();
            // The reasoning-strength knobs are config-schema keys served by
            // the Python server, so the card always exists; everything below
            // is laid out to make room for it. The cards grew by 64px for the
            // guard labels, so the footer moves down by the same amount.
            bool reasoning = tuning.SupportsReasoningStrength;
            int footerTop = reasoning ? 648 : 552;
            BuildReasoningCard(reasoning, footerTop - 96);
            statusLabel = AddLabel(this, "", 18, footerTop, 644, 18,
                7.4F, Color.FromArgb(219, 132, 132), false);
            AddLabel(this,
                UiLanguage.T("只改当前模型在各上下文预设中的条目；显示按所选上限估算，写入按各预设 max-context 封顶。",
                    "Only the current model's row is updated; estimates use the chosen ceiling, each preset caps it at max-context."),
                18, footerTop + 20, 644, 18, 6.8F, Color.FromArgb(106, 119, 133), false);

            var reset = MakeButton(UiLanguage.T("恢复默认", "Reset"), 18, footerTop + 52, 112, 32, false);
            reset.Click += delegate { ResetDefaults(); };
            Controls.Add(reset);

            var cancel = MakeButton(UiLanguage.T("取消", "Cancel"), 492, footerTop + 52, 80, 32, false);
            cancel.Click += delegate
            {
                DialogResult = DialogResult.Cancel;
                Close();
            };
            Controls.Add(cancel);

            var save = MakeButton(UiLanguage.T("保存", "Save"), 584, footerTop + 52, 80, 32, true);
            save.Click += delegate { SaveAndClose(); };
            Controls.Add(save);

            lastTuning = tuning;
            ReflectLoadedPreset(tuning);
            SyncButtonBackgrounds(this);
            UiLanguage.Apply(this);
        }

        private void ResetDefaults()
        {
            EngineTuning defaults = EngineTuning.CreateDefaults(root, modelPath, modelAlias);
            kvIndex = IndexOf(kvValues, defaults.Kv);
            residentIndex = IndexOfResident(defaults.KvResidentTokens, defaults.KvResidentAuto);
            specIndex = IndexOfSpec(defaults.Spec, defaults.SuffixDraft);
            prefillIndex = IndexOfPrefill(defaults.Prefill);
            drafter = defaults.Drafter ?? "";
            draftExperts = defaults.DraftExperts;
            mtpMaxT = defaults.MtpMaxT;
            mtpWindow = defaults.MtpWindow;
            residentExperts = defaults.ResidentExperts;
            adaptSwaps = defaults.AdaptSwaps;
            residentBudgetGib = defaults.ResidentBudgetGib;
            pleIo = defaults.PleIo ?? "direct";
            pleInflight = defaults.PleInflight;
            conversationCacheMib = defaults.ConversationCacheMib;
            conversationCacheDiskMib = defaults.ConversationCacheDiskMib;
            prefillCpuShareInput.Text = supportsPrefillCpuShare
                ? defaults.PrefillCpuSharePercent.ToString(CultureInfo.InvariantCulture) : "";
            poolWorkers = defaults.PoolWorkers;
            conversationSlots = defaults.ConversationSlots;
            conversationMinFreeMib = defaults.ConversationMinFreeMib;

            kvSelect.Text = KvLabel(kvIndex);
            residentSelect.Text = ResidentDisplayLabel(residentIndex);
            specSelect.Text = SpecLabel(specIndex);
            prefillSelect.Text = PrefillLabel(prefillIndex);
            vramInput.Text = defaults.VramReserveMib.ToString(CultureInfo.InvariantCulture);
            ramInput.Text = defaults.RamReserveMib.ToString(CultureInfo.InvariantCulture);
            LastRamReserveMib = defaults.RamReserveMib;
            int defaultMaxRunning = Math.Max(1, Math.Min(maxRunningLimit,
                defaults.MaxRunning));
            bool maxRunningChanged = maxRunningLimit > 1 &&
                initialMaxRunning != defaultMaxRunning;
            maxRunningInput.Text = defaultMaxRunning
                .ToString(CultureInfo.InvariantCulture);

            UpdateKvResidentUi();
            UpdatePrefillDetail();
            ShowStatus(UiLanguage.T("已恢复默认值，点击“保存”后生效。",
                "Defaults restored. Save to apply.") +
                (maxRunningChanged
                    ? UiLanguage.T("（最大并发 " + initialMaxRunning + " → " +
                        defaultMaxRunning + "）",
                        " (max running " + initialMaxRunning + " -> " +
                        defaultMaxRunning + ")")
                    : ""), false);
        }

        /// <summary>
        /// Keeps the hint next to the max-running input truthful. The static
        /// range text only says what is ALLOWED (1..limit); it never said
        /// what the engine will actually run. When the field shows a value
        /// different from what was loaded — because a guided preset or Reset
        /// pulled it back — the hint says so, so the user can always tell
        /// "what is the value that will actually run".
        /// </summary>
        private void UpdateMaxRunningHint()
        {
            if (maxRunningHintLabel == null || maxRunningInput == null) return;
            if (maxRunningLimit <= 1)
            {
                maxRunningHintLabel.Text = UiLanguage.T(
                    "该模型仅支持单序列", "This model runs one slot");
                return;
            }
            int current;
            int.TryParse(maxRunningInput.Text.Trim(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out current);
            int effective = Math.Max(1, Math.Min(maxRunningLimit, current));
            if (effective == initialMaxRunning)
            {
                maxRunningHintLabel.Text = UiLanguage.T(
                    "1–" + maxRunningLimit + "；同时请求",
                    "1–" + maxRunningLimit + "; simultaneous");
            }
            else
            {
                maxRunningHintLabel.Text = UiLanguage.T(
                    "将按 " + effective + " 运行（已保存为 " + initialMaxRunning + "）",
                    "Will run " + effective + " (saved " + initialMaxRunning + ")");
            }
        }

        internal static string[] PresetLabels()
        {
            return new[]
            {
                UiLanguage.T("🚀 最大性能（思考充足）", "🚀 Max performance"),
                UiLanguage.T("🧠 最大推理（质量优先）", "🧠 Max reasoning (quality)"),
                UiLanguage.T("⚖️ 均衡（都够强）", "⚖️ Balanced")
            };
        }

        internal static string[] CpuPowerLabels()
        {
            return new[]
            {
                UiLanguage.T("100W+ 全性能（野兽/高性能）", "100W+ full (beast/high)"),
                UiLanguage.T("65W 高性能", "65W high"),
                UiLanguage.T("45W 平衡", "45W balanced"),
                UiLanguage.T("20W 节能 / 低功耗", "20W saver / low")
            };
        }

        // Compact variants for narrow dropdowns (e.g. the Advanced guided tab).
        internal static string[] CpuPowerShortLabels()
        {
            return new[]
            {
                UiLanguage.T("100W+ 全性能", "100W+ full"),
                UiLanguage.T("65W 高性能", "65W high"),
                UiLanguage.T("45W 平衡", "45W balanced"),
                UiLanguage.T("20W 节能", "20W saver")
            };
        }

        private static string CpuPowerLabel(int i)
        {
            string[] all = CpuPowerLabels();
            return all[Math.Max(0, Math.Min(all.Length - 1, i))];
        }

        // CPU share baseline per goal, scaled by the chosen power tier.
        private static int[] CpuShareByTier(int preset)
        {
            // Order: 100W, 65W, 45W, 20W
            if (preset == 0) return new[] { 70, 50, 30, 0 };   // performance
            if (preset == 1) return new[] { 35, 25, 15, 0 };   // reasoning: conservative
            return new[] { 55, 40, 22, 0 };                    // balanced
        }

        // Builds the reasoning-strength card: effort level, thinking-loop
        // repeat cap, code-block cap, thinking budget and answer room. Only
        // the knobs the installed engine documents are shown.
        private void BuildReasoningCard(bool supported, int top)
        {
            if (!supported)
            {
                return;
            }
            reasoningCard = new CardPanel();
            reasoningCard.Location = new Point(18, top);
            reasoningCard.Size = new Size(640, 88);
            reasoningCard.BackColor = Color.FromArgb(19, 25, 33);
            reasoningCard.BorderColor = Color.FromArgb(40, 51, 63);
            reasoningCard.Radius = 14;
            Controls.Add(reasoningCard);
            AddLabel(reasoningCard, UiLanguage.T("思考强度（引擎思考参数）", "Reasoning strength (engine thinking knobs)"),
                14, 6, 300, 16, 9.2F, Color.FromArgb(240, 166, 58), true);

            int x = 14;
            const int gap = 8;
            int width = (612 - gap * 4) / 5;
            const int titleTop = 28;
            const int controlTop = 46;

            if (supportsReasoningEffort)
            {
                reasoningEffortValues = new[] { "", "none", "low", "medium", "high", "xhigh", "max" };
                reasoningEffortIndex = IndexOfReasoningEffort(reasoningEffort);
                AddLabel(reasoningCard, UiLanguage.T("思考强度档位", "Effort level"),
                    x, titleTop, width, 14, 7.6F, Color.FromArgb(226, 233, 241), true);
                reasoningEffortSelect = new SetupSelect();
                reasoningEffortSelect.Location = new Point(x, controlTop);
                reasoningEffortSelect.Size = new Size(width, 28);
                reasoningEffortSelect.Font = new Font("Microsoft YaHei UI", 8.2F, FontStyle.Regular, GraphicsUnit.Point);
                reasoningEffortSelect.Text = ReasoningEffortLabel(reasoningEffortIndex);
                reasoningEffortSelect.Cursor = Cursors.Hand;
                reasoningEffortSelect.MouseUp += delegate(object sender, MouseEventArgs args)
                {
                    if (args.Button == MouseButtons.Left)
                    {
                        ShowChoiceMenu(reasoningEffortSelect, ReasoningEffortLabels(),
                            delegate(int i)
                            {
                                reasoningEffortIndex = i;
                                reasoningEffort = reasoningEffortValues[i];
                                reasoningEffortSelect.Text = ReasoningEffortLabel(i);
                            });
                    }
                };
                reasoningCard.Controls.Add(reasoningEffortSelect);
                x += width + gap;
            }

            if (supportsThinkingLoopTokens)
            {
                thinkingLoopValues = BuildReasoningIntValues(new[] { 0, 64, 128, 256, 512, 1024 }, thinkingLoopTokens);
                thinkingLoopIndex = IndexOfInt(thinkingLoopValues, thinkingLoopTokens);
                AddLabel(reasoningCard, UiLanguage.T("思考重复上限", "Thinking repeat cap"),
                    x, titleTop, width, 14, 7.6F, Color.FromArgb(226, 233, 241), true);
                thinkingLoopSelect = new SetupSelect();
                thinkingLoopSelect.Location = new Point(x, controlTop);
                thinkingLoopSelect.Size = new Size(width, 28);
                thinkingLoopSelect.Font = new Font("Microsoft YaHei UI", 8.2F, FontStyle.Regular, GraphicsUnit.Point);
                thinkingLoopSelect.Text = ReasoningIntLabel(thinkingLoopValues[thinkingLoopIndex],
                    UiLanguage.T("永不", "Never"));
                thinkingLoopSelect.Cursor = Cursors.Hand;
                thinkingLoopSelect.MouseUp += delegate(object sender, MouseEventArgs args)
                {
                    if (args.Button == MouseButtons.Left)
                    {
                        ShowChoiceMenu(thinkingLoopSelect,
                            ReasoningIntLabels(thinkingLoopValues, UiLanguage.T("永不", "Never")),
                            delegate(int i)
                            {
                                thinkingLoopIndex = i;
                                thinkingLoopTokens = thinkingLoopValues[i];
                                thinkingLoopSelect.Text = ReasoningIntLabel(thinkingLoopValues[i],
                                    UiLanguage.T("永不", "Never"));
                            });
                    }
                };
                reasoningCard.Controls.Add(thinkingLoopSelect);
                x += width + gap;
            }

            if (supportsThinkingMaxCodeblocks)
            {
                thinkingBlocksValues = BuildReasoningIntValues(new[] { 0, 2, 4, 6, 8, 12 }, thinkingMaxCodeblocks);
                thinkingBlocksIndex = IndexOfInt(thinkingBlocksValues, thinkingMaxCodeblocks);
                AddLabel(reasoningCard, UiLanguage.T("代码块上限", "Code-block cap"),
                    x, titleTop, width, 14, 7.6F, Color.FromArgb(226, 233, 241), true);
                thinkingBlocksSelect = new SetupSelect();
                thinkingBlocksSelect.Location = new Point(x, controlTop);
                thinkingBlocksSelect.Size = new Size(width, 28);
                thinkingBlocksSelect.Font = new Font("Microsoft YaHei UI", 8.2F, FontStyle.Regular, GraphicsUnit.Point);
                thinkingBlocksSelect.Text = ReasoningIntLabel(thinkingBlocksValues[thinkingBlocksIndex],
                    UiLanguage.T("关闭", "Off"));
                thinkingBlocksSelect.Cursor = Cursors.Hand;
                thinkingBlocksSelect.MouseUp += delegate(object sender, MouseEventArgs args)
                {
                    if (args.Button == MouseButtons.Left)
                    {
                        ShowChoiceMenu(thinkingBlocksSelect,
                            ReasoningIntLabels(thinkingBlocksValues, UiLanguage.T("关闭", "Off")),
                            delegate(int i)
                            {
                                thinkingBlocksIndex = i;
                                thinkingMaxCodeblocks = thinkingBlocksValues[i];
                                thinkingBlocksSelect.Text = ReasoningIntLabel(thinkingBlocksValues[i],
                                    UiLanguage.T("关闭", "Off"));
                            });
                    }
                };
                reasoningCard.Controls.Add(thinkingBlocksSelect);
                x += width + gap;
            }

            if (supportsReasoningBudgetTokens)
            {
                reasoningBudgetValues = BuildReasoningIntValues(
                    new[] { -1, 0, 2048, 4096, 8192, 16384, 32768 }, reasoningBudgetTokens);
                reasoningBudgetIndex = IndexOfInt(reasoningBudgetValues, reasoningBudgetTokens);
                AddLabel(reasoningCard, UiLanguage.T("思考预算", "Thinking budget"),
                    x, titleTop, width, 14, 7.6F, Color.FromArgb(226, 233, 241), true);
                reasoningBudgetSelect = new SetupSelect();
                reasoningBudgetSelect.Location = new Point(x, controlTop);
                reasoningBudgetSelect.Size = new Size(width, 28);
                reasoningBudgetSelect.Font = new Font("Microsoft YaHei UI", 8.2F, FontStyle.Regular, GraphicsUnit.Point);
                reasoningBudgetSelect.Text = ReasoningBudgetLabel(reasoningBudgetValues[reasoningBudgetIndex]);
                reasoningBudgetSelect.Cursor = Cursors.Hand;
                reasoningBudgetSelect.MouseUp += delegate(object sender, MouseEventArgs args)
                {
                    if (args.Button == MouseButtons.Left)
                    {
                        ShowChoiceMenu(reasoningBudgetSelect, ReasoningBudgetLabels(),
                            delegate(int i)
                            {
                                reasoningBudgetIndex = i;
                                reasoningBudgetTokens = reasoningBudgetValues[i];
                                reasoningBudgetSelect.Text = ReasoningBudgetLabel(reasoningBudgetValues[i]);
                            });
                    }
                };
                reasoningCard.Controls.Add(reasoningBudgetSelect);
                x += width + gap;
            }

            if (supportsAnswerRoom)
            {
                answerRoomValues = new[] { "", "auto", "512", "1024", "2048", "4096" };
                answerRoomIndex = IndexOf(answerRoomValues, answerRoom);
                AddLabel(reasoningCard, UiLanguage.T("回答保留", "Answer room"),
                    x, titleTop, width, 14, 7.6F, Color.FromArgb(226, 233, 241), true);
                answerRoomSelect = new SetupSelect();
                answerRoomSelect.Location = new Point(x, controlTop);
                answerRoomSelect.Size = new Size(width, 28);
                answerRoomSelect.Font = new Font("Microsoft YaHei UI", 8.2F, FontStyle.Regular, GraphicsUnit.Point);
                answerRoomSelect.Text = AnswerRoomLabel(answerRoomIndex);
                answerRoomSelect.Cursor = Cursors.Hand;
                answerRoomSelect.MouseUp += delegate(object sender, MouseEventArgs args)
                {
                    if (args.Button == MouseButtons.Left)
                    {
                        ShowChoiceMenu(answerRoomSelect, AnswerRoomLabels(),
                            delegate(int i)
                            {
                                answerRoomIndex = i;
                                answerRoom = answerRoomValues[i];
                                answerRoomSelect.Text = AnswerRoomLabel(i);
                            });
                    }
                };
                reasoningCard.Controls.Add(answerRoomSelect);
            }
        }

        private int IndexOfReasoningEffort(string value)
        {
            if (string.IsNullOrEmpty(value)) return 0;
            // ApplyPreset may run before BuildReasoningCard (reflection tests
            // build the form without the reasoning card), so fall back to the
            // canonical candidate list instead of dereferencing null.
            string[] values = reasoningEffortValues != null
                ? reasoningEffortValues
                : new[] { "", "none", "low", "medium", "high", "xhigh", "max" };
            for (int i = 1; i < values.Length; i++)
            {
                if (string.Equals(values[i], value, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
            return 0;
        }

        private string ReasoningEffortLabel(int index)
        {
            string[] values = new[] { "", "none", "low", "medium", "high", "xhigh", "max" };
            if (index <= 0) return UiLanguage.T("跟随模型", "Follow model");
            return values[index];
        }

        private string[] ReasoningEffortLabels()
        {
            return new[]
            {
                UiLanguage.T("跟随模型", "Follow model"), "none", "low", "medium", "high", "xhigh", "max"
            };
        }

        private string AnswerRoomLabel(int index)
        {
            string[] values = new[] { "", "auto", "512", "1024", "2048", "4096" };
            if (index <= 0) return UiLanguage.T("跟随引擎", "Follow engine");
            return values[index];
        }

        private string[] AnswerRoomLabels()
        {
            return new[]
            {
                UiLanguage.T("跟随引擎", "Follow engine"),
                UiLanguage.T("自动", "Auto"), "512", "1024", "2048", "4096"
            };
        }

        private static int[] BuildReasoningIntValues(int[] baseline, int current)
        {
            var values = new List<int>();
            foreach (int value in baseline)
            {
                if (!values.Contains(value)) values.Add(value);
            }
            if (!values.Contains(current)) values.Add(current);
            values.Sort();
            return values.ToArray();
        }

        private static int IndexOfInt(int[] values, int value)
        {
            for (int i = 0; i < values.Length; i++)
            {
                if (values[i] == value) return i;
            }
            return 0;
        }

        private static string ReasoningIntLabel(int value, string zeroLabel)
        {
            return value == 0 ? zeroLabel : value.ToString(CultureInfo.InvariantCulture);
        }

        private static string[] ReasoningIntLabels(int[] values, string zeroLabel)
        {
            var labels = new string[values.Length];
            for (int i = 0; i < values.Length; i++)
            {
                labels[i] = ReasoningIntLabel(values[i], zeroLabel);
            }
            return labels;
        }

        private string ReasoningBudgetLabel(int value)
        {
            if (value == -1) return UiLanguage.T("跟随引擎", "Follow engine");
            if (value == 0) return UiLanguage.T("不限", "Unlimited");
            return value.ToString(CultureInfo.InvariantCulture);
        }

        private string[] ReasoningBudgetLabels()
        {
            var labels = new string[reasoningBudgetValues.Length];
            for (int i = 0; i < reasoningBudgetValues.Length; i++)
            {
                labels[i] = ReasoningBudgetLabel(reasoningBudgetValues[i]);
            }
            return labels;
        }

        private static int ContextIndexForTokens(int tokens)
        {
            long[] all = SetupWizardForm.ContextTokens;
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i] == tokens) return i;
            }
            return -1;
        }

        private static string FormatTokens(int tokens)
        {
            if (tokens >= 1048576 && tokens % 1048576 == 0)
                return (tokens / 1048576).ToString(CultureInfo.InvariantCulture) + "M";
            if (tokens >= 1024 && tokens % 1024 == 0)
                return (tokens / 1024).ToString(CultureInfo.InvariantCulture) + "K";
            return tokens.ToString(CultureInfo.InvariantCulture);
        }

        internal static TuningPreset BuildPreset(int goal, int power)
        {
            var p = new TuningPreset();
            p.CpuShare100W = CpuShareByTier(goal)[Math.Max(0, Math.Min(3, power))];
            p.MaxRunning = 1;             // single-request stability on 8 GB
            p.ResidentExperts = true;
            // KV tail pages to pinned RAM on long contexts. Budget the context
            // from PHYSICAL RAM, not the card's VRAM: ~28 KiB/token here means
            // 1M context alone needs ~30 GiB and collides with the ~11 GiB
            // expert copy -> "RAM ran out loading" before weights land. Keep
            // every preset inside a budget the machine can actually boot.
            // GpuInfo is the single RAM-budget source shared with config
            // generation, so the tuning dialog and the context chip can never
            // disagree about what fits.
            long ramCap = GpuInfo.RamContextCap();
            int maxCtx = ramCap > 0 ? (int)ramCap : 131072;

            if (goal == 0)                // max performance
            {
                p.Name = PresetLabels()[0];
                p.Kv = "k8v4"; p.ResidentCells = 20480; p.Spec = -1; p.SuffixDraft = 0;
                p.Prefill = "auto"; p.VramReserveMib = 256; p.RamReserveMib = 2048;
                p.AdaptSwaps = 96; p.PleIo = "direct";
                p.LongContext = true; p.ContextTokens = maxCtx;
                p.Hint = UiLanguage.T(
                    "k8v4 最省显存 + 引擎默认投机解码 + 动态分块：单请求吞吐最高；上下文按物理内存自动封顶，保证可启动。",
                    "k8v4 (least VRAM) + engine default drafting + chunked prefill: top throughput; context auto-capped by RAM so it always boots.");
            }
            else if (goal == 1)           // max reasoning / quality
            {
                p.Name = PresetLabels()[1];
                p.Kv = "int8"; p.ResidentCells = 32768; p.Spec = 8; p.SuffixDraft = 3;
                p.Prefill = "16384"; p.VramReserveMib = 512; p.RamReserveMib = 4096;
                p.AdaptSwaps = 96; p.PleIo = "direct";
                p.LongContext = true; p.ContextTokens = Math.Min(maxCtx, 262144);
                // The reasoning goal also steers the engine's thinking knobs:
                // raise the default effort and cap the thinking loop so a
                // quality-first run never stalls on a repeated token.
                p.ReasoningEffort = "high";
                p.ThinkingLoopTokens = 256;
                p.Hint = UiLanguage.T(
                    "int8 KV + 更大常驻 + 固定分块 + 保守投机 + 思考强度 high：减少换页抖动，greedy 输出更稳定；上下文按物理内存封顶（≤256K）。",
                    "int8 KV + larger resident + fixed chunks + conservative drafting + high reasoning effort: less paging, steadier greedy; context RAM-capped (≤256K).");
            }
            else                          // balanced
            {
                p.Name = PresetLabels()[2];
                p.Kv = "k8v4"; p.ResidentCells = 20480; p.Spec = 8; p.SuffixDraft = 3;
                p.Prefill = "auto"; p.VramReserveMib = 256; p.RamReserveMib = 3072;
                p.AdaptSwaps = 96; p.PleIo = "direct";
                p.LongContext = true; p.ContextTokens = Math.Min(maxCtx, 131072);
                p.Hint = UiLanguage.T(
                    "省显存 KV + 默认投机 + 动态分块 + 折中内存：速度与质量都够强；上下文按物理内存封顶（≤128K）。",
                    "Compact KV + default drafting + chunked prefill + middle RAM: strong speed and quality; context RAM-capped (≤128K).");
            }
            return p;
        }

        /// <summary>
        /// On open, reflect the loaded configuration in the guided header:
        /// if the saved values line up with one of the presets, preselect it
        /// (so changing the CPU tier applies that goal), otherwise keep the
        /// "current settings" label and describe the effective values.
        /// </summary>
        private void ReflectLoadedPreset(EngineTuning tuning)
        {
            // First align the CPU-power dropdown with the machine's CURRENT
            // Windows power plan. This is display-only (presetTouched stays
            // false), so merely opening the dialog never re-applies a preset
            // on Save unless the user actively picks something. The plan NAME
            // goes into the wide hint label, not the narrow dropdown, so the
            // dropdown text stays within its width budget.
            int activeTier = PowerPlan.ActiveTier();
            if (activeTier >= 0) cpuPowerIndex = activeTier;
            string powerPlanName = PowerPlan.ActiveName();
            string powerNote = string.IsNullOrEmpty(powerPlanName)
                ? ""
                : " · " + UiLanguage.T("当前电源模式", "current power plan") +
                    " " + powerPlanName;
            cpuPowerSelect.Text = CpuPowerLabel(cpuPowerIndex);

            // Max running is part of the identity of a preset too: every
            // guided preset pins it to 1. Without this comparison a config
            // saved with a different concurrency still "matched" the preset,
            // so the header claimed a preset the values did not fully agree
            // with — and the next ApplyPreset silently dropped the 2.
            int effectiveMaxRunning = Math.Max(1, Math.Min(maxRunningLimit,
                tuning.MaxRunning));
            if (!supportsPrefillCpuShare)
            {
                presetHintLabel.Text = UiLanguage.T(
                    "下方为当前生效参数；可直接修改，或选方案一键套用。",
                    "Below are the live values; edit directly or pick a preset.")
                    + powerNote + LiveValueNote(effectiveMaxRunning);
                return;
            }
            for (int goal = 0; goal < 3; goal++)
            {
                for (int power = 0; power < 4; power++)
                {
                    TuningPreset p = BuildPreset(goal, power);
                    int resident = tuning.KvResidentAuto ? -1 : tuning.KvResidentTokens;
                    if (!string.Equals(tuning.Kv, p.Kv, StringComparison.OrdinalIgnoreCase) ||
                        resident != p.ResidentCells ||
                        tuning.Spec != p.Spec || tuning.SuffixDraft != p.SuffixDraft ||
                        !string.Equals(NormalizePrefill(tuning.Prefill),
                            NormalizePrefill(p.Prefill), StringComparison.OrdinalIgnoreCase) ||
                        tuning.VramReserveMib != p.VramReserveMib ||
                        tuning.RamReserveMib != p.RamReserveMib ||
                        tuning.AdaptSwaps != p.AdaptSwaps ||
                        !string.Equals(tuning.PleIo ?? "direct", p.PleIo ?? "direct",
                            StringComparison.OrdinalIgnoreCase) ||
                        tuning.PrefillCpuSharePercent != p.CpuShare100W ||
                        effectiveMaxRunning != p.MaxRunning)
                    {
                        continue;
                    }
                    presetIndex = goal;
                    // The saved config is the user's explicit choice; it wins
                    // over the auto-detected power-plan alignment.
                    cpuPowerIndex = power;
                    presetSelect.Text = p.Name;
                    cpuPowerSelect.Text = CpuPowerLabel(power);
                    presetHintLabel.Text = UiLanguage.T("当前配置对应", "Current config matches")
                        + " " + p.Name + " · " + CpuPowerLabel(power) + powerNote;
                    return;
                }
            }
            // No preset matches the loaded values EXACTLY. A config with one
            // or two hand-tuned values (vram reserve 32 instead of 256, a
            // custom CPU share, …) still is that preset for every practical
            // purpose: name the closest one, keep it as the adaptive goal so
            // switching the CPU tier re-applies it without a re-pick, and
            // say plainly that values differ slightly.
            int nearGoal = BestNearGoal(tuning, supportsPrefill,
                supportsPrefillCpuShare);
            if (nearGoal >= 0)
            {
                TuningPreset near = BuildPreset(nearGoal, 0);
                presetIndex = nearGoal;
                presetSelect.Text = near.Name + UiLanguage.T("（接近）", " (near)");
                presetHintLabel.Text = UiLanguage.T(
                    "当前配置接近「" + near.Name + "」，仅个别值微调；切换 CPU 档位将按该方案重算。",
                    "Live values closely match " + near.Name +
                    "; switching the CPU tier re-applies that plan.")
                    + powerNote + LiveValueNote(effectiveMaxRunning);
                return;
            }
            // Genuinely custom. Show the live values so the user can always
            // see what the engine will actually run with — including max
            // running, which every preset forces back to 1.
            presetHintLabel.Text = UiLanguage.T(
                "下方为当前生效参数（自定义）；可直接修改，或选方案一键套用。",
                "Below are the live values (custom); edit directly or pick a preset.")
                + powerNote + LiveValueNote(effectiveMaxRunning);
        }

        /// <summary>
        /// True when the loaded configuration fully agrees with the given
        /// goal x power preset on every knob the guided card owns. The match
        /// ignores max running (each preset pins it to 1, so a config with a
        /// higher concurrency never agrees and the goal used to stay hidden
        /// until the user re-picked it), and skips the prefill and the CPU
        /// share when the model does not expose them — the presets differ
        /// there but the engine would not honour it, so agreement on the
        /// other eight knobs is what "adaptive" has to look like.
        /// </summary>
        public static bool TuningMatchesPreset(EngineTuning tuning, int goal,
            int power, int effectiveMaxRunning, bool supportsPrefill,
            bool supportsPrefillCpuShare)
        {
            if (tuning == null || goal < 0 || goal > 2 || power < 0 || power > 3)
            {
                return false;
            }
            int compared;
            return CountPresetMatches(tuning, goal, power, effectiveMaxRunning,
                supportsPrefill, supportsPrefillCpuShare, out compared) == compared;
        }

        /// <summary>
        /// How many of the preset's identity knobs the configuration agrees
        /// with at the given goal x power, and how many were compared. The
        /// near-match view needs the count, not just the boolean: a config
        /// with two hand-tuned values (e.g. vram reserve 32 instead of 256)
        /// still IS the performance preset for every practical purpose, and
        /// the strict equality used to hide that from the user.
        /// </summary>
        internal static int CountPresetMatches(EngineTuning tuning, int goal,
            int power, int effectiveMaxRunning, bool supportsPrefill,
            bool supportsPrefillCpuShare, out int compared)
        {
            TuningPreset p = BuildPreset(goal, power);
            int resident = tuning.KvResidentAuto ? -1 : tuning.KvResidentTokens;
            compared = 0;
            int matched = 0;
            if (string.Equals(tuning.Kv, p.Kv, StringComparison.OrdinalIgnoreCase)) matched++;
            compared++;
            if (resident == p.ResidentCells) matched++;
            compared++;
            if (tuning.Spec == p.Spec && tuning.SuffixDraft == p.SuffixDraft) matched++;
            compared++;
            if (tuning.VramReserveMib == p.VramReserveMib) matched++;
            compared++;
            if (tuning.RamReserveMib == p.RamReserveMib) matched++;
            compared++;
            if (tuning.AdaptSwaps == p.AdaptSwaps) matched++;
            compared++;
            if (string.Equals(tuning.PleIo ?? "direct", p.PleIo ?? "direct",
                    StringComparison.OrdinalIgnoreCase)) matched++;
            compared++;
            if (supportsPrefill)
            {
                compared++;
                if (string.Equals(NormalizePrefill(tuning.Prefill),
                        NormalizePrefill(p.Prefill), StringComparison.OrdinalIgnoreCase)) matched++;
            }
            if (supportsPrefillCpuShare)
            {
                compared++;
                if (tuning.PrefillCpuSharePercent == p.CpuShare100W) matched++;
            }
            if (effectiveMaxRunning == p.MaxRunning) matched++;
            compared++;
            return matched;
        }

        /// <summary>
        /// The goal whose preset the configuration comes closest to, when at
        /// most two of its knobs differ (the power tier is chosen freely: the
        /// best tier scores). Returns -1 when even the closest preset differs
        /// in more than two values — that is genuinely custom, and claiming a
        /// preset there would be a lie.
        /// </summary>
        internal static int BestNearGoal(EngineTuning tuning, bool supportsPrefill,
            bool supportsPrefillCpuShare)
        {
            int effectiveMaxRunning = Math.Max(1, Math.Min(tuning.MaxRunningLimit,
                tuning.MaxRunning));
            int bestGoal = -1;
            int bestScore = -1;
            int compared = 0;
            for (int goal = 0; goal < 3; goal++)
            {
                int goalBest = -1;
                for (int power = 0; power < 4; power++)
                {
                    int score = CountPresetMatches(tuning, goal, power,
                        effectiveMaxRunning, supportsPrefill,
                        supportsPrefillCpuShare, out compared);
                    if (score > goalBest) goalBest = score;
                }
                if (goalBest > bestScore)
                {
                    bestScore = goalBest;
                    bestGoal = goal;
                }
            }
            return bestScore >= compared - 2 ? bestGoal : -1;
        }

        /// <summary>
        /// The goal x power preset the loaded configuration agrees with,
        /// or -1 when nothing matches. Shared by the guided header and the
        /// advanced dialog's guided tab so both always show the same
        /// adaptive goal — the bug this fixes was the advanced tab falling
        /// back to the placeholder "当前设置" while the main dialog
        /// recognised the preset, so switching the CPU tier there never
        /// re-applied the goal until the user picked the goal again.
        /// </summary>
        internal static int MatchPreset(EngineTuning tuning, bool supportsPrefill,
            bool supportsPrefillCpuShare)
        {
            // Max running is part of the identity of a preset too: every
            // guided preset pins it to 1. Without this comparison a config
            // saved with a different concurrency would "match" the preset
            // and the next ApplyPreset would silently drop it.
            int effectiveMaxRunning = Math.Max(1, Math.Min(tuning.MaxRunningLimit,
                tuning.MaxRunning));
            for (int goal = 0; goal < 3; goal++)
            {
                for (int power = 0; power < 4; power++)
                {
                    if (!TuningMatchesPreset(tuning, goal, power, effectiveMaxRunning,
                            supportsPrefill, supportsPrefillCpuShare))
                    {
                        continue;
                    }
                    return goal;
                }
            }
            return -1;
        }

        /// <summary>
        /// Pushes the given goal x power preset into the live dialog state
        /// (every guided knob plus the max-running field) without touching
        /// presetIndex/presetTouched: the caller decides when the preset
        /// becomes the user's official choice. Shared by ApplyPreset and by
        /// the advanced dialog's OK path so the two can never diverge.
        /// </summary>
        private void SyncFromPreset(TuningPreset p)
        {
            int kv = IndexOf(kvValues, p.Kv);
            if (kv < 0) kv = 0;
            kvIndex = kv;
            residentIndex = p.ResidentCells > 0
                ? IndexOfResident(p.ResidentCells, false)
                : 0;
            specIndex = IndexOfSpec(p.Spec, p.SuffixDraft);
            prefillIndex = IndexOfPrefill(p.Prefill);
            residentExperts = p.ResidentExperts;
            adaptSwaps = p.AdaptSwaps;
            pleIo = p.PleIo ?? "direct";

            // A preset carries the thinking knobs the goal implies: the
            // quality goal raises reasoning effort and caps the thinking
            // loop. Only the knobs the installed engine exposes are touched.
            if (supportsReasoningEffort &&
                !string.IsNullOrEmpty(p.ReasoningEffort) &&
                EngineTuning.IsReasoningEffortChoice(p.ReasoningEffort))
            {
                reasoningEffort = p.ReasoningEffort;
                if (reasoningEffortValues != null)
                {
                    reasoningEffortIndex = IndexOfReasoningEffort(p.ReasoningEffort);
                    if (reasoningEffortSelect != null)
                    {
                        reasoningEffortSelect.Text =
                            ReasoningEffortLabel(reasoningEffortIndex);
                    }
                }
            }
            if (supportsThinkingLoopTokens && p.ThinkingLoopTokens >= 0)
            {
                thinkingLoopTokens = p.ThinkingLoopTokens;
                if (thinkingLoopValues != null)
                {
                    thinkingLoopIndex = IndexOfInt(thinkingLoopValues, p.ThinkingLoopTokens);
                    if (thinkingLoopSelect != null)
                    {
                        thinkingLoopSelect.Text = ReasoningIntLabel(
                            thinkingLoopValues[thinkingLoopIndex],
                            UiLanguage.T("永不", "Never"));
                    }
                }
            }
            residentSelect.Text = ResidentDisplayLabel(residentIndex);
            specSelect.Text = SpecLabel(specIndex);
            prefillSelect.Text = PrefillLabel(prefillIndex);
            vramInput.Text = p.VramReserveMib.ToString(CultureInfo.InvariantCulture);
            ramInput.Text = p.RamReserveMib.ToString(CultureInfo.InvariantCulture);
            LastRamReserveMib = p.RamReserveMib;
            maxRunningInput.Text = Math.Max(1, Math.Min(maxRunningLimit,
                p.MaxRunning)).ToString(CultureInfo.InvariantCulture);
            prefillCpuShareInput.Text = supportsPrefillCpuShare
                ? p.CpuShare100W.ToString(CultureInfo.InvariantCulture) : "";
            UpdateKvResidentUi();
            UpdatePrefillDetail();
            GpuInfo.LongContextMode = p.LongContext;

            // Remember which context chip this preset needs. The wizard reads
            // RequestedContextIndex after save and switches the global context
            // so a 128K/256K preset never runs under a stale 1M config that
            // cannot fit the KV tail into RAM.
            requestedContextIndex = ContextIndexForTokens(p.ContextTokens);
            string ctxName = requestedContextIndex >= 0 &&
                requestedContextIndex < SetupWizardForm.ContextLabels.Length
                    ? SetupWizardForm.ContextLabels[requestedContextIndex]
                    : FormatTokens(p.ContextTokens);
            presetHintLabel.Text = p.Name + " · " + UiLanguage.T("上下文", "Context") +
                " " + ctxName + " · " + p.Hint;
        }

        private int ReadIntSafe(SetupInput input)
        {
            int parsed;
            return input != null && int.TryParse(input.Text, out parsed) ? parsed : -1;
        }

        /// <summary>
        /// The live dialog state as an EngineTuning snapshot, so the adaptive
        /// preset match always sees what is on screen right now (the user may
        /// have edited fields since the dialog opened, or applied a preset
        /// earlier in this session). Fields that cannot be parsed back out of
        /// the controls keep their loaded value.
        /// </summary>
        private EngineTuning AdaptiveTuningSnapshot()
        {
            var snapshot = new EngineTuning();
            EngineTuning source = lastTuning ?? new EngineTuning();
            snapshot.SupportsPrefillCpuShare = source.SupportsPrefillCpuShare;
            snapshot.MaxRunningLimit = maxRunningLimit;
            snapshot.Kv = kvIndex >= 0 && kvIndex < kvValues.Length
                ? kvValues[kvIndex] : source.Kv;
            snapshot.KvResidentAuto = residentIndex == 0;
            snapshot.KvResidentTokens = residentIndex == 0 ? 0
                : residentValues[Math.Max(0, Math.Min(
                    residentValues.Length - 1, residentIndex))];
            snapshot.Spec = specValues[Math.Max(0, Math.Min(
                specValues.Length - 1, specIndex))];
            snapshot.SuffixDraft = suffixValues[Math.Max(0, Math.Min(
                suffixValues.Length - 1, specIndex))];
            snapshot.Prefill = prefillIndex >= 0 && prefillIndex < prefillValues.Length
                ? prefillValues[prefillIndex] : source.Prefill;
            int parsed;
            snapshot.MaxRunning = int.TryParse(maxRunningInput != null
                    ? maxRunningInput.Text : null, out parsed)
                ? Math.Max(1, Math.Min(maxRunningLimit, parsed))
                : source.MaxRunning;
            snapshot.VramReserveMib = ReadIntSafe(vramInput);
            if (snapshot.VramReserveMib < 0) snapshot.VramReserveMib = source.VramReserveMib;
            snapshot.RamReserveMib = ReadIntSafe(ramInput);
            if (snapshot.RamReserveMib < 0) snapshot.RamReserveMib = source.RamReserveMib;
            snapshot.AdaptSwaps = adaptSwaps;
            snapshot.PleIo = pleIo;
            snapshot.ResidentExperts = residentExperts;
            if (supportsPrefillCpuShare)
            {
                snapshot.PrefillCpuSharePercent = ReadIntSafe(prefillCpuShareInput);
                if (snapshot.PrefillCpuSharePercent < 0)
                {
                    snapshot.PrefillCpuSharePercent = source.PrefillCpuSharePercent;
                }
            }
            return snapshot;
        }

        /// <summary>
        /// A short suffix for the custom-config hint that names the value the
        /// engine will actually run. Max running is the knob the user most
        /// often adjusts and most often loses to a preset, so it is the one
        /// value quoted here.
        /// </summary>
        private string LiveValueNote(int effectiveMaxRunning)
        {
            if (maxRunningLimit <= 1) return "";
            return " · " + UiLanguage.T(
                "当前最大并发 " + effectiveMaxRunning + "，保存后引擎按此值运行",
                "Current max running " + effectiveMaxRunning +
                "; the engine runs with it after Save");
        }

        private void ApplyPreset()
        {
            if (presetIndex < 0)
            {
                presetHintLabel.Text = UiLanguage.T(
                    "请先选①优化目标，再选②CPU 功耗档位。",
                    "Pick ① goal, then ② CPU power tier.");
                return;
            }
            TuningPreset p = BuildPreset(presetIndex, cpuPowerIndex);
            int presetMaxRunning = Math.Max(1, Math.Min(maxRunningLimit, p.MaxRunning));
            bool maxRunningOverridden = maxRunningLimit > 1 &&
                initialMaxRunning != presetMaxRunning;
            SyncFromPreset(p);
            if (maxRunningOverridden)
            {
                // Every guided preset pins max-running to 1. If the loaded
                // config carried a different value, say so here instead of
                // silently dropping it — the user asked "where did my 2 go?".
                presetHintLabel.Text += UiLanguage.T(
                    " · 最大并发已改为 " + presetMaxRunning + "（原 " +
                    initialMaxRunning + "）",
                    " · max running set to " + presetMaxRunning + " (was " +
                    initialMaxRunning + ")");
            }
        }

        // Returns the applied plan name, or null when the switch failed.
        private string ApplySelectedPowerPlan()
        {
            // 0/1 -> high performance, 2 -> balanced, 3 -> saver
            int kind = cpuPowerIndex <= 1 ? 1 : (cpuPowerIndex == 3 ? 2 : 0);
            string name;
            return PowerPlan.Apply(kind, out name) ? name : null;
        }

        private void ApplyPowerPlanOnly()
        {
            string name = ApplySelectedPowerPlan();
            if (name != null)
            {
                powerPlanPending = false;
                presetHintLabel.Text = UiLanguage.T("电源模式已切换为", "Power plan switched to")
                    + " " + name + " · " + CpuPowerLabel(cpuPowerIndex);
            }
            else
            {
                ShowStatus(UiLanguage.T("未能切换电源模式（可能需要管理员权限）。",
                    "Could not switch power plan (may need admin rights)."), true);
            }
        }

        private void ShowStatus(string text, bool error)
        {
            statusLabel.Text = text;
            statusLabel.ForeColor = error
                ? Color.FromArgb(219, 132, 132)
                : Color.FromArgb(126, 139, 153);
        }

        private void SaveAndClose()
        {
            int vram;
            if (!int.TryParse(vramInput.Text.Trim(), out vram) || vram < 0 || vram > 4096)
            {
                ShowStatus(UiLanguage.T("显存预留请输入 0–4096 MiB。",
                    "VRAM reserve must be 0–4096 MiB."), true);
                return;
            }
            int ram;
            if (!int.TryParse(ramInput.Text.Trim(), out ram) || ram < 0 || ram > 32768)
            {
                ShowStatus(UiLanguage.T("内存预留请输入 0–32768 MiB。",
                    "RAM reserve must be 0–32768 MiB."), true);
                return;
            }
            int maxRunning;
            if (!int.TryParse(maxRunningInput.Text.Trim(), out maxRunning) ||
                maxRunning < 1 || maxRunning > maxRunningLimit)
            {
                ShowStatus(UiLanguage.T("最大并发请输入 1–" + maxRunningLimit + "。",
                    "Max running must be 1–" + maxRunningLimit + "."), true);
                return;
            }
            int prefillCpuShare = 0;
            if (supportsPrefillCpuShare &&
                (!int.TryParse(prefillCpuShareInput.Text.Trim(), out prefillCpuShare) ||
                    prefillCpuShare < 0 || prefillCpuShare > 100))
            {
                ShowStatus(UiLanguage.T("预填充 CPU 分担请输入 0–100。", "Prefill CPU share must be 0–100."), true);
                prefillCpuShareInput.Focus();
                return;
            }
            var tuning = new EngineTuning();
            tuning.ModelInfo = modelInfo;
            tuning.Kv = kvValues[Math.Max(0, Math.Min(kvValues.Length - 1, kvIndex))];
            tuning.VramReserveMib = vram;
            tuning.RamReserveMib = ram;
            tuning.Spec = specValues[Math.Max(0, Math.Min(specValues.Length - 1, specIndex))];
            tuning.SuffixDraft = suffixValues[Math.Max(0, Math.Min(suffixValues.Length - 1, specIndex))];
            tuning.Prefill = supportsPrefill
                ? prefillValues[Math.Max(0, Math.Min(prefillValues.Length - 1, prefillIndex))]
                : "auto";
            tuning.MaxRunning = maxRunning;
            tuning.PrefillCpuSharePercent = supportsPrefillCpuShare ? prefillCpuShare : 0;
            tuning.SupportsPrefillCpuShare = supportsPrefillCpuShare;
            tuning.KvResidentAuto = residentIndex == 0;
            tuning.KvResidentTokens = residentIndex == 0
                ? -1
                : residentValues[Math.Max(0, Math.Min(residentValues.Length - 1, residentIndex))];
            tuning.Drafter = drafter;
            tuning.DraftExperts = draftExperts;
            tuning.MtpMaxT = mtpMaxT;
            tuning.MtpWindow = mtpWindow;
            tuning.ResidentExperts = residentExperts;
            tuning.AdaptSwaps = adaptSwaps;
            tuning.ResidentBudgetGib = residentBudgetGib;
            tuning.PleIo = pleIo;
            tuning.PleInflight = pleInflight;
            tuning.ConversationCacheMib = conversationCacheMib;
            tuning.ConversationCacheDiskMib = conversationCacheDiskMib;
            tuning.PoolWorkers = poolWorkers;
            tuning.ConversationSlots = conversationSlots;
            tuning.ConversationMinFreeMib = conversationMinFreeMib;
            tuning.SupportsExpertCache = supportsExpertCache;
            tuning.SupportsPleIo = supportsPleIo;
            tuning.SupportsPleInflight = supportsPleInflight;
            tuning.SupportsConversationCache = supportsConversationCache;
            tuning.SupportsReasoningEffort = supportsReasoningEffort;
            tuning.ReasoningEffort = reasoningEffort;
            tuning.SupportsThinkingLoopTokens = supportsThinkingLoopTokens;
            tuning.ThinkingLoopTokens = thinkingLoopTokens;
            tuning.SupportsThinkingMaxCodeblocks = supportsThinkingMaxCodeblocks;
            tuning.ThinkingMaxCodeblocks = thinkingMaxCodeblocks;
            tuning.SupportsReasoningBudgetTokens = supportsReasoningBudgetTokens;
            tuning.ReasoningBudgetTokens = reasoningBudgetTokens;
            tuning.SupportsAnswerRoom = supportsAnswerRoom;
            tuning.AnswerRoom = answerRoom;

            // Save is linked to the power plan: once a goal/power tier was
            // chosen, apply it here so no separate "Apply power plan" click
            // is required. A failed switch (admin rights) must not block the
            // parameter save.
            string powerPlanName = null;
            if (powerPlanPending)
            {
                powerPlanName = ApplySelectedPowerPlan();
            }
            AppliedPowerPlan = powerPlanName;

            int count;
            try
            {
                if (ensureConfigs != null) ensureConfigs();
                tuning.ModelAlias = modelAlias;
                count = tuning.Save(root, modelPath, modelAlias);
                EngineTuning.SaveLongContextMode(GpuInfo.LongContextMode);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (count == 0)
            {
                ShowStatus(UiLanguage.T("没有找到可写入的配置文件，请先保存运行环境。",
                    "No config file to update. Save the runtime folder first."), true);
                return;
            }
            DialogResult = DialogResult.OK;
            Close();
        }

        private static string NormalizePrefill(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return "auto";
            }
            string text = value.Trim();
            if (string.Equals(text, "auto", StringComparison.OrdinalIgnoreCase))
            {
                return "auto";
            }
            if (text.StartsWith("auto:", StringComparison.OrdinalIgnoreCase))
            {
                string suffix = text.Substring(5).Trim();
                int tokens;
                if (int.TryParse(suffix, NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out tokens) && tokens > 0)
                {
                    return "auto:" + tokens.ToString(CultureInfo.InvariantCulture);
                }
            }
            int fixedValue;
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture,
                    out fixedValue) && fixedValue > 0)
            {
                return fixedValue.ToString(CultureInfo.InvariantCulture);
            }
            return "auto";
        }

        private static int IndexOf(string[] values, string value)
        {
            for (int i = 0; i < values.Length; i++)
            {
                if (string.Equals(values[i], value, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
            return 0;
        }

        /// <summary>
        /// The built-in prefill choices plus the value already stored in the
        /// preset. A fixed 12288 (hand-edited or from an older build) must stay
        /// visible and be saved back unchanged instead of turning into
        /// "dynamic" merely because it is not one of the seven defaults.
        /// </summary>
        private static string[] BuildPrefillValues(string current)
        {
            var list = new List<string>(PrefillBaseValues);
            string normalized = NormalizePrefill(current);
            int existing = list.FindIndex(x => string.Equals(x, normalized,
                StringComparison.OrdinalIgnoreCase));
            if (existing >= 0)
            {
                return list.ToArray();
            }
            if (normalized.StartsWith("auto:", StringComparison.OrdinalIgnoreCase))
            {
                int insertAt = 1;
                for (int i = 1; i < list.Count; i++)
                {
                    if (!list[i].StartsWith("auto:", StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }
                    insertAt = i + 1;
                }
                list.Insert(insertAt, normalized);
            }
            else
            {
                int value;
                int insertAt = list.Count;
                if (int.TryParse(normalized, NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out value))
                {
                    for (int i = 4; i < list.Count; i++)
                    {
                        int candidate;
                        if (int.TryParse(list[i], NumberStyles.Integer,
                                CultureInfo.InvariantCulture, out candidate) && candidate > value)
                        {
                            insertAt = i;
                            break;
                        }
                    }
                }
                list.Insert(insertAt, normalized);
            }
            return list.ToArray();
        }

        private int IndexOfPrefill(string value)
        {
            string normalized = NormalizePrefill(value);
            for (int i = 0; i < prefillValues.Length; i++)
            {
                if (string.Equals(prefillValues[i], normalized, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
            return 0;
        }

        private int IndexOfSpec(int spec, int suffix)
        {
            for (int i = 0; i < specValues.Length; i++)
            {
                if (specValues[i] == spec && suffixValues[i] == suffix)
                {
                    return i;
                }
            }
            return 0;
        }

        private string KvLabel(int index)
        {
            int normalized = Math.Max(0, Math.Min(kvLabels.Length - 1, index));
            return kvLabels[normalized];
        }

        private string SpecLabel(int index)
        {
            return specLabels[Math.Max(0, Math.Min(specLabels.Length - 1, index))];
        }

        private string PrefillLabel(int index)
        {
            if (!supportsPrefill)
            {
                return UiLanguage.T("不可用", "Unavailable");
            }
            int normalized = Math.Max(0, Math.Min(prefillValues.Length - 1, index));
            string value = prefillValues[normalized];
            if (string.Equals(value, "auto", StringComparison.OrdinalIgnoreCase))
            {
                return UiLanguage.English ? "Dynamic" : "动态分配";
            }
            if (value.StartsWith("auto:", StringComparison.OrdinalIgnoreCase))
            {
                string tokens = TokenLabel(int.Parse(value.Substring(5),
                    CultureInfo.InvariantCulture));
                return UiLanguage.English
                    ? "Auto ≤ " + tokens
                    : "自动上限 " + tokens;
            }
            string fixedTokens = TokenLabel(int.Parse(value,
                CultureInfo.InvariantCulture));
            return UiLanguage.English
                ? "Fixed " + fixedTokens
                : "固定 " + fixedTokens;
        }

        private string[] PrefillLabelsForMenu()
        {
            var labels = new string[prefillValues.Length];
            for (int i = 0; i < labels.Length; i++)
            {
                labels[i] = PrefillLabel(i);
            }
            return labels;
        }

        private void UpdatePrefillDetail()
        {
            if (prefillDetailLabel == null)
            {
                return;
            }
            if (!supportsPrefill)
            {
                prefillDetailLabel.Text = UiLanguage.T("仅 Qwen4 / Flash-Next 支持",
                    "Qwen4 / Flash-Next only");
                return;
            }
            string value = prefillValues[Math.Max(0, Math.Min(
                prefillValues.Length - 1, prefillIndex))];
            if (string.Equals(value, "auto", StringComparison.OrdinalIgnoreCase))
            {
                prefillDetailLabel.Text = UiLanguage.T("按长度/显存动态分配",
                    "Dynamic by length/VRAM");
            }
            else if (value.StartsWith("auto:", StringComparison.OrdinalIgnoreCase))
            {
                prefillDetailLabel.Text = UiLanguage.T("自动分块，限制单块上限",
                    "Auto chunks, capped");
            }
            else
            {
                prefillDetailLabel.Text = UiLanguage.T("固定分块，方便对比",
                    "Fixed chunk");
            }
        }

        /// <summary>
        /// Rewrites the two memory-guard labels under the RAM reserve input:
        /// what the reserve actually does (a soft floor that can be borrowed
        /// from, not an exit) and the concrete levers that keep the model up
        /// when RAM runs low. Both labels stay short (AutoEllipsis) so the
        /// card keeps its clean fixed layout; the full explanation and the
        /// full suggestion list are reachable by hovering, which is set on
        /// the same refresh. Safe to call from TextChanged, presets, resets
        /// and the advanced dialog.
        /// </summary>
        private void UpdateMemoryGuardAdvice()
        {
            if (memoryGuardLabel == null || memorySuggestionLabel == null)
            {
                return;
            }
            int reserve;
            if (!int.TryParse(ramInput != null ? ramInput.Text : null,
                    NumberStyles.Integer, CultureInfo.InvariantCulture,
                    out reserve) || reserve < 0)
            {
                // An empty or invalid field is mid-typing: fall back to the
                // last known value instead of explaining "guard off".
                reserve = Math.Max(0, LastRamReserveMib);
            }
            string explanation = MemoryGuardAdvisor.Explain(
                reserve, conversationMinFreeMib);
            memoryGuardLabel.Text = explanation;
            memoryGuardLabel.ForeColor = Color.FromArgb(126, 139, 153);
            if (memoryGuardTip != null)
            {
                memoryGuardTip.SetToolTip(memoryGuardLabel,
                    WrapTipText(explanation, memoryGuardLabel.Font, TipTextWidth));
            }

            List<string> lines = MemoryGuardAdvisor.Suggestions(reserve,
                conversationMinFreeMib, conversationCacheDiskMib,
                residentExperts, supportsConversationCache,
                supportsConversationCache, MemoryGuardAdvisor.TotalRamMib(),
                MemoryGuardAdvisor.CommitFreeMib(),
                MemoryGuardAdvisor.PageFileAutomatic() ?? true);
            string suggestion = lines.Count == 0 ? "" :
                string.Join("\n", lines.ToArray());
            memorySuggestionLabel.Text = suggestion;
            if (memorySuggestionTip != null)
            {
                memorySuggestionTip.SetToolTip(memorySuggestionLabel,
                    WrapTipText(suggestion, memorySuggestionLabel.Font, TipTextWidth));
            }
        }

        // The hover tips carry long Chinese sentences that WinForms renders
        // as one strip when the text has no newlines. Wrapping them to a
        // fixed width keeps the popup readable. 330px fits the card's
        // content column and stays inside the tuning window.
        private const int TipTextWidth = 330;

        /// <summary>
        /// Wraps text to a fixed pixel width so a ToolTip popup stays a
        /// readable block instead of one long strip. Explicit newlines are
        /// preserved (each line is wrapped on its own); CJK breaks anywhere
        /// and Latin words break at spaces. Pure function — the same input
        /// always yields the same output, so the test suite can pin it.
        /// </summary>
        internal static string WrapTipText(string text, Font font, int width)
        {
            if (string.IsNullOrEmpty(text) || width <= 0)
            {
                return text ?? "";
            }
            var result = new StringBuilder();
            string[] lines = text.Replace("\r\n", "\n").Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                if (i > 0) result.Append('\n');
                result.Append(WrapTipLine(lines[i], font, width));
            }
            return result.ToString();
        }

        private static string WrapTipLine(string line, Font font, int width)
        {
            if (string.IsNullOrEmpty(line)) return line ?? "";
            // One measure surface for the whole line; TextRenderingHint set
            // explicitly so the width estimate matches how ToolTip paints.
            using (var bitmap = new Bitmap(1, 1))
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.TextRenderingHint =
                    System.Drawing.Text.TextRenderingHint.AntiAlias;
                var result = new StringBuilder();
                int start = 0;
                while (start < line.Length)
                {
                    // Skip any leading space so a wrapped line never starts
                    // with whitespace.
                    while (start < line.Length && line[start] == ' ') start++;
                    if (start >= line.Length) break;

                    // Longest prefix of this segment that still fits. CJK
                    // has no spaces, so this breaks anywhere; Latin text
                    // breaks at whatever character count fits (a space
                    // inside the segment is a legal break point for CJK
                    // fonts too, but we do not chase word boundaries here —
                    // the tip text is mostly Chinese).
                    int best = start;
                    for (int end = line.Length; end > start; end--)
                    {
                        SizeF size = graphics.MeasureString(
                            line.Substring(start, end - start), font,
                            new PointF(0, 0),
                            StringFormat.GenericTypographic);
                        if (size.Width <= width)
                        {
                            best = end;
                            break;
                        }
                    }
                    if (best == start)
                    {
                        // Not even one character fits: place a single
                        // character so the loop always advances.
                        best = start + 1;
                    }
                    if (result.Length > 0) result.Append('\n');
                    result.Append(line.Substring(start, best - start));
                    start = best;
                }
                return result.ToString();
            }
        }

        // Last known ram-reserve-mib, read at construction. UpdateMemoryGuardAdvice
        // falls back to it while the input is empty or invalid (mid-typing), so
        // the advice never flips to "guard off" on a keystroke.
        private int LastRamReserveMib;

        private void OpenAdvanced()
        {
            if (advancedButton == null || !advancedButton.Enabled)
            {
                return;
            }
            // Hand the guided tab the live alignment so its "引导方案" dropdowns
            // open on the current goal/power instead of a blank placeholder.
            // The goal is the ADAPTIVE one: whenever the loaded configuration
            // agrees with a preset, show that goal even if the user never
            // picked one this session. The old value was presetTouched-only,
            // so the guided tab fell back to "当前设置" while the main dialog
            // recognised the same config — and switching the CPU tier there
            // never re-applied the goal until the user picked the goal again.
            int goal = presetTouched ? presetIndex
                : EngineTuningForm.MatchPreset(AdaptiveTuningSnapshot(),
                    supportsPrefill, supportsPrefillCpuShare);
            if (goal < 0 && !presetTouched)
            {
                // Even an approximate match names the plan better than the
                // placeholder; the advanced tab keeps it dormant until the
                // user actually picks something there.
                goal = EngineTuningForm.BestNearGoal(AdaptiveTuningSnapshot(),
                    supportsPrefill, supportsPrefillCpuShare);
            }
            int power = presetTouched
                ? cpuPowerIndex
                : (PowerPlan.ActiveTier() >= 0 ? PowerPlan.ActiveTier() : cpuPowerIndex);
            // Speculative decoding advice is only as good as the live values
            // it cites: the verification window (spec), the model's context
            // ceiling, the KV precision and the KV-residency state the draft
            // cache would interact with.
            int liveSpec = specValues[Math.Max(0, Math.Min(specValues.Length - 1,
                specIndex))];
            int liveContext = modelInfo != null && modelInfo.Valid
                ? (int)Math.Min(int.MaxValue, modelInfo.ContextLength) : 0;
            int liveKvResident = residentIndex == 0 ? -1
                : residentValues[Math.Max(0, Math.Min(
                    residentValues.Length - 1, residentIndex))];
            using (var dialog = new AdvancedTuningForm(modelInfo, drafter,
                draftExperts, mtpMaxT, mtpWindow, residentExperts, adaptSwaps,
                residentBudgetGib, pleIo, pleInflight, conversationCacheMib,
                conversationCacheDiskMib, modelInfo != null && modelInfo.HasDmtp &&
                    EngineCapabilities.SupportsDmtp(root), root,
                poolWorkers, conversationSlots, conversationMinFreeMib,
                goal, power, liveSpec, liveContext, liveKvResident,
                residentIndex == 0,
                // -1 means "the live reserve is unknown". Passing it through
                // would make the memory page seed its reserve field from the
                // advisor default while its reference column still quoted the
                // unknown state ("0 = 关闭守卫"), so the two disagree. Resolve
                // it to the default the page itself opens on.
                LastRamReserveMib >= 0
                    ? LastRamReserveMib
                    : MemoryGuardAdvisor.DefaultRamReserveMib))
            {
                if (dialog.ShowDialog(this) == DialogResult.OK)
                {
                    drafter = dialog.DrafterValue;
                    draftExperts = dialog.DraftExpertsValue;
                    mtpMaxT = dialog.MtpMaxTValue;
                    mtpWindow = dialog.MtpWindowValue;
                    residentExperts = dialog.ResidentExpertsValue;
                    adaptSwaps = dialog.AdaptSwapsValue;
                    residentBudgetGib = dialog.ResidentBudgetGibValue;
                    pleIo = dialog.PleIoValue;
                    pleInflight = dialog.PleInflightValue;
                    conversationCacheMib = dialog.ConversationCacheMibValue;
                    conversationCacheDiskMib = dialog.ConversationCacheDiskMibValue;
                    poolWorkers = dialog.PoolWorkersValue;
                    conversationSlots = dialog.ConversationSlotsValue;
                    conversationMinFreeMib = dialog.ConversationMinFreeMibValue;
                    // The memory-optimisation tab owns the RAM reserve and
                    // the conversation disk tier: mirror both onto the main
                    // card (the reserve input and the guard advice read it)
                    // so the two dialogs never disagree about what runs.
                    if (dialog.MemoryPageTouched)
                    {
                        ramInput.Text = dialog.MemoryReserveValue
                            .ToString(CultureInfo.InvariantCulture);
                        LastRamReserveMib = dialog.MemoryReserveValue;
                        conversationCacheDiskMib = dialog.MemoryDiskTierMib;
                    }
                    // The advanced dialog carries the conversation-cache floor
                    // and disk tier that the guard advice is built from; the
                    // labels under the reserve must not keep quoting the old
                    // pair after the dialog closes.
                    UpdateMemoryGuardAdvice();
                    // A guided preset picked on the Advanced "引导方案" tab wins
                    // over the raw advanced switches: re-apply the full goal x
                    // power plan so every field and the context stay coherent.
                    if (dialog.PresetGoal >= 0)
                    {
                        presetIndex = dialog.PresetGoal;
                        cpuPowerIndex = dialog.PresetPower >= 0 ? dialog.PresetPower : cpuPowerIndex;
                        // The advanced guided tab is an explicit pick, so Save
                        // must apply the power plan too.
                        presetTouched = true;
                        powerPlanPending = true;
                        presetSelect.Text = PresetLabels()[presetIndex];
                        cpuPowerSelect.Text = CpuPowerLabel(cpuPowerIndex);
                        ApplyPreset();
                        lastTuning = AdaptiveTuningSnapshot();
                        ApplyPowerPlanOnly();
                    }
                }
            }
        }

        private string ResidentDisplayLabel(int index)
        {
            int normalized = Math.Max(0, Math.Min(residentLabels.Length - 1, index));
            if (normalized == 0)
            {
                return UiLanguage.English ? "Dynamic" : "动态分配";
            }
            return ResidentLabel(normalized);
        }

        private string ResidentLabel(int index)
        {
            int normalized = Math.Max(0, Math.Min(residentLabels.Length - 1, index));
            if (normalized == 0)
            {
                return UiLanguage.English ? "Dynamic" : "动态分配";
            }
            if (normalized == 1)
            {
                return UiLanguage.T("关闭", "Off");
            }
            return TokenLabel(residentValues[normalized]);
        }

        private string[] ResidentLabelsForMenu()
        {
            var labels = new string[residentLabels.Length];
            for (int i = 0; i < labels.Length; i++)
            {
                labels[i] = ResidentLabel(i);
            }
            return labels;
        }

        private string[] ResidentDetails()
        {
            int precisionIndex = Math.Max(0, Math.Min(kvValues.Length - 1, kvIndex));
            string precision = kvValues[precisionIndex];
            string vram = GpuMemory.FormatVram(GpuMemory.TotalMib());
            var details = new string[residentValues.Length];
            for (int i = 0; i < details.Length; i++)
            {
                if (i == 0)
                {
                    details[i] = UiLanguage.English
                        ? vram + "; suggested ceiling from the VRAM tier"
                        : vram + "，按显存档位推荐上限";
                }
                else if (i == 1)
                {
                    details[i] = UiLanguage.T("不预留 KV 驻留", "No resident KV");
                }
                else
                {
                    int mib = GpuMemory.EstimatedKvResidentMib(residentValues[i],
                        precision, modelInfo);
                    details[i] = mib > 0
                        ? (UiLanguage.English ? "~" : "约 ") + mib + " MiB main-model KV (" +
                            precision + ")"
                        : UiLanguage.English
                            ? TokenLabel(residentValues[i]) + " positions (no layer count)"
                            : TokenLabel(residentValues[i]) + " 个位置（缺少模型层数）";
                }
            }
            return details;
        }

        private int EffectiveResidentTokens()
        {
            if (residentIndex <= 0)
            {
                return GpuMemory.RecommendKvResidentTokens(
                    kvValues[Math.Max(0, Math.Min(kvValues.Length - 1, kvIndex))]);
            }
            return residentValues[Math.Max(0, Math.Min(residentValues.Length - 1, residentIndex))];
        }

        private bool ResidentUsable()
        {
            string precision = kvValues[Math.Max(0, Math.Min(kvValues.Length - 1, kvIndex))];
            return modelInfo != null && modelInfo.Valid &&
                BasaltModelInspector.CanUseKvResident(modelInfo, precision);
        }

        private void UpdateKvResidentUi()
        {
            if (residentSelect == null)
            {
                return;
            }
            string precision = kvValues[Math.Max(0, Math.Min(kvValues.Length - 1, kvIndex))];
            bool packed = BasaltModelInspector.IsPackedKv(precision);
            bool usable = ResidentUsable();
            residentSelect.Enabled = usable;
            residentSelect.Cursor = usable ? Cursors.Hand : Cursors.Default;
            residentSelect.Text = usable
                ? ResidentDisplayLabel(residentIndex)
                : packed
                    ? UiLanguage.T("打包 KV 不支持", "Not with packed KV")
                    : UiLanguage.T("该模型不支持", "Not supported");
            UpdateResidentDetail();
        }

        private void UpdateResidentDetail()
        {
            if (residentDetailLabel == null)
            {
                return;
            }
            string precision = kvValues[Math.Max(0, Math.Min(kvValues.Length - 1, kvIndex))];
            if (!ResidentUsable())
            {
                residentDetailLabel.Text = BasaltModelInspector.IsPackedKv(precision)
                    ? UiLanguage.T("打包 KV 不支持", "Not with packed KV")
                    : UiLanguage.T("该模型不支持 KV 驻留", "KV resident not supported");
                residentDetailLabel.ForeColor = Color.FromArgb(106, 119, 133);
                return;
            }
            int tokens = EffectiveResidentTokens();
            if (tokens <= 0)
            {
                residentDetailLabel.Text = UiLanguage.T("不预留 KV 驻留", "No resident KV");
                residentDetailLabel.ForeColor = Color.FromArgb(106, 119, 133);
                return;
            }
            int normalized = Math.Max(0, Math.Min(residentLabels.Length - 1, residentIndex));
            if (normalized == 1)
            {
                residentDetailLabel.Text = UiLanguage.T("不预留 KV 驻留",
                    "No resident KV");
                return;
            }
            int mib = GpuMemory.EstimatedKvResidentMib(tokens, precision, modelInfo);
            string amount = mib > 0
                ? (UiLanguage.English ? "~" : "约 ") + mib + " MiB"
                : UiLanguage.English
                    ? tokens + " positions"
                    : tokens + " 个位置";
            if (normalized == 0)
            {
                residentDetailLabel.Text = GpuMemory.FormatVram(GpuMemory.TotalMib()) +
                    UiLanguage.T(" · 按档位推荐上限", " · tier suggestion");
                return;
            }
            bool aboveRecommended = GpuMemory.RecommendKvResidentTokens(precision) > 0 &&
                tokens > GpuMemory.RecommendKvResidentTokens(precision);
            string text = amount + (mib > 0
                ? UiLanguage.T(" 主模型 KV", " KV")
                : "");
            if (modelInfo != null && modelInfo.Valid &&
                string.Equals((modelInfo.Architecture ?? "").Trim(), "qwen35",
                    StringComparison.OrdinalIgnoreCase) &&
                GpuCardPreferenceCount() >= 2)
            {
                // Qwen3.8-27B refuses a partial residency on a peer pair; the
                // launcher drops the flag at start when it is below the
                // preset's context, so say why before the user saves it.
                text += UiLanguage.T(" · 多卡需整段", " · full 2 cards");
            }
            else if (aboveRecommended)
            {
                text += UiLanguage.T(" · 偏高", " · high");
            }
            residentDetailLabel.Text = text;
            residentDetailLabel.ForeColor = aboveRecommended
                ? Color.FromArgb(219, 132, 132)
                : Color.FromArgb(106, 119, 133);
        }

        private static int GpuCardPreferenceCount()
        {
            string raw = LauncherStorage.ReadValue(
                LauncherStorage.PrefsReadPath, "gpu_cards");
            if (string.IsNullOrWhiteSpace(raw)) return 0;
            int count = 0;
            foreach (string part in raw.Split(new[] { ',', ' ', ';' },
                         StringSplitOptions.RemoveEmptyEntries))
            {
                int card;
                if (int.TryParse(part.Trim(), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out card) && card >= 0)
                {
                    count++;
                }
            }
            return count;
        }

        private static int[] WithSelectedResident(int[] values, EngineTuning tuning)
        {
            if (tuning == null || tuning.KvResidentAuto || tuning.KvResidentTokens <= 0 ||
                Array.IndexOf(values, tuning.KvResidentTokens) >= 0)
            {
                return values;
            }
            // Keep a value that is not one of the presets visible, rather than
            // silently falling back to "dynamic" on the next open.
            var list = new List<int>(values);
            list.Add(tuning.KvResidentTokens);
            list.Sort(delegate(int left, int right)
            {
                if (left < 0) return right < 0 ? right.CompareTo(left) : -1;
                if (right < 0) return 1;
                if (left == 0) return right == 0 ? 0 : -1;
                if (right == 0) return 1;
                return right.CompareTo(left);
            });
            return list.ToArray();
        }

        private int IndexOfResident(int tokens, bool auto)
        {
            if (auto)
            {
                return 0;
            }
            if (tokens <= 0)
            {
                return 1;
            }
            for (int i = 2; i < residentValues.Length; i++)
            {
                if (residentValues[i] == tokens)
                {
                    return i;
                }
            }
            return 0;
        }

        private static string TokenLabel(int tokens)
        {
            if (tokens <= 0) return UiLanguage.T("关闭", "Off");
            if (tokens >= 1048576) return "1M";
            if (tokens % 1024 != 0) return tokens.ToString(CultureInfo.InvariantCulture);
            return (tokens / 1024) + "K";
        }

        private static string[] BuildKvValues(BasaltModelInfo info)
        {
            string[] supported = BasaltModelInspector.SupportedKvValues(info);
            var ordered = new List<string>();
            foreach (string candidate in KvOrder)
            {
                if (Array.FindIndex(supported, x => string.Equals(x, candidate,
                        StringComparison.OrdinalIgnoreCase)) >= 0)
                {
                    ordered.Add(candidate);
                }
            }
            foreach (string candidate in supported)
            {
                if (ordered.FindIndex(x => string.Equals(x, candidate,
                        StringComparison.OrdinalIgnoreCase)) < 0)
                {
                    ordered.Add(candidate);
                }
            }
            return ordered.ToArray();
        }

        private static string[] BuildKvLabels(string[] values)
        {
            var labels = new string[values.Length];
            for (int i = 0; i < values.Length; i++)
            {
                labels[i] = KvLabelFor(values[i]);
            }
            return labels;
        }

        private static string KvLabelFor(string value)
        {
            bool en = UiLanguage.English;
            switch ((value ?? "").Trim().ToLowerInvariant())
            {
                case "int8": return en ? "int8" : "int8 推荐";
                case "fp16": return en ? "fp16" : "fp16 更高质量";
                case "fp8": return en ? "fp8" : "fp8 省显存";
                case "nvfp4": return en ? "nvfp4" : "nvfp4 更省显存";
                case "q4_0": return en ? "q4_0" : "q4_0 更省显存";
                case "k8v4": return en ? "k8v4" : "k8v4 实验";
                case "k8v5": return en ? "k8v5" : "k8v5 实验";
                default: return value ?? "";
            }
        }

        private static string KvDetail(string value)
        {
            switch ((value ?? "").Trim().ToLowerInvariant())
            {
                case "int8": return UiLanguage.T("质量与显存平衡", "Balanced quality and VRAM");
                case "fp16": return UiLanguage.T("质量更高，显存占用更多", "Higher quality, more VRAM");
                case "fp8": return UiLanguage.T("8-bit 浮点，更省显存", "8-bit float, less VRAM");
                case "nvfp4": return UiLanguage.T("4-bit 打包，显著省显存", "4-bit packed, much less VRAM");
                case "q4_0": return UiLanguage.T("4-bit 旋转量化，更省显存", "4-bit rotated, less VRAM");
                case "k8v4": return UiLanguage.T("K int8 + V 4-bit，实验项", "K int8 + V 4-bit, experimental");
                case "k8v5": return UiLanguage.T("K/V 混合量化，实验项", "K/V hybrid quantization, experimental");
                default: return "";
            }
        }

        private static int[] BuildResidentValues(BasaltModelInfo info)
        {
            var values = new List<int> { -1, 0 };
            if (info == null || !info.Valid || !BasaltModelInspector.SupportsKvResident(info))
            {
                return values.ToArray();
            }
            int minimum = BasaltModelInspector.MinKvResident(info);
            foreach (int candidate in ResidentFixed)
            {
                if (candidate < minimum) continue;
                if (!values.Contains(candidate)) values.Add(candidate);
            }
            if (minimum > 0 && !values.Contains(minimum))
            {
                values.Insert(2, minimum);
            }
            return values.ToArray();
        }

        private static string[] BuildResidentLabels(int[] values)
        {
            var labels = new string[values.Length];
            for (int i = 0; i < values.Length; i++)
            {
                if (values[i] < 0)
                {
                    labels[i] = UiLanguage.English ? "Dynamic" : "动态分配";
                }
                else if (values[i] == 0)
                {
                    labels[i] = UiLanguage.T("关闭", "Off");
                }
                else
                {
                    labels[i] = TokenLabel(values[i]);
                }
            }
            return labels;
        }

        private static void BuildSpecOptions(EngineTuning tuning, BasaltModelInfo info,
            List<int> specs, List<int> suffixes, List<string> labels)
        {
            bool hasDrafter = info != null && info.Valid && info.HasDrafter;
            if (!hasDrafter)
            {
                specs.Add(0);
                suffixes.Add(0);
                labels.Add(UiLanguage.T("关闭（无 drafter）", "Off (no drafter)"));
                return;
            }
            specs.Add(0);
            suffixes.Add(0);
            labels.Add(UiLanguage.T("关闭", "Off"));

            AddSpecOption(specs, suffixes, labels, -1, 0,
                UiLanguage.T("跟随引擎 ", "Follow engine "));
            labels[labels.Count - 1] = UiLanguage.T("跟随引擎", "Follow engine");

            int defaultSpec = BasaltModelInspector.DefaultSpec(info);
            int defaultSuffix = BasaltModelInspector.DefaultSuffix(info);
            if (defaultSpec > 0)
            {
                AddSpecOption(specs, suffixes, labels, defaultSpec, defaultSuffix,
                    UiLanguage.T("默认 ", "Default "));
            }
            else
            {
                // GLM's next-n block is off by default; make the opt-in clear.
                int optIn = string.Equals((info.Architecture ?? "").Trim(), "glm5next",
                    StringComparison.OrdinalIgnoreCase) ? 5 : 6;
                AddSpecOption(specs, suffixes, labels, optIn, 0,
                    UiLanguage.T("开启 ", "On "));
            }

            int ceiling = BasaltModelInspector.MaxSpec(info);
            int aggressive = defaultSpec > 0 && ceiling > defaultSpec
                ? Math.Min(ceiling, defaultSpec + 4)
                : 0;
            if (defaultSpec > 0 && aggressive > defaultSpec)
            {
                int aggressiveSuffix = BasaltModelInspector.SupportsSuffixDraft(info) ? 4 : 0;
                AddSpecOption(specs, suffixes, labels, aggressive, aggressiveSuffix,
                    UiLanguage.T("激进 ", "Aggressive "));
            }

            if (!ContainsSpec(specs, suffixes, tuning.Spec, tuning.SuffixDraft))
            {
                AddSpecOption(specs, suffixes, labels, tuning.Spec, tuning.SuffixDraft,
                    UiLanguage.T("当前 ", "Current "));
            }
        }

        private static void AddSpecOption(List<int> specs, List<int> suffixes,
            List<string> labels, int spec, int suffix, string prefix)
        {
            if (ContainsSpec(specs, suffixes, spec, suffix)) return;
            specs.Add(spec);
            suffixes.Add(suffix);
            labels.Add(prefix + spec + " / " + (suffix > 0 ? suffix.ToString() : "—"));
        }

        private static bool ContainsSpec(List<int> specs, List<int> suffixes, int spec, int suffix)
        {
            for (int i = 0; i < specs.Count; i++)
            {
                if (specs[i] == spec && suffixes[i] == suffix) return true;
            }
            return false;
        }

        private static string SpecDetail(int spec, int suffix)
        {
            if (spec < 0) return UiLanguage.T("不写入 spec，使用引擎默认值", "Omit spec; use the engine default");
            if (spec <= 0) return UiLanguage.T("关闭投机解码", "Disable speculative decoding");
            string suffixText = suffix > 0 ? suffix.ToString() : "—";
            return UiLanguage.T("验证窗口 " + spec + "，suffix " + suffixText,
                "Verify window " + spec + ", suffix " + suffixText);
        }

        private void ShowChoiceMenu(SetupSelect anchor, string[] labels, Action<int> chosen)
        {
            if (activePopup != null && !activePopup.IsDisposed)
            {
                activePopup.Close();
                activePopup = null;
                return;
            }

            int selected = anchor == kvSelect
                ? kvIndex
                : (anchor == residentSelect
                    ? residentIndex
                    : (anchor == specSelect ? specIndex : prefillIndex));
            string[] details;
            if (anchor == kvSelect)
            {
                details = new string[labels.Length];
                for (int i = 0; i < details.Length; i++)
                {
                    details[i] = KvDetail(kvValues[i]);
                }
            }
            else if (anchor == residentSelect)
            {
                details = ResidentDetails();
            }
            else if (anchor == specSelect)
            {
                details = new string[labels.Length];
                for (int i = 0; i < details.Length; i++)
                {
                    details[i] = SpecDetail(specValues[i], suffixValues[i]);
                }
            }
            else
            {
                details = new string[labels.Length];
                for (int i = 0; i < details.Length; i++)
                {
                    string value = prefillValues[Math.Max(0, Math.Min(
                        prefillValues.Length - 1, i))];
                    if (string.Equals(value, "auto", StringComparison.OrdinalIgnoreCase))
                    {
                        details[i] = UiLanguage.T("按长度/显存动态分配",
                            "Dynamic by length and VRAM");
                    }
                    else if (value.StartsWith("auto:", StringComparison.OrdinalIgnoreCase))
                    {
                        details[i] = UiLanguage.T("自动分块，限制单块上限",
                            "Automatic chunks, capped per chunk");
                    }
                    else
                    {
                        details[i] = UiLanguage.T("固定分块，方便对比",
                            "Fixed chunk for comparison");
                    }
                }
            }

            var popup = new OptionPopup(anchor, labels, details, selected, delegate(int index)
            {
                chosen(index);
            });
            popup.FormClosed += delegate
            {
                if (activePopup == popup)
                {
                    activePopup = null;
                }
            };
            activePopup = popup;
            Form owner = anchor.FindForm();
            if (owner != null)
            {
                popup.Show(owner);
            }
            else
            {
                popup.Show();
            }
            popup.BringToFront();
            popup.Activate();
        }

        private Label AddLabel(Control parent, string text, int x, int y, int w, int h,
            float size, Color color, bool bold)
        {
            var label = new Label();
            label.AutoSize = false;
            label.Location = new Point(x, y);
            label.Size = new Size(w, h);
            label.Font = new Font("Microsoft YaHei UI", size,
                bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Point);
            label.ForeColor = color;
            label.BackColor = Color.Transparent;
            label.Text = text;
            label.UseMnemonic = false;
            label.AutoEllipsis = true;
            label.TextAlign = ContentAlignment.MiddleLeft;
            parent.Controls.Add(label);
            return label;
        }

        private FlatButton MakeButton(string text, int x, int y, int w, int h, bool accent)
        {
            var button = new FlatButton();
            button.Text = text;
            button.Location = new Point(x, y);
            button.Size = new Size(w, h);
            button.Font = new Font("Microsoft YaHei UI", 8.1F,
                accent ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Point);
            if (accent)
            {
                button.NormalBack = Color.FromArgb(240, 166, 58);
                button.HoverBack = Color.FromArgb(247, 183, 89);
                button.PressedBack = Color.FromArgb(219, 148, 46);
                button.BorderColor = Color.Transparent;
                button.ForeColor = Color.FromArgb(27, 20, 9);
            }
            else
            {
                button.NormalBack = Color.FromArgb(29, 37, 46);
                button.HoverBack = Color.FromArgb(42, 53, 65);
                button.PressedBack = Color.FromArgb(23, 30, 38);
                button.BorderColor = Color.FromArgb(44, 55, 68);
                button.ForeColor = Color.FromArgb(190, 200, 211);
            }
            button.BackColor = Color.Transparent;
            button.Cursor = Cursors.Hand;
            return button;
        }

        private static void SyncButtonBackgrounds(Control parent)
        {
            foreach (Control child in parent.Controls)
            {
                var button = child as FlatButton;
                if (button != null && button.Parent != null)
                {
                    button.BackColor = button.Parent.BackColor;
                }
                SyncButtonBackgrounds(child);
            }
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            using (var brush = new System.Drawing.Drawing2D.LinearGradientBrush(
                ClientRectangle, Color.FromArgb(11, 15, 21),
                Color.FromArgb(16, 22, 30), 90f))
            {
                e.Graphics.FillRectangle(brush, ClientRectangle);
            }
        }
    }

    internal static class GpuMemory
    {
        private static int cachedTotalMib = int.MinValue;

        internal static int TotalMib()
        {
            if (cachedTotalMib != int.MinValue)
            {
                return cachedTotalMib;
            }
            int total = QueryNvidiaSmi();
            cachedTotalMib = total > 0 ? total : 0;
            return cachedTotalMib;
        }

        internal static int RecommendKvResidentTokens(string kv)
        {
            bool k8v5 = string.Equals((kv ?? "").Trim(), "k8v5",
                StringComparison.OrdinalIgnoreCase);
            if (BasaltModelInspector.IsPackedKv(kv) && !k8v5)
            {
                return 0;
            }
            int mib = TotalMib();
            int tokens;
            if (mib <= 0)
            {
                // Without a reliable driver query, use the 16 GB default.
                tokens = 32768;
            }
            else if (mib < 13 * 1024)
            {
                tokens = 16384;
            }
            else if (mib < 20 * 1024)
            {
                tokens = 32768;
            }
            else if (mib < 24 * 1024)
            {
                tokens = 65536;
            }
            else if (mib < 30 * 1024)
            {
                tokens = 131072;
            }
            else if (mib < 40 * 1024)
            {
                tokens = 262144;
            }
            else if (mib < 80 * 1024)
            {
                tokens = 524288;
            }
            else
            {
                tokens = 1048576;
            }
            if (IsFp16(kv))
            {
                tokens /= 2;
            }
            else if (k8v5)
            {
                tokens = (int)Math.Round(tokens * 0.88);
            }
            return tokens;
        }

        internal static int EstimatedKvResidentMib(int tokens, string kv,
            BasaltModelInfo info)
        {
            if (tokens <= 0)
            {
                return 0;
            }
            long bytes = KvBytesPerPosition(info, kv);
            if (bytes <= 0)
            {
                return -1;
            }
            return Math.Max(1, (int)Math.Round(tokens * (double)bytes / (1024.0 * 1024.0)));
        }

        /// <summary>
        /// KV bytes per position for the main model (one copy) for the
        /// architectures whose guides state them. A return value of 0 means the
        /// model/format has no reliable public coefficient, or the pack does
        /// not expose its KV-bearing layer count, so the UI should show
        /// positions instead of a made-up MiB figure.
        /// </summary>
        internal static long KvBytesPerPosition(BasaltModelInfo info, string kv)
        {
            if (info == null || !info.Valid)
            {
                return 0;
            }
            string format = (kv ?? "").Trim().ToLowerInvariant();
            switch ((info.Architecture ?? "").Trim().ToLowerInvariant())
            {
                case "qwen4exp":
                    {
                        // Qwen4-35B-A3B / Flash-Next keep KV on their
                        // full-attention (QSA) layers only; the figures below
                        // are per cell, so multiply by the layer count parsed
                        // from the pack's meta. Without that count the page
                        // shows positions instead of a made-up MiB figure.
                        long perLayer;
                        switch (format)
                        {
                            case "fp16": perLayer = 2048; break;
                            case "int8": perLayer = 1056; break;
                            case "nvfp4": perLayer = 528; break;
                            case "q4_0": perLayer = 528; break;
                            case "k8v4": perLayer = 816; break;
                            case "k8v5": perLayer = 928; break;
                            default: return 0;
                        }
                        if (info.KvAttentionLayers <= 0) return 0;
                        return perLayer * info.KvAttentionLayers;
                    }
                case "qwen35":
                    // Qwen3.8-27B: 64 KiB fp16, 33 KiB int8, 18 KiB nvfp4,
                    // 29 KiB k8v5 over 16 attention layers.
                    switch (format)
                    {
                        case "fp16": return 65536;
                        case "int8": return 33792;
                        case "nvfp4": return 18432;
                        case "k8v5": return 29696;
                    }
                    break;
                case "qwen35moe":
                    // Qwen3.6-35B-A3B: 10.3 KiB int8, 9.1 KiB k8v5.
                    switch (format)
                    {
                        case "int8": return 10547;
                        case "k8v5": return 9318;
                    }
                    break;
                case "deepseek41":
                    switch (format)
                    {
                        case "fp8": return 920;
                        case "fp16": return 3200;
                    }
                    break;
                case "hy4flash":
                    switch (format)
                    {
                        case "fp16": return 14950;
                        case "fp8": return 8806;
                    }
                    break;
                case "inkling2":
                    switch (format)
                    {
                        case "fp16": return 32768;
                        case "fp8": return 16384;
                        case "int8": return 18432;
                        case "nvfp4": return 10240;
                    }
                    break;
                case "ernie55":
                    switch (format)
                    {
                        case "fp8": return 4608;
                        case "fp16": return 8908;
                    }
                    break;
            }
            return 0;
        }

        internal static string FormatVram(int mib)
        {
            if (mib <= 0)
            {
                return UiLanguage.T("显存未知", "VRAM unknown");
            }
            if (mib >= 1024)
            {
                return ((int)Math.Round(mib / 1024.0)) + "GB";
            }
            return mib + "MiB";
        }

        private static bool IsFp16(string kv)
        {
            return string.Equals((kv ?? "").Trim(), "fp16", StringComparison.OrdinalIgnoreCase);
        }

        private static int QueryNvidiaSmi()
        {
            string system32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string[] candidates =
            {
                "nvidia-smi",
                "nvidia-smi.exe",
                Path.Combine(system32, "nvidia-smi.exe"),
                Path.Combine(programFiles, "NVIDIA Corporation", "NVSMI", "nvidia-smi.exe")
            };
            foreach (string candidate in candidates)
            {
                try
                {
                    var psi = new ProcessStartInfo(candidate,
                        "--query-gpu=memory.total --format=csv,noheader,nounits")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    using (var process = Process.Start(psi))
                    {
                        if (process == null)
                        {
                            continue;
                        }
                        if (!process.WaitForExit(1500))
                        {
                            try { process.Kill(); } catch { }
                            continue;
                        }
                        string text = process.StandardOutput.ReadToEnd();
                        Match match = Regex.Match(text, @"\d+");
                        int value;
                        if (match.Success && int.TryParse(match.Value, out value) && value > 0)
                        {
                            return value;
                        }
                    }
                }
                catch
                {
                }
            }
            return 0;
        }
    }

    internal sealed class OptionPopup : Form
    {
        private readonly string[] labels;
        private readonly string[] details;
        private readonly int selected;
        private readonly Action<int> chosen;
        private readonly Control anchorControl;
        private readonly float scale;
        private readonly Font itemFont;
        private readonly Font detailFont;
        private int hover = -1;
        private bool readyToClose;

        public OptionPopup(Control anchor, string[] labels, string[] details,
            int selected, Action<int> chosen)
        {
            this.labels = labels ?? new string[0];
            this.details = details ?? new string[0];
            this.selected = selected;
            this.chosen = chosen;
            this.anchorControl = anchor;
            scale = UiScale.For(anchor);

            Text = "选择";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Color.FromArgb(13, 18, 24);
            DoubleBuffered = true;
            SetStyle(ControlStyles.UserPaint |
                     ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw, true);

            itemFont = UiScale.CreateFont("Microsoft YaHei UI", 8.6F, FontStyle.Bold, scale);
            detailFont = UiScale.CreateFont("Microsoft YaHei UI", 6.7F, FontStyle.Regular, scale);

            int rowHeight = S(44);
            ClientSize = new Size(
                Math.Max(S(190), anchor.Width),
                S(8) + rowHeight * Math.Max(1, this.labels.Length) + S(8));
            UpdateRegion();

            Point below = anchor.PointToScreen(new Point(0, anchor.Height + S(4)));
            Point above = anchor.PointToScreen(new Point(0, -Height - S(4)));
            Rectangle work = Screen.FromControl(anchor).WorkingArea;
            int x = Math.Max(work.Left + S(4),
                Math.Min(below.X, work.Right - Width - S(4)));
            int y = below.Y;
            if (y + Height > work.Bottom - S(4))
            {
                y = above.Y;
            }
            Location = new Point(x, Math.Max(work.Top + S(4), y));

            Shown += delegate
            {
                readyToClose = true;
                Activate();
            };
        }

        private int S(int value)
        {
            return Math.Max(1, (int)Math.Round(value * scale));
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ClassStyle |= 0x00020000;
                return cp;
            }
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            if (readyToClose && !IsCursorOverAnchor())
            {
                Close();
            }
        }

        private bool IsCursorOverAnchor()
        {
            if (anchorControl == null || anchorControl.IsDisposed)
            {
                return false;
            }
            try
            {
                return anchorControl.RectangleToScreen(anchorControl.ClientRectangle)
                    .Contains(Cursor.Position);
            }
            catch
            {
                return false;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            UiMotion.DisableWindowTransitions(Handle);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            UpdateRegion();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape)
            {
                Close();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void UpdateRegion()
        {
            if (Width <= 0 || Height <= 0)
            {
                return;
            }
            using (GraphicsPath path = CardPanel.RoundRect(
                       new Rectangle(0, 0, Width, Height), S(13)))
            {
                Region old = Region;
                Region = new Region(path);
                if (old != null)
                {
                    old.Dispose();
                }
            }
        }

        private int RowAt(Point point)
        {
            int top = S(8);
            int rowHeight = S(44);
            if (point.Y < top || point.Y >= top + rowHeight * labels.Length)
            {
                return -1;
            }
            return (point.Y - top) / rowHeight;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int next = RowAt(e.Location);
            if (next != hover)
            {
                hover = next;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hover != -1)
            {
                hover = -1;
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left)
            {
                return;
            }
            int index = RowAt(e.Location);
            if (index < 0)
            {
                return;
            }
            Close();
            if (chosen != null)
            {
                chosen(index);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            e.Graphics.Clear(BackColor);

            Rectangle bounds = new Rectangle(0, 0, Width - 1, Height - 1);
            using (GraphicsPath path = CardPanel.RoundRect(bounds, S(13)))
            using (var fill = new System.Drawing.Drawing2D.LinearGradientBrush(
                       bounds, Color.FromArgb(29, 36, 46),
                       Color.FromArgb(13, 18, 24), 90f))
            using (var border = new Pen(Color.FromArgb(62, 76, 91), Math.Max(1f, scale * 0.8f)))
            {
                e.Graphics.FillPath(fill, path);
                e.Graphics.DrawPath(border, path);
            }

            using (var topLight = new Pen(Color.FromArgb(44, 55, 68), Math.Max(1f, scale * 0.7f)))
            {
                e.Graphics.DrawLine(topLight, S(16), S(1), Width - S(16), S(1));
            }

            int top = S(8);
            int rowHeight = S(44);
            for (int i = 0; i < labels.Length; i++)
            {
                Rectangle row = new Rectangle(S(5), top + rowHeight * i,
                    Width - S(10), rowHeight - S(2));
                bool active = i == hover;
                bool isSelected = i == selected;

                if (active || isSelected)
                {
                    using (GraphicsPath rowPath = CardPanel.RoundRect(row, S(8)))
                    using (var rowFill = new System.Drawing.Drawing2D.LinearGradientBrush(
                               row, active ? Color.FromArgb(51, 42, 27) : Color.FromArgb(33, 38, 35),
                               active ? Color.FromArgb(34, 30, 23) : Color.FromArgb(22, 28, 32), 0f))
                    {
                        e.Graphics.FillPath(rowFill, rowPath);
                    }
                    using (var accent = new SolidBrush(isSelected
                               ? Color.FromArgb(240, 166, 58)
                               : Color.FromArgb(132, 103, 60)))
                    {
                        e.Graphics.FillRectangle(accent, row.X + S(1), row.Y + S(9),
                            S(2), row.Height - S(18));
                    }
                }

                int textX = row.X + S(16);
                int textWidth = row.Width - S(54);
                string detail = i < details.Length ? details[i] : null;
                if (!string.IsNullOrEmpty(detail))
                {
                    TextRenderer.DrawText(e.Graphics, labels[i], itemFont,
                        new Rectangle(textX, row.Y + S(5), textWidth, S(20)),
                        active || isSelected
                            ? Color.FromArgb(255, 244, 225)
                            : Color.FromArgb(229, 235, 242),
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                        TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                    TextRenderer.DrawText(e.Graphics, detail, detailFont,
                        new Rectangle(textX, row.Y + S(23), textWidth, S(15)),
                        active || isSelected
                            ? Color.FromArgb(191, 172, 141)
                            : Color.FromArgb(126, 141, 156),
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                        TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                }
                else
                {
                    TextRenderer.DrawText(e.Graphics, labels[i], itemFont,
                        new Rectangle(textX, row.Y, textWidth, row.Height),
                        active || isSelected
                            ? Color.FromArgb(255, 244, 225)
                            : Color.FromArgb(229, 235, 242),
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                        TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                }

                if (isSelected)
                {
                    int cx = row.Right - S(17);
                    int cy = row.Top + row.Height / 2;
                    using (var check = new Pen(Color.FromArgb(240, 166, 58), Math.Max(1.6f, scale * 1.4f)))
                    {
                        check.StartCap = System.Drawing.Drawing2D.LineCap.Round;
                        check.EndCap = System.Drawing.Drawing2D.LineCap.Round;
                        e.Graphics.DrawLine(check, cx - S(5), cy, cx - S(1), cy + S(4));
                        e.Graphics.DrawLine(check, cx - S(1), cy + S(4), cx + S(5), cy - S(4));
                    }
                }

                if (i < labels.Length - 1)
                {
                    using (var sep = new Pen(Color.FromArgb(36, 45, 56), Math.Max(1f, scale * 0.7f)))
                    {
                        e.Graphics.DrawLine(sep, row.X + S(14), row.Bottom + S(1),
                            row.Right - S(14), row.Bottom + S(1));
                    }
                }
            }
        }
    }
}
