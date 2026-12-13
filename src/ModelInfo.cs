using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace BasaltLauncher
{
    /// <summary>
    /// The parts of a .basalt header and meta section that decide whether a
    /// generated config can actually start. Reading is bounded to 64 KiB of
    /// header + 64 KiB of meta, so scanning a 30 GB model is cheap.
    /// </summary>
    internal sealed class BasaltModelInfo
    {
        public string Path;
        public string Name = "";
        public bool Valid;
        public string Architecture = "";
        public long ContextLength;
        public bool HasVision;
        public bool HasExperts;
        public bool HasDrafter;
        public bool HasMtp;
        public bool HasDflash2;
        public bool HasDmtp;
        public bool HasDspark;
        public int DrafterBlockCount;
        public int BlockCount;
        public int KvAttentionLayers;
        public string ExpertFormat = "";
        public long Length;
    }

    internal static class BasaltModelInspector
    {
        private const int HeaderBytes = 65536;
        private const long MinimumBytes = 2L * 1024L * 1024L;

        internal static BasaltModelInfo Inspect(string path)
        {
            var result = new BasaltModelInfo();
            result.Path = path;
            try
            {
                if (string.IsNullOrWhiteSpace(path)) return result;
                var file = new FileInfo(path);
                if (!file.Exists) return result;
                result.Length = file.Length;
                if (result.Length < MinimumBytes) return result;

                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    byte[] header = new byte[HeaderBytes];
                    int read = 0;
                    while (read < header.Length)
                    {
                        int got = stream.Read(header, read, header.Length - read);
                        if (got <= 0) break;
                        read += got;
                    }
                    if (read < 64 || Encoding.ASCII.GetString(header, 0, 8) != "BASALTMF") return result;

                    int version = BitConverter.ToInt32(header, 8);
                    int count = BitConverter.ToInt32(header, 12);
                    if (version != 2 || count < 3 || count > 511) return result;

                    var sections = new Dictionary<string, long[]>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < count; i++)
                    {
                        int position = 64 + i * 128;
                        if (position + 80 > read) return result;
                        string name = Encoding.ASCII.GetString(header, position, 64).TrimEnd('\0');
                        if (name.Length == 0 || sections.ContainsKey(name)) return result;
                        long offset = BitConverter.ToInt64(header, position + 64);
                        long size = BitConverter.ToInt64(header, position + 72);
                        if (offset < HeaderBytes || size <= 0 || offset > result.Length - size) return result;
                        sections.Add(name, new[] { offset, size });
                    }

                    long[] metaSection;
                    long[] ggufSection;
                    if (!sections.TryGetValue("meta", out metaSection) ||
                        !sections.TryGetValue("gguf", out ggufSection)) return result;
                    if (metaSection[1] <= 1024 || ggufSection[1] <= 1024 * 1024) return result;
                    bool hasTokenizer = false;
                    foreach (string name in sections.Keys)
                    {
                        if (name.StartsWith("tokenizer/", StringComparison.OrdinalIgnoreCase))
                        {
                            hasTokenizer = true;
                        }
                    }
                    if (!hasTokenizer) return result;

                    result.Valid = true;
                    foreach (string name in sections.Keys)
                    {
                        if (name.Equals("vision/mmproj", StringComparison.OrdinalIgnoreCase)) result.HasVision = true;
                        if (name.StartsWith("experts", StringComparison.OrdinalIgnoreCase)) result.HasExperts = true;
                        bool mtpSection = name.StartsWith("mtp/", StringComparison.OrdinalIgnoreCase) ||
                            name.Equals("mtp", StringComparison.OrdinalIgnoreCase);
                        bool dflashSection = name.Equals("dflash2", StringComparison.OrdinalIgnoreCase) ||
                            name.StartsWith("dflash2/", StringComparison.OrdinalIgnoreCase) ||
                            name.Equals("dfly", StringComparison.OrdinalIgnoreCase) ||
                            name.StartsWith("dfly/", StringComparison.OrdinalIgnoreCase) ||
                            name.Equals("dfly2", StringComparison.OrdinalIgnoreCase) ||
                            name.StartsWith("dfly2/", StringComparison.OrdinalIgnoreCase);
                        bool dmtpSection = name.Equals("dmtp", StringComparison.OrdinalIgnoreCase) ||
                            name.StartsWith("dmtp/", StringComparison.OrdinalIgnoreCase);
                        bool dsparkSection = name.Equals("dspark", StringComparison.OrdinalIgnoreCase) ||
                            name.StartsWith("dspark/", StringComparison.OrdinalIgnoreCase);
                        if (mtpSection) result.HasMtp = true;
                        if (dflashSection) result.HasDflash2 = true;
                        if (dmtpSection) result.HasDmtp = true;
                        if (dsparkSection) result.HasDspark = true;
                        if (mtpSection || dflashSection || dmtpSection || dsparkSection ||
                            name.Equals("assistant", StringComparison.OrdinalIgnoreCase) ||
                            name.StartsWith("assistant/", StringComparison.OrdinalIgnoreCase))
                        {
                            result.HasDrafter = true;
                        }
                    }

                    long[] meta;
                    if (sections.TryGetValue("meta", out meta) && meta[1] > 0)
                    {
                        int limit = (int)Math.Min(meta[1], 65536L);
                        byte[] buffer = new byte[limit];
                        stream.Position = meta[0];
                        int n = 0;
                        while (n < limit)
                        {
                            int got = stream.Read(buffer, n, limit - n);
                            if (got <= 0) break;
                            n += got;
                        }
                        string text = Encoding.UTF8.GetString(buffer, 0, n);
                        Match name = Regex.Match(text,
                            "\"name\"\\s*:\\s*\"([^\"]+)\"");
                        if (name.Success)
                        {
                            result.Name = name.Groups[1].Value;
                        }
                        Match architecture = Regex.Match(text,
                            "\"general\\.architecture\"\\s*:\\s*\"([^\"]+)\"");
                        if (architecture.Success)
                        {
                            result.Architecture = architecture.Groups[1].Value;
                        }
                        // Drafters are not always separate sections. Use the
                        // pack's own metadata first; the architecture name alone
                        // must not turn every Gemma pack into a speculative one.
                        int drafterBlocks;
                        if (TryPositiveInt(text, "gemma4.assistant.block_count", out drafterBlocks))
                        {
                            result.HasDrafter = true;
                            result.DrafterBlockCount = drafterBlocks;
                        }
                        if (TryPositiveInt(text, "inkling2.dspark.block_count", out drafterBlocks))
                        {
                            result.HasDrafter = true;
                            result.HasDspark = true;
                            result.DrafterBlockCount = drafterBlocks;
                        }
                        if (TryPositiveInt(text, "inkling2.dflash2.block_count", out drafterBlocks))
                        {
                            result.HasDrafter = true;
                            result.HasDflash2 = true;
                            result.DrafterBlockCount = drafterBlocks;
                        }
                        if (TryPositiveInt(text, "qwen35.nextn_predict_layers", out drafterBlocks))
                        {
                            result.HasDrafter = true;
                            result.HasMtp = true;
                        }
                        if (result.Architecture.Length > 0)
                        {
                            Match context = Regex.Match(text,
                                "\"" + Regex.Escape(result.Architecture) +
                                "\\.context_length\"\\s*:\\s*(\\d+)",
                                RegexOptions.IgnoreCase);
                            long value;
                            if (context.Success && long.TryParse(context.Groups[1].Value,
                                    NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
                            {
                                result.ContextLength = value;
                            }
                        }
                        if (result.ContextLength <= 0 &&
                            string.Equals((result.Architecture ?? "").Trim(),
                                "hy4flash", StringComparison.OrdinalIgnoreCase))
                        {
                            // Hy4's published metadata uses the model key
                            // hy_v4_flash, not the runtime architecture string.
                            Match context = Regex.Match(text,
                                "\"hy_v4_flash\\.context_length\"\\s*:\\s*(\\d+)",
                                RegexOptions.IgnoreCase);
                            long value;
                            if (context.Success && long.TryParse(context.Groups[1].Value,
                                    NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
                            {
                                result.ContextLength = value;
                            }
                        }
                        if (result.ContextLength <= 0)
                        {
                            Match context = Regex.Match(text, "\"context_length\"\\s*:\\s*(\\d+)");
                            long value;
                            if (context.Success && long.TryParse(context.Groups[1].Value,
                                    NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
                            {
                                result.ContextLength = value;
                            }
                        }
                        ReadAttentionLayout(text, result);
                        result.ExpertFormat = FindExpertFormat(stream, meta[0], meta[1]);
                    }
                }
            }
            catch
            {
                result.Valid = false;
            }
            if (string.IsNullOrWhiteSpace(result.ExpertFormat))
            {
                // A pack name is a secondary signal only when the header has
                // no checkpoint metadata (older packs and test fixtures).
                string fileName = Path.GetFileName(path ?? "");
                if (fileName.IndexOf("MXFP8", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    result.ExpertFormat = "mxfp8";
                }
                else if (fileName.IndexOf("NVFP4", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    result.ExpertFormat = "nvfp4";
                }
            }
            return result;
        }

        private static bool TryPositiveInt(string text, string key, out int value)
        {
            value = 0;
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(key)) return false;
            Match match = Regex.Match(text,
                "\"" + Regex.Escape(key) + "\"\\s*:\\s*(\\d+)",
                RegexOptions.IgnoreCase);
            return match.Success &&
                int.TryParse(match.Groups[1].Value, NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out value) && value > 0;
        }

        /// <summary>
        /// Hybrid packs keep KV only on their full-attention layers; the
        /// recurrent layers hold a fixed state instead. The published KV
        /// coefficients are per cell, so the resident estimate must multiply
        /// them by that layer count rather than assume the whole block stack.
        /// </summary>
        private static void ReadAttentionLayout(string text, BasaltModelInfo result)
        {
            if (result == null || string.IsNullOrWhiteSpace(result.Architecture)) return;
            string architecture = Regex.Escape(result.Architecture);
            Match blocks = Regex.Match(text,
                "\"" + architecture + "\\.block_count\"\\s*:\\s*(\\d+)",
                RegexOptions.IgnoreCase);
            int blockCount;
            if (blocks.Success && int.TryParse(blocks.Groups[1].Value, NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out blockCount) && blockCount > 0)
            {
                result.BlockCount = blockCount;
            }

            Match recurrent = Regex.Match(text,
                "\"" + architecture + "\\.attention\\.recurrent_layers\"\\s*:\\s*\\[([^\\]]*)\\]",
                RegexOptions.IgnoreCase);
            if (recurrent.Success)
            {
                MatchCollection values = Regex.Matches(recurrent.Groups[1].Value,
                    "true|false", RegexOptions.IgnoreCase);
                int attentionLayers = 0;
                foreach (Match value in values)
                {
                    if (string.Equals(value.Value, "false", StringComparison.OrdinalIgnoreCase))
                    {
                        attentionLayers++;
                    }
                }
                if (attentionLayers > 0)
                {
                    result.KvAttentionLayers = attentionLayers;
                    if (result.BlockCount <= 0) result.BlockCount = values.Count;
                    return;
                }
            }

            Match interval = Regex.Match(text,
                "\"" + architecture + "\\.full_attention_interval\"\\s*:\\s*(\\d+)",
                RegexOptions.IgnoreCase);
            int every;
            if (result.BlockCount > 0 && interval.Success &&
                int.TryParse(interval.Groups[1].Value, NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out every) && every > 0)
            {
                result.KvAttentionLayers = (result.BlockCount + every - 1) / every;
            }
        }

        private static string FindExpertFormat(Stream stream, long offset, long size)
        {
            if (stream == null || size <= 0)
            {
                return "";
            }
            const int ChunkBytes = 262144;
            const int OverlapBytes = 512;
            string carry = "";
            long remaining = size;
            long position = offset;
            try
            {
                while (remaining > 0)
                {
                    int request = (int)Math.Min(ChunkBytes, remaining);
                    byte[] buffer = new byte[request];
                    stream.Position = position;
                    int read = 0;
                    while (read < request)
                    {
                        int got = stream.Read(buffer, read, request - read);
                        if (got <= 0) break;
                        read += got;
                    }
                    if (read <= 0)
                    {
                        break;
                    }
                    string text = carry + Encoding.UTF8.GetString(buffer, 0, read);
                    Match match = Regex.Match(text,
                        "\"experts\"\\s*:\\s*\\{\\s*\"format\"\\s*:\\s*\"([^\"]+)\"",
                        RegexOptions.IgnoreCase | RegexOptions.Singleline);
                    if (match.Success)
                    {
                        return match.Groups[1].Value.Trim().ToLowerInvariant();
                    }
                    int keep = Math.Min(OverlapBytes, text.Length);
                    carry = keep > 0 ? text.Substring(text.Length - keep) : "";
                    position += read;
                    remaining -= read;
                }
            }
            catch
            {
            }
            return "";
        }

        internal static bool HasMxfp8Experts(BasaltModelInfo info)
        {
            if (info == null || !info.Valid)
            {
                return false;
            }
            return string.Equals((info.ExpertFormat ?? "").Trim(), "mxfp8",
                StringComparison.OrdinalIgnoreCase);
        }

        internal static bool SupportsPeerMode(BasaltModelInfo info)
        {
            if (info == null || !info.Valid || HasMxfp8Experts(info))
            {
                return false;
            }
            switch ((info.Architecture ?? "").Trim().ToLowerInvariant())
            {
                case "qwen4exp":
                case "deepseek41":
                case "qwen35":
                case "hy4flash":
                case "inkling2":
                case "ernie55":
                case "glm5next":
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// The KV format each shipped dialect accepts. Unknown architectures
        /// get null so the launcher leaves the config's value alone instead of
        /// guessing and making the engine refuse the start.
        /// </summary>
        internal static string DefaultKv(BasaltModelInfo info)
        {
            if (info == null || !info.Valid) return null;
            string architecture = (info.Architecture ?? "").Trim().ToLowerInvariant();
            if (architecture == "qwen4exp")
            {
                // Qwen4 is measured at int8; Qwen3.8 Flash-Next keeps the
                // engine's fp16 default and trades VRAM for precision.
                if (IsFlashNext(info)) return "fp16";
                // Basalt-Ada's hybrid k8v4 paged KV is what lets a 35B-A3B
                // expert pack run on an 8-16 GB Ada card: the cache pages
                // through system RAM instead of evicting the experts. Above
                // that the resident int8 layout is faster.
                long vram = GpuInfo.PrimaryVramMib();
                if (vram > 0 && vram < 16384) return "k8v4";
                return "int8";
            }
            if (architecture == "deepseek41") return "fp8";      // DeepSeek refuses int8/fp16 defaults
            if (architecture == "qwen35" || architecture == "qwen35moe") return "fp16";
            if (architecture == "hy4flash") return "fp16";
            if (architecture == "inkling2") return "fp16";
            if (architecture == "ernie55") return "fp8";
            if (architecture == "gemma4") return "fp16";
            return null;
        }

        internal static bool SupportsKv(BasaltModelInfo info, string kv)
        {
            if (info == null || !info.Valid || string.IsNullOrWhiteSpace(kv)) return true;
            string architecture = (info.Architecture ?? "").Trim().ToLowerInvariant();
            switch (architecture)
            {
                case "qwen4exp":
                    return IsOne(kv, "fp16", "int8", "nvfp4", "q4_0", "k8v4", "k8v5");
                case "deepseek41":
                    return IsOne(kv, "fp8", "fp16");
                case "qwen35":
                case "qwen35moe":
                    return IsOne(kv, "fp16", "int8", "nvfp4", "k8v5");
                case "hy4flash":
                    return IsOne(kv, "fp16", "fp8");
                case "inkling2":
                    return IsOne(kv, "fp16", "fp8", "int8", "nvfp4");
                case "ernie55":
                    return IsOne(kv, "fp8", "fp16");
                case "gemma4":
                    return IsOne(kv, "fp16", "fp8");
                case "glm5next":
                    return IsOne(kv, "fp16");
                default:
                    return true;
            }
        }

        internal static string[] SupportedKvValues(BasaltModelInfo info)
        {
            if (info == null || !info.Valid)
            {
                return new[] { "int8", "fp16", "fp8", "nvfp4", "q4_0", "k8v4", "k8v5" };
            }
            switch ((info.Architecture ?? "").Trim().ToLowerInvariant())
            {
                case "qwen4exp":
                    return new[] { "fp16", "int8", "nvfp4", "q4_0", "k8v4", "k8v5" };
                case "deepseek41":
                    return new[] { "fp8", "fp16" };
                case "qwen35":
                case "qwen35moe":
                    return new[] { "fp16", "int8", "nvfp4", "k8v5" };
                case "hy4flash":
                    return new[] { "fp16", "fp8" };
                case "inkling2":
                    return new[] { "fp16", "fp8", "int8", "nvfp4" };
                case "ernie55":
                    return new[] { "fp8", "fp16" };
                case "gemma4":
                    return new[] { "fp16", "fp8" };
                case "glm5next":
                    return new[] { "fp16" };
                default:
                    return new[] { "int8", "fp16", "fp8", "nvfp4", "q4_0", "k8v4", "k8v5" };
            }
        }

        internal static bool IsPackedKv(string kv)
        {
            return IsOne(kv, "nvfp4", "q4_0", "k8v4", "k8v5");
        }

        internal static bool IsFlashNext(BasaltModelInfo info)
        {
            if (info == null || !info.Valid) return false;
            // Use the pack's own identity. A parent folder named Flash-Next
            // must not change the dialect of an unrelated Qwen4 model.
            string text = (info.Name ?? "") + " " +
                Path.GetFileName(info.Path ?? "");
            return text.IndexOf("flash-next", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("flash next", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("qwen3.8-fn", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("qwen38-fn", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        internal static bool IsOneSlot(BasaltModelInfo info)
        {
            if (info == null || !info.Valid) return false;
            string architecture = (info.Architecture ?? "").Trim().ToLowerInvariant();
            return architecture == "glm5next" || architecture == "ernie55";
        }

        internal static int MaxRunning(BasaltModelInfo info)
        {
            return IsOneSlot(info) ? 1 : 64;
        }

        internal static int DefaultSpec(BasaltModelInfo info)
        {
            if (info == null || !info.Valid || !info.HasDrafter) return 0;
            switch ((info.Architecture ?? "").Trim().ToLowerInvariant())
            {
                case "qwen4exp":
                    return 8;
                case "deepseek41":
                    return 6;
                case "qwen35":
                    return 16;
                case "qwen35moe":
                    return 8;
                case "hy4flash":
                    return 8;
                case "inkling2":
                    return info.DrafterBlockCount > 0 ? info.DrafterBlockCount : 16;
                case "ernie55":
                    return 8;
                case "gemma4":
                    return info.DrafterBlockCount > 0 ? info.DrafterBlockCount : 7;
                default:
                    return 0;
            }
        }

        // The verification window the engine actually uses for this model.
        // Spec < 0 means "follow the engine": the config carries no explicit
        // spec key, so the engine's own default decides. Guidance must quote
        // this number, never treat -1 as "off" (0/1 = off).
        internal static int EffectiveSpec(BasaltModelInfo info, int spec)
        {
            if (spec >= 0) return spec;
            return info != null && info.Valid && info.HasDrafter
                ? DefaultSpec(info) : 0;
        }

        internal static int DefaultSuffix(BasaltModelInfo info)
        {
            if (info == null || !info.Valid || !info.HasDrafter) return 0;
            return SupportsSuffixDraft(info) ? 3 : 0;
        }

        internal static int MaxSpec(BasaltModelInfo info)
        {
            if (info == null || !info.Valid || !info.HasDrafter) return 0;
            switch ((info.Architecture ?? "").Trim().ToLowerInvariant())
            {
                case "qwen35":
                case "qwen4exp":
                case "qwen35moe":
                    return 16;
                case "deepseek41":
                case "hy4flash":
                case "ernie55":
                case "glm5next":
                    return Math.Max(8, info.DrafterBlockCount);
                case "inkling2":
                    return Math.Max(16, info.DrafterBlockCount);
                case "gemma4":
                    return Math.Max(8, info.DrafterBlockCount);
                default:
                    return 8;
            }
        }

        internal static int DefaultVramReserve(BasaltModelInfo info)
        {
            if (info == null || !info.Valid) return 1024;
            if (IsFlashNext(info)) return 700;
            string architecture = (info.Architecture ?? "").Trim().ToLowerInvariant();
            if (architecture == "hy4flash") return 1536;
            if (architecture == "gemma4" || architecture == "inkling2") return 1024;
            return 1024;
        }

        internal static int DefaultRamReserve(BasaltModelInfo info)
        {
            if (info == null || !info.Valid) return 2048;
            string architecture = (info.Architecture ?? "").Trim().ToLowerInvariant();
            // ERNIE 5.5's shipped 16–32 GB-card profile reserves 24 GiB of
            // host RAM; leaving the generic 2 GiB lets the expert tier claim
            // memory the OS and guard need.
            if (architecture == "ernie55") return 24576;
            return 2048;
        }

        internal static int MinKvResident(BasaltModelInfo info)
        {
            if (info == null || !info.Valid) return 0;
            return string.Equals((info.Architecture ?? "").Trim(), "qwen4exp",
                StringComparison.OrdinalIgnoreCase) ? 20480 : 0;
        }

        internal static bool SupportsPrefill(BasaltModelInfo info)
        {
            if (info == null || !info.Valid) return false;
            // The 0.7.2 dialect only accepts the prefill chunking flags on the
            // qwen4exp family (Qwen4 and Flash-Next). Other families reject
            // --prefill and --prefill-cpu-share even when they have experts.
            return string.Equals((info.Architecture ?? "").Trim(),
                "qwen4exp", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool SupportsPrefillCpuShare(BasaltModelInfo info)
        {
            return SupportsPrefill(info);
        }

        internal static bool IsKnownArchitecture(BasaltModelInfo info)
        {
            if (info == null || !info.Valid) return false;
            switch ((info.Architecture ?? "").Trim().ToLowerInvariant())
            {
                case "qwen4exp":
                case "deepseek41":
                case "qwen35":
                case "qwen35moe":
                case "hy4flash":
                case "inkling2":
                case "ernie55":
                case "gemma4":
                case "glm5next":
                    return true;
                default:
                    return false;
            }
        }

        internal static bool SupportsKvResident(BasaltModelInfo info)
        {
            if (info == null || !info.Valid) return false;
            string architecture = (info.Architecture ?? "").Trim().ToLowerInvariant();
            return architecture == "qwen4exp" || architecture == "qwen35" ||
                architecture == "qwen35moe";
        }

        internal static bool CanUseKvResident(BasaltModelInfo info, string kv)
        {
            if (!SupportsKvResident(info)) return false;
            // k8v4 / k8v5 are the paged layouts the engine streams with
            // --kv-resident; the other packed layouts (nvfp4, q4_0) do not.
            if (IsPackedKv(kv) &&
                !IsOne(kv, "k8v4", "k8v5"))
            {
                return false;
            }
            string architecture = (info.Architecture ?? "").Trim().ToLowerInvariant();
            if (architecture == "qwen35" || architecture == "qwen35moe")
            {
                // Qwen3.8-27B and Qwen3.6-35B-A3B: fp16 and int8 can stay
                // resident on one card. nvfp4 and k8v5 run on one card but
                // not with --kv-resident.
                return string.IsNullOrWhiteSpace(kv) ||
                    string.Equals(kv.Trim(), "fp16", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(kv.Trim(), "int8", StringComparison.OrdinalIgnoreCase);
            }
            return true;
        }

        internal static bool SupportsSuffixDraft(BasaltModelInfo info)
        {
            if (info == null || !info.Valid) return false;
            // Prompt lookup rides the MTP drafter. The engine accepts it on
            // Qwen4 too (the docs' Flash-Next/27B table is stale).
            return info.HasDrafter && info.HasMtp;
        }

        internal static bool HasDrafter(BasaltModelInfo info, string drafter)
        {
            if (info == null || !info.Valid || string.IsNullOrWhiteSpace(drafter))
                return false;
            if (string.Equals(drafter, "dflash2", StringComparison.OrdinalIgnoreCase))
                return info.HasDflash2;
            if (string.Equals(drafter, "mtp", StringComparison.OrdinalIgnoreCase))
                return info.HasMtp;
            if (string.Equals(drafter, "dmtp", StringComparison.OrdinalIgnoreCase))
                return info.HasDmtp;
            return false;
        }

        internal static bool SupportsDrafterChoice(BasaltModelInfo info)
        {
            // MTP drafter plus a block drafter (DFlash2 or its DMTP wrapper).
            // A pack with a single drafter keeps the engine's own choice.
            return info != null && info.Valid && info.HasMtp &&
                (info.HasDflash2 || info.HasDmtp);
        }

        internal static bool SupportsDraftExperts(BasaltModelInfo info)
        {
            if (info == null || !info.Valid || !info.HasDrafter) return false;
            string architecture = (info.Architecture ?? "").Trim().ToLowerInvariant();
            return architecture == "deepseek41" || architecture == "ernie55";
        }

        internal static int DefaultDraftExperts(BasaltModelInfo info)
        {
            if (info == null || !info.Valid) return 0;
            return string.Equals((info.Architecture ?? "").Trim(), "deepseek41",
                StringComparison.OrdinalIgnoreCase) ? 32 : 0;
        }

        internal static bool SupportsMtpMaxT(BasaltModelInfo info)
        {
            // mtp-max-t is the Qwen4/Flash-Next MTP contract. Decide from the
            // architecture and the pack's MTP section, never the file name:
            // a renamed Qwen4 pack must keep the flag, a dense pack must not
            // receive it.
            return info != null && info.Valid && info.HasMtp &&
                string.Equals((info.Architecture ?? "").Trim(), "qwen4exp",
                    StringComparison.OrdinalIgnoreCase);
        }

        internal static bool SupportsMtpWindow(BasaltModelInfo info)
        {
            if (info == null || !info.Valid || !info.HasMtp) return false;
            string architecture = (info.Architecture ?? "").Trim().ToLowerInvariant();
            return architecture == "qwen4exp" || IsFlashNext(info);
        }

        internal static bool SupportsPleIo(BasaltModelInfo info)
        {
            if (info == null || !info.Valid) return false;
            string architecture = (info.Architecture ?? "").Trim().ToLowerInvariant();
            return architecture == "qwen4exp" || architecture == "deepseek41" ||
                architecture == "hy4flash";
        }

        internal static bool SupportsPleInflight(BasaltModelInfo info)
        {
            // ple-inflight only reads the n-gram table's direct-SSD path and
            // is currently measured on Qwen4. Other PLE models keep the
            // engine default instead of writing a flag their path ignores.
            return info != null && info.Valid &&
                string.Equals((info.Architecture ?? "").Trim(), "qwen4exp",
                    StringComparison.OrdinalIgnoreCase);
        }

        internal static bool SupportsExpertCache(BasaltModelInfo info)
        {
            if (info == null || !info.Valid || !info.HasExperts) return false;
            string architecture = (info.Architecture ?? "").Trim().ToLowerInvariant();
            // DeepSeek and Inkling expose the same shared expert tier and
            // honour --expert-cache; the other MoE packs place experts
            // automatically and must not inherit this flag.
            return architecture == "qwen4exp" || architecture == "deepseek41" ||
                architecture == "inkling2" || IsFlashNext(info);
        }

        internal static bool SupportsExpertResidency(BasaltModelInfo info)
        {
            if (info == null || !info.Valid || !info.HasExperts) return false;
            // Only the qwen4exp dialect (Qwen4 and Flash-Next) accepts the
            // resident/mmap/adapt family. expert-cache support is a different
            // capability and must not be used to expose these controls.
            return string.Equals((info.Architecture ?? "").Trim(),
                "qwen4exp", StringComparison.OrdinalIgnoreCase);
        }

        internal static long ClampContext(BasaltModelInfo info, long requested)
        {
            long value = requested;
            if (info != null && info.Valid && info.ContextLength > 0 &&
                value > info.ContextLength)
            {
                value = info.ContextLength;
            }
            // The presets are sized for 24 GB+ cards. Writing 128K into an
            // 8 GB Ada machine pushes the expert tier to the SSD, so the
            // generated config is clamped to what the card can hold.
            long cap = GpuInfo.ContextCapMib();
            if (cap > 0 && value > cap)
            {
                value = cap;
            }
            return value;
        }

        internal static string DescribeArchitecture(BasaltModelInfo info)
        {
            if (info == null || !info.Valid) return "未知";
            return string.IsNullOrWhiteSpace(info.Architecture) ? "未知" : info.Architecture;
        }

        private static bool IsOne(string value, params string[] candidates)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            foreach (string candidate in candidates)
            {
                if (string.Equals(value.Trim(), candidate, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }
    }

    /// <summary>
    /// One model file can be configured under several aliases, each with its
    /// own cache and tuning. Loading, saving and launching must therefore use
    /// the same (path, alias) identity instead of the first path match.
    /// </summary>
    internal static class ModelIdentity
    {
        internal static string FullPath(string root, string configured)
        {
            if (string.IsNullOrWhiteSpace(configured)) return "";
            string text = configured.Trim().Replace('/', '\\');
            try
            {
                return Path.GetFullPath(Path.IsPathRooted(text) || string.IsNullOrWhiteSpace(root)
                    ? text
                    : Path.Combine(root, text));
            }
            catch
            {
                return text;
            }
        }

        internal static string AliasOf(Dictionary<string, object> entry, string root)
        {
            if (entry == null) return "";
            object alias;
            if (entry.TryGetValue("alias", out alias))
            {
                string text = Convert.ToString(alias).Trim();
                if (text.Length > 0) return text;
            }
            object model;
            if (!entry.TryGetValue("model", out model)) return "";
            return Path.GetFileNameWithoutExtension(FullPath(root, Convert.ToString(model)));
        }

        internal static bool MatchesAlias(Dictionary<string, object> entry, string root,
            string alias)
        {
            if (string.IsNullOrWhiteSpace(alias)) return true;
            return string.Equals(AliasOf(entry, root), alias.Trim(),
                StringComparison.OrdinalIgnoreCase);
        }

        internal static Dictionary<string, object> Find(IList models, string root,
            string modelPath, string alias)
        {
            if (models == null || models.Count == 0) return null;
            string target = FullPath(root, modelPath);
            var candidates = new List<Dictionary<string, object>>();
            foreach (object item in models)
            {
                var entry = item as Dictionary<string, object>;
                if (entry == null) continue;
                if (string.IsNullOrWhiteSpace(target))
                {
                    candidates.Add(entry);
                    continue;
                }
                object model;
                if (!entry.TryGetValue("model", out model)) continue;
                if (string.Equals(FullPath(root, Convert.ToString(model)), target,
                        StringComparison.OrdinalIgnoreCase))
                {
                    candidates.Add(entry);
                }
            }
            if (candidates.Count == 0) return null;
            if (!string.IsNullOrWhiteSpace(alias))
            {
                foreach (Dictionary<string, object> candidate in candidates)
                {
                    if (MatchesAlias(candidate, root, alias)) return candidate;
                }
                // A requested alias that none of the entries carries must not
                // silently resolve to a different alias of the same file.
                return null;
            }
            return candidates[0];
        }
    }
}
