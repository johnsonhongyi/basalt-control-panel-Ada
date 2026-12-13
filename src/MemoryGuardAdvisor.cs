using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace BasaltLauncher
{
    /// <summary>
    /// Turns the engine's RAM guard figures into concrete advice.
    ///
    /// The user's complaint: a 2048 MiB reserve is a SOFT floor meant to be
    /// borrowed from in spikes ("the reserve exists so the model can keep
    /// running through a tight period"), but the engine treats a running
    /// request as an error the moment free RAM drops below it ("RAM low
    /// (2061 MiB free < 2048 MiB guard): request stopped"). Long model
    /// uptime is the first priority, so every recommendation below aims at
    /// buying headroom (trim, disk tier, reserve tuning) BEFORE the guard
    /// fires, and the guard's own recovery (park to disk, 30 s wait) after.
    ///
    /// Facts the advice is built on (docs/running.md "Memory floors",
    /// docs/configuration/index.md, serve/ code):
    /// - ram-reserve-mib 2048: the engine parks conversations to disk below
    ///   the guard; a running request stops only when RAM is critical
    ///   (under 1 GiB free, half the reserve when smaller, or below the
    ///   reserve under memory pressure). 0 turns the guard off.
    /// - conversation-cache-min-free-mib (default 2560) is taken as the
    ///   LARGER of it and the reserve: the real park threshold here is 2560.
    /// - conversation-cache-disk-mib 0 = off; with a budget, conversations
    ///   leave RAM for disk instead of being dropped.
    /// - POST /v1/trim gives RAM back without a reload (busy while a request
    ///   runs; the engine trims itself then).
    /// - Windows charges page-locked RAM to the commit charge; a near-zero
    ///   free commit means a larger page file lets the model load.
    /// </summary>
    internal static class MemoryGuardAdvisor
    {
        internal const int DefaultRamReserveMib = 2048;
        internal const int DefaultParkMinFreeMib = 2560;
        internal const int DiskTierFloorMib = 1024;   // disk tier floor = reserve + 1 GiB
        internal const int HardFloorMinimumMib = 1024;

        // ---- Defaults the memory-optimisation UI suggests -------------------
        // The advisor's own recommended values. Every control the UI offers
        // starts here, so a user who never edits anything lands on a working
        // configuration: a 4096 MiB disk tier is the floor the suggestion text
        // already names ("set 4096+").
        //
        // The resident cap recommendation is deliberately NOT a fixed number.
        // The user asked "16 GiB 是不是直接限制了模型内存上限？0 自动是不是更好？
        // 需要给出默认 0 会用多少内存的参考数据". The engine's own rule for the
        // automatic value is "free RAM above the safety floor, capped at the
        // experts the GPUs do not hold" (docs/configuration/index.md), i.e. it
        // depends on the machine, not on the model. AutoAutoCapGib therefore
        // derives the figure from the installed RAM and quotes it next to the
        // control, so the user sees what "自动" would actually use instead of
        // guessing. A hard 16 GiB cap on a 64 GiB machine leaves RAM idle; on
        // a 16 GiB machine it can be refused outright ("a value that would
        // leave less than the floor is refused with the largest safe value",
        // docs/running.md "Memory floors").
        internal const int RecommendedDiskTierMib = 4096;
        // The largest fixed cap the one-click button may fill in. Anything
        // larger is better left on 自动 (0): the engine already sizes the
        // resident tier from the free RAM above the reserve.
        internal const int MaxResidentBudgetGib = 32;
        // The minimum fixed cap when the machine is too small for the rule
        // above (under 16 GiB of RAM). The engine refuses a cap that would
        // leave less than its floor, so the floor value is never below 8.
        internal const int MinResidentBudgetGib = 8;

        /// <summary>
        /// The resident-cap figure the "一键优化" button fills in, derived from
        /// the machine rather than hard-coded: at least 8 GiB, at most half the
        /// installed RAM and never more than MaxResidentBudgetGib. On a 32 GiB
        /// machine that is 16 GiB, on 64 GiB 32 GiB, on a 16 GiB machine 8 GiB.
        /// </summary>
        internal static int RecommendedResidentBudgetGib()
        {
            long totalMib = TotalRamMib();
            if (totalMib <= 0)
            {
                // RAM could not be read: fall back to the documented ceiling
                // the advanced tab quotes, which is safe on every machine.
                return MaxResidentBudgetGib;
            }
            // Half in MiB, then floored to whole GiB: rounding the total to
            // GiB FIRST would shave a GiB off odd-sized machines (a 32767 MiB
            // box must still recommend 16, not 15).
            long half = totalMib / 2 / 1024;
            if (half < MinResidentBudgetGib) return MinResidentBudgetGib;
            return (int)Math.Min(half, MaxResidentBudgetGib);
        }

        /// <summary>
        /// What the engine actually holds resident when the cap is left on
        /// 自动 (0): "free RAM above the safety floor", i.e. total RAM minus
        /// the reserve, minus a further GiB of slack for the engine's own
        /// host buffers. Returns 0 when the figure cannot be derived, so the
        /// caller omits the reference instead of quoting a wrong number.
        /// </summary>
        internal static long AutoResidentEstimateMib(int ramReserveMib)
        {
            long total = TotalRamMib();
            if (total <= 0)
            {
                return 0;
            }
            long reserve = Math.Max(0, ramReserveMib);
            long estimate = total - reserve - 1024;
            return estimate < 0 ? 0 : estimate;
        }

        /// <summary>
        /// Formats a MiB figure the way the UI quotes memory elsewhere:
        /// whole GiB when it is a multiple of 1024, otherwise MiB.
        /// </summary>
        internal static string FormatMib(long mib)
        {
            if (mib <= 0)
            {
                return "0 MiB";
            }
            if (mib >= 1024 && mib % 1024 == 0)
            {
                return (mib / 1024) + " GiB";
            }
            return mib + " MiB";
        }

        /// <summary>
        /// The guard the engine actually holds: 0 when the reserve is 0 (the
        /// guard is off), otherwise the larger of the reserve and the
        /// conversation-cache-min-free-mib the config pins. A negative
        /// conversation-min-free-mib is "follow the engine", which leaves
        /// the reserve in charge.
        /// </summary>
        internal static int EffectiveGuard(int ramReserveMib, int conversationMinFreeMib)
        {
            if (ramReserveMib <= 0)
            {
                return 0;
            }
            return Math.Max(ramReserveMib,
                conversationMinFreeMib > 0 ? conversationMinFreeMib : 0);
        }

        /// <summary>
        /// The floor below which the engine stops a running request: under
        /// 1 GiB free, or half the reserve when the reserve is smaller.
        /// Between this floor and the guard the request keeps running while
        /// the engine parks conversations to disk.
        /// </summary>
        internal static int CriticalFloor(int guardMib)
        {
            if (guardMib <= 0)
            {
                return 0;
            }
            return Math.Max(HardFloorMinimumMib, guardMib / 2);
        }

        /// <summary>
        /// One-line explanation of what the reserve actually does: a soft
        /// floor that can be borrowed from, not an exit. Returns "" when the
        /// guard is off and there is nothing to explain.
        /// </summary>
        internal static string Explain(int ramReserveMib, int conversationMinFreeMib)
        {
            int guard = EffectiveGuard(ramReserveMib, conversationMinFreeMib);
            if (guard <= 0)
            {
                return "";
            }
            int critical = CriticalFloor(guard);
            string park = conversationMinFreeMib > ramReserveMib && conversationMinFreeMib > 0
                ? UiLanguage.T("（实际按缓存下限 " + conversationMinFreeMib + " 执行）",
                    " (the cache floor " + conversationMinFreeMib + " governs)")
                : "";
            return UiLanguage.T(
                "保留区是软底线：低于 " + guard + " MiB 引擎先把会话移到磁盘，请求最多等 30 秒；低于 " +
                critical + " MiB 才停请求。可临时借用，不会立即退出。" + park,
                "A soft floor: below " + guard + " MiB the engine parks conversations to disk and a request "
                + "waits up to 30 s; below " + critical + " MiB a running request stops. It may be borrowed "
                + "temporarily; the model does not exit. " + park);
        }

        /// <summary>
        /// Concrete actions that make the model survive a RAM squeeze, ordered
        /// by impact. Each string is one complete UI line. Pure function of
        /// the supplied state so the test suite can pin every branch.
        /// </summary>
        internal static List<string> Suggestions(int ramReserveMib,
            int conversationMinFreeMib, int conversationCacheDiskMib,
            bool residentExperts, bool supportsDiskTier, bool supportsParkMinFree,
            long freeRamMib, long commitFreeMib, bool pageFileAutomatic)
        {
            var lines = new List<string>();
            int guard = EffectiveGuard(ramReserveMib, conversationMinFreeMib);
            int critical = CriticalFloor(guard);

            // 1. The trim lever: always the first thing to reach for.
            lines.Add(UiLanguage.T(
                "· 内存吃紧时点「清理内存」(POST /v1/trim)：会话移磁盘、工作集归还系统，模型不退。",
                "· Hit “Clean memory” (POST /v1/trim) when RAM runs low: conversations move to disk and the "
                + "working set returns to the OS; the model stays up."));

            // 2. The disk tier: without it, parked conversations leave RAM and
            // come back on the next turn (re-read), which is exactly what the
            // reserve was meant to absorb. The tier itself also writes only
            // while RAM is free above the cache floor, so the hint says so —
            // a disk tier is not a fix for RAM that is already below the floor.
            if (supportsDiskTier && conversationCacheDiskMib <= 0)
            {
                lines.Add(UiLanguage.T(
                    "· 会话磁盘层未开启 (conversation-cache-disk-mib=0)：建议设 4096+，会话移出 RAM 后可原样读回；" +
                    "注意写入本身也要求 RAM 余量高于缓存下限，RAM 已跌破下限时先清理或调低预留。",
                    "· The conversation disk tier is off (conversation-cache-disk-mib=0): set 4096+ so parked "
                    + "conversations come back from disk instead of being re-read. Writing it also needs RAM "
                    + "free above the cache floor, so when RAM is already below the floor clean up or lower "
                    + "the reserve first."));
            }

            // 3. The park floor: the engine parks at the LARGER of the reserve
            // and conversation-cache-min-free-mib. Raising the reserve alone
            // below the cache floor changes nothing.
            if (supportsParkMinFree && conversationMinFreeMib > ramReserveMib &&
                conversationMinFreeMib > 0)
            {
                lines.Add(UiLanguage.T(
                    "· 缓存下限 " + conversationMinFreeMib + " 高于内存预留 " + ramReserveMib +
                    "：实际按 " + conversationMinFreeMib + " 起停会话，二者应一起调。",
                    "· The cache floor " + conversationMinFreeMib + " is above the RAM reserve " + ramReserveMib +
                    ": conversations park at " + conversationMinFreeMib + "; tune both together."));
            }

            // 4. Reserve tuning: the guard is the threshold. Lowering it buys
            // headroom for the resident tier at the cost of less system room.
            if (ramReserveMib > 0 && ramReserveMib > 1024 &&
                freeRamMib > 0 && freeRamMib < ramReserveMib + 1536)
            {
                lines.Add(UiLanguage.T(
                    "· 可用内存 " + freeRamMib + " MiB 已贴近预留 " + ramReserveMib +
                    "：可把 ram-reserve-mib 降到 1024–1536，把 RAM 让给常驻专家层（模型更稳）。",
                    "· Free RAM " + freeRamMib + " MiB is close to the reserve " + ramReserveMib +
                    ": lowering ram-reserve-mib to 1024–1536 hands RAM to the resident expert tier (steadier model)."));
            }
            else if (ramReserveMib > 0 && ramReserveMib > 2048 &&
                freeRamMib > ramReserveMib + 4096)
            {
                lines.Add(UiLanguage.T(
                    "· 内存预留 " + ramReserveMib + " 偏大：可用内存充足，可降到 2048，多出的 RAM 给专家层。",
                    "· The reserve " + ramReserveMib + " is generous: RAM is plentiful, drop it to 2048 and "
                    + "give the spare to the expert tier."));
            }

            // 5. Resident experts: the page-locked tier is the biggest RAM
            // consumer; mmap trades first-round speed for RAM.
            if (residentExperts)
            {
                lines.Add(UiLanguage.T(
                    "· 常驻专家层是 RAM 大头：可用 mmap-experts 改文件映射（首轮变慢），或调小 resident-budget-gib。",
                    "· The resident expert tier is the biggest RAM consumer: mmap-experts switches it to a file "
                    + "mapping (slower first rounds), or lower resident-budget-gib."));
            }

            // 6. Windows commit charge: page-locked RAM counts against RAM +
            // page file; a near-zero free commit blocks loads.
            if (commitFreeMib >= 0 && commitFreeMib < 2048)
            {
                lines.Add(UiLanguage.T(
                    "· 提交内存仅剩 " + commitFreeMib + " MiB：页面文件偏小，建议增大（系统管理或固定 16–32 GiB），" +
                    "否则大模型加载会被拒。",
                    "· Commit charge has only " + commitFreeMib + " MiB left: the page file is too small; enlarge "
                    + "it (system-managed or a fixed 16–32 GiB) or large model loads will be refused."));
            }
            else if (commitFreeMib >= 0 && !pageFileAutomatic && commitFreeMib < 8192)
            {
                lines.Add(UiLanguage.T(
                    "· 页面文件为固定大小且余量 " + commitFreeMib + " MiB：可改为系统管理，避免提交内存耗尽。",
                    "· The page file is fixed-size with " + commitFreeMib + " MiB left: switch it to "
                    + "system-managed to avoid exhausting the commit charge."));
            }

            return lines;
        }

        /// <summary>
        /// Parses the engine's guard event lines. Two shapes occur:
        /// "RAM low (2061 MiB free < 2048 MiB guard): request stopped;
        /// other programs took 2801 MiB since the engine was ready" and the
        /// hard-floor variant "RAM critical (956 MiB free < 1024 MiB hard
        /// floor): request stopped; ...". Returns null when the text carries
        /// no such figures.
        /// </summary>
        internal static GuardReport Parse(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return null;
            }
            int open = text.IndexOf("RAM low (", StringComparison.Ordinal);
            if (open < 0)
            {
                open = text.IndexOf("RAM critical (", StringComparison.Ordinal);
            }
            if (open < 0)
            {
                return null;
            }
            int openParen = text.IndexOf('(', open);
            if (openParen < 0)
            {
                return null;
            }
            int freeAt = text.IndexOf("MiB free <", openParen, StringComparison.Ordinal);
            if (freeAt < 0)
            {
                return null;
            }
            long free;
            if (!long.TryParse(text.Substring(openParen + 1,
                    freeAt - openParen - 1).Trim(),
                    NumberStyles.Integer, CultureInfo.InvariantCulture, out free))
            {
                return null;
            }
            int guardAt = text.IndexOf("MiB guard)", freeAt, StringComparison.Ordinal);
            if (guardAt < 0)
            {
                guardAt = text.IndexOf("MiB hard floor)", freeAt, StringComparison.Ordinal);
            }
            if (guardAt < 0)
            {
                return null;
            }
            long guard;
            if (!long.TryParse(text.Substring(freeAt + "MiB free <".Length,
                    guardAt - freeAt - "MiB free <".Length).Trim(),
                    NumberStyles.Integer, CultureInfo.InvariantCulture, out guard))
            {
                return null;
            }
            var report = new GuardReport { FreeMib = free, GuardMib = guard };
            int tookAt = text.IndexOf("other programs took ", guardAt, StringComparison.Ordinal);
            if (tookAt >= 0)
            {
                int mibAt = text.IndexOf(" MiB", tookAt, StringComparison.Ordinal);
                long took;
                if (mibAt > 0 && long.TryParse(text.Substring(tookAt + "other programs took ".Length,
                        mibAt - tookAt - "other programs took ".Length).Trim(),
                        NumberStyles.Integer, CultureInfo.InvariantCulture, out took))
                {
                    report.TookMib = took;
                }
            }
            return report;
        }

        /// <summary>
        /// A short, honest summary of what the guard did and what to do about
        /// it. Used after a "RAM low ... request stopped" event.
        /// </summary>
        internal static string Interpret(GuardReport report)
        {
            if (report == null)
            {
                return "";
            }
            // The engine already names the floor it stopped under: "RAM low
            // (2061 MiB free < 2048 MiB guard)" and "RAM critical (956 MiB
            // free < 1024 MiB hard floor)". Recomputing half the reported
            // figure would quote the wrong floor for the hard-floor shape
            // (half of 1024 is 512, not 1024), so the reported number is
            // used as-is.
            int floor = (int)report.GuardMib;
            if (report.FreeMib < floor)
            {
                return UiLanguage.T(
                    "内存 " + report.FreeMib + " MiB 低于底线 " + floor +
                    " MiB，引擎按设计停掉了当前请求。先点「清理内存」，再按上面的建议腾 RAM；" +
                    "模型本身没有退出，下次请求会自动继续。",
                    "RAM " + report.FreeMib + " MiB fell under the " + floor +
                    " MiB floor, so the engine stopped the request by design. "
                    + "Clean memory first, then free RAM as suggested above; the model "
                    + "itself did not exit and the next request continues automatically.");
            }
            return UiLanguage.T(
                "内存 " + report.FreeMib + " MiB 略低于预留 " + report.GuardMib + " MiB：这是软底线被临时借用，" +
                "引擎本应先移会话到磁盘并等待 30 秒。若频繁出现，说明 RAM 余量太薄，按建议调整。",
                "RAM " + report.FreeMib + " MiB is slightly under the reserve " + report.GuardMib +
                " MiB: the soft floor was borrowed temporarily; the engine should park conversations and wait "
                + "30 s first. If this repeats, the RAM headroom is too thin — adjust as suggested.");
        }

        internal sealed class GuardReport
        {
            public long FreeMib;
            public long GuardMib;
            public long TookMib = -1;
        }

        // ---- Windows commit charge (page file) ----------------------------
        // Windows charges page-locked RAM against RAM + page file. When the
        // commit limit nears, big model loads get refused even though
        // physical RAM still looks free. -1 means "not read" so the
        // suggestion list stays quiet instead of guessing.
        //
        // FreeVirtualMemory is the commit limit MINUS the commit charge
        // (the headroom a new commit would get), not the file-backed free
        // space inside the page file, so it is exactly the figure the
        // engine's load refusal depends on.

        private static long? cachedCommitFreeMib;
        private static long? cachedCommitTotalMib;
        private static bool? cachedPageFileAutomatic;
        // Cached physical RAM from GlobalMemoryStatusEx (KiB). Zero means
        // "not read". Read once per process: RAM does not change mid-run.
        private static ulong cachedTotalPhysicalKiB;

        // MEMORYSTATUSEX. The C struct is 72 bytes: a 4-byte DWORD followed
        // by eight 64-bit members, each 8-byte aligned (4 bytes of padding
        // after Length). The default sequential layout reproduces that, so
        // Marshal.SizeOf is 72 and the call succeeds. Pack=1 crushes the
        // padding and hands the API 68 bytes, which it rejects with error 87
        // — TotalPhysical stays 0 and every RAM-derived figure silently
        // falls back to "unknown".
        [StructLayout(LayoutKind.Sequential)]
        internal struct MemoryStatusEx
        {
            public uint Length;
            public ulong MemoryLoad;
            public ulong TotalPhysical;
            public ulong AvailablePhysical;
            public ulong TotalPageFile;
            public ulong AvailablePageFile;
            public ulong TotalVirtual;
            public ulong AvailableVirtual;
            public ulong AvailableExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

        // The 32-bit-era API, kept as a fallback: on hosts where the Ex call
        // is refused (error 87 even with a correctly sized 72-byte buffer)
        // this still answers, so the RAM figures never silently collapse.
        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatus32
        {
            public uint Length;
            public uint MemoryLoad;
            public uint TotalPhysical;
            public uint AvailablePhysical;
            public uint TotalPageFile;
            public uint AvailablePageFile;
            public uint TotalVirtual;
            public uint AvailableVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalMemoryStatus(ref MemoryStatus32 buffer);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool GetPhysicallyInstalledSystemMemory(out long totalInKilobytes);

        /// <summary>
        /// Free commit charge — the commit limit minus what is committed —
        /// in MiB, or -1 when it cannot be read. This is the headroom a new
        /// page-locked allocation needs; the engine's model-load refusal is
        /// keyed on it. Cached per process; the figure moves slowly enough.
        /// </summary>
        internal static long CommitFreeMib()
        {
            if (cachedCommitFreeMib.HasValue)
            {
                return cachedCommitFreeMib.Value;
            }
            long free = -1;
            try
            {
                var status = new MemoryStatusEx();
                status.Length = (uint)Marshal.SizeOf(typeof(MemoryStatusEx));
                if (GlobalMemoryStatusEx(ref status))
                {
                    free = (long)(status.AvailableVirtual / (1024UL * 1024UL));
                }
            }
            catch
            {
                free = -1;
            }
            cachedCommitFreeMib = free;
            return free;
        }

        /// <summary>
        /// Total commit limit (RAM + page file) in MiB, or -1 when unknown.
        /// </summary>
        internal static long CommitTotalMib()
        {
            if (cachedCommitTotalMib.HasValue)
            {
                return cachedCommitTotalMib.Value;
            }
            long total = -1;
            try
            {
                var status = new MemoryStatusEx();
                status.Length = (uint)Marshal.SizeOf(typeof(MemoryStatusEx));
                if (GlobalMemoryStatusEx(ref status))
                {
                    total = (long)(status.TotalVirtual / (1024UL * 1024UL));
                }
            }
            catch
            {
                total = -1;
            }
            cachedCommitTotalMib = total;
            return total;
        }

        /// <summary>
        /// Physical RAM in MiB, or 0 when it cannot be read. Used to phrase
        /// the page-file advice in absolute sizes.
        ///
        /// GlobalMemoryStatusEx is tried first, but it is not guaranteed to
        /// answer: on hosts where the Ex call is refused (error 87 even with
        /// a correctly sized 72-byte buffer — observed in the check harness)
        /// the figure would silently stay 0 and every RAM-derived reference
        /// would vanish. Two fallbacks follow: the 32-bit-era
        /// GlobalMemoryStatus (works wherever the Ex call fails), then the
        /// firmware-reported installed memory. A single attempt flag keeps the
        /// fallbacks from being retried on every call.
        /// </summary>
        internal static long TotalRamMib()
        {
            if (cachedTotalPhysicalKiB == 0 && !totalRamProbed)
            {
                totalRamProbed = true;
                try
                {
                    var status = new MemoryStatusEx();
                    status.Length = (uint)Marshal.SizeOf(typeof(MemoryStatusEx));
                    if (GlobalMemoryStatusEx(ref status))
                    {
                        cachedTotalPhysicalKiB = status.TotalPhysical;
                    }
                }
                catch
                {
                    cachedTotalPhysicalKiB = 0;
                }
                if (cachedTotalPhysicalKiB == 0)
                {
                    cachedTotalPhysicalKiB = TotalRamFallbackKiB();
                }
            }
            return cachedTotalPhysicalKiB == 0
                ? 0 : (long)(cachedTotalPhysicalKiB / 1024UL);
        }

        private static bool totalRamProbed;

        private static ulong TotalRamFallbackKiB()
        {
            try
            {
                var old = new MemoryStatus32();
                old.Length = (uint)Marshal.SizeOf(typeof(MemoryStatus32));
                if (GlobalMemoryStatus(ref old) && old.TotalPhysical > 0)
                {
                    return old.TotalPhysical;
                }
            }
            catch { }
            try
            {
                long kib;
                if (GetPhysicallyInstalledSystemMemory(out kib) && kib > 0)
                {
                    return (ulong)kib;
                }
            }
            catch { }
            return 0;
        }

        /// <summary>
        /// True when the page file is system-managed. A fixed-size page file
        /// is the usual cause of a commit-charge ceiling; false is actionable,
        /// null means unknown.
        /// </summary>
        internal static bool? PageFileAutomatic()
        {
            if (cachedPageFileAutomatic.HasValue)
            {
                return cachedPageFileAutomatic.Value;
            }
            bool? automatic = null;
            try
            {
                using (var cs = new System.Management.ManagementObject(
                    "Win32_ComputerSystem"))
                {
                    automatic = Convert.ToBoolean(cs["AutomaticManagedPagefile"],
                        CultureInfo.InvariantCulture);
                }
            }
            catch
            {
                automatic = null;
            }
            cachedPageFileAutomatic = automatic;
            return automatic;
        }

        /// <summary>
        /// Drops the cached commit/page-file readings so the next call reads
        /// the system again. Used after the user changes the page file.
        /// </summary>
        internal static void InvalidateCommitCache()
        {
            cachedCommitFreeMib = null;
            cachedCommitTotalMib = null;
            cachedPageFileAutomatic = null;
        }
    }
}