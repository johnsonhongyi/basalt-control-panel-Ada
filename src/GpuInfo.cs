using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace BasaltLauncher
{
    internal sealed class GpuReading
    {
        internal int Index;
        internal int TaskManagerIndex = -1;
        internal string Uuid = "";
        internal string PciBus = "";
        internal string Name = "";
        internal double MemoryUsedMib = -1;
        internal double MemoryTotalMib = -1;
        internal double Utilization = -1;
        internal double Temperature = -1;
        internal double Power = -1;
        internal double PowerLimit = -1;
        internal double ComputeCapability = -1;
    }

    /// <summary>
    /// NVIDIA card discovery for the monitor and for the launch config. The
    /// engine numbers cards as nvidia-smi does; the console keeps that number
    /// for launch arguments, and separately resolves Task Manager's PCI-order
    /// GPU number for display.
    /// </summary>
    internal static class GpuInfo
    {
        /// <summary>
        /// Lowest compute capability this console accepts as a main card.
        /// The console is pinned to the Basalt-Ada build (sm_89), so an Ada
        /// card is a first-class main card here; Blackwell stays supported
        /// because the same console can drive an upstream build.
        /// </summary>
        internal const double MinMainCompute = 8.9;

        /// <summary>Blackwell (sm_120 / sm_121) keeps the preferred slot.</summary>
        internal const double BlackwellCompute = 11.9;

#if BASALT_GPU_SIMULATION
        // Test-build only: add a deterministic second card after the real
        // nvidia-smi rows. The production build never defines this symbol.
        internal static bool SimulationMode = true;
#endif
        private static readonly object cacheLock = new object();
        private static List<GpuReading> cached;
        private static DateTime cachedAt;
        private static List<PciLocation> cachedLocations;
        private static DateTime cachedLocationsAt;

        internal static List<GpuReading> Read()
        {
            lock (cacheLock)
            {
                if (cached != null &&
                    (DateTime.UtcNow - cachedAt).TotalMilliseconds < 900)
                {
                    return cached;
                }
                List<GpuReading> rows = Query(true);
                if (rows.Count == 0)
                {
                    rows = Query(false);
                }
                ApplyTaskManagerNumbers(rows);
                EnsureUniqueDisplayNumbers(rows);
#if BASALT_GPU_SIMULATION
                if (SimulationMode)
                {
                    AddSimulatedCard(rows);
                }
#endif
                cached = rows;
                cachedAt = DateTime.UtcNow;
                return cached;
            }
        }

#if BASALT_GPU_SIMULATION
        private static void AddSimulatedCard(List<GpuReading> rows)
        {
            rows.RemoveAll(delegate(GpuReading gpu)
            {
                return gpu != null &&
                    string.Equals(gpu.Uuid, "GPU-00000000-0000-0000-0000-000000005060",
                        StringComparison.OrdinalIgnoreCase);
            });
            if (rows.Count == 0)
            {
                rows.Add(new GpuReading
                {
                    Index = 0,
                    TaskManagerIndex = 0,
                    Uuid = "GPU-00000000-0000-0000-0000-000000005070",
                    PciBus = "00000000:01:00.0",
                    Name = "NVIDIA GeForce RTX 5070 Ti",
                    MemoryTotalMib = 16303,
                    MemoryUsedMib = 3100,
                    Utilization = 6,
                    Temperature = 42,
                    Power = 47,
                    PowerLimit = 300,
                    ComputeCapability = 12.0
                });
            }
            int index = 0;
            foreach (GpuReading gpu in rows)
            {
                index = Math.Max(index, gpu.Index + 1);
            }
            rows.Add(new GpuReading
            {
                Index = index,
                TaskManagerIndex = -1,
                Uuid = "GPU-00000000-0000-0000-0000-000000005060",
                PciBus = "00000000:02:00.0",
                Name = "NVIDIA GeForce RTX 5060 Ti",
                MemoryTotalMib = 16384,
                MemoryUsedMib = 1024,
                Utilization = 0,
                Temperature = 38,
                Power = 22,
                PowerLimit = 180,
                ComputeCapability = 12.0
            });
            EnsureUniqueDisplayNumbers(rows);
            rows.Sort(delegate(GpuReading a, GpuReading b)
            {
                return a.Index.CompareTo(b.Index);
            });
        }
#endif

        internal static void Invalidate()
        {
            lock (cacheLock)
            {
                cached = null;
            }
        }

        /// <summary>
        /// The cards this model can use together. A non-empty result always
        /// starts with the main card. Models without a peer mode get one card,
        /// not a multi-card mode the engine would refuse.
        /// </summary>
        internal static List<int> CardsFor(BasaltModelInfo info)
        {
            return AutomaticCards(info, Read());
        }

        /// <summary>
        /// The cards the console selects when the user has not chosen any.
        /// A Blackwell card wins the main slot when both architectures are
        /// present, otherwise an Ada card (this fork's native target) takes
        /// it. An unknown compute capability is left for the engine's
        /// preflight to verify rather than being mixed into a peer launch
        /// automatically. The console itself offers two roles, so an engine
        /// that accepts four cards still gets at most two from this path.
        /// </summary>
        internal static List<int> AutomaticCards(BasaltModelInfo info,
            IList<GpuReading> gpus)
        {
            var result = new List<int>();
            if (gpus == null || gpus.Count == 0)
            {
                return result;
            }

            GpuReading main = null;
            // Pass 1: Blackwell. Pass 2: any supported arch (Ada). Pass 3:
            // cards whose capability the driver did not report.
            for (int pass = 0; pass < 3 && main == null; pass++)
            {
                for (int i = 0; i < gpus.Count; i++)
                {
                    GpuTier tier = TierOf(gpus[i]);
                    if (pass == 0 && tier == GpuTier.Supported && IsBlackwell(gpus[i]))
                    {
                        main = gpus[i];
                        break;
                    }
                    if (pass == 1 && tier == GpuTier.Supported)
                    {
                        main = gpus[i];
                        break;
                    }
                    if (pass == 2 && tier == GpuTier.Unverified)
                    {
                        main = gpus[i];
                        break;
                    }
                }
            }
            if (main == null)
            {
                return result;
            }
            result.Add(main.Index);

            int limit = SelectionLimit(info);
            if (limit < 2)
            {
                return result;
            }
            for (int i = 0; i < gpus.Count && result.Count < limit; i++)
            {
                if (gpus[i] == main || TierOf(gpus[i]) != GpuTier.Supported)
                {
                    continue;
                }
                result.Add(gpus[i].Index);
            }
            return result;
        }

        internal enum GpuTier
        {
            Unsupported,
            Unverified,
            Supported
        }

        internal static GpuTier TierOf(GpuReading gpu)
        {
            if (gpu == null)
            {
                return GpuTier.Unsupported;
            }
            if (gpu.ComputeCapability < 0)
            {
                return GpuTier.Unverified;
            }
            if (gpu.ComputeCapability >= MinMainCompute)
            {
                return GpuTier.Supported;
            }
            // Ampere (sm_86) and Turing (sm_75) can only join a launch when
            // the installed build was compiled with -DPEER_AMPERE=ON, which
            // the console cannot see from here. Leave that answer to the
            // engine preflight instead of hiding the card.
            if (gpu.ComputeCapability >= 7.5)
            {
                return GpuTier.Unverified;
            }
            return GpuTier.Unsupported;
        }

        internal static bool IsAda(GpuReading gpu)
        {
            return gpu != null && gpu.ComputeCapability >= 0 &&
                Math.Abs(gpu.ComputeCapability - 8.9) < 0.01;
        }

        internal static bool IsBlackwell(GpuReading gpu)
        {
            return gpu != null && gpu.ComputeCapability >= BlackwellCompute;
        }

        /// <summary>Short architecture tag for the card rows.</summary>
        internal static string ArchitectureLabel(GpuReading gpu)
        {
            if (gpu == null || gpu.ComputeCapability < 0)
            {
                return UiLanguage.T("算力未知", "capability unknown");
            }
            if (IsBlackwell(gpu)) return "Blackwell";
            if (IsAda(gpu)) return "Ada";
            return "sm_" + gpu.ComputeCapability.ToString("0.0",
                CultureInfo.InvariantCulture);
        }

        internal static bool CanBeMain(GpuReading gpu)
        {
            GpuTier tier = TierOf(gpu);
            if (tier == GpuTier.Supported)
            {
                return true;
            }
            // An unknown capability (an older driver that does not print
            // compute_cap) is not rejected here: the engine preflight is the
            // authority. A known pre-Ada card cannot be the main card.
            return tier == GpuTier.Unverified && gpu.ComputeCapability < 0;
        }

        internal static bool CanBePeer(GpuReading gpu, BasaltModelInfo info)
        {
            if (gpu == null)
            {
                return false;
            }
            if (TierOf(gpu) == GpuTier.Unsupported)
            {
                return false;
            }
            // The engine refuses a peer card for MXFP8 expert packs, so the
            // console does not offer one either.
            if (BasaltModelInspector.HasMxfp8Experts(info))
            {
                return false;
            }
            // Everything else (Ada peer included) is offered and the engine
            // preflight gives the definitive answer for the installed build.
            return true;
        }

        internal static bool SupportsAdaPeer(BasaltModelInfo info)
        {
            if (info == null || !info.Valid || BasaltModelInspector.HasMxfp8Experts(info))
            {
                return false;
            }
            switch ((info.Architecture ?? "").Trim().ToLowerInvariant())
            {
                case "qwen4exp":
                case "deepseek41":
                case "hy4flash":
                case "glm5next":
                    return true;
                default:
                    return false;
            }
        }

        internal static int PeerCardLimit(BasaltModelInfo info)
        {
            if (info == null || !info.Valid)
            {
                return 0;
            }
            if (BasaltModelInspector.HasMxfp8Experts(info))
            {
                // 0.7.2 refuses a peer card or a layer split for MXFP8 experts.
                return 1;
            }
            switch ((info.Architecture ?? "").Trim().ToLowerInvariant())
            {
                case "qwen4exp": return 4;      // Qwen4 / Flash-Next
                case "deepseek41": return 5;
                case "qwen35": return 2;        // Qwen3.8-27B
                case "hy4flash": return 4;
                case "inkling2": return 2;
                case "ernie55": return 4;
                case "glm5next": return 2;
                default: return 0;
            }
        }

        /// <summary>How many cards the console's two-slot UI accepts.</summary>
        internal static int SelectionLimit(BasaltModelInfo info)
        {
            if (info == null || !info.Valid)
            {
                return 0;
            }
            int engineLimit = PeerCardLimit(info);
            // Unknown architectures are still allowed to run on one card;
            // only an explicitly peer-capable architecture gets a second
            // slot, and the console never grows past two.
            return engineLimit <= 0 ? 1 : Math.Min(2, engineLimit);
        }

        internal static int DisplayNumber(GpuReading gpu)
        {
            if (gpu == null)
            {
                return 0;
            }
            return gpu.TaskManagerIndex >= 0 ? gpu.TaskManagerIndex : gpu.Index;
        }

        private static long cachedVramMib = -1;
        private static DateTime cachedVramAt;

        /// <summary>
        /// Overrides the VRAM seen by config generation. -1 means "read the
        /// installed cards". Tests set this so context and KV assertions do
        /// not depend on the build machine's GPU.
        /// </summary>
        internal static long VramOverrideMib = -1;

        /// <summary>
        /// Long-context mode: let every preset write its full token count
        /// instead of clamping it to what the card can hold entirely in VRAM.
        /// The engine pages the KV tail out to pinned host RAM via kv-resident,
        /// the same way other local front ends run 128K on an 8 GB card. It
        /// costs decode speed (host-RAM bandwidth) but removes the 8K window
        /// that rejects long prompts. Off by default so the Ada fast path is
        /// unchanged; the control panel toggles and persists it.
        /// </summary>
        internal static bool LongContextMode = false;

        /// <summary>
        /// Total VRAM of the largest usable card, used to keep generated
        /// configs inside what the machine can actually hold. Cached longer
        /// than the readings because it is queried from layout code.
        /// </summary>
        internal static long PrimaryVramMib()
        {
            if (VramOverrideMib >= 0)
            {
                return VramOverrideMib;
            }
            lock (cacheLock)
            {
                if (cachedVramMib >= 0 &&
                    (DateTime.UtcNow - cachedVramAt).TotalSeconds < 30)
                {
                    return cachedVramMib;
                }
            }
            long value = 0;
            foreach (GpuReading gpu in Read())
            {
                if (gpu == null || gpu.MemoryTotalMib <= 0) continue;
                if (TierOf(gpu) == GpuTier.Unsupported) continue;
                if (gpu.MemoryTotalMib > value) value = (long)gpu.MemoryTotalMib;
            }
            lock (cacheLock)
            {
                cachedVramMib = value;
                cachedVramAt = DateTime.UtcNow;
            }
            return value;
        }

        /// <summary>
        /// The context budget used by config generation: the VRAM-derived cap
        /// unless a caller overrode the VRAM figure.
        /// </summary>
        internal static long ContextCapMib()
        {
            // Long-context mode drops the VRAM clamp (KV tail streams to
            // pinned RAM), but must still respect PHYSICAL RAM: a 1M context
            // needs ~30 GiB of KV on top of the expert copy and dies at load
            // time ("RAM ran out loading"). Cap by RAM instead so changing
            // the context chip outside the tuning dialog cannot recreate the
            // crash. Returns 0 only when even 128K cannot be budgeted.
            if (LongContextMode) return RamContextCap();
            return ContextCapForVram(PrimaryVramMib());
        }

        private static long? cachedRamGib;
        private static long InstalledRamGib()
        {
            if (cachedRamGib.HasValue) return cachedRamGib.Value;
            long detected = 16; // conservative fallback when WMI is unavailable
            try
            {
                using (var searcher = new System.Management.ManagementObjectSearcher(
                    "SELECT TotalPhysicalMemory FROM Win32_ComputerSystem"))
                using (var collection = searcher.Get())
                {
                    foreach (System.Management.ManagementObject obj in collection)
                    {
                        using (obj)
                        {
                            ulong bytes = Convert.ToUInt64(obj["TotalPhysicalMemory"],
                                CultureInfo.InvariantCulture);
                            if (bytes > 0)
                            {
                                detected = (long)(bytes / (1024UL * 1024UL * 1024UL));
                                break;
                            }
                        }
                    }
                }
            }
            catch { }
            cachedRamGib = detected;
            return detected;
        }

        /// <summary>
        /// Largest context preset the machine's RAM can boot with a paged KV
        /// tail: RAM minus ~11 GiB expert copy minus ~3 GiB headroom, at a
        /// conservative 64 KiB/token. On 32 GiB this is 256K; below 128K it
        /// returns 0 (no usable cap, caller keeps its own behaviour).
        /// </summary>
        internal static long RamContextCap()
        {
            long ramGib = InstalledRamGib();
            long kvBudgetMib = Math.Max(0, ramGib - 11 - 3) * 1024;
            long tokens = kvBudgetMib * 1024 / 64;
            long[] choices = SetupWizardForm.ContextTokens;
            long best = 0;
            for (int i = 0; i < choices.Length; i++)
            {
                if (tokens >= choices[i]) best = choices[i];
            }
            return best;
        }

        /// <summary>
        /// Largest context this much VRAM can hold with the expert tier
        /// resident. The presets top out at 1M tokens, which is a 24 GB+
        /// setting; on an 8 GB Ada card the KV cache would push the experts
        /// to the SSD and collapse decode speed, so the generated config is
        /// clamped to the card instead. 0 means "no local cap".
        /// </summary>
        internal static long ContextCapForVram(long vramMib)
        {
            if (vramMib <= 0)
            {
                return 0;
            }
            if (vramMib < 9216) return 8192;      // 8 GB class (RTX 4060 Laptop)
            if (vramMib < 12288) return 16384;    // 10-11 GB
            if (vramMib < 16384) return 32768;    // 12 GB
            if (vramMib < 24576) return 65536;    // 16-20 GB
            if (vramMib < 32768) return 131072;   // 24 GB
            return 0;                             // 32 GB+: preset is fine
        }

        private static void EnsureUniqueDisplayNumbers(List<GpuReading> rows)
        {
            if (rows == null || rows.Count == 0)
            {
                return;
            }
            var used = new Dictionary<int, bool>();
            foreach (GpuReading gpu in rows)
            {
                if (gpu.TaskManagerIndex < 0)
                {
                    continue;
                }
                if (used.ContainsKey(gpu.TaskManagerIndex))
                {
                    gpu.TaskManagerIndex = -1;
                }
                else
                {
                    used[gpu.TaskManagerIndex] = true;
                }
            }
            foreach (GpuReading gpu in rows)
            {
                if (gpu.TaskManagerIndex >= 0)
                {
                    continue;
                }
                int candidate = 0;
                while (used.ContainsKey(candidate))
                {
                    candidate++;
                }
                gpu.TaskManagerIndex = candidate;
                used[candidate] = true;
            }
        }

        private static void ApplyTaskManagerNumbers(List<GpuReading> rows)
        {
            if (rows == null || rows.Count == 0)
            {
                return;
            }
            List<PciLocation> locations = TaskManagerLocations();
            if (locations.Count == 0)
            {
                return;
            }
            foreach (GpuReading gpu in rows)
            {
                PciAddress address = PciAddress.Parse(gpu.PciBus);
                if (address == null)
                {
                    continue;
                }
                foreach (PciLocation location in locations)
                {
                    if (location.Bus == address.Bus &&
                        location.Device == address.Device &&
                        location.Function == address.Function)
                    {
                        gpu.TaskManagerIndex = location.TaskNumber;
                        break;
                    }
                }
            }
        }

        private static List<PciLocation> TaskManagerLocations()
        {
            lock (cacheLock)
            {
                if (cachedLocations != null &&
                    (DateTime.UtcNow - cachedLocationsAt).TotalSeconds < 15)
                {
                    return cachedLocations;
                }
            }

            var found = new List<PciLocation>();
            try
            {
                using (RegistryKey pci = Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Enum\PCI"))
                {
                    if (pci != null)
                    {
                        foreach (string vendorName in pci.GetSubKeyNames())
                        {
                            using (RegistryKey vendor = pci.OpenSubKey(vendorName))
                            {
                                if (vendor == null)
                                {
                                    continue;
                                }
                                foreach (string instanceName in vendor.GetSubKeyNames())
                                {
                                    using (RegistryKey device = vendor.OpenSubKey(instanceName))
                                    {
                                        if (device == null)
                                        {
                                            continue;
                                        }
                                        string classGuid = Convert.ToString(
                                            device.GetValue("ClassGUID"), CultureInfo.InvariantCulture);
                                        if (!string.Equals(classGuid,
                                                "{4d36e968-e325-11ce-bfc1-08002be10318}",
                                                StringComparison.OrdinalIgnoreCase))
                                        {
                                            continue;
                                        }
                                        string location = Convert.ToString(
                                            device.GetValue("LocationInformation"),
                                            CultureInfo.InvariantCulture);
                                        PciLocation parsed = PciLocation.Parse(location);
                                        if (parsed != null && !found.Exists(delegate(PciLocation other)
                                        {
                                            return other.Bus == parsed.Bus &&
                                                   other.Device == parsed.Device &&
                                                   other.Function == parsed.Function;
                                        }))
                                        {
                                            found.Add(parsed);
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
                found.Clear();
            }

            found.Sort(delegate(PciLocation a, PciLocation b)
            {
                int result = a.Bus.CompareTo(b.Bus);
                if (result != 0) return result;
                result = a.Device.CompareTo(b.Device);
                return result != 0 ? result : a.Function.CompareTo(b.Function);
            });
            for (int i = 0; i < found.Count; i++)
            {
                found[i].TaskNumber = i;
            }

            lock (cacheLock)
            {
                cachedLocations = found;
                cachedLocationsAt = DateTime.UtcNow;
            }
            return found;
        }

        private sealed class PciAddress
        {
            internal int Bus;
            internal int Device;
            internal int Function;

            internal static PciAddress Parse(string text)
            {
                string value = (text ?? "").Trim();
                if (value.Length == 0 || value.IndexOf(':') < 0)
                {
                    return null;
                }
                string[] parts = value.Split(':');
                if (parts.Length < 2)
                {
                    return null;
                }
                string devicePart = parts.Length > 2 ? parts[2] : "";
                string[] deviceFunction = devicePart.Split('.');
                if (deviceFunction.Length < 2)
                {
                    return null;
                }
                int bus;
                int device;
                int function;
                if (!int.TryParse(parts[1], NumberStyles.HexNumber,
                        CultureInfo.InvariantCulture, out bus) ||
                    !int.TryParse(deviceFunction[0], NumberStyles.HexNumber,
                        CultureInfo.InvariantCulture, out device) ||
                    !int.TryParse(deviceFunction[1], NumberStyles.HexNumber,
                        CultureInfo.InvariantCulture, out function))
                {
                    return null;
                }
                return new PciAddress { Bus = bus, Device = device, Function = function };
            }
        }

        private sealed class PciLocation
        {
            internal int Bus;
            internal int Device;
            internal int Function;
            internal int TaskNumber = -1;

            internal static PciLocation Parse(string text)
            {
                if (string.IsNullOrWhiteSpace(text))
                {
                    return null;
                }
                Match match = Regex.Match(text,
                    @"\((\d+)\s*,\s*(\d+)\s*,\s*(\d+)\)\s*$",
                    RegexOptions.IgnoreCase);
                if (!match.Success)
                {
                    match = Regex.Match(text,
                        @"PCI\s+bus\s+(\d+)\s*,\s*device\s+(\d+)\s*,\s*function\s+(\d+)",
                        RegexOptions.IgnoreCase);
                }
                if (!match.Success)
                {
                    return null;
                }
                return new PciLocation
                {
                    Bus = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
                    Device = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture),
                    Function = int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture)
                };
            }
        }

        internal static string ShortName(string name)
        {
            string text = (name ?? "").Trim();
            if (text.StartsWith("NVIDIA ", StringComparison.OrdinalIgnoreCase))
            {
                text = text.Substring(7).Trim();
            }
            if (text.StartsWith("GeForce ", StringComparison.OrdinalIgnoreCase))
            {
                text = text.Substring(8).Trim();
            }
            return text.Length == 0 ? "NVIDIA GPU" : text;
        }

        internal static string FormatGiB(double mib)
        {
            if (mib <= 0)
            {
                return "—";
            }
            double gib = mib / 1024.0;
            return gib.ToString("0.0", CultureInfo.InvariantCulture) + "G";
        }

        internal static List<GpuReading> Parse(string output)
        {
            var rows = new List<GpuReading>();
            if (string.IsNullOrWhiteSpace(output))
            {
                return rows;
            }
            foreach (string raw in output.Split(new[] { '\r', '\n' },
                         StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length == 0)
                {
                    continue;
                }
                string[] parts = line.Split(',');
                if (parts.Length < 8)
                {
                    continue;
                }
                int index;
                if (!int.TryParse(parts[0].Trim(), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out index) || index < 0)
                {
                    continue;
                }
                int valueStart = 1;
                string uuid = "";
                if (parts.Length > 1 && LooksLikeUuid(parts[1]))
                {
                    uuid = parts[1].Trim();
                    valueStart = 2;
                }
                if (parts.Length < valueStart + 7)
                {
                    continue;
                }
                var gpu = new GpuReading
                {
                    Index = index,
                    Uuid = uuid,
                    Name = parts[valueStart].Trim(),
                    MemoryTotalMib = Number(parts[valueStart + 1]),
                    MemoryUsedMib = Number(parts[valueStart + 2]),
                    Utilization = Number(parts[valueStart + 3]),
                    Temperature = Number(parts[valueStart + 4]),
                    Power = Number(parts[valueStart + 5]),
                    PowerLimit = Number(parts[valueStart + 6])
                };
                int tail = valueStart + 7;
                if (parts.Length > tail)
                {
                    int computePosition = tail;
                    string last = parts[parts.Length - 1].Trim();
                    if (last.IndexOf(':') >= 0)
                    {
                        gpu.PciBus = last;
                        computePosition = parts.Length - 2;
                    }
                    if (computePosition >= tail)
                    {
                        gpu.ComputeCapability = Number(parts[computePosition]);
                    }
                }
                rows.Add(gpu);
            }
            rows.Sort(delegate(GpuReading a, GpuReading b)
            {
                return a.Index.CompareTo(b.Index);
            });
            return rows;
        }

        private static List<GpuReading> Query(bool withComputeCapability)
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
            string fields = "index,uuid,name,memory.total,memory.used,utilization.gpu," +
                "temperature.gpu,power.draw,power.limit";
            if (withComputeCapability)
            {
                fields += ",compute_cap";
            }
            fields += ",pci.bus_id";
            string arguments = "--query-gpu=" + fields + " --format=csv,noheader,nounits";
            foreach (string candidate in candidates)
            {
                try
                {
                    var psi = new ProcessStartInfo(candidate, arguments)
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
                        if (!process.WaitForExit(2200))
                        {
                            try { process.Kill(); } catch { }
                            continue;
                        }
                        string text = process.StandardOutput.ReadToEnd();
                        List<GpuReading> rows = Parse(text);
                        if (rows.Count > 0)
                        {
                            return rows;
                        }
                    }
                }
                catch
                {
                }
            }
            return new List<GpuReading>();
        }

        private static double Number(string text)
        {
            string value = (text ?? "").Trim();
            if (value.Length == 0 ||
                value.Equals("N/A", StringComparison.OrdinalIgnoreCase) ||
                value.Equals("[N/A]", StringComparison.OrdinalIgnoreCase))
            {
                return -1;
            }
            double parsed;
            return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed)
                ? parsed
                : -1;
        }

        private static bool LooksLikeUuid(string text)
        {
            string value = (text ?? "").Trim();
            if (value.StartsWith("GPU-", StringComparison.OrdinalIgnoreCase) ||
                value.StartsWith("MIG-", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return Regex.IsMatch(value,
                @"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$");
        }
    }
}
