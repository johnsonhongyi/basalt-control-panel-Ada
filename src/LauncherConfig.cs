using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace BasaltLauncher
{
    internal static class LauncherConfig
    {
        internal static Dictionary<string, object> Read(string file)
        {
            var doc = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(file));
            if (doc == null || !doc.ContainsKey("models") || !(doc["models"] is IList) || ((IList)doc["models"]).Count == 0)
                throw new InvalidDataException("配置缺少 models：" + file);
            foreach (object entry in (IList)doc["models"])
                if (!(entry is Dictionary<string, object>)) throw new InvalidDataException("模型配置格式错误：" + file);
            return doc;
        }

        internal static bool IsUsableConfig(string file, out string error)
        {
            error = null;
            try
            {
                var doc = Read(file);
                var models = doc["models"] as IList;
                if (models == null || models.Count == 0)
                {
                    error = "配置没有 models";
                    return false;
                }
                foreach (object item in models)
                {
                    var entry = item as Dictionary<string, object>;
                    if (entry == null)
                    {
                        error = "模型配置格式错误";
                        return false;
                    }
                    object model;
                    if (!entry.TryGetValue("model", out model) ||
                        !(model is string) ||
                        string.IsNullOrWhiteSpace((string)model))
                    {
                        error = "模型路径为空或不是字符串";
                        return false;
                    }
                    object context;
                    if (entry.TryGetValue("max-context", out context))
                    {
                        long value;
                        if (!long.TryParse(Convert.ToString(context), out value) || value <= 0)
                        {
                            error = "max-context 无效";
                            return false;
                        }
                    }
                }
                object engine;
                if (doc.TryGetValue("engine", out engine) &&
                    !(engine is Dictionary<string, object>))
                {
                    error = "engine 段格式错误";
                    return false;
                }
                object server;
                if (doc.TryGetValue("server", out server) &&
                    server != null &&
                    !(server is Dictionary<string, object>))
                {
                    error = "server 段格式错误";
                    return false;
                }
                var serverValues = server as Dictionary<string, object>;
                if (serverValues != null)
                {
                    object port;
                    if (serverValues.TryGetValue("port", out port))
                    {
                        int value;
                        if (!int.TryParse(Convert.ToString(port), out value) || value < 1 || value > 65535)
                        {
                            error = "server.port 无效";
                            return false;
                        }
                    }
                    object host;
                    if (serverValues.TryGetValue("host", out host) &&
                        !string.Equals(Convert.ToString(host), "127.0.0.1",
                            StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(Convert.ToString(host), "localhost",
                            StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(Convert.ToString(host), "0.0.0.0",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        error = "server.host 必须是本机地址";
                        return false;
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        internal static Dictionary<string, object> Section(Dictionary<string, object> doc, string name)
        {
            object value;
            if (!doc.TryGetValue(name, out value))
            {
                value = new Dictionary<string, object>();
                doc[name] = value;
            }
            var section = value as Dictionary<string, object>;
            if (section == null) throw new InvalidDataException("配置段格式错误：" + name);
            return section;
        }

        internal static string Serialize(object doc) { return new JavaScriptSerializer().Serialize(doc); }

        internal static void Write(string file, string text)
        {
            string tmp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(tmp, text, new UTF8Encoding(false));
                if (File.Exists(file))
                {
                    try
                    {
                        File.Replace(tmp, file, null);
                    }
                    catch (PlatformNotSupportedException)
                    {
                        // FAT32/exFAT and some network shares do not implement ReplaceFile.
                        File.Copy(tmp, file, true);
                        File.Delete(tmp);
                    }
                    catch (IOException)
                    {
                        // ReplaceFile can also fail with a plain IOException on
                        // removable and network volumes; a copy is still atomic
                        // enough for a small settings file.
                        File.Copy(tmp, file, true);
                        File.Delete(tmp);
                    }
                }
                else File.Move(tmp, file);
            }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }
        }

        internal static string ForLaunch(string root, string preset, string model, string alias,
            int port, bool lanShare = false, IList<int> gpuCards = null)
        {
            var doc = DocumentForLaunch(root, preset, model, alias, port, lanShare, gpuCards);
            string file = Path.Combine(root, ".basalt-launch.json");
            Write(file, Serialize(doc));
            return file;
        }

        /// <summary>
        /// Build the launch document without writing it, so a card preflight
        /// can validate exactly the settings that will be written on start.
        /// </summary>
        internal static Dictionary<string, object> DocumentForLaunch(string root, string preset, string model,
            string alias, int port, bool lanShare = false, IList<int> gpuCards = null)
        {
            if (port < 1 || port > 65535)
            {
                throw new InvalidDataException("控制台端口无效：" + port);
            }
            var doc = Read(Path.Combine(root, preset));
            if (string.IsNullOrEmpty(model) || !BasaltModelValidator.IsUsable(model))
                throw new InvalidDataException("请选择可用的 .basalt 模型。");
            var models = (IList)doc["models"];
            Dictionary<string, object> selected = ModelIdentity.Find(models, root, model, alias);
            if (selected == null)
            {
                // The preset has no row for this (path, alias) yet. Build a
                // fresh entry instead of copying the first, unrelated model
                // and only renaming it.
                selected = CreateModelEntry(root, model, alias, preset);
            }
            selected["model"] = Path.GetFullPath(model);
            selected["alias"] = string.IsNullOrWhiteSpace(alias) ? Path.GetFileNameWithoutExtension(model) : alias;
            selected["conversation-cache-dir"] = Path.Combine(root, "cache", "conversations",
                CacheName(Convert.ToString(selected["alias"])));
            var engine = Section(doc, "engine");
            ApplyModelProfile(root, preset, selected, engine, Path.GetFullPath(model), gpuCards);
            // The console's auto-stop setting owns idle behavior. The engine's
            // idle-unload only drops the model while leaving the server up,
            // which looks like "the model unloaded even though auto-stop is
            // off". Strip the old 300-second default from presets and never
            // write it into the launch config.
            selected.Remove("idle-unload");
            engine.Remove("idle-unload");
            var tunedInfo = BasaltModelInspector.Inspect(model);
            foreach (string flag in new[] { "pool-workers", "conversation-cache-slots", "conversation-cache-min-free-mib" })
            {
                if (!selected.ContainsKey(flag) && !engine.ContainsKey(flag)) continue;
                bool supported = flag == "pool-workers"
                    ? EngineTuning.SupportsPoolWorkers(tunedInfo, root)
                    : tunedInfo != null && tunedInfo.Valid && EngineCapabilities.SupportsFlag(root, flag);
                if (supported) continue;
                selected.Remove(flag);
                engine.Remove(flag);
            }
            doc["models"] = new[] { selected };
            var server = Section(doc, "server");
            // The console owns the bind address: LAN sharing uses 0.0.0.0,
            // otherwise loopback. Do not reject an existing 0.0.0.0 config when
            // sharing is being turned off; it must be allowed to switch back.
            server["port"] = port;
            server["host"] = lanShare ? "0.0.0.0" : "127.0.0.1";
            server["open"] = false;
            return doc;
        }

        private static Dictionary<string, object> CreateModelEntry(string root,
            string model, string alias, string preset)
        {
            BasaltModelInfo info = BasaltModelInspector.Inspect(Path.GetFullPath(model));
            var entry = new Dictionary<string, object>();
            entry["model"] = Path.GetFullPath(model);
            entry["alias"] = string.IsNullOrWhiteSpace(alias)
                ? Path.GetFileNameWithoutExtension(model)
                : alias;
            entry["gpu"] = "0";
            long requested = SetupWizardForm.ContextTokensForConfig(preset);
            long context = BasaltModelInspector.ClampContext(info, requested);
            if (context > 0) entry["max-context"] = context;
            entry["vision"] = info != null && info.Valid && info.HasVision ? "dynamic" : "off";
            string kv = BasaltModelInspector.DefaultKv(info);
            if (!string.IsNullOrWhiteSpace(kv)) entry["kv"] = kv;
            if (BasaltModelInspector.SupportsExpertResidency(info))
            {
                entry["resident-experts"] = true;
            }
            int ramReserve = BasaltModelInspector.DefaultRamReserve(info);
            if (ramReserve != 2048) entry["ram-reserve-mib"] = ramReserve;
            entry["fit-max-tokens"] = true;
            if (BasaltModelInspector.MaxRunning(info) > 1) entry["max-running"] = 1;
            return entry;
        }

        private static bool IsDflash2WithLayerSplit(Dictionary<string, object> selected,
            string drafter)
        {
            if (!string.Equals(drafter, "dflash2", StringComparison.OrdinalIgnoreCase))
                return false;
            object mode;
            if (selected != null && selected.TryGetValue("gpu-mode", out mode) &&
                string.Equals(Convert.ToString(mode), "split",
                    StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return selected != null && selected.ContainsKey("gpu-share");
        }

        private static string CacheName(string alias)
        {
            string text = string.IsNullOrWhiteSpace(alias) ? "local-model" : alias.Trim();
            foreach (char c in Path.GetInvalidFileNameChars())
            {
                text = text.Replace(c, '-');
            }
            text = text.Replace(' ', '-').ToLowerInvariant();
            if (text == "." || text == ".." || text.Length == 0)
            {
                return "local-model";
            }
            return text;
        }

        /// <summary>
        /// A config generated for one model can outlive that model's selection.
        /// Enforce the requested context and the selected model's dialect at
        /// launch so switching models cannot leave a KV format the engine
        /// refuses, a vision flag without a projector, or flash-only flags on
        /// a dense model.
        /// </summary>
        /// <summary>
        /// The console owns the local card selection. A model that runs peer
        /// gets every usable card, main card first; a model that does not run
        /// multi-card gets one card so a stale two-card config cannot survive
        /// a model switch.
        /// </summary>
        private static void ApplyGpuSelection(Dictionary<string, object> selected,
            IList<int> gpuCards, int peerLimit)
        {
            if (selected == null || gpuCards == null)
            {
                return;
            }
            if (gpuCards.Count >= 2 && peerLimit >= 2)
            {
                var parts = new List<string>();
                foreach (int card in gpuCards)
                {
                    if (card >= 0)
                    {
                        parts.Add(card.ToString(CultureInfo.InvariantCulture));
                    }
                    if (parts.Count >= 2)
                    {
                        // The console exposes two slots; an engine that takes
                        // more cards never receives an extra hidden card.
                        break;
                    }
                }
                if (parts.Count >= 2)
                {
                    selected["gpu"] = string.Join(",", parts.ToArray());
                    selected["gpu-mode"] = "peer";
                    selected.Remove("gpu-share");
                    return;
                }
            }
            int first = 0;
            if (gpuCards.Count > 0 && gpuCards[0] >= 0)
            {
                first = gpuCards[0];
            }
            selected["gpu"] = first.ToString(CultureInfo.InvariantCulture);
            selected.Remove("gpu-mode");
            selected.Remove("gpu-share");
        }

        private static bool IsGpuNumber(string text)
        {
            int index;
            return int.TryParse((text ?? "").Trim(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out index) && index >= 0;
        }

        private static bool ReadBool(object value, bool fallback)
        {
            if (value is bool) return (bool)value;
            string text = Convert.ToString(value, CultureInfo.InvariantCulture);
            bool parsed;
            if (bool.TryParse(text, out parsed)) return parsed;
            int number;
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture,
                    out number)) return number != 0;
            return fallback;
        }

        private static void RemoveExpertRuntimeKeys(Dictionary<string, object> entry)
        {
            if (entry == null) return;
            entry.Remove("mmap-experts");
            entry.Remove("resident-experts");
            entry.Remove("resident-cpu-experts");
            entry.Remove("adapt-swaps");
            entry.Remove("peer-adapt-swaps");
            entry.Remove("resident-budget-gib");
        }

        private static void ApplyModelProfile(string root, string preset,
            Dictionary<string, object> selected, Dictionary<string, object> engine,
            string modelPath, IList<int> gpuCards)
        {
            BasaltModelInfo info = BasaltModelInspector.Inspect(modelPath);
            if (!info.Valid) return;

            long requested = SetupWizardForm.ContextTokensForConfig(preset);
            if (requested > 0)
            {
                selected["max-context"] = BasaltModelInspector.ClampContext(info, requested);
            }
            // The selected cards are authoritative even for an unknown
            // architecture: a stale peer mode from an earlier model must not
            // leak into a single-card launch.
            ApplyGpuSelection(selected, gpuCards, GpuInfo.PeerCardLimit(info));
            if (!BasaltModelInspector.IsKnownArchitecture(info))
            {
                // Unknown dialects do not get speculative tuning keys copied
                // from the previous model; leave them to their own defaults.
                RemoveExpertRuntimeKeys(selected);
                RemoveExpertRuntimeKeys(engine);
                selected.Remove("prefill");
                selected.Remove("prefill-cpu-share");
                engine.Remove("prefill");
                engine.Remove("prefill-cpu-share");
                return;
            }

            int defaultRamReserve = BasaltModelInspector.DefaultRamReserve(info);
            if (defaultRamReserve != 2048)
            {
                // A preset written before this model existed carries the
                // generic 2 GiB host-RAM reserve. ERNIE's expert tier needs
                // 24 GiB beside the OS; put the model's floor in its row only
                // when the user has not chosen a different value.
                object selectedRam;
                if (!selected.TryGetValue("ram-reserve-mib", out selectedRam))
                {
                    object engineRam;
                    int engineValue;
                    if (!engine.TryGetValue("ram-reserve-mib", out engineRam) ||
                        (int.TryParse(Convert.ToString(engineRam, CultureInfo.InvariantCulture),
                            NumberStyles.Integer, CultureInfo.InvariantCulture, out engineValue) &&
                         engineValue == 2048))
                    {
                        selected["ram-reserve-mib"] = defaultRamReserve;
                    }
                }
            }

            object value;
            string kv = null;
            if (selected.TryGetValue("kv", out value)) kv = Convert.ToString(value);
            else if (engine.TryGetValue("kv", out value)) kv = Convert.ToString(value);
            string fallback = BasaltModelInspector.DefaultKv(info);
            if (string.IsNullOrWhiteSpace(fallback))
            {
                // GLM-5.3 and future dialects may not take a KV selector at all.
                selected.Remove("kv");
                engine.Remove("kv");
                kv = null;
            }
            else if (string.IsNullOrWhiteSpace(kv) || !BasaltModelInspector.SupportsKv(info, kv))
            {
                selected["kv"] = fallback;
                kv = fallback;
            }
            if (!string.IsNullOrWhiteSpace(kv))
            {
                // Keep the model entry authoritative; a stale engine-level KV
                // selector can otherwise override the row being launched.
                selected["kv"] = kv;
                engine.Remove("kv");
            }

            object visionValue;
            string vision = selected.TryGetValue("vision", out visionValue)
                ? Convert.ToString(visionValue)
                : null;
            if (!info.HasVision)
            {
                selected["vision"] = "off";
            }
            else
            {
                string normalized = (vision ?? "").Trim().ToLowerInvariant();
                if (normalized == "static")
                {
                    // 0.7.2 no longer accepts the historical static value.
                    normalized = "dynamic";
                }
                if (!(normalized == "off" || normalized == "dynamic" ||
                      normalized == "cpu" || IsGpuNumber(normalized)))
                {
                    normalized = "dynamic";
                }
                if ((normalized == "cpu" || IsGpuNumber(normalized)) &&
                    !BasaltModelInspector.IsFlashNext(info))
                {
                    // Only the Flash-Next family documents device-specific
                    // vision placement; other packs keep the safe dynamic mode.
                    normalized = "dynamic";
                }
                selected["vision"] = normalized;
            }

            if (!BasaltModelInspector.SupportsExpertResidency(info))
            {
                // expert-cache support is not the same capability as the
                // resident/mmap/adapt controls. Keep those keys only for
                // qwen4exp and remove stale values inherited from Qwen4.
                RemoveExpertRuntimeKeys(selected);
                RemoveExpertRuntimeKeys(engine);
            }
            else
            {
                // resident-experts and mmap-experts are two modes of the
                // same switch. The model row wins over the shared engine
                // section. An explicit resident=false means file mapping;
                // mmap=false alone means the engine default, not false.
                object residentValue;
                object mmapValue;
                bool hasResident = selected.TryGetValue("resident-experts", out residentValue) ||
                    engine.TryGetValue("resident-experts", out residentValue);
                bool hasMmap = selected.TryGetValue("mmap-experts", out mmapValue) ||
                    engine.TryGetValue("mmap-experts", out mmapValue);
                bool resident;
                if (hasResident)
                {
                    resident = ReadBool(residentValue, true);
                }
                else
                {
                    resident = !(hasMmap && ReadBool(mmapValue, false));
                }
                if (resident)
                {
                    selected.Remove("mmap-experts");
                    engine.Remove("mmap-experts");
                }
                else
                {
                    selected["mmap-experts"] = true;
                    engine.Remove("mmap-experts");
                }
            }
            if (!BasaltModelInspector.SupportsPrefill(info))
            {
                selected.Remove("prefill");
                engine.Remove("prefill");
            }
            if (!BasaltModelInspector.SupportsPrefillCpuShare(info))
            {
                selected.Remove("prefill-cpu-share");
                engine.Remove("prefill-cpu-share");
            }
            object hasSpecValue;
            bool hasSpec = selected.TryGetValue("spec", out hasSpecValue) ||
                engine.TryGetValue("spec", out hasSpecValue);
            if (!hasSpec)
            {
                // Following the engine means omitting the whole speculative
                // override, including the associated suffix-draft policy.
                selected.Remove("suffix-draft");
                engine.Remove("suffix-draft");
            }
            if (!BasaltModelInspector.SupportsPleIo(info))
            {
                selected.Remove("ple-io");
                selected.Remove("ple-inflight");
                engine.Remove("ple-io");
                engine.Remove("ple-inflight");
            }
            else
            {
                object pleValue;
                string pleIo = selected.TryGetValue("ple-io", out pleValue)
                    ? Convert.ToString(pleValue)
                    : engine.TryGetValue("ple-io", out pleValue)
                        ? Convert.ToString(pleValue)
                        : "direct";
                pleIo = (pleIo ?? "").Trim().ToLowerInvariant();
                if (pleIo != "direct" && pleIo != "ram")
                {
                    selected.Remove("ple-io");
                    engine.Remove("ple-io");
                    pleIo = "direct";
                }
                if (!BasaltModelInspector.SupportsPleInflight(info) || pleIo == "ram")
                {
                    selected.Remove("ple-inflight");
                    engine.Remove("ple-inflight");
                }
            }
            if (!info.HasDrafter)
            {
                selected.Remove("spec");
                selected.Remove("suffix-draft");
                engine.Remove("spec");
                engine.Remove("suffix-draft");
            }
            else
            {
                int maxSpec = BasaltModelInspector.MaxSpec(info);
                object specValue;
                int spec;
                if (selected.TryGetValue("spec", out specValue) &&
                    int.TryParse(Convert.ToString(specValue), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out spec))
                {
                    selected["spec"] = Math.Max(0, Math.Min(maxSpec, spec));
                }
                if (engine.TryGetValue("spec", out specValue) &&
                    int.TryParse(Convert.ToString(specValue), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out spec))
                {
                    engine["spec"] = Math.Max(0, Math.Min(maxSpec, spec));
                }
                if (!BasaltModelInspector.SupportsSuffixDraft(info))
                {
                    selected.Remove("suffix-draft");
                    engine.Remove("suffix-draft");
                }
            }

            if (!BasaltModelInspector.SupportsDrafterChoice(info))
            {
                selected.Remove("drafter");
                engine.Remove("drafter");
            }
            else
            {
                bool dmtpSupported = EngineCapabilities.SupportsDmtp(root);
                object drafterValue;
                if (engine.TryGetValue("drafter", out drafterValue))
                {
                    string drafter = Convert.ToString(drafterValue);
                    if (!EngineTuning.IsDrafterChoice(drafter) ||
                        !BasaltModelInspector.HasDrafter(info, drafter) ||
                        (string.Equals(drafter, "dmtp", StringComparison.OrdinalIgnoreCase) &&
                         !dmtpSupported) ||
                        IsDflash2WithLayerSplit(selected, drafter))
                    {
                        engine.Remove("drafter");
                    }
                }
                if (selected.TryGetValue("drafter", out drafterValue))
                {
                    string drafter = Convert.ToString(drafterValue);
                    if (!EngineTuning.IsDrafterChoice(drafter) ||
                        !BasaltModelInspector.HasDrafter(info, drafter) ||
                        (string.Equals(drafter, "dmtp", StringComparison.OrdinalIgnoreCase) &&
                         !dmtpSupported) ||
                        IsDflash2WithLayerSplit(selected, drafter))
                    {
                        // selected overrides engine; dropping only the entry
                        // value would let an inherited drafter take over.
                        selected.Remove("drafter");
                        engine.Remove("drafter");
                    }
                }
            }
            if (!BasaltModelInspector.SupportsDraftExperts(info))
            {
                selected.Remove("draft-experts");
                engine.Remove("draft-experts");
            }
            else
            {
                object draftExpertsValue;
                int draftExperts;
                if (engine.TryGetValue("draft-experts", out draftExpertsValue) &&
                    (!int.TryParse(Convert.ToString(draftExpertsValue), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out draftExperts) ||
                     !EngineTuning.IsDraftExpertsChoice(draftExperts)))
                {
                    engine.Remove("draft-experts");
                }
                if (selected.TryGetValue("draft-experts", out draftExpertsValue) &&
                    (!int.TryParse(Convert.ToString(draftExpertsValue), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out draftExperts) ||
                     !EngineTuning.IsDraftExpertsChoice(draftExperts)))
                {
                    selected.Remove("draft-experts");
                }
            }
            if (!BasaltModelInspector.SupportsMtpMaxT(info))
            {
                selected.Remove("mtp-max-t");
                engine.Remove("mtp-max-t");
            }
            else
            {
                object mtpMaxValue;
                int mtpMax;
                if (engine.TryGetValue("mtp-max-t", out mtpMaxValue))
                {
                    if (!int.TryParse(Convert.ToString(mtpMaxValue), NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out mtpMax) || mtpMax < 0)
                    {
                        engine.Remove("mtp-max-t");
                    }
                    else if (mtpMax > 16)
                    {
                        engine["mtp-max-t"] = 16;
                    }
                }
                if (selected.TryGetValue("mtp-max-t", out mtpMaxValue))
                {
                    if (!int.TryParse(Convert.ToString(mtpMaxValue), NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out mtpMax) || mtpMax < 0)
                    {
                        selected.Remove("mtp-max-t");
                    }
                    else if (mtpMax > 16)
                    {
                        selected["mtp-max-t"] = 16;
                    }
                }
            }
            if (!BasaltModelInspector.SupportsMtpWindow(info))
            {
                selected.Remove("mtp-window");
                engine.Remove("mtp-window");
            }
            else
            {
                object mtpWindowValue;
                int mtpWindow;
                if (engine.TryGetValue("mtp-window", out mtpWindowValue))
                {
                    if (!int.TryParse(Convert.ToString(mtpWindowValue), NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out mtpWindow) || mtpWindow < 0)
                    {
                        engine.Remove("mtp-window");
                    }
                    else if (mtpWindow > 1048576)
                    {
                        engine["mtp-window"] = 1048576;
                    }
                }
                if (selected.TryGetValue("mtp-window", out mtpWindowValue))
                {
                    if (!int.TryParse(Convert.ToString(mtpWindowValue), NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out mtpWindow) || mtpWindow < 0)
                    {
                        selected.Remove("mtp-window");
                    }
                    else if (mtpWindow > 1048576)
                    {
                        selected["mtp-window"] = 1048576;
                    }
                }
            }

            int maxRunningLimit = BasaltModelInspector.MaxRunning(info);
            engine.Remove("max-running");
            if (maxRunningLimit <= 1)
            {
                selected.Remove("max-running");
            }
            else
            {
                object runningValue;
                int running;
                if (selected.TryGetValue("max-running", out runningValue) &&
                    int.TryParse(Convert.ToString(runningValue), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out running))
                {
                    selected["max-running"] = Math.Max(1, Math.Min(maxRunningLimit, running));
                }
            }

            if (!BasaltModelInspector.CanUseKvResident(info, kv))
            {
                selected.Remove("kv-resident");
                engine.Remove("kv-resident");
            }
            else
            {
                string architecture = (info.Architecture ?? "").Trim().ToLowerInvariant();
                // qwen4exp's k8v4/k8v5 stream keeps a fixed VRAM budget for
                // the paged cache. That budget is not the context length, so
                // a small context (8K on an 8 GB Ada card) must not shrink or
                // drop it: without the flag the whole cache goes to the SSD.
                bool pagedQwen4 = architecture == "qwen4exp";
                object residentValue;
                bool hasResident = selected.TryGetValue("kv-resident", out residentValue);
                if (!hasResident)
                {
                    hasResident = engine.TryGetValue("kv-resident", out residentValue);
                }
                int minimum = BasaltModelInspector.MinKvResident(info);
                if (!hasResident && pagedQwen4 && minimum > 0)
                {
                    // The preset predates this model. Write the streaming
                    // budget the engine needs instead of silently launching a
                    // paged KV layout with no resident cache.
                    engine["kv-resident"] = minimum;
                    selected.Remove("kv-resident");
                    hasResident = false;
                }
                else if (hasResident)
                {
                    int resident;
                    if (int.TryParse(Convert.ToString(residentValue), NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out resident) && resident > 0)
                    {
                        long maxContext = 0;
                        object contextValue;
                        if (selected.TryGetValue("max-context", out contextValue))
                        {
                            long.TryParse(Convert.ToString(contextValue), NumberStyles.Integer,
                                CultureInfo.InvariantCulture, out maxContext);
                        }
                        if (maxContext <= 0)
                        {
                            maxContext = requested;
                        }
                        // A paged qwen4exp cache is capped by the context, but
                        // never below the model's resident floor: an 8K context
                        // on an 8 GB card still keeps a 20K paged window.
                        long upper = pagedQwen4 && minimum > 0
                            ? Math.Max(maxContext, minimum)
                            : maxContext;
                        if (upper > 0 && resident > upper)
                        {
                            resident = (int)Math.Min(upper, int.MaxValue);
                        }
                        bool peerPair = false;
                        object gpuMode;
                        if (selected.TryGetValue("gpu-mode", out gpuMode))
                        {
                            peerPair = string.Equals(Convert.ToString(gpuMode), "peer",
                                StringComparison.OrdinalIgnoreCase);
                        }
                        bool partialPeerQwen35 = peerPair &&
                            string.Equals((info.Architecture ?? "").Trim(), "qwen35",
                                StringComparison.OrdinalIgnoreCase) &&
                            maxContext > 0 && resident < maxContext;
                        if ((!pagedQwen4 && minimum > 0 && maxContext > 0 &&
                             maxContext < minimum) || partialPeerQwen35)
                        {
                            // Qwen3.8-27B on a peer pair refuses to start with
                            // a residency shorter than the full context; drop
                            // the flag rather than hand the engine a config it
                            // will reject.
                            selected.Remove("kv-resident");
                            engine.Remove("kv-resident");
                        }
                        else
                        {
                            if (minimum > 0) resident = Math.Max(resident, minimum);
                            engine["kv-resident"] = resident;
                            selected.Remove("kv-resident");
                        }
                    }
                    else
                    {
                        selected.Remove("kv-resident");
                        engine.Remove("kv-resident");
                    }
                }
            }
        }
    }
}
