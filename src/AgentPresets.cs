using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace BasaltLauncher
{
    internal enum AgentPresetKind
    {
        DeepSeekHarness,
        Qoder,
        WorkBuddy,
        CherryStudio
    }

    internal sealed class AgentPresetInfo
    {
        public bool Installed;
        public bool Ready;
        public bool HasBasalt;
        public string State;
        public string Detail;
    }

    internal sealed class AgentPresetOutcome
    {
        public bool Applied;
        public string Message;
    }

    /// <summary>
    /// Writes the small, user-owned configuration files for supported Agent
    /// clients. Paths are resolved from the current Windows user profile, so a
    /// different install location or user name does not change the target.
    /// </summary>
    internal static class AgentPresets
    {
        private static readonly Regex DshDefaultBlock = new Regex(
            @"(?m)^- id:\s*agent-default-model\s*$", RegexOptions.Compiled);

        private static readonly Regex DshEmptyProviders = new Regex(
            @"(?m)^([ \t]*)providers:\s*\{\}\s*$", RegexOptions.Compiled);

        private static readonly Regex DshBasaltProvider = new Regex(
            @"(?m)^(?<indent>[ \t]*)basalt-qwen:\s*$", RegexOptions.Compiled);

        private static readonly Regex DshProvidersLine = new Regex(
            @"(?m)^(?<indent>[ \t]*)providers:\s*$", RegexOptions.Compiled);

        private static string Home
        {
            get
            {
                // WORKBUDDY_HOME overrides the user profile so the test suite
                // can point the WorkBuddy preset at a temp folder, the same
                // pattern CODEX_HOME / ANTIGRAVITY_HOME use.
                string configured = Environment.GetEnvironmentVariable("WORKBUDDY_HOME");
                return string.IsNullOrWhiteSpace(configured)
                    ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
                    : configured;
            }
        }

        // The user's REAL WorkBuddy app keeps its custom-model list in
        // ~/.workbuddy-ai/models.json; ~/.workbuddy/models.json is the old
        // location (and what this code wrote until now). The user reported
        // the custom entry out of sync — the app had rewritten
        // .workbuddy-ai\models.json with a stale id and a missing "none"
        // tier while the presets kept updating the legacy file. Every
        // WorkBuddy read/write therefore covers BOTH files: the real one
        // first, the legacy one second.
        private static string WorkBuddyLegacyConfig()
        {
            return Path.Combine(Home, ".workbuddy", "models.json");
        }

        private static string WorkBuddyAiConfig()
        {
            return Path.Combine(Home, ".workbuddy-ai", "models.json");
        }

        private static string DshHome
        {
            get
            {
                string configured = Environment.GetEnvironmentVariable("DSH_HOME");
                return string.IsNullOrWhiteSpace(configured)
                    ? Path.Combine(Home, ".dsh")
                    : configured;
            }
        }

        internal static string DisplayName(AgentPresetKind kind)
        {
            switch (kind)
            {
                case AgentPresetKind.DeepSeekHarness: return "DeepSeek Harness";
                case AgentPresetKind.Qoder: return "Qoder";
                case AgentPresetKind.CherryStudio: return "Cherry Studio";
                default: return "WorkBuddy";
            }
        }

        internal static AgentPresetInfo Inspect(AgentPresetKind kind)
        {
            var info = new AgentPresetInfo();
            switch (kind)
            {
                case AgentPresetKind.DeepSeekHarness:
                {
                    string config = FindDshConfig();
                    info.Installed = Directory.Exists(DshHome) ||
                                     FindShortcut("DeepSeek Harness") != null;
                    info.HasBasalt = IsDshBasaltPresent(config);
                    info.Ready = IsDshConfigured(config);
                    info.State = info.Ready ? "已配置" : (info.HasBasalt ? "待更新" : "未配置");
                    info.Detail = info.Ready
                        ? "已指向本机 Basalt"
                        : (info.HasBasalt ? "Basalt 配置端口待更新" : "尚未写入 Basalt 配置");
                    break;
                }
                case AgentPresetKind.Qoder:
                {
                    info.Installed = Directory.Exists(Path.Combine(Home, ".qoder")) ||
                                     FindShortcut("Qoder") != null;
                    info.Ready = info.Installed;
                    info.State = info.Installed ? "已安装" : "未安装";
                    info.Detail = info.Installed ? "打开并复制配置" : "请先安装软件";
                    break;
                }
                case AgentPresetKind.CherryStudio:
                {
                    info.Installed = IsCherryStudioInstalled();
                    bool hasBasalt;
                    info.Ready = IsCherryStudioConfigured(out hasBasalt);
                    info.HasBasalt = hasBasalt;
                    info.State = info.Ready ? "已配置"
                        : (hasBasalt ? "待更新" : "未配置");
                    info.Detail = info.Ready
                        ? "已指向本机 Basalt"
                        : (hasBasalt
                            ? "Basalt 模型端口或能力待更新"
                            : "尚未写入 Basalt 模型");
                    break;
                }
                default:
                {
                    // Both locations are real: .workbuddy-ai is the live app
                    // config, .workbuddy is the legacy one. The state must
                    // describe the file the app actually reads.
                    string root = Path.Combine(Home, ".workbuddy");
                    string aiRoot = Path.Combine(Home, ".workbuddy-ai");
                    info.Installed = Directory.Exists(root) ||
                        Directory.Exists(aiRoot) ||
                        FindShortcut("WorkBuddy") != null;
                    // "Ready" means the file the app reads (.workbuddy-ai)
                    // carries a current Basalt entry. A legacy-only config
                    // counts as installed-but-not-ready, so 一键配置 can
                    // migrate it.
                    info.Ready = IsWorkBuddyConfigured(WorkBuddyAiConfig());
                    bool aiHasBasalt;
                    bool legacyHasBasalt;
                    bool hasBasalt = IsWorkBuddyConfigured(WorkBuddyAiConfig(),
                        out aiHasBasalt) ||
                        IsWorkBuddyConfigured(WorkBuddyLegacyConfig(),
                            out legacyHasBasalt);
                    info.HasBasalt = hasBasalt;
                    info.State = info.Ready ? "已配置" : (hasBasalt ? "待更新" : "未配置");
                    info.Detail = info.Ready
                        ? "已指向本机 Basalt"
                        : (hasBasalt ? "Basalt 模型端口待更新" : "尚未写入 Basalt 模型");
                    break;
                }
            }
            return info;
        }

        internal static AgentPresetOutcome Configure(
            AgentPresetKind kind, string baseUrl, string apiKey, string model)
        {
            try
            {
                if (kind == AgentPresetKind.CherryStudio)
                {
                    // Cherry Studio speaks the server's OpenAI-compatible
                    // protocol directly, so the model id must stay exactly
                    // as the server reports it — no quantization-suffix
                    // stripping here.
                    return ConfigureCherryStudio(baseUrl, apiKey, model ?? "");
                }
                model = NormalizeModelForAgent(model);
                switch (kind)
                {
                    case AgentPresetKind.DeepSeekHarness:
                        return ConfigureDsh(baseUrl, apiKey, model);
                    case AgentPresetKind.WorkBuddy:
                        return ConfigureWorkBuddy(baseUrl, apiKey, model);
                    default:
                        return PrepareQoder(baseUrl, apiKey, model);
                }
            }
            catch (Exception ex)
            {
                return new AgentPresetOutcome
                {
                    Applied = false,
                    Message = "配置失败：" + ex.Message
                };
            }
        }

        internal static AgentPresetOutcome Undo(AgentPresetKind kind)
        {
            try
            {
                switch (kind)
                {
                    case AgentPresetKind.DeepSeekHarness:
                        return UndoDsh();
                    case AgentPresetKind.WorkBuddy:
                        return UndoWorkBuddy();
                    case AgentPresetKind.CherryStudio:
                        return UndoCherryStudio();
                    default:
                        return new AgentPresetOutcome
                        {
                            Applied = false,
                            Message = "Qoder 不支持一键取消接入。"
                        };
                }
            }
            catch (Exception ex)
            {
                return new AgentPresetOutcome
                {
                    Applied = false,
                    Message = "取消接入失败：" + ex.Message
                };
            }
        }

        internal static bool IsBasaltServiceReachable()
        {
            try
            {
                using (var client = new TcpClient())
                {
                    var task = client.ConnectAsync("127.0.0.1", ServerEndpoint.Port);
                    if (!task.Wait(260))
                    {
                        return false;
                    }
                    return client.Connected;
                }
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Keeps existing Agent configs usable when the console has to move to
        /// another port. Only local loopback URLs in the pool are rewritten;
        /// unrelated provider URLs are left untouched.
        /// </summary>
        internal static void Retarget(int oldPort, int newPort)
        {
            if (oldPort == newPort ||
                !ServerEndpoint.InPool(oldPort) ||
                !ServerEndpoint.InPool(newPort))
            {
                return;
            }

            RetargetFile(FindDshConfig(), oldPort, newPort);
            // Both WorkBuddy locations: the app reads .workbuddy-ai, the
            // legacy file is kept in step.
            RetargetWorkBuddy(WorkBuddyAiConfig(), oldPort, newPort);
            RetargetWorkBuddy(WorkBuddyLegacyConfig(), oldPort, newPort);
            RetargetCherryStudio(oldPort, newPort);
        }

        private static void RetargetWorkBuddy(string file, int oldPort, int newPort)
        {
            if (string.IsNullOrWhiteSpace(file) || !File.Exists(file))
            {
                return;
            }
            try
            {
                // models.json is strict JSON. Do not regex-edit a file that no
                // longer parses: a broken optional config must not be made worse.
                object parsed = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(file));
                if (!(parsed is IList))
                {
                    return;
                }
            }
            catch
            {
                return;
            }
            RetargetFile(file, oldPort, newPort);
        }

        private static void RetargetFile(string file, int oldPort, int newPort)
        {
            if (string.IsNullOrWhiteSpace(file) || !File.Exists(file))
            {
                return;
            }
            try
            {
                string original = File.ReadAllText(file);
                string updated = Regex.Replace(original,
                    @"(?i)(?<host>127\.0\.0\.1|localhost):" + oldPort + @"(?![0-9])",
                    "${host}:" + newPort);
                if (string.Equals(original, updated, StringComparison.Ordinal))
                {
                    return;
                }
                Backup(file);
                WriteUtf8(file, updated);
            }
            catch
            {
                // Agent configs are optional; never block the service start.
            }
        }

        private static AgentPresetOutcome ConfigureDsh(string baseUrl, string apiKey, string model)
        {
            string config = FindDshConfig();
            if (config == null)
            {
                if (!Directory.Exists(DshHome) &&
                    FindShortcut("DeepSeek Harness") == null)
                {
                    return NotInstalled("DeepSeek Harness");
                }
                return new AgentPresetOutcome
                {
                    Applied = false,
                    Message = "DeepSeek Harness 还没生成配置，请先启动一次软件再试。"
                };
            }

            string dshModel = model ?? "";

            string original = File.ReadAllText(config);
            string updated = PatchDshDefaultModel(original, dshModel);
            updated = PatchDshProvider(updated, baseUrl, dshModel);
            if (!Regex.IsMatch(updated, @"(?m)^\s*basalt-qwen:\s*$"))
            {
                return new AgentPresetOutcome
                {
                    Applied = false,
                    Message = "DeepSeek Harness 的 providers 配置无法自动写入，请先在软件里确认模型提供方配置。"
                };
            }
            Backup(config);
            WriteUtf8(config, updated);
            EnsureDshCredential(apiKey);

            return new AgentPresetOutcome
            {
                Applied = true,
                Message = "DeepSeek Harness 已配置：图片识别、思考已开启，默认最高思考等级；重启软件后生效。"
            };
        }

        private static AgentPresetOutcome ConfigureWorkBuddy(string baseUrl, string apiKey, string model)
        {
            // The app reads .workbuddy-ai\models.json; the legacy
            // .workbuddy\models.json is kept in step so both locations agree.
            // Neither directory has to exist yet — a missing one is created
            // when its file is written, and the shortcut check only gates the
            // "not installed" verdict.
            string aiRoot = Path.Combine(Home, ".workbuddy-ai");
            string legacyRoot = Path.Combine(Home, ".workbuddy");
            if (!Directory.Exists(aiRoot) && !Directory.Exists(legacyRoot) &&
                FindShortcut("WorkBuddy") == null)
            {
                return NotInstalled("WorkBuddy");
            }

            var serializer = new JavaScriptSerializer();
            // Prefer the live file as the source of truth; fall back to the
            // legacy one so a pre-migration install is upgraded in place
            // instead of getting a duplicate entry.
            string sourceFile = File.Exists(WorkBuddyAiConfig())
                ? WorkBuddyAiConfig() : WorkBuddyLegacyConfig();
            var models = new ArrayList();
            if (File.Exists(sourceFile))
            {
                object parsed = serializer.DeserializeObject(File.ReadAllText(sourceFile));
                IList parsedList = parsed as IList;
                if (parsedList == null)
                {
                    return new AgentPresetOutcome
                    {
                        Applied = false,
                        Message = "WorkBuddy 配置格式异常，未修改原文件。"
                    };
                }
                foreach (object item in parsedList)
                {
                    models.Add(item);
                }
            }

            // One-click must leave exactly ONE Basalt entry carrying the
            // current model id. A live file the app rewrote can hold a
            // stale id (an older alias) or a second Basalt entry; both must
            // collapse into the aligned one, or the picker keeps showing
            // the stale duplicate. Non-Basalt entries are kept untouched.
            Dictionary<string, object> target = null;
            foreach (object item in models)
            {
                var entry = item as Dictionary<string, object>;
                if (entry == null)
                {
                    continue;
                }
                string url = entry.ContainsKey("url") ? Convert.ToString(entry["url"]) : "";
                if (IsBasaltUrl(url))
                {
                    target = entry;
                    break;
                }
            }

            if (target == null)
            {
                foreach (object item in models)
                {
                    var entry = item as Dictionary<string, object>;
                    if (entry == null)
                    {
                        continue;
                    }
                    string id = entry.ContainsKey("id") ? Convert.ToString(entry["id"]) : "";
                    if (string.Equals(id, model, StringComparison.OrdinalIgnoreCase))
                    {
                        target = entry;
                        break;
                    }
                }
            }

            if (target == null)
            {
                target = new Dictionary<string, object>();
                models.Add(target);
            }

            target["id"] = model;
            target["name"] = model;
            target["vendor"] = "Custom";
            target["url"] = baseUrl;
            target["apiKey"] = apiKey;
            target["supportsToolCall"] = true;
            target["supportsImages"] = true;
            target["supportsReasoning"] = true;
            target["useCustomProtocol"] = false;

            // Mirror the server's own capability report (/v1/models lists
            // reasoning.supported_efforts, Qwen4: none/low/medium/high/xhigh/
            // max) instead of a hard-coded list, so WorkBuddy's picker offers
            // every tier the engine accepts. medium and xhigh are accepted
            // keys; the server maps medium->high and xhigh->xhigh for Qwen4.
            var reasoning = new Dictionary<string, object>();
            reasoning["defaultEffort"] = "max";
            reasoning["supportedEfforts"] = new ArrayList(EffortTiersFor(model));
            reasoning["canDisableThinking"] = true;
            target["reasoning"] = reasoning;
            target["maxInputTokens"] = 524000;
            target["maxOutputTokens"] = 65536;

            // Drop every OTHER Basalt entry (a stale duplicate the app may
            // have created), keep non-Basalt entries, keep the target once.
            var aligned = new ArrayList();
            bool targetAdded = false;
            foreach (object item in models)
            {
                var entry = item as Dictionary<string, object>;
                if (entry == null)
                {
                    aligned.Add(item);
                    continue;
                }
                if (ReferenceEquals(entry, target))
                {
                    aligned.Add(entry);
                    targetAdded = true;
                    continue;
                }
                string url = entry.ContainsKey("url")
                    ? Convert.ToString(entry["url"]) : "";
                if (IsBasaltUrl(url))
                {
                    // A stale second Basalt entry: dropped, the aligned
                    // target replaces it.
                    continue;
                }
                aligned.Add(item);
            }
            if (!targetAdded)
            {
                aligned.Add(target);
            }
            models = aligned;

            string serialized = serializer.Serialize(models);
            WriteWorkBuddyFile(WorkBuddyAiConfig(), aiRoot, serialized,
                File.Exists(WorkBuddyAiConfig()));
            WriteWorkBuddyFile(WorkBuddyLegacyConfig(), legacyRoot, serialized,
                File.Exists(WorkBuddyLegacyConfig()));

            return new AgentPresetOutcome
            {
                Applied = true,
                Message = "WorkBuddy 已配置：图片识别、思考已开启，默认最高思考等级；重启软件后生效。"
            };
        }

        // Writes one of the two WorkBuddy model files. The live
        // .workbuddy-ai file is what the app reads, so it is written first
        // and its backup taken before the overwrite; the legacy file is kept
        // in step. A file that does not exist yet is created with its parent
        // directory; an existing one is backed up first.
        private static void WriteWorkBuddyFile(string file, string root,
            string serialized, bool exists)
        {
            if (exists)
            {
                Backup(file);
            }
            else
            {
                Directory.CreateDirectory(root);
            }
            WriteUtf8(file, serialized);
        }

        private static AgentPresetOutcome PrepareQoder(string baseUrl, string apiKey, string model)
        {
            if (!Directory.Exists(Path.Combine(Home, ".qoder")) &&
                FindShortcut("Qoder") == null)
            {
                return NotInstalled("Qoder");
            }

            string payload = "Base URL: " + baseUrl + Environment.NewLine +
                             "API Key: " + apiKey + Environment.NewLine +
                             "Model ID: " + model;
            bool copied = false;
            try
            {
                System.Windows.Forms.Clipboard.SetText(payload);
                copied = true;
            }
            catch
            {
            }

            bool opened = false;
            try
            {
                opened = OpenShortcut("Qoder");
            }
            catch
            {
            }

            string message;
            if (copied && opened)
            {
                message = "已复制配置并打开 Qoder，请在「设置 → 模型 → 添加模型」中粘贴。";
            }
            else if (copied)
            {
                message = "已复制配置；请打开 Qoder 的「设置 → 模型 → 添加模型」粘贴。";
            }
            else if (opened)
            {
                message = "已打开 Qoder；请到「设置 → 模型 → 添加模型」填写当前接口。";
            }
            else
            {
                message = "请打开 Qoder 的「设置 → 模型 → 添加模型」填写当前接口。";
            }

            return new AgentPresetOutcome { Applied = false, Message = message };
        }

        private static AgentPresetOutcome NotInstalled(string name)
        {
            return new AgentPresetOutcome
            {
                Applied = false,
                Message = "未检测到 " + name + "，请先安装软件后再试。"
            };
        }

        private static string FindDshConfig()
        {
            string root = DshHome;
            if (!Directory.Exists(root))
            {
                return null;
            }

            string preferred = Path.Combine(root, "profiles", "desktop", "cordis.patch.yml");
            if (File.Exists(preferred))
            {
                return preferred;
            }

            string web = Path.Combine(root, "profiles", "web", "cordis.patch.yml");
            if (File.Exists(web))
            {
                return web;
            }

            try
            {
                string[] matches = Directory.GetFiles(root, "cordis.patch.yml",
                    SearchOption.AllDirectories);
                if (matches.Length > 0)
                {
                    return matches[0];
                }
            }
            catch
            {
            }

            string settings = Path.Combine(root, "settings.yaml");
            return File.Exists(settings) ? settings : null;
        }

        private static string PatchDshDefaultModel(string text, string model)
        {
            string normalized = (text ?? "").Replace("\r\n", "\n");
            string block = "- id: agent-default-model\n" +
                           "  name: \"@deepseek-ai/dsh-agent-default-model\"\n" +
                           "  config:\n" +
                           "    provider: basalt-qwen\n" +
                           "    model: " + YamlScalar(model) + "\n" +
                           "    reasoningEffort: " + DefaultReasoningEffort(model);

            Match match = DshDefaultBlock.Match(normalized);
            if (!match.Success)
            {
                return normalized.TrimEnd('\n') + "\n" + block + "\n";
            }

            int start = match.Index;
            int end = normalized.IndexOf("\n- id:", start + 1, StringComparison.Ordinal);
            string prefix = normalized.Substring(0, start);
            string suffix = end >= 0 ? normalized.Substring(end) : "\n";
            if (!suffix.StartsWith("\n", StringComparison.Ordinal))
            {
                suffix = "\n" + suffix;
            }
            return prefix + block + suffix;
        }

        private static string PatchDshProvider(string text, string baseUrl, string model)
        {
            text = NormalizeDshProviderLayout(text);
            Match provider = DshBasaltProvider.Match(text);
            if (provider.Success)
            {
                int start = provider.Index;
                int indent = provider.Groups["indent"].Length;
                int end = FindDshYamlBlockEnd(text, start, indent);
                string parent = indent >= 2
                    ? provider.Groups["indent"].Value.Substring(0, indent - 2)
                    : "";
                string replacement = BuildDshProviderBlock(parent, baseUrl, model);
                return text.Substring(0, start) + replacement +
                       (end < text.Length ? "\n" : "") + text.Substring(end);
            }

            Match empty = DshEmptyProviders.Match(text);
            if (empty.Success)
            {
                string parent = empty.Groups[1].Value;
                string replacement = parent + "providers:\n" +
                                     BuildDshProviderBlock(parent, baseUrl, model);
                string suffix = text.Substring(empty.Index + empty.Length);
                if (suffix.Length > 0 && !suffix.StartsWith("\n", StringComparison.Ordinal) &&
                    !suffix.StartsWith("\r", StringComparison.Ordinal))
                {
                    suffix = "\n" + suffix;
                }
                return text.Substring(0, empty.Index) + replacement + suffix;
            }

            Match providers = DshProvidersLine.Match(text);
            if (providers.Success)
            {
                string parent = providers.Groups["indent"].Value;
                string block = BuildDshProviderBlock(parent, baseUrl, model);
                string suffix = text.Substring(providers.Index + providers.Length);
                if (suffix.Length > 0 && !suffix.StartsWith("\n", StringComparison.Ordinal) &&
                    !suffix.StartsWith("\r", StringComparison.Ordinal))
                {
                    suffix = "\n" + suffix;
                }
                return text.Substring(0, providers.Index + providers.Length) +
                       "\n" + block + suffix;
            }
            return text;
        }

        private static string NormalizeDshProviderLayout(string text)
        {
            return Regex.Replace(text,
                @"(?m)^([ \t]*)providers:[ \t]*\{\}(?=[^\r\n])",
                "$1providers: {}\n");
        }

        private static string BuildDshProviderBlock(
            string parentIndent, string baseUrl, string model)
        {
            string child = parentIndent + "  ";
            string field = child + "  ";
            // The tier list comes from the same aligned source every other
            // client uses, so DSH never offers a tier the engine rejects.
            string effort = DefaultReasoningEffort(model);
            var levelLines = new List<string>();
            foreach (string tier in EffortTiersFor(model))
            {
                levelLines.Add(field + "    " + tier + ": " + tier);
            }
            string levels = string.Join("\n", levelLines.ToArray());
            return child + "basalt-qwen:\n" +
                   field + "apiKeyEnv: BASALT_API_KEY\n" +
                   field + "api: openai-completions\n" +
                   field + "baseURL: " + YamlScalar(baseUrl) + "\n" +
                   field + "reasoning: " + effort + "\n" +
                   field + "models:\n" +
                   field + "- id: " + YamlScalar(model) + "\n" +
                   field + "  name: " + YamlScalar(model) + "\n" +
                   field + "  contextWindow: 524288\n" +
                   field + "  maxOutputTokens: 65536\n" +
                   field + "  input: [text, image]\n" +
                   field + "  reasoningEfforts:\n" +
                   levels;
        }

        private static string NormalizeModelForAgent(string model)
        {
            string value = model ?? "";
            if (value.EndsWith("-NVFP4", StringComparison.OrdinalIgnoreCase))
            {
                return value.Substring(0, value.Length - "-NVFP4".Length);
            }
            if (value.EndsWith("-MXFP8", StringComparison.OrdinalIgnoreCase))
            {
                return value.Substring(0, value.Length - "-MXFP8".Length);
            }
            return value;
        }

        private static bool IsQwen4Model(string model)
        {
            return !string.IsNullOrWhiteSpace(model) &&
                model.IndexOf("Qwen4", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string DefaultReasoningEffort(string model)
        {
            // Qwen4's encoder calls its top level xhigh; Basalt exposes it as max.
            // max is the portable name across DSH, WorkBuddy and OpenAI clients.
            return "max";
        }

        // The effort tiers every client is aligned on. The server's
        // /v1/models reports none/low/medium/high/xhigh/max for Qwen4; the
        // console mirrors that set everywhere (WorkBuddy's reasoning list,
        // DSH's reasoningEfforts) so no client offers a tier the engine
        // would reject or silently normalise. medium and xhigh are accepted
        // keys the server maps to high and xhigh for Qwen4.
        internal static readonly string[] EffortTiers = new[]
        {
            "none", "low", "medium", "high", "xhigh", "max"
        };

        // The tiers a Qwen4 client may offer: the engine's own mapping drops
        // medium (->high) and keeps xhigh, so a Qwen4 list is the full set
        // minus medium. Other models get the generic set.
        internal static string[] EffortTiersFor(string model)
        {
            if (!IsQwen4Model(model))
            {
                return new[] { "none", "low", "medium", "high", "max" };
            }
            var tiers = new List<string>();
            foreach (string tier in EffortTiers)
            {
                if (!string.Equals(tier, "medium", StringComparison.Ordinal))
                {
                    tiers.Add(tier);
                }
            }
            return tiers.ToArray();
        }

        private static int FindDshYamlBlockEnd(string text, int start, int indentLength)
        {
            int lineStart = text.IndexOf('\n', start);
            if (lineStart < 0)
            {
                return text.Length;
            }
            lineStart++;
            while (lineStart < text.Length)
            {
                int lineEnd = text.IndexOf('\n', lineStart);
                if (lineEnd < 0)
                {
                    lineEnd = text.Length;
                }
                string line = text.Substring(lineStart, lineEnd - lineStart).TrimEnd('\r');
                string trimmed = line.Trim();
                if (trimmed.Length > 0 && !trimmed.StartsWith("#", StringComparison.Ordinal))
                {
                    int indent = 0;
                    while (indent < line.Length && line[indent] == ' ')
                    {
                        indent++;
                    }
                    if (indent <= indentLength)
                    {
                        return lineStart;
                    }
                }
                if (lineEnd >= text.Length)
                {
                    return text.Length;
                }
                lineStart = lineEnd + 1;
            }
            return text.Length;
        }

        private static void EnsureDshCredential(string apiKey)
        {
            string root = DshHome;
            string file = Path.Combine(root, ".credentials.yaml");
            string key = string.IsNullOrWhiteSpace(apiKey) ? "local" : apiKey.Trim();
            if (File.Exists(file))
            {
                string text = File.ReadAllText(file);
                Match existing = Regex.Match(text, @"(?m)^(\s+BASALT_API_KEY\s*:\s*).*$");
                if (existing.Success)
                {
                    string updated = text.Substring(0, existing.Index) +
                        existing.Groups[1].Value + key +
                        text.Substring(existing.Index + existing.Length);
                    if (string.Equals(updated, text, StringComparison.Ordinal))
                    {
                        return;
                    }
                    Backup(file);
                    WriteUtf8(file, updated);
                    return;
                }

                Backup(file);
                string inserted;
                Match empty = Regex.Match(text, @"(?m)^refs:\s*\{\}\s*$");
                if (empty.Success)
                {
                    inserted = text.Substring(0, empty.Index) + "refs:\n  BASALT_API_KEY: " + key +
                              text.Substring(empty.Index + empty.Length);
                }
                else
                {
                    Match refs = Regex.Match(text, @"(?m)^refs:\s*$");
                    if (refs.Success)
                    {
                        int insert = refs.Index + refs.Length;
                        inserted = text.Substring(0, insert) + "\n  BASALT_API_KEY: " + key +
                                  text.Substring(insert);
                    }
                    else
                    {
                        inserted = text.TrimEnd() + "\nrefs:\n  BASALT_API_KEY: " + key + "\n";
                    }
                }
                WriteUtf8(file, inserted);
                return;
            }

            WriteUtf8(file, "refs:\n  BASALT_API_KEY: " + key + "\n");
        }

        private static int LocalBasaltPort(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                return 0;
            }
            string value = url.Trim();
            if (value.IndexOf("://", StringComparison.Ordinal) < 0)
            {
                value = "http://" + value;
            }
            Uri uri;
            if (!Uri.TryCreate(value, UriKind.Absolute, out uri))
            {
                return 0;
            }
            if (!uri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) &&
                !uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }
            return ServerEndpoint.InPool(uri.Port) ? uri.Port : 0;
        }

        private static bool IsBasaltUrl(string url)
        {
            return LocalBasaltPort(url) > 0;
        }

        private static bool IsCurrentBasaltUrl(string url)
        {
            return LocalBasaltPort(url) == ServerEndpoint.Port;
        }

        private static bool IsDshBasaltPresent(string config)
        {
            if (string.IsNullOrWhiteSpace(config) || !File.Exists(config))
            {
                return false;
            }
            try
            {
                string text = File.ReadAllText(config);
                if (DshBasaltProvider.IsMatch(text))
                {
                    return true;
                }
                string block = GetDshDefaultBlock(text);
                return !string.IsNullOrEmpty(block) &&
                    Regex.IsMatch(block,
                        @"(?m)^\s*provider:\s*basalt(?:-qwen)?\s*$");
            }
            catch
            {
                return false;
            }
        }

        private static bool IsDshConfigured(string config)
        {
            if (string.IsNullOrWhiteSpace(config) || !File.Exists(config))
            {
                return false;
            }
            try
            {
                string text = File.ReadAllText(config);
                string block = GetDshDefaultBlock(text);
                if (string.IsNullOrEmpty(block))
                {
                    return false;
                }
                bool hasBasaltProvider = Regex.IsMatch(block,
                    @"(?m)^\s*provider:\s*basalt(?:-qwen)?\s*$");
                bool hasModel = Regex.IsMatch(block,
                    @"(?m)^\s*model:\s*\S.+$");
                string provider = GetDshProviderBlock(text);
                bool hasImages = !string.IsNullOrEmpty(provider) &&
                    Regex.IsMatch(provider,
                        @"(?m)^\s*input:\s*\[[^\]]*\bimage\b[^\]]*\]\s*$|^\s*-\s*image\s*$");
                bool hasReasoning = !string.IsNullOrEmpty(provider) &&
                    Regex.IsMatch(provider, @"(?m)^\s*reasoningEfforts:\s*$");
                bool hasCurrentUrl = !string.IsNullOrEmpty(provider) &&
                    Regex.IsMatch(provider,
                        @"(?im)^\s*baseURL:\s*[""']?https?://(?:127\.0\.0\.1|localhost):" +
                        ServerEndpoint.Port + @"(?:[/""']|$)");
                return hasBasaltProvider && hasModel && hasImages && hasReasoning && hasCurrentUrl;
            }
            catch
            {
                return false;
            }
        }

        private static string GetDshProviderBlock(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return null;
            }
            Match match = DshBasaltProvider.Match(text);
            if (!match.Success)
            {
                return null;
            }
            int end = FindDshYamlBlockEnd(text, match.Index,
                match.Groups["indent"].Length);
            return text.Substring(match.Index, end - match.Index);
        }

        private static string GetDshDefaultBlock(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return null;
            }
            Match match = DshDefaultBlock.Match(text);
            if (!match.Success)
            {
                return null;
            }
            int end = text.IndexOf("\n- id:", match.Index + 1,
                StringComparison.Ordinal);
            return end >= 0
                ? text.Substring(match.Index, end - match.Index)
                : text.Substring(match.Index);
        }

        private static AgentPresetOutcome UndoDsh()
        {
            string config = FindDshConfig();
            if (config == null)
            {
                return new AgentPresetOutcome
                {
                    Applied = false,
                    Message = "没有找到 DeepSeek Harness 配置，未做修改。"
                };
            }

            string original = File.ReadAllText(config);
            string text = original.Replace("\r\n", "\n");
            bool configChanged = false;
            bool providerRemoved;
            bool defaultRemoved;

            text = RemoveDshBasaltProvider(text, out providerRemoved);
            configChanged |= providerRemoved;
            text = RemoveDshDefaultBasaltBlock(text, out defaultRemoved);
            configChanged |= defaultRemoved;
            bool credentialRemoved = RemoveDshCredential();

            if (!configChanged && !credentialRemoved)
            {
                return new AgentPresetOutcome
                {
                    Applied = false,
                    Message = "当前没有可取消的 Basalt 接入。"
                };
            }

            if (configChanged)
            {
                Backup(config);
                WriteUtf8(config, text);
            }
            return new AgentPresetOutcome
            {
                Applied = true,
                Message = "已取消接入，重启软件后生效。"
            };
        }

        private static string RemoveDshBasaltProvider(string text, out bool changed)
        {
            changed = false;
            Match provider = DshBasaltProvider.Match(text);
            if (!provider.Success)
            {
                return text;
            }

            int start = provider.Index;
            int indent = provider.Groups["indent"].Length;
            int end = FindDshYamlBlockEnd(text, start, indent);
            string updated = text.Remove(start, end - start);
            changed = true;
            return CollapseDshProvidersIfEmpty(updated, start, Math.Max(0, indent - 2));
        }

        private static string CollapseDshProvidersIfEmpty(
            string text, int providerStart, int parentIndent)
        {
            string prefix = text.Substring(0, Math.Min(providerStart, text.Length));
            MatchCollection matches = DshProvidersLine.Matches(prefix);
            if (matches.Count == 0)
            {
                return text;
            }
            Match providers = matches[matches.Count - 1];
            int lineStart = providers.Index + providers.Length;
            if (lineStart < text.Length && text[lineStart] == '\r')
            {
                lineStart++;
            }
            if (lineStart < text.Length && text[lineStart] == '\n')
            {
                lineStart++;
            }

            bool hasChild = false;
            while (lineStart < text.Length)
            {
                int lineEnd = text.IndexOf('\n', lineStart);
                if (lineEnd < 0)
                {
                    lineEnd = text.Length;
                }
                string line = text.Substring(lineStart, lineEnd - lineStart).TrimEnd('\r');
                string trimmed = line.Trim();
                if (trimmed.Length > 0 && !trimmed.StartsWith("#", StringComparison.Ordinal))
                {
                    int indent = 0;
                    while (indent < line.Length && line[indent] == ' ')
                    {
                        indent++;
                    }
                    hasChild = indent > parentIndent;
                    break;
                }
                if (lineEnd >= text.Length)
                {
                    break;
                }
                lineStart = lineEnd + 1;
            }

            if (hasChild)
            {
                return text;
            }
            string replacement = providers.Groups["indent"].Value + "providers: {}";
            string suffix = text.Substring(providers.Index + providers.Length);
            if (suffix.Length > 0 && !suffix.StartsWith("\n", StringComparison.Ordinal) &&
                !suffix.StartsWith("\r", StringComparison.Ordinal))
            {
                suffix = "\n" + suffix;
            }
            return text.Substring(0, providers.Index) + replacement + suffix;
        }

        private static string RemoveDshDefaultBasaltBlock(string text, out bool changed)
        {
            changed = false;
            Match match = DshDefaultBlock.Match(text);
            if (!match.Success)
            {
                return text;
            }

            int start = match.Index;
            int end = FindDshYamlBlockEnd(text, start, 0);
            string block = text.Substring(start, end - start);
            if (!Regex.IsMatch(block,
                @"(?m)^\s*provider:\s*basalt(?:-qwen)?\s*$"))
            {
                return text;
            }

            string before = text.Substring(0, start).TrimEnd('\n');
            string after = end < text.Length
                ? text.Substring(end).TrimStart('\n')
                : "";
            string updated = before;
            if (updated.Length > 0 && after.Length > 0)
            {
                updated += "\n";
            }
            updated += after;
            changed = true;
            return updated.TrimEnd() + "\n";
        }

        private static bool RemoveDshCredential()
        {
            string file = Path.Combine(DshHome, ".credentials.yaml");
            if (!File.Exists(file))
            {
                return false;
            }

            string original = File.ReadAllText(file);
            string updated = Regex.Replace(original,
                @"(?m)^[ \t]*BASALT_API_KEY\s*:[^\r\n]*(?:\r?\n)?", "");
            if (string.Equals(original, updated, StringComparison.Ordinal))
            {
                return false;
            }

            updated = CollapseEmptyDshRefs(updated);
            Backup(file);
            WriteUtf8(file, updated);
            return true;
        }

        private static string CollapseEmptyDshRefs(string text)
        {
            Match refs = Regex.Match(text, @"(?m)^([ \t]*)refs:\s*$");
            if (!refs.Success)
            {
                return text;
            }
            int indent = refs.Groups[1].Length;
            int end = FindDshYamlBlockEnd(text, refs.Index, indent);
            string block = text.Substring(refs.Index, end - refs.Index);
            string[] lines = block.Split('\n');
            for (int i = 1; i < lines.Length; i++)
            {
                string line = lines[i].TrimEnd('\r');
                if (line.Trim().Length == 0)
                {
                    continue;
                }
                int childIndent = 0;
                while (childIndent < line.Length && line[childIndent] == ' ')
                {
                    childIndent++;
                }
                if (childIndent > indent)
                {
                    return text;
                }
            }

            string replacement = refs.Groups[1].Value + "refs: {}";
            string suffix = text.Substring(refs.Index + refs.Length);
            if (suffix.Length > 0 && !suffix.StartsWith("\n", StringComparison.Ordinal) &&
                !suffix.StartsWith("\r", StringComparison.Ordinal))
            {
                suffix = "\n" + suffix;
            }
            return text.Substring(0, refs.Index) + replacement + suffix;
        }

        private static bool IsWorkBuddyConfigured(string config)
        {
            bool hasBasalt;
            return IsWorkBuddyConfigured(config, out hasBasalt);
        }

        private static bool IsWorkBuddyConfigured(string config, out bool hasBasalt)
        {
            hasBasalt = false;
            if (string.IsNullOrWhiteSpace(config) || !File.Exists(config))
            {
                return false;
            }
            try
            {
                object parsed = new JavaScriptSerializer().DeserializeObject(
                    File.ReadAllText(config));
                var list = parsed as IList;
                if (list == null)
                {
                    return false;
                }
                foreach (object item in list)
                {
                    var entry = item as Dictionary<string, object>;
                    if (entry == null)
                    {
                        continue;
                    }
                    string url = entry.ContainsKey("url")
                        ? Convert.ToString(entry["url"])
                        : "";
                    if (!IsBasaltUrl(url))
                    {
                        continue;
                    }
                    hasBasalt = true;
                    if (!IsCurrentBasaltUrl(url))
                    {
                        // A config left on an old pool port is still a Basalt
                        // entry (so Undo can find it), but it is not ready until
                        // Retarget or a re-apply updates the URL.
                        continue;
                    }
                    bool images = false;
                    bool reasoning = false;
                    try
                    {
                        if (entry.ContainsKey("supportsImages"))
                        {
                            images = Convert.ToBoolean(entry["supportsImages"]);
                        }
                        if (entry.ContainsKey("supportsReasoning"))
                        {
                            reasoning = Convert.ToBoolean(entry["supportsReasoning"]);
                        }
                    }
                    catch
                    {
                        return false;
                    }
                    var settings = entry.ContainsKey("reasoning")
                        ? entry["reasoning"] as Dictionary<string, object>
                        : null;
                    bool levels = settings != null &&
                        settings.ContainsKey("defaultEffort") &&
                        settings.ContainsKey("supportedEfforts");
                    return images && reasoning && levels;
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        private static AgentPresetOutcome UndoWorkBuddy()
        {
            // Remove the Basalt entry from BOTH locations. The live
            // .workbuddy-ai file is what the app reads; the legacy one is
            // kept in step. A file that is missing or holds no Basalt entry
            // is simply skipped — only a removal somewhere counts.
            var serializer = new JavaScriptSerializer();
            bool removed = RemoveBasaltFromWorkBuddyFile(WorkBuddyAiConfig(),
                serializer, out removed);
            bool legacyRemoved = RemoveBasaltFromWorkBuddyFile(
                WorkBuddyLegacyConfig(), serializer, out legacyRemoved);
            if (!removed && !legacyRemoved)
            {
                return new AgentPresetOutcome
                {
                    Applied = false,
                    Message = File.Exists(WorkBuddyAiConfig()) ||
                        File.Exists(WorkBuddyLegacyConfig())
                        ? "当前没有可取消的 Basalt 模型。"
                        : "没有找到 WorkBuddy 配置，未做修改。"
                };
            }

            return new AgentPresetOutcome
            {
                Applied = true,
                Message = "已取消接入，重启软件后生效。"
            };
        }

        // Strips every Basalt entry from one models.json. Returns true when
        // at least one entry was removed and the file was rewritten; a
        // missing or unparsable file counts as "nothing to remove" rather
        // than an error. `removed` reports the same outcome for the caller
        // that aggregates both files.
        private static bool RemoveBasaltFromWorkBuddyFile(string file,
            JavaScriptSerializer serializer, out bool removed)
        {
            removed = false;
            if (!File.Exists(file))
            {
                return false;
            }
            IList parsed;
            try
            {
                parsed = serializer.DeserializeObject(File.ReadAllText(file)) as IList;
            }
            catch
            {
                return false;
            }
            if (parsed == null)
            {
                return false;
            }

            var kept = new ArrayList();
            foreach (object item in parsed)
            {
                var entry = item as Dictionary<string, object>;
                string url = entry != null && entry.ContainsKey("url")
                    ? Convert.ToString(entry["url"])
                    : "";
                if (entry != null && IsBasaltUrl(url))
                {
                    removed = true;
                    continue;
                }
                kept.Add(item);
            }

            if (!removed)
            {
                return false;
            }

            Backup(file);
            WriteUtf8(file, serializer.Serialize(kept));
            return true;
        }

        // ------------------------------------------------------------------
        // Cherry Studio
        // ------------------------------------------------------------------

        // Cherry Studio keeps every provider and model in one SQLite
        // database (WAL mode) inside its roaming data folder.
        // CHERRYSTUDIO_DATA overrides that folder for the test suite, the
        // same pattern WORKBUDDY_HOME / CODEX_HOME use.
        private static string CherryStudioDataDir()
        {
            string configured =
                Environment.GetEnvironmentVariable("CHERRYSTUDIO_DATA");
            if (!string.IsNullOrWhiteSpace(configured))
            {
                return configured;
            }
            return Path.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.ApplicationData),
                "CherryStudio", "Data");
        }

        private static string CherryStudioDatabasePath()
        {
            return Path.Combine(CherryStudioDataDir(), "cherrystudio.sqlite");
        }

        private static bool IsCherryStudioInstalled()
        {
            return File.Exists(CherryStudioDatabasePath()) ||
                Directory.Exists(CherryStudioDataDir()) ||
                FindShortcut("Cherry Studio") != null;
        }

        // Pulls the first baseUrl out of an endpoint_configs JSON blob.
        private static string CherryStudioBaseUrl(string endpointConfigs)
        {
            if (string.IsNullOrEmpty(endpointConfigs))
            {
                return "";
            }
            Match match = Regex.Match(endpointConfigs,
                "\"baseUrl\"\\s*:\\s*\"([^\"]*)\"");
            return match.Success ? match.Groups[1].Value : "";
        }

        private static bool CherryStudioProviderMatches(CherryStudioRow row,
            CherryStudioTable table)
        {
            int nameIndex = table.Columns.IndexOf("name");
            int endpointIndex = table.Columns.IndexOf("endpoint_configs");
            string name = nameIndex >= 0 && row.Values.Count > nameIndex
                ? row.Values[nameIndex] as string : null;
            string endpoint = endpointIndex >= 0 &&
                row.Values.Count > endpointIndex
                ? row.Values[endpointIndex] as string : null;
            if (string.Equals(name, "basalt",
                StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return IsBasaltUrl(CherryStudioBaseUrl(endpoint));
        }

        private static string JsonString(string value)
        {
            return (value ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"");
        }

        // The reasoning control block mirrors the effort tiers every other
        // client is aligned on (EffortTiersFor) with the top tier as the
        // default, matching the WorkBuddy preset's promise.
        private static string BuildCherryReasoningJson(string model)
        {
            string[] tiers = EffortTiersFor(model);
            var values = new StringBuilder();
            for (int i = 0; i < tiers.Length; i++)
            {
                if (i > 0)
                {
                    values.Append(",");
                }
                values.Append("\"").Append(tiers[i]).Append("\"");
            }
            string defaultValue = "\"" + DefaultReasoningEffort(model) + "\"";
            return "{\"controls\":[{\"kind\":\"effort\",\"values\":[" +
                values + "],\"default\":" + defaultValue +
                "}],\"selectableEfforts\":[" + values +
                "],\"defaultEffort\":" + defaultValue + "}";
        }

        private static string GroupFromModel(string model)
        {
            if (string.IsNullOrEmpty(model))
            {
                return null;
            }
            int dash = model.IndexOf('-');
            return dash > 0 ? model.Substring(0, dash) : model;
        }

        private static bool IsCherryStudioConfigured(out bool hasBasalt)
        {
            hasBasalt = false;
            string dbPath = CherryStudioDatabasePath();
            if (!File.Exists(dbPath))
            {
                return false;
            }
            try
            {
                using (var db = new CherryStudioDatabase(dbPath))
                {
                    List<CherryStudioTable> tables = db.LoadTables(
                        "user_provider", "user_model");
                    CherryStudioTable providerTable = null;
                    CherryStudioTable modelTable = null;
                    foreach (CherryStudioTable table in tables)
                    {
                        if (table.Name == "user_provider")
                        {
                            providerTable = table;
                        }
                        if (table.Name == "user_model")
                        {
                            modelTable = table;
                        }
                    }
                    if (providerTable == null || modelTable == null)
                    {
                        return false;
                    }
                    int pidIndex = db.ColumnIndex(providerTable, "provider_id");
                    CherryStudioRow providerRow = null;
                    foreach (CherryStudioRow row in db.Scan(providerTable))
                    {
                        if (CherryStudioProviderMatches(row, providerTable))
                        {
                            providerRow = row;
                            break;
                        }
                    }
                    if (providerRow == null)
                    {
                        return false;
                    }
                    hasBasalt = true;
                    string providerId = Convert.ToString(
                        providerRow.Values[pidIndex]);
                    string url = CherryStudioBaseUrl(Convert.ToString(
                        providerRow.Values[
                            db.ColumnIndex(providerTable,
                                "endpoint_configs")]));
                    if (!IsCurrentBasaltUrl(url))
                    {
                        return false;
                    }
                    // The model row must carry every capability the console
                    // promises: image recognition, function calling and
                    // reasoning tiers, with an explicit text+image modality
                    // set so auto-refresh cannot silently drop them.
                    int mPid = db.ColumnIndex(modelTable, "provider_id");
                    int mCaps = db.ColumnIndex(modelTable, "capabilities");
                    int mModes = db.ColumnIndex(modelTable, "input_modalities");
                    int mExplicit = db.ColumnIndex(modelTable,
                        "input_modalities_explicit");
                    int mReasoning = db.ColumnIndex(modelTable, "reasoning");
                    foreach (CherryStudioRow row in db.Scan(modelTable))
                    {
                        if (row.Values.Count <= mPid ||
                            !string.Equals(
                                Convert.ToString(row.Values[mPid]),
                                providerId, StringComparison.Ordinal))
                        {
                            continue;
                        }
                        string caps = row.Values.Count > mCaps
                            ? Convert.ToString(row.Values[mCaps]) : "";
                        string modes = row.Values.Count > mModes
                            ? Convert.ToString(row.Values[mModes]) : "";
                        object explicitFlag = row.Values.Count > mExplicit
                            ? row.Values[mExplicit] : null;
                        string reasoning = row.Values.Count > mReasoning
                            ? Convert.ToString(row.Values[mReasoning]) : "";
                        if (caps.IndexOf("image-recognition") < 0 ||
                            caps.IndexOf("function-call") < 0 ||
                            caps.IndexOf("reasoning") < 0)
                        {
                            continue;
                        }
                        if (modes.IndexOf("image") < 0 ||
                            modes.IndexOf("text") < 0)
                        {
                            continue;
                        }
                        bool explicitSet = explicitFlag is long &&
                            (long)explicitFlag == 1L;
                        bool reasoningSet =
                            reasoning.IndexOf("defaultEffort") >= 0 &&
                            reasoning.IndexOf("selectableEfforts") >= 0;
                        if (explicitSet && reasoningSet)
                        {
                            return true;
                        }
                    }
                    return false;
                }
            }
            catch
            {
                return false;
            }
        }

        private static AgentPresetOutcome ConfigureCherryStudio(
            string baseUrl, string apiKey, string model)
        {
            if (!IsCherryStudioInstalled())
            {
                return NotInstalled("Cherry Studio");
            }
            string dbPath = CherryStudioDatabasePath();
            if (!File.Exists(dbPath))
            {
                return new AgentPresetOutcome
                {
                    Applied = false,
                    Message = "还没有找到 Cherry Studio 的数据文件，请先启动一次 Cherry Studio，再运行一键配置。"
                };
            }
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                return new AgentPresetOutcome
                {
                    Applied = false,
                    Message = "缺少 Basalt 接口地址，未修改。"
                };
            }

            // Back the database (and its WAL) up before the first write —
            // the same guarantee the file-based presets get from Backup().
            Backup(dbPath);
            string walPath = dbPath + "-wal";
            if (File.Exists(walPath))
            {
                Backup(walPath);
            }

            using (var db = new CherryStudioDatabase(dbPath))
            {
                List<CherryStudioTable> tables = db.LoadTables(
                    "user_provider", "user_model");
                CherryStudioTable providerTable = null;
                CherryStudioTable modelTable = null;
                foreach (CherryStudioTable table in tables)
                {
                    if (table.Name == "user_provider")
                    {
                        providerTable = table;
                    }
                    if (table.Name == "user_model")
                    {
                        modelTable = table;
                    }
                }
                if (providerTable == null || modelTable == null)
                {
                    return new AgentPresetOutcome
                    {
                        Applied = false,
                        Message = "Cherry Studio 数据库结构异常，未修改。"
                    };
                }

                long now = DateTimeOffset.Now.ToUnixTimeMilliseconds();

                // Provider row: refresh the connection in place. Identity
                // fields (provider_id, created_at, order_key) survive; the
                // endpoint, key and enabled state are rewritten.
                CherryStudioRow providerRow = null;
                foreach (CherryStudioRow row in db.Scan(providerTable))
                {
                    if (CherryStudioProviderMatches(row, providerTable))
                    {
                        providerRow = row;
                        break;
                    }
                }
                int pPid = db.ColumnIndex(providerTable, "provider_id");
                int pPreset = db.ColumnIndex(providerTable,
                    "preset_provider_id");
                int pLogo = db.ColumnIndex(providerTable, "logo_key");
                int pSettings = db.ColumnIndex(providerTable,
                    "provider_settings");
                int pOrder = db.ColumnIndex(providerTable, "order_key");
                int pCreated = db.ColumnIndex(providerTable, "created_at");
                string providerId = providerRow != null
                    ? Convert.ToString(providerRow.Values[pPid])
                    : Guid.NewGuid().ToString();
                var providerValues = new List<object>();
                providerValues.Add(providerId);
                providerValues.Add(providerRow != null
                    ? providerRow.Values[pPreset] : null);
                providerValues.Add("basalt");
                providerValues.Add(providerRow != null
                    ? providerRow.Values[pLogo] : null);
                providerValues.Add(
                    "{\"openai-chat-completions\":{\"baseUrl\":\"" +
                    JsonString(baseUrl) + "\"}}");
                providerValues.Add("openai-chat-completions");
                providerValues.Add(
                    "[{\"id\":\"" + Guid.NewGuid().ToString() +
                    "\",\"key\":\"" + JsonString(apiKey) +
                    "\",\"isEnabled\":true}]");
                providerValues.Add("{\"type\":\"api-key\"}");
                providerValues.Add(providerRow != null
                    ? providerRow.Values[pSettings] : null);
                providerValues.Add(1L);
                providerValues.Add(providerRow != null
                    ? providerRow.Values[pOrder] : "Zz");
                providerValues.Add(providerRow != null
                    ? providerRow.Values[pCreated] : now);
                providerValues.Add(now);
                if (providerRow != null)
                {
                    db.UpdateRow(providerTable, providerRow.RowId,
                        providerValues);
                }
                else
                {
                    db.InsertRow(providerTable, providerValues);
                }

                // Model row: full capability set, explicit text+image
                // modalities, reasoning tiers aligned with the server.
                string modelRowId = providerId + "::" + model;
                int mId = db.ColumnIndex(modelTable, "id");
                int mPid = db.ColumnIndex(modelTable, "provider_id");
                int mModelId = db.ColumnIndex(modelTable, "model_id");
                int mPresetModel = db.ColumnIndex(modelTable,
                    "preset_model_id");
                int mName = db.ColumnIndex(modelTable, "name");
                int mDesc = db.ColumnIndex(modelTable, "description");
                int mGroup = db.ColumnIndex(modelTable, "group");
                int mOutModes = db.ColumnIndex(modelTable,
                    "output_modalities");
                int mContext = db.ColumnIndex(modelTable, "context_window");
                int mMaxIn = db.ColumnIndex(modelTable, "max_input_tokens");
                int mMaxOut = db.ColumnIndex(modelTable, "max_output_tokens");
                int mParams = db.ColumnIndex(modelTable, "parameters");
                int mPricing = db.ColumnIndex(modelTable, "pricing");
                int mHidden = db.ColumnIndex(modelTable, "is_hidden");
                int mDeprecated = db.ColumnIndex(modelTable, "is_deprecated");
                int mOrder = db.ColumnIndex(modelTable, "order_key");
                int mNotes = db.ColumnIndex(modelTable, "notes");
                int mCreated = db.ColumnIndex(modelTable, "created_at");
                int mCustom = db.ColumnIndex(modelTable, "custom_parameters");

                CherryStudioRow modelRow = null;
                foreach (CherryStudioRow row in db.Scan(modelTable))
                {
                    if (row.Values.Count <= mPid ||
                        !string.Equals(Convert.ToString(row.Values[mPid]),
                            providerId, StringComparison.Ordinal))
                    {
                        continue;
                    }
                    string rowModelId = row.Values.Count > mModelId
                        ? Convert.ToString(row.Values[mModelId]) : "";
                    string rowId = row.Values.Count > mId
                        ? Convert.ToString(row.Values[mId]) : "";
                    if (string.Equals(rowModelId, model,
                            StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(rowId, modelRowId,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        modelRow = row;
                        break;
                    }
                }
                var modelValues = new List<object>();
                modelValues.Add(modelRowId);
                modelValues.Add(providerId);
                modelValues.Add(model);
                modelValues.Add(modelRow != null
                    ? modelRow.Values[mPresetModel] : null);
                modelValues.Add(modelRow != null &&
                    modelRow.Values[mName] != null
                    ? modelRow.Values[mName] : model);
                modelValues.Add(modelRow != null
                    ? modelRow.Values[mDesc] : null);
                modelValues.Add(modelRow != null &&
                    modelRow.Values[mGroup] != null
                    ? modelRow.Values[mGroup] : GroupFromModel(model));
                modelValues.Add(
                    "[\"reasoning\",\"function-call\",\"image-recognition\"]");
                modelValues.Add("[\"text\",\"image\"]");
                modelValues.Add(modelRow != null
                    ? modelRow.Values[mOutModes] : null);
                modelValues.Add("[\"openai-chat-completions\"]");
                modelValues.Add(modelRow != null
                    ? modelRow.Values[mContext] : null);
                modelValues.Add(modelRow != null
                    ? modelRow.Values[mMaxIn] : null);
                modelValues.Add(modelRow != null
                    ? modelRow.Values[mMaxOut] : null);
                modelValues.Add(1L);
                modelValues.Add(BuildCherryReasoningJson(model));
                modelValues.Add(modelRow != null
                    ? modelRow.Values[mParams] : null);
                modelValues.Add(modelRow != null
                    ? modelRow.Values[mPricing] : null);
                modelValues.Add(1L);
                modelValues.Add(modelRow != null
                    ? modelRow.Values[mHidden] : 0L);
                modelValues.Add(modelRow != null
                    ? modelRow.Values[mDeprecated] : 0L);
                modelValues.Add(modelRow != null
                    ? modelRow.Values[mOrder] : "a0");
                modelValues.Add(modelRow != null
                    ? modelRow.Values[mNotes] : null);
                modelValues.Add(modelRow != null
                    ? modelRow.Values[mCreated] : now);
                modelValues.Add(now);
                modelValues.Add(1L);
                modelValues.Add(modelRow != null
                    ? modelRow.Values[mCustom] : null);
                if (modelRow != null)
                {
                    db.UpdateRow(modelTable, modelRow.RowId, modelValues);
                }
                else
                {
                    db.InsertRow(modelTable, modelValues);
                }
                db.Save();

                return new AgentPresetOutcome
                {
                    Applied = true,
                    Message = "Cherry Studio 已配置：图片识别、思考已开启，默认最高思考等级；重启软件后生效。"
                };
            }
        }

        private static AgentPresetOutcome UndoCherryStudio()
        {
            string dbPath = CherryStudioDatabasePath();
            if (!File.Exists(dbPath))
            {
                return new AgentPresetOutcome
                {
                    Applied = false,
                    Message = "没有找到 Cherry Studio 配置，未做修改。"
                };
            }
            using (var db = new CherryStudioDatabase(dbPath))
            {
                List<CherryStudioTable> tables = db.LoadTables(
                    "user_provider", "user_model");
                CherryStudioTable providerTable = null;
                CherryStudioTable modelTable = null;
                foreach (CherryStudioTable table in tables)
                {
                    if (table.Name == "user_provider")
                    {
                        providerTable = table;
                    }
                    if (table.Name == "user_model")
                    {
                        modelTable = table;
                    }
                }
                if (providerTable == null || modelTable == null)
                {
                    return new AgentPresetOutcome
                    {
                        Applied = false,
                        Message = "Cherry Studio 数据库结构异常，未做修改。"
                    };
                }
                CherryStudioRow providerRow = null;
                foreach (CherryStudioRow row in db.Scan(providerTable))
                {
                    if (CherryStudioProviderMatches(row, providerTable))
                    {
                        providerRow = row;
                        break;
                    }
                }
                if (providerRow == null)
                {
                    return new AgentPresetOutcome
                    {
                        Applied = false,
                        Message = "当前没有可取消的 Basalt 模型。"
                    };
                }
                string providerId = Convert.ToString(providerRow.Values[
                    db.ColumnIndex(providerTable, "provider_id")]);
                int mPid = db.ColumnIndex(modelTable, "provider_id");
                var doomed = new List<CherryStudioRow>();
                foreach (CherryStudioRow row in db.Scan(modelTable))
                {
                    if (row.Values.Count > mPid &&
                        string.Equals(Convert.ToString(row.Values[mPid]),
                            providerId, StringComparison.Ordinal))
                    {
                        doomed.Add(row);
                    }
                }
                foreach (CherryStudioRow row in doomed)
                {
                    db.DeleteRow(modelTable, row.RowId);
                }
                db.DeleteRow(providerTable, providerRow.RowId);
                db.Save();
                return new AgentPresetOutcome
                {
                    Applied = true,
                    Message = "已取消接入，重启软件后生效。"
                };
            }
        }

        private static void RetargetCherryStudio(int oldPort, int newPort)
        {
            string dbPath = CherryStudioDatabasePath();
            if (!File.Exists(dbPath))
            {
                return;
            }
            try
            {
                using (var db = new CherryStudioDatabase(dbPath))
                {
                    List<CherryStudioTable> tables =
                        db.LoadTables("user_provider");
                    if (tables.Count == 0)
                    {
                        return;
                    }
                    CherryStudioTable providerTable = tables[0];
                    int pEndpoint = db.ColumnIndex(providerTable,
                        "endpoint_configs");
                    int pUpdated = db.ColumnIndex(providerTable, "updated_at");
                    bool changed = false;
                    long now = DateTimeOffset.Now.ToUnixTimeMilliseconds();
                    foreach (CherryStudioRow row in db.Scan(providerTable))
                    {
                        if (!CherryStudioProviderMatches(row, providerTable))
                        {
                            continue;
                        }
                        string endpoint = row.Values.Count > pEndpoint
                            ? Convert.ToString(row.Values[pEndpoint]) : "";
                        string url = CherryStudioBaseUrl(endpoint);
                        if (LocalBasaltPort(url) != oldPort)
                        {
                            continue;
                        }
                        string newUrl = Regex.Replace(url,
                            ":" + oldPort + "(?![0-9])",
                            ":" + newPort);
                        List<object> values =
                            new List<object>(row.Values);
                        values[pEndpoint] = endpoint.Replace(url, newUrl);
                        values[pUpdated] = now;
                        db.UpdateRow(providerTable, row.RowId, values);
                        changed = true;
                    }
                    if (changed)
                    {
                        db.Save();
                    }
                }
            }
            catch
            {
                // Cherry Studio's config is optional; never block the
                // service start because of it.
            }
        }
        private static string YamlScalar(string value)
        {
            string text = value ?? "";
            if (Regex.IsMatch(text, @"^[A-Za-z0-9_./:+-]+$"))
            {
                return text;
            }
            return "'" + text.Replace("'", "''") + "'";
        }

        private static void Backup(string file)
        {
            if (!File.Exists(file))
            {
                return;
            }
            // The timestamp alone can collide when two backups land in the
            // same millisecond (the test suite writes several configs in a
            // row). Append a random suffix and overwrite on the rare clash
            // so a duplicate never fails the whole undo.
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") +
                "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
            try
            {
                File.Copy(file, file + ".bak-" + stamp, false);
            }
            catch (IOException)
            {
                File.Copy(file, file + ".bak-" + stamp, true);
            }
        }

        private static void WriteUtf8(string file, string text)
        {
            File.WriteAllText(file, text, new UTF8Encoding(false));
        }

        private static string FindShortcut(params string[] names)
        {
            var roots = new List<string>();
            AddRoot(roots, Environment.GetFolderPath(Environment.SpecialFolder.StartMenu));
            AddRoot(roots, Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu));
            AddRoot(roots, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
            AddRoot(roots, Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));

            var files = new List<string>();
            foreach (string root in roots)
            {
                try
                {
                    files.AddRange(Directory.GetFiles(root, "*.lnk",
                        SearchOption.AllDirectories));
                }
                catch
                {
                }
            }

            // Prefer an exact shortcut name. WorkBuddy, for example, also ships
            // a "WorkBuddy 积分挂件" shortcut that must not be launched instead
            // of the main application.
            foreach (string file in files)
            {
                string name = Path.GetFileNameWithoutExtension(file);
                foreach (string wanted in names)
                {
                    if (string.Equals(name, wanted, StringComparison.OrdinalIgnoreCase))
                    {
                        return file;
                    }
                }
            }

            foreach (string file in files)
            {
                string name = Path.GetFileNameWithoutExtension(file);
                foreach (string wanted in names)
                {
                    if (name.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return file;
                    }
                }
            }
            return null;
        }

        private static void AddRoot(List<string> roots, string path)
        {
            if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
            {
                roots.Add(path);
            }
        }

        private static bool OpenShortcut(string name)
        {
            string shortcut = FindShortcut(name);
            if (shortcut != null)
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = shortcut,
                    UseShellExecute = true
                });
                return true;
            }

            string executable = FindExecutable(name + ".exe", name + " Launcher.exe");
            if (executable != null)
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = executable,
                    UseShellExecute = true
                });
                return true;
            }
            return false;
        }

        private static string FindExecutable(params string[] names)
        {
            foreach (string name in names)
            {
                foreach (RegistryKey root in new[]
                {
                    Registry.CurrentUser,
                    Registry.LocalMachine
                })
                {
                    try
                    {
                        using (RegistryKey key = root.OpenSubKey(
                            @"Software\Microsoft\Windows\CurrentVersion\App Paths\" + name))
                        {
                            string path = key == null ? null : key.GetValue(null) as string;
                            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path.Trim('"')))
                            {
                                return path.Trim('"');
                            }
                        }
                    }
                    catch
                    {
                    }
                }
            }

            var roots = new List<string>();
            AddRoot(roots, Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs"));
            AddRoot(roots, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
            AddRoot(roots, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));

            foreach (string root in roots)
            {
                foreach (string name in names)
                {
                    try
                    {
                        string[] matches = Directory.GetFiles(root, name,
                            SearchOption.AllDirectories);
                        if (matches.Length > 0)
                        {
                            return matches[0];
                        }
                    }
                    catch
                    {
                    }
                }
            }
            return null;
        }
    }
}
