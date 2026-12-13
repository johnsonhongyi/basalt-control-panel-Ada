using System;
using System.Collections.Generic;
using System.Globalization;

namespace BasaltLauncher
{
    /// <summary>
    /// Turns the speculative-decoding state (drafter choice, MTP draft cap,
    /// MTP attention window, draft experts, KV residency) into concrete,
    /// per-option guidance for the advanced tuning dialog. The numbers come
    /// from the engine's own documentation: single-card RTX 5090 benchmarks
    /// (conversation 313/392/445, structured output 313/529/1080, prose
    /// 313/346/369 tok/s for drafter off/MTP/DFlash2) and the draft KV cost
    /// of roughly 1.2 kB per token for the int8 MTP cache.
    /// </summary>
    internal static class DraftingAdvisor
    {
        // Draft KV bytes per context cell for the int8 MTP cache (docs:
        // ~1.2 kB/cell, 1M tokens ~= 1.16 GiB).
        private const long DraftKbPerCell = 1229;

        public static string DrafterRowDetail(string current)
        {
            switch (Normalize(current))
            {
                case "dflash2":
                    return UiLanguage.T("单卡更快；结构化输出约 2 倍",
                        "Faster on 1 card; ~2x structured output");
                case "mtp":
                    return UiLanguage.T("多卡默认；单卡可试 DFlash2",
                        "Multi-card default; try DFlash2 on 1 card");
                case "dmtp":
                    return UiLanguage.T("DMTP 包装；单卡可试 DFlash2",
                        "DMTP wrapper; try DFlash2 on 1 card");
                default:
                    return UiLanguage.T("引擎自动：单卡 DFlash2，多卡 MTP",
                        "Engine auto: DFlash2 on 1 card, MTP on many");
            }
        }

        public static string[] DrafterOptionDetails(bool hasDflash2, bool hasMtp,
            bool hasDmtp, string current)
        {
            var details = new List<string>();
            details.Add(UiLanguage.T("单卡 DFlash2，多卡 MTP；引擎自动选择",
                "DFlash2 on 1 card, MTP on many; the engine decides"));
            if (hasDflash2)
            {
                details.Add(string.Equals(Normalize(current), "dflash2",
                    StringComparison.Ordinal)
                    ? UiLanguage.T("当前选择；单卡/结构化负载最快",
                        "Current pick; fastest on 1 card and structured work")
                    : UiLanguage.T("单卡首选；结构化输出约 2 倍于 MTP",
                        "Best on 1 card; ~2x MTP on structured output"));
            }
            if (hasMtp)
            {
                details.Add(string.Equals(Normalize(current), "mtp",
                    StringComparison.Ordinal)
                    ? UiLanguage.T("当前选择；MTP 逐 token 草稿",
                        "Current pick; MTP drafts token by token")
                    : UiLanguage.T("MTP 草稿；多卡默认，单卡慢于 DFlash2",
                        "MTP drafting; multi-card default, slower on 1 card"));
            }
            if (hasDmtp)
            {
                details.Add(string.Equals(Normalize(current), "dmtp",
                    StringComparison.Ordinal)
                    ? UiLanguage.T("当前选择；DMTP 是 MTP 的包装实现",
                        "Current pick; DMTP wraps the MTP drafter")
                    : UiLanguage.T("MTP 包装；与 MTP 同速，除非另有理由",
                        "MTP wrapper; same speed as MTP unless you need it"));
            }
            return details.ToArray();
        }

        public static string MtpMaxTDetail(int current, int spec)
        {
            if (current <= 0)
            {
                return spec > 0
                    ? string.Format(CultureInfo.InvariantCulture,
                        "跟随 spec={0}；更短草稿更省显存", spec)
                    : UiLanguage.T("跟随 spec；spec 未开时不生效",
                        "Follows spec; inert while spec is off");
            }
            return string.Format(CultureInfo.InvariantCulture,
                "固定 {0} 步草稿，不随 spec 变化", current);
        }

        public static string[] MtpMaxTOptionDetails(int spec)
        {
            return new string[]
            {
                spec > 0
                    ? string.Format(CultureInfo.InvariantCulture,
                        "跟随 spec={0}，推荐", spec)
                    : UiLanguage.T("跟随 spec；spec 未开时不生效",
                        "Follows spec; inert while spec is off"),
                UiLanguage.T("固定 4 步；草稿更短更省显存",
                    "Fixed 4 steps; shorter drafts save memory"),
                UiLanguage.T("固定 8 步；与默认 spec 相当",
                    "Fixed 8 steps; matches the default spec"),
                UiLanguage.T("固定 12 步；草稿更长更激进",
                    "Fixed 12 steps; longer, more aggressive drafts"),
                UiLanguage.T("固定 16 步；上限，验证开销最大",
                    "Fixed 16 steps; the ceiling, highest verify cost")
            };
        }

        public static string MtpWindowDetail(int window, int context, int kvResident,
            bool kvResidentAuto, bool dflashChosen)
        {
            // With DFlash2 drafting, the MTP attention window is inert: it
            // only limits how far back the MTP drafter attends.
            if (dflashChosen)
            {
                return UiLanguage.T("仅 MTP 草稿时生效；DFlash2 下不生效",
                    "Applies to MTP drafting only; inert under DFlash2");
            }
            if (window <= 0)
            {
                return kvResident > 0
                    ? string.Format(CultureInfo.InvariantCulture,
                        "0 = 全部；草稿 KV 最省，驻留仅 {0}",
                        TokenLabel(kvResident))
                    : "0 = " + UiLanguage.T("全部（最省草稿显存）",
                        "all (cheapest draft memory)");
            }
            if (kvResident > 0 && window <= kvResident)
            {
                return string.Format(CultureInfo.InvariantCulture,
                    "窗口 {0} ≤ 驻留 {1}；草稿 KV 可驻留",
                    TokenLabel(window), TokenLabel(kvResident));
            }
            if (window > 0 && context > 0 && window >= context)
            {
                return string.Format(CultureInfo.InvariantCulture,
                    "≈ 全部（上下文 {0}）", TokenLabel(context));
            }
            // The window outruns the resident set: the draft KV beyond it
            // falls back to GPU/host memory, so name the residency too.
            if (kvResident > 0)
            {
                return string.Format(CultureInfo.InvariantCulture,
                    "窗口 {0} 超出驻留 {1}；草稿 KV ≈ {2}",
                    TokenLabel(window), TokenLabel(kvResident),
                    DraftGiB(window));
            }
            return string.Format(CultureInfo.InvariantCulture,
                "≈ {0} tokens；草稿 KV ≈ {1}",
                TokenLabel(window), DraftGiB(window));
        }

        // One detail per entry of the MtpWindowBase ladder: 0, 16K, 32K, 64K,
        // 128K, 256K, 512K, 1M.
        public static string[] MtpWindowOptionDetails(int context, int kvResident,
            bool kvResidentAuto)
        {
            return new string[]
            {
                UiLanguage.T("全部 token；草稿 KV 最省",
                    "Every token; cheapest draft KV"),
                UiLanguage.T("小窗口；草稿 KV 最省，长文命中率低",
                    "Small window; cheapest draft KV, fewer long-text hits"),
                kvResidentAuto && kvResident > 0 && 32768 <= kvResident
                    ? string.Format(CultureInfo.InvariantCulture,
                        "默认；窗口 ≤ 驻留 {0}，草稿 KV 可驻留",
                        "Default; fits inside resident " + TokenLabel(kvResident))
                    : UiLanguage.T("默认；长文命中率与显存折中",
                        "Default; balances long-text hits and memory"),
                string.Format(CultureInfo.InvariantCulture,
                    "中等窗口；草稿 KV ≈ {0}", DraftGiB(65536)),
                string.Format(CultureInfo.InvariantCulture,
                    "较大窗口；草稿 KV ≈ {0}", DraftGiB(131072)),
                context > 0 && 262144 >= context
                    ? string.Format(CultureInfo.InvariantCulture,
                        "≈ 全上下文（{0}）", TokenLabel(context))
                    : string.Format(CultureInfo.InvariantCulture,
                        "较大窗口；草稿 KV ≈ {0}", DraftGiB(262144)),
                string.Format(CultureInfo.InvariantCulture,
                    "较大窗口；草稿 KV ≈ {0}", DraftGiB(524288)),
                string.Format(CultureInfo.InvariantCulture,
                    "≈ 1M；草稿 KV ≈ {0}", DraftGiB(1048576))
            };
        }

        public static string DraftExpertsDetail(int current, int defaultExperts)
        {
            if (current <= 0)
            {
                return UiLanguage.T("全部专家参与草稿；显存占用最高",
                    "All experts draft; highest VRAM use");
            }
            if (current == defaultExperts)
            {
                return string.Format(CultureInfo.InvariantCulture,
                    "默认 {0} 个专家参与草稿", current);
            }
            return string.Format(CultureInfo.InvariantCulture,
                "{0} 个专家参与草稿；越少越省显存", current);
        }

        public static string[] DraftExpertsOptionDetails(int[] values,
            int defaultExperts)
        {
            var details = new List<string>();
            foreach (int value in values)
            {
                if (value <= 0)
                {
                    details.Add(UiLanguage.T("全部 128 个专家；显存最高",
                        "All 128 experts; highest VRAM"));
                }
                else if (value == defaultExperts)
                {
                    details.Add(string.Format(CultureInfo.InvariantCulture,
                        "默认 {0} 个专家", value));
                }
                else
                {
                    details.Add(string.Format(CultureInfo.InvariantCulture,
                        "{0} 个专家；{1}", value,
                        value < defaultExperts
                            ? UiLanguage.T("比默认省显存", "less VRAM than default")
                            : UiLanguage.T("比默认更耗显存", "more VRAM than default")));
                }
            }
            return details.ToArray();
        }

        public static string SpecTip(string drafter, int mtpMaxT, int mtpWindow,
            int spec, int kvResident, bool kvResidentAuto, int context)
        {
            bool mtpChosen = string.Equals(Normalize(drafter), "mtp",
                StringComparison.Ordinal);
            bool dflashChosen = string.Equals(Normalize(drafter), "dflash2",
                StringComparison.Ordinal);
            // A plain MTP drafter on 1 card is the slow default; the tip
            // always names the concrete alternative (structured output
            // roughly doubles), so the page never stays silent on a setup
            // that still has headroom.
            if (mtpChosen && spec > 0)
            {
                return UiLanguage.T(
                    "单卡 MTP 偏慢；改 DFlash2 结构化输出约 2 倍",
                    "MTP is the slower pick on 1 card; DFlash2 roughly " +
                    "doubles structured output");
            }
            // Spec is genuinely off (explicit 0/1): the MTP knobs below are
            // inert until drafting is switched back on.
            if (spec <= 0 && (mtpMaxT > 0 || mtpWindow > 0))
            {
                return UiLanguage.T("spec 未开启；先开启投机解码再调草稿参数",
                    "Spec is off; enable speculative decoding first");
            }
            // DFlash2 is the faster single-card drafter. The MTP attention
            // window only applies while MTP drafts, so at 32K (the engine
            // default) or any larger window there is nothing to gain.
            if (dflashChosen && spec > 0 && mtpWindow >= 32768)
            {
                return UiLanguage.T(
                    "DFlash2 已是最快草稿；MTP 窗口 32K 为默认，仅切回 MTP 时生效",
                    "DFlash2 is already the fastest drafter; the 32K MTP " +
                    "window is the default and only applies to MTP");
            }
            if (mtpChosen && kvResident > 0 && mtpWindow > 0 &&
                mtpWindow > kvResident)
            {
                return string.Format(CultureInfo.InvariantCulture,
                    "窗口大于驻留 {0}；草稿 KV 将回落显存",
                    TokenLabel(kvResident));
            }
            if (mtpChosen && mtpMaxT > 0 && spec > 0 && mtpMaxT > spec)
            {
                return string.Format(CultureInfo.InvariantCulture,
                    "草稿上限 {0} 高于 spec={1}；验证开销增大",
                    mtpMaxT, spec);
            }
            return string.Empty;
        }

        private static string Normalize(string drafter)
        {
            return (drafter ?? "").Trim().ToLowerInvariant();
        }

        private static string DraftGiB(int tokens)
        {
            long kib = (long)Math.Max(0, tokens) * DraftKbPerCell / 1024;
            return (kib / 1024.0 / 1024.0).ToString("0.0#",
                CultureInfo.InvariantCulture) + " GiB";
        }

        private static string TokenLabel(int tokens)
        {
            if (tokens <= 0) return UiLanguage.T("关闭", "Off");
            if (tokens >= 1048576) return "1M";
            if (tokens % 1024 != 0)
                return tokens.ToString(CultureInfo.InvariantCulture);
            return (tokens / 1024) + "K";
        }
    }
}