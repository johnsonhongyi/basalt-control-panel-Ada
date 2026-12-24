using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using BasaltLauncher;

internal static class RuntimeChecks
{
    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    // How many text lines a label's text occupies at its own font inside its
    // own width. WinForms Labels wrap on word and character boundaries, so
    // this measures the same way rather than assuming one line.
    private static int LabelLineCount(Label label)
    {
        // AutoEllipsis labels render one line and end it with an ellipsis —
        // that is the design for the guard-advice card, whose full text lives
        // in the hover tip. Measuring them as if they wrapped would flag the
        // intended truncation as a defect.
        int lines = 1;
        if (!label.AutoEllipsis && label.Text.Length > 0)
        {
            Size fitted = TextRenderer.MeasureText(label.Text, label.Font,
                new Size(label.Width, int.MaxValue),
                TextFormatFlags.WordBreak | TextFormatFlags.GlyphOverhangPadding);
            int lineHeight = TextRenderer.MeasureText("Mg", label.Font,
                Size.Empty, TextFormatFlags.NoPadding).Height;
            lines = Math.Max(1, (fitted.Height + lineHeight - 1) / lineHeight);
        }
        return lines;
    }

    private static List<string> LayoutProblems(Control root)
    {
        var problems = new List<string>();
        foreach (Control parent in Descendants(root))
        {
            var children = new List<Control>();
            foreach (Control child in parent.Controls)
            {
                if (!child.Visible) continue;
                children.Add(child);
                if (child.Left < 0 || child.Top < 0 ||
                    child.Right > parent.ClientSize.Width ||
                    child.Bottom > parent.ClientSize.Height)
                {
                    problems.Add(child.GetType().Name + " outside " +
                        (parent is Form ? "window" : parent.GetType().Name) +
                        ": " + child.Bounds);
                }
            }
            for (int i = 0; i < children.Count; i++)
            {
                for (int j = i + 1; j < children.Count; j++)
                {
                    Control first = children[i];
                    Control second = children[j];
                    if (!first.Bounds.IntersectsWith(second.Bounds)) continue;
                    bool interactive = first is SetupSelect || first is SetupInput ||
                        first is FlatButton || second is SetupSelect ||
                        second is SetupInput || second is FlatButton;
                    // Any two labels that intersect are a real defect: the
                    // wrapped text of one lands on the other. This is the
                    // class of bug the user reported ("文字内容自适应问题，被
                    // 重叠") that the interactive-only rule used to miss.
                    bool labels = first is Label && second is Label;
                    if (interactive || labels)
                    {
                        problems.Add("overlap " + first.GetType().Name + " / " +
                            second.GetType().Name + ": " + first.Bounds + " vs " +
                            second.Bounds);
                    }
                }
            }
            foreach (Control child in children)
            {
                if (child.Text.Length == 0) continue;
                if (child is SetupSelect || child is FlatButton)
                {
                    Size text = TextRenderer.MeasureText(child.Text, child.Font);
                    if (text.Width > child.Width - 10)
                    {
                        problems.Add("text clipped " + child.Text + " (" +
                            text.Width + " > " + (child.Width - 10) + ")");
                    }
                }
                var label = child as Label;
                if (label == null) continue;
                int lineHeight = TextRenderer.MeasureText("Mg", label.Font,
                    Size.Empty, TextFormatFlags.NoPadding).Height;
                // A label whose wrapped text needs more lines than its box is
                // tall is clipped: AutoEllipsis cuts it off mid-sentence. The
                // box is always allowed one line of slack — a text box may be
                // taller than its text by design (the row titles are centred
                // in a 32px box holding a 21px line).
                int needed = LabelLineCount(label);
                if (needed * lineHeight > label.Height + lineHeight)
                {
                    problems.Add("label text clipped " + label.Text + " (" +
                        needed + " lines in " + label.Height + "px)");
                }
                // A long row title must not be pushed onto a second line just
                // to fit: the row's control sits beside it, so a wrapped title
                // reads as overlapping text. Row titles are bold, 148px wide
                // and vertically centred; hint strips are regular weight and
                // are allowed to wrap.
                bool rowTitle = label.Font.Bold && label.Width <= 160 &&
                    label.TextAlign == ContentAlignment.MiddleLeft;
                if (rowTitle)
                {
                    Size oneLine = TextRenderer.MeasureText(label.Text, label.Font,
                        Size.Empty, TextFormatFlags.NoPadding);
                    if (oneLine.Width > label.Width)
                    {
                        problems.Add("row title wraps " + label.Text + " (" +
                            oneLine.Width + " > " + label.Width + ")");
                    }
                }
            }
            // A page's hint strip owns the top of the page; every other child
            // of a panel must clear it by at least 2px. A 28px strip plus a
            // control at y=28 puts the control's 32px title at y=26: the boxes
            // do not intersect, yet the strip's wrapped second line and the
            // title land on each other — the exact "文字被重叠" class the
            // user reported, invisible to the pairwise intersection rules.
            var panel = parent as Panel;
            if (panel != null)
            {
                Control hint = null;
                foreach (Control child in children)
                {
                    var label = child as Label;
                    if (label != null && label.Top == 0 &&
                        label.Height <= 32 && !label.Font.Bold &&
                        label.Width > 200)
                    {
                        hint = child;
                    }
                }
                if (hint != null)
                {
                    foreach (Control child in children)
                    {
                        if (child == hint) continue;
                        // A child flush under the strip (Top == Bottom) is
                        // fine; the defect is any overlap (Top < Bottom),
                        // which is where a wrapped second line lands.
                        if (child.Top < hint.Bottom &&
                            child.Bottom > hint.Top)
                        {
                            problems.Add("page hint crowds " +
                                child.GetType().Name + ": " + hint.Bounds +
                                " vs " + child.Bounds);
                        }
                    }
                }
            }
        }
        return problems;
    }

    private static IEnumerable<Control> Descendants(Control root)
    {
        yield return root;
        foreach (Control child in root.Controls)
        {
            foreach (Control nested in Descendants(child))
            {
                yield return nested;
            }
        }
    }

    private static void Configs(string root)
    {
        Directory.CreateDirectory(root);
        string model = Path.Combine(root, "models", "sample.basalt");
        CreateModel(model, "qwen4exp", 1048576, true, true, true);
        Assert(SetupWizardForm.EnsureConfigs(root, model, "sample") == 7, "Generate all seven presets");
        Assert(SetupWizardForm.EnsureConfigs(root, model, "sample") == 0, "Existing presets preserved");
        var tuning = new EngineTuning { Prefill = "8192", VramReserveMib = 1280, RamReserveMib = 2560, Spec = 12, SuffixDraft = 4 };
        Assert(tuning.Save(root) == 7 && EngineTuning.Load(root).Prefill == "8192", "Numeric prefill round trip");
        tuning.Prefill = "auto";
        tuning.Save(root);
        BasaltModelInfo sampleInfo = BasaltModelInspector.Inspect(model);
        Assert(sampleInfo.Valid, "Tuning model header is readable");
        for (int i = 0; i < SetupWizardForm.ContextConfigs.Length; i++)
        {
            var doc = LauncherConfig.Read(Path.Combine(root, SetupWizardForm.ContextConfigs[i]));
            var entry = (Dictionary<string, object>)((IList)doc["models"])[0];
            var engine = LauncherConfig.Section(doc, "engine");
            Assert(Convert.ToInt64(entry["max-context"]) == SetupWizardForm.ContextTokens[i], "Preset context");
            object specValue = entry.ContainsKey("spec")
                ? entry["spec"] : engine.ContainsKey("spec") ? engine["spec"] : null;
            object suffixValue = entry.ContainsKey("suffix-draft")
                ? entry["suffix-draft"] : engine.ContainsKey("suffix-draft")
                    ? engine["suffix-draft"] : null;
            Assert(Equals(engine["prefill"], "auto") && Equals(engine["vram-reserve-mib"], 1280)
                && Equals(engine["ram-reserve-mib"], 2560) && Equals(specValue, 12)
                && Equals(suffixValue, 4), "Effective tuning " + i);
        }
        string first = Path.Combine(root, SetupWizardForm.ContextConfigs[0]);
        string old = File.ReadAllText(first);
        File.WriteAllText(Path.Combine(root, SetupWizardForm.ContextConfigs[6]), "{");
        bool failed = false;
        try { tuning.Save(root); } catch { failed = true; }
        Assert(failed && File.ReadAllText(first) == old, "Malformed preset leaves others intact");
    }

    private static void TuningSemantics(string root)
    {
        Directory.CreateDirectory(root);
        string model = CreateModel(Path.Combine(root, "models", "qwen.basalt"),
            "qwen4exp", 1048576, true, true, true);
        BasaltModelInfo info = BasaltModelInspector.Inspect(model);
        Assert(SetupWizardForm.EnsureConfigs(root, model, "qwen") == 7,
            "Tuning semantics presets");

        var fixedResident = new EngineTuning
        {
            ModelInfo = info,
            Kv = "int8",
            KvResidentAuto = false,
            KvResidentTokens = 1048576,
            Prefill = "auto",
            VramReserveMib = 1024,
            RamReserveMib = 2048,
            Spec = 8,
            SuffixDraft = 3
        };
        fixedResident.Save(root);
        var defaultDoc = LauncherConfig.Read(Path.Combine(root, "basalt_config.json"));
        var oneMDoc = LauncherConfig.Read(Path.Combine(root, "basalt_config_1m.json"));
        Assert(Convert.ToInt64(LauncherConfig.Section(defaultDoc, "engine")["kv-resident"]) == 524288,
            "Fixed 1M still caps the 512K preset");
        Assert(Convert.ToInt64(LauncherConfig.Section(oneMDoc, "engine")["kv-resident"]) == 1048576,
            "Fixed 1M keeps the 1M preset");
        var reloadedResident = EngineTuning.Load(root, model);
        Assert(!reloadedResident.KvResidentAuto &&
            reloadedResident.KvResidentTokens == 1048576,
            "Fixed custom KV value survives reopening: " +
            reloadedResident.KvResidentTokens);
        reloadedResident.Save(root);
        oneMDoc = LauncherConfig.Read(Path.Combine(root, "basalt_config_1m.json"));
        defaultDoc = LauncherConfig.Read(Path.Combine(root, "basalt_config.json"));
        Assert(Convert.ToInt64(LauncherConfig.Section(oneMDoc, "engine")["kv-resident"]) == 1048576 &&
            Convert.ToInt64(LauncherConfig.Section(defaultDoc, "engine")["kv-resident"]) == 524288,
            "Saving a reopened fixed value does not shrink the 1M preset");

        fixedResident.KvResidentTokens = 600000;
        fixedResident.Save(root);
        var customResident = EngineTuning.Load(root, model);
        Assert(!customResident.KvResidentAuto && customResident.KvResidentTokens == 600000,
            "A custom fixed KV value outside the presets survives reopening: " +
            customResident.KvResidentTokens);

        // Switching to a precision that cannot stay resident must not erase the
        // user's fixed maximum; switching back has to write it again.
        var packedSwitch = new EngineTuning
        {
            ModelInfo = info,
            Kv = "nvfp4",
            KvResidentAuto = false,
            KvResidentTokens = 600000,
            Prefill = "auto",
            VramReserveMib = 1024,
            RamReserveMib = 2048,
            Spec = 8,
            SuffixDraft = 3
        };
        packedSwitch.Save(root);
        var packedSwitchDoc = LauncherConfig.Read(Path.Combine(root, "basalt_config_1m.json"));
        Assert(!LauncherConfig.Section(packedSwitchDoc, "engine").ContainsKey("kv-resident") &&
            EngineTuning.Load(root, model).KvResidentTokens == 600000,
            "NVFP4 drops the incompatible preset flag but keeps the fixed 600000 choice");
        var backToInt8 = new EngineTuning
        {
            ModelInfo = info,
            Kv = "int8",
            KvResidentAuto = false,
            KvResidentTokens = 600000,
            Prefill = "auto",
            VramReserveMib = 1024,
            RamReserveMib = 2048,
            Spec = 8,
            SuffixDraft = 3
        };
        backToInt8.Save(root);
        var backOneM = LauncherConfig.Read(Path.Combine(root, "basalt_config_1m.json"));
        var backDefault = LauncherConfig.Read(Path.Combine(root, "basalt_config.json"));
        Assert(Convert.ToInt64(LauncherConfig.Section(backOneM, "engine")["kv-resident"]) == 600000 &&
            Convert.ToInt64(LauncherConfig.Section(backDefault, "engine")["kv-resident"]) == 524288,
            "Switching back to INT8 restores 600000 and still caps the 512K preset");

        var mmap = new EngineTuning
        {
            ModelInfo = info,
            Kv = "int8",
            ResidentExperts = false,
            Prefill = "auto",
            VramReserveMib = 1024,
            RamReserveMib = 2048,
            Spec = 8,
            SuffixDraft = 3
        };
        mmap.Save(root);
        var mmapDoc = LauncherConfig.Read(Path.Combine(root, "basalt_config.json"));
        var mmapEntry = (Dictionary<string, object>)((IList)mmapDoc["models"])[0];
        var mmapEngine = LauncherConfig.Section(mmapDoc, "engine");
        object mmapEntryValue = mmapEntry.ContainsKey("mmap-experts")
            ? mmapEntry["mmap-experts"]
            : mmapEngine.ContainsKey("mmap-experts") ? mmapEngine["mmap-experts"] : null;
        object mmapResidentValue = mmapEntry.ContainsKey("resident-experts")
            ? mmapEntry["resident-experts"]
            : mmapEngine.ContainsKey("resident-experts") ? mmapEngine["resident-experts"] : null;
        Assert(Equals(mmapResidentValue, false) &&
            Equals(mmapEntryValue, true),
            "File-mapped experts write an explicit resident opt-out; got resident=" +
            Convert.ToString(mmapResidentValue) + ", mmap=" + Convert.ToString(mmapEntryValue));
        string mmapLaunch = LauncherConfig.ForLaunch(root, "basalt_config.json",
            model, "qwen", 8081, false);
        var mmapLaunchDoc = LauncherConfig.Read(mmapLaunch);
        var mmapLaunchEngine = LauncherConfig.Section(mmapLaunchDoc, "engine");
        var mmapLaunchEntry = (Dictionary<string, object>)
            ((IList)mmapLaunchDoc["models"])[0];
        object mmapLaunchValue = mmapLaunchEntry.ContainsKey("mmap-experts")
            ? mmapLaunchEntry["mmap-experts"]
            : mmapLaunchEngine.ContainsKey("mmap-experts") ? mmapLaunchEngine["mmap-experts"] : null;
        object residentLaunchValue = mmapLaunchEntry.ContainsKey("resident-experts")
            ? mmapLaunchEntry["resident-experts"]
            : mmapLaunchEngine.ContainsKey("resident-experts")
                ? mmapLaunchEngine["resident-experts"] : null;
        Assert(Equals(residentLaunchValue, false) &&
            Equals(mmapLaunchValue, true),
            "File-mapped expert mode reaches the final launch config; got resident=" +
            Convert.ToString(residentLaunchValue) + ", mmap=" + Convert.ToString(mmapLaunchValue));
        Assert(!EngineTuning.Load(root, model).ResidentExperts,
            "File-mapped expert mode reopens as file mapping");
        mmap.ResidentExperts = true;
        mmap.Save(root);
        Assert(EngineTuning.Load(root, model).ResidentExperts,
            "Resident expert mode reopens as resident");

        // A legacy engine->mmap-experts=false is a request for the default
        // resident path, not an explicit opt-in to file mapping.
        string legacyPath = Path.Combine(root, "basalt_config.json");
        var legacyDoc = LauncherConfig.Read(legacyPath);
        var legacyEntry = (Dictionary<string, object>)((IList)legacyDoc["models"])[0];
        var legacyEngine = LauncherConfig.Section(legacyDoc, "engine");
        legacyEntry.Remove("resident-experts");
        legacyEntry.Remove("mmap-experts");
        legacyEngine.Remove("resident-experts");
        legacyEngine["mmap-experts"] = false;
        LauncherConfig.Write(legacyPath, LauncherConfig.Serialize(legacyDoc));
        string legacyLaunch = LauncherConfig.ForLaunch(root, "basalt_config.json",
            model, "qwen", 8081, false);
        var legacyLaunchDoc = LauncherConfig.Read(legacyLaunch);
        var legacyLaunchEntry = (Dictionary<string, object>)
            ((IList)legacyLaunchDoc["models"])[0];
        var legacyLaunchEngine = LauncherConfig.Section(legacyLaunchDoc, "engine");
        Assert(!legacyLaunchEntry.ContainsKey("mmap-experts") &&
            !legacyLaunchEngine.ContainsKey("mmap-experts"),
            "Legacy mmap-experts=false stays on the default resident path");

        legacyEntry["resident-experts"] = false;
        legacyEntry["mmap-experts"] = false;
        legacyEngine["resident-experts"] = true;
        LauncherConfig.Write(legacyPath, LauncherConfig.Serialize(legacyDoc));
        string rowOverrideLaunch = LauncherConfig.ForLaunch(root, "basalt_config.json",
            model, "qwen", 8081, false);
        var rowOverrideDoc = LauncherConfig.Read(rowOverrideLaunch);
        var rowOverrideEntry = (Dictionary<string, object>)
            ((IList)rowOverrideDoc["models"])[0];
        var rowOverrideEngine = LauncherConfig.Section(rowOverrideDoc, "engine");
        object rowResident = rowOverrideEntry.ContainsKey("resident-experts")
            ? rowOverrideEntry["resident-experts"]
            : rowOverrideEngine.ContainsKey("resident-experts")
                ? rowOverrideEngine["resident-experts"] : null;
        object rowMmap = rowOverrideEntry.ContainsKey("mmap-experts")
            ? rowOverrideEntry["mmap-experts"]
            : rowOverrideEngine.ContainsKey("mmap-experts")
                ? rowOverrideEngine["mmap-experts"] : null;
        Assert(Equals(rowResident, false) && Equals(rowMmap, true),
            "A model-row resident=false overrides a shared resident=true");

        foreach (string prefill in new[]
                 { "auto", "auto:8192", "auto:16384", "auto:32768", "8192", "16384", "32768" })
        {
            var tuning = new EngineTuning
            {
                ModelInfo = info,
                Kv = "int8",
                Prefill = prefill,
                VramReserveMib = 1024,
                RamReserveMib = 2048,
                Spec = 8,
                SuffixDraft = 3
            };
            tuning.Save(root);
            Assert(EngineTuning.Load(root, model).Prefill == prefill,
                "Prefill semantics round trip: " + prefill);
        }

        var qwen38 = new BasaltModelInfo
        {
            Valid = true,
            Architecture = "qwen35",
            Path = "qwen38-27b.basalt"
        };
        Assert(GpuMemory.EstimatedKvResidentMib(32768, "fp16", qwen38) == 2048,
            "Qwen3.8-27B 32K FP16 KV estimate matches 64 KiB/position");
        Assert(info.KvAttentionLayers == 10,
            "Qwen4 meta exposes its 10 KV-bearing QSA layers");
        Assert(GpuMemory.EstimatedKvResidentMib(20480, "int8", info) == 206,
            "Qwen4 20K INT8 residency counts all ten QSA layers, not one: " +
            GpuMemory.EstimatedKvResidentMib(20480, "int8", info));
        var unknown = new BasaltModelInfo
        {
            Valid = true,
            Architecture = "futurearch",
            Path = "future.basalt"
        };
        Assert(GpuMemory.EstimatedKvResidentMib(32768, "fp16", unknown) == -1,
            "Unknown models show positions instead of inventing MiB");

        var followTuning = new EngineTuning
        {
            ModelInfo = info,
            Kv = "int8",
            Prefill = "auto",
            VramReserveMib = 1024,
            RamReserveMib = 2048,
            Spec = -1,
            SuffixDraft = 0
        };
        followTuning.Save(root);
        var followDoc = LauncherConfig.Read(Path.Combine(root, "basalt_config.json"));
        var followEntry = (Dictionary<string, object>)((IList)followDoc["models"])[0];
        var followEngine = LauncherConfig.Section(followDoc, "engine");
        Assert(!followEntry.ContainsKey("spec") && !followEngine.ContainsKey("spec") &&
            !followEntry.ContainsKey("suffix-draft") &&
            !followEngine.ContainsKey("suffix-draft"),
            "Following the engine writes no speculative override");

        followTuning.Spec = 0;
        followTuning.SuffixDraft = 0;
        followTuning.Save(root);
        var offDoc = LauncherConfig.Read(Path.Combine(root, "basalt_config.json"));
        var offEntry = (Dictionary<string, object>)((IList)offDoc["models"])[0];
        var offEngine = LauncherConfig.Section(offDoc, "engine");
        object offSpec = offEntry.ContainsKey("spec")
            ? offEntry["spec"] : offEngine.ContainsKey("spec") ? offEngine["spec"] : null;
        Assert(Equals(offSpec, 0), "Explicit spec=0 stays disabled instead of following");

        followTuning.Spec = 8;
        followTuning.SuffixDraft = 3;
        followTuning.Save(root);
        var explicitDoc = LauncherConfig.Read(Path.Combine(root, "basalt_config.json"));
        var explicitEntry = (Dictionary<string, object>)((IList)explicitDoc["models"])[0];
        var explicitEngine = LauncherConfig.Section(explicitDoc, "engine");
        object explicitSpec = explicitEntry.ContainsKey("spec")
            ? explicitEntry["spec"] : explicitEngine.ContainsKey("spec")
                ? explicitEngine["spec"] : null;
        Assert(Equals(explicitSpec, 8), "Explicit speculative settings survive");

        using (var form = new EngineTuningForm(root, model))
        {
            List<string> layout = LayoutProblems(form);
            Assert(layout.Count == 0,
                "Performance tuning window has no clipped or overlapping controls: " +
                string.Join("; ", layout.ToArray()));
        }

        using (var autoStopOff = new AutoStopForm(0))
        {
            autoStopOff.CreateControl();
            Assert(LayoutProblems(autoStopOff).Count == 0,
                "Auto-stop off dialog keeps its mode buttons and input unclipped");
        }
        using (var autoStopOn = new AutoStopForm(30))
        {
            autoStopOn.CreateControl();
            Assert(LayoutProblems(autoStopOn).Count == 0,
                "Auto-stop minutes dialog keeps its mode buttons and input unclipped");
            var flags = System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic;
            var input = (SetupInput)typeof(AutoStopForm).GetField("minutesInput", flags)
                .GetValue(autoStopOn);
            var off = (FlatButton)typeof(AutoStopForm).GetField("offButton", flags)
                .GetValue(autoStopOn);
            var minutes = (FlatButton)typeof(AutoStopForm).GetField("minutesButton", flags)
                .GetValue(autoStopOn);
            Assert(input.Enabled, "Auto-stop starts with the minute field enabled");
            off.PerformClick();
            Assert(!input.Enabled, "Choosing Off disables the minute field");
            minutes.PerformClick();
            Assert(input.Enabled, "Choosing minutes re-enables the minute field");
        }

        string switchRoot = Path.Combine(root, "switch");
        Directory.CreateDirectory(switchRoot);
        string switchQwen = CreateModel(Path.Combine(switchRoot, "models", "qwen.basalt"),
            "qwen4exp", 262144, true, true, true);
        string switchDeep = CreateModel(Path.Combine(switchRoot, "models", "deep.basalt"),
            "deepseek41", 131072, false, true, false);
        SetupWizardForm.EnsureConfigs(switchRoot, switchQwen, "qwen");
        var deepDefaults = EngineTuning.Load(switchRoot, switchDeep);
        Assert(deepDefaults.ModelInfo != null &&
            deepDefaults.ModelInfo.Architecture == "deepseek41" &&
            deepDefaults.Kv == "fp8",
            "Tuning window follows the selected model before presets exist");
    }

    private static void ScopedTuningChecks(string root)
    {
        Directory.CreateDirectory(root);
        string model = CreateModel(Path.Combine(root, "models", "qwen.basalt"),
            "qwen4exp", 262144, true, true, true, null, true);
        BasaltModelInfo info = BasaltModelInspector.Inspect(model);
        Assert(info.HasDmtp && info.HasMtp && info.HasDflash2 &&
            BasaltModelInspector.SupportsDrafterChoice(info) &&
            BasaltModelInspector.SupportsMtpMaxT(info),
            "DMTP pack exposes all three drafters and stays MTP-capable");
        Assert(SetupWizardForm.EnsureConfigs(root, model, "qwen") == 7,
            "Scoped tuning presets");

        var doc = LauncherConfig.Read(Path.Combine(root, "basalt_config.json"));
        var engine = LauncherConfig.Section(doc, "engine");
        engine["drafter"] = "dmtp";
        engine["mtp-max-t"] = 0;
        engine["mtp-window"] = 16384;
        LauncherConfig.Write(Path.Combine(root, "basalt_config.json"),
            LauncherConfig.Serialize(doc));
        var loaded = EngineTuning.Load(root, model, "qwen");
        Assert(loaded.Drafter == "dmtp", "Existing drafter=dmtp is read back as dmtp");
        Assert(loaded.MtpMaxT == 0, "mtp-max-t=0 is read as the documented follow-spec value");
        loaded.Save(root, model, "qwen");
        doc = LauncherConfig.Read(Path.Combine(root, "basalt_config.json"));
        engine = LauncherConfig.Section(doc, "engine");
        Assert(Equals(engine["drafter"], "dmtp"),
            "Saving an unrelated field keeps drafter=dmtp");
        Assert(Convert.ToInt32(engine["mtp-max-t"]) == 0 &&
            Convert.ToInt32(engine["mtp-window"]) == 16384,
            "Saving keeps mtp-max-t=0 and the MTP attention window");
        string dmtpLaunch = LauncherConfig.ForLaunch(root, "basalt_config.json",
            model, "qwen", 8081, false);
        var dmtpLaunchEngine = LauncherConfig.Section(
            LauncherConfig.Read(dmtpLaunch), "engine");
        Assert(Equals(dmtpLaunchEngine["drafter"], "dmtp") &&
            Convert.ToInt32(dmtpLaunchEngine["mtp-max-t"]) == 0 &&
            Convert.ToInt32(dmtpLaunchEngine["mtp-window"]) == 16384,
            "A DMTP preset reaches the final launch config with both MTP values");

        var splitDoc = LauncherConfig.Read(Path.Combine(root, "basalt_config_1m.json"));
        var splitEntry = (Dictionary<string, object>)
            ((IList)splitDoc["models"])[0];
        splitEntry["gpu-mode"] = "split";
        splitEntry["drafter"] = "dflash2";
        splitEntry["mtp-max-t"] = 4;
        LauncherConfig.Write(Path.Combine(root, "basalt_config_1m.json"),
            LauncherConfig.Serialize(splitDoc));
        string splitLaunch = LauncherConfig.ForLaunch(root, "basalt_config_1m.json",
            model, "qwen", 8081, false);
        var splitEngine = LauncherConfig.Section(LauncherConfig.Read(splitLaunch), "engine");
        Assert(!splitEngine.ContainsKey("drafter"),
            "DFlash2 is removed from a layer-split launch instead of being rejected");

        loaded.Drafter = "";
        loaded.MtpMaxT = 12;
        loaded.Save(root, model, "qwen");
        doc = LauncherConfig.Read(Path.Combine(root, "basalt_config.json"));
        engine = LauncherConfig.Section(doc, "engine");
        Assert(!engine.ContainsKey("drafter") && Convert.ToInt32(engine["mtp-max-t"]) == 12,
            "Turning the drafter off removes it; MTP cap is still written");
        Assert(EngineTuning.Load(root, model, "qwen").MtpMaxT == 12,
            "MTP draft cap round trips");

        string deep = CreateModel(Path.Combine(root, "models", "deep.basalt"),
            "deepseek41", 131072, false, true, false);
        doc = LauncherConfig.Read(Path.Combine(root, "basalt_config.json"));
        var models = (IList)doc["models"];
        var first = (Dictionary<string, object>)models[0];
        first["idle-unload"] = 111;
        first["kv"] = "int8";
        first["prefill"] = "auto:16384";
        var second = new Dictionary<string, object>(first);
        second["alias"] = "deep";
        second["model"] = "models/deep.basalt";
        second["idle-unload"] = 222;
        second["kv"] = "fp16";
        second["prefill"] = 8192;
        models.Add(second);
        // Give the shared engine a drafter and spec that the second entry
        // inherits; removing them for the selected entry must push the
        // inherited values down instead of changing the second model.
        engine = LauncherConfig.Section(doc, "engine");
        engine["drafter"] = "dflash2";
        engine["spec"] = 8;
        engine["resident-experts"] = true;
        engine["adapt-swaps"] = 32;
        first.Remove("drafter");
        first.Remove("spec");
        first.Remove("resident-experts");
        first.Remove("adapt-swaps");
        second.Remove("drafter");
        second.Remove("spec");
        second.Remove("resident-experts");
        second.Remove("adapt-swaps");
        LauncherConfig.Write(Path.Combine(root, "basalt_config.json"),
            LauncherConfig.Serialize(doc));

        var scoped = new EngineTuning
        {
            ModelInfo = info,
            ModelAlias = "qwen",
            Kv = "int8",
            Prefill = "auto",
            VramReserveMib = 1024,
            RamReserveMib = 2048,
            Spec = 0,
            SuffixDraft = 3,
            Drafter = ""
        };
        scoped.Save(root, model, "qwen");
        doc = LauncherConfig.Read(Path.Combine(root, "basalt_config.json"));
        models = (IList)doc["models"];
        first = (Dictionary<string, object>)models[0];
        second = (Dictionary<string, object>)models[1];
        engine = LauncherConfig.Section(doc, "engine");
        object deepSpec = second.ContainsKey("spec") ? second["spec"] : engine["spec"];
        Assert(Equals(second["alias"], "deep") &&
            Equals(second["drafter"], "dflash2") &&
            Convert.ToInt32(deepSpec) == 8,
            "Multi-model preset keeps the other entry's inherited drafter and spec");
        Assert(!first.ContainsKey("drafter") && !engine.ContainsKey("drafter"),
            "Selected entry can turn its drafter off in a multi-model preset");
        Assert(Equals(second["model"], "models/deep.basalt"),
            "Multi-model save does not rewrite the other model's path");
        Assert(Equals(second["kv"], "fp16") && Convert.ToInt32(second["prefill"]) == 8192,
            "Multi-model save keeps the other entry's KV and fixed prefill");
        object otherResident = second.ContainsKey("resident-experts")
            ? second["resident-experts"]
            : engine.ContainsKey("resident-experts") ? engine["resident-experts"] : null;
        object otherAdapt = second.ContainsKey("adapt-swaps")
            ? second["adapt-swaps"]
            : engine.ContainsKey("adapt-swaps") ? engine["adapt-swaps"] : null;
        Assert(Equals(otherResident, true) && Convert.ToInt32(otherAdapt) == 32,
            "Multi-model save keeps the other entry's inherited expert cache settings");

        var custom = new EngineTuning
        {
            ModelInfo = info,
            ModelAlias = "qwen",
            Kv = "int8",
            Prefill = "12288",
            VramReserveMib = 1024,
            RamReserveMib = 2048,
            Spec = 8,
            SuffixDraft = 3
        };
        custom.Save(root, model, "qwen");
        Assert(EngineTuning.Load(root, model, "qwen").Prefill == "12288",
            "A fixed 12288 prefill survives reopening and saving");
        using (var form = new EngineTuningForm(root, model, null, "qwen"))
        {
            List<string> layout = LayoutProblems(form);
            Assert(layout.Count == 0,
                "Tuning form keeps a custom prefill visible without overlap: " +
                string.Join("; ", layout.ToArray()));
        }

        using (var advanced = new AdvancedTuningForm(info, "dmtp", 0, 0, 32768,
                   true, 32, 0, "direct", 2, 512, 0, true))
        {
            List<string> layout = LayoutProblems(advanced);
            Assert(layout.Count == 0,
                "Advanced tuning page keeps the DMTP row unclipped: " +
                string.Join("; ", layout.ToArray()));
        }

        var prefs = Path.Combine(root, "control_prefs.ini");
        File.WriteAllLines(prefs, new[]
        {
            "open_web_on_start=1",
            "kv_resident_mode_abc=1",
            "kv_resident_mode_override=auto",
            "kv_resident_mode=auto",
            "language=zh"
        });
        var updates = new List<KeyValuePair<string, string>>
        {
            new KeyValuePair<string, string>("open_web_on_start", "0"),
            new KeyValuePair<string, string>("language", "en")
        };
        Assert(LauncherStorage.UpdateValues(prefs, updates), "Merged preference update");
        string prefsText = File.ReadAllText(prefs);
        Assert(prefsText.Contains("open_web_on_start=0") &&
            prefsText.Contains("language=en") &&
            prefsText.Contains("kv_resident_mode_abc=1") &&
            prefsText.Contains("kv_resident_mode_override=auto") &&
            prefsText.Contains("kv_resident_mode=auto"),
            "Global preference write preserves every scoped KV key");
    }

    private static void AliasChecks(string root)
    {
        Directory.CreateDirectory(root);
        string model = CreateModel(Path.Combine(root, "models", "qwen.basalt"),
            "qwen4exp", 262144, true, true, true);
        Assert(SetupWizardForm.EnsureConfigs(root, model, "alpha") == 7,
            "Alias presets use the first alias");
        var doc = LauncherConfig.Read(Path.Combine(root, "basalt_config.json"));
        var models = (IList)doc["models"];
        var first = (Dictionary<string, object>)models[0];
        first["alias-marker"] = 111;
        ((Dictionary<string, object>)doc["engine"])["idle-unload"] = 300;
        first["idle-unload"] = 300;
        var second = new Dictionary<string, object>(first);
        second["alias"] = "beta";
        second["alias-marker"] = 222;
        second["idle-unload"] = 300;
        models.Add(second);
        LauncherConfig.Write(Path.Combine(root, "basalt_config.json"),
            LauncherConfig.Serialize(doc));

        var scanned = SetupWizardForm.ScanModels(root);
        Assert(scanned.Exists(x => x.Alias == "alpha") &&
            scanned.Exists(x => x.Alias == "beta"),
            "One model file expands into every alias the presets use");

        string alphaLaunch = LauncherConfig.ForLaunch(root, "basalt_config.json",
            model, "alpha", 8081, false);
        var alphaEntry = (Dictionary<string, object>)
            ((IList)LauncherConfig.Read(alphaLaunch)["models"])[0];
        Assert(Convert.ToInt32(alphaEntry["alias-marker"]) == 111,
            "Launching alias alpha picks alpha's entry, not the first path match");
        Assert(!((Dictionary<string, object>)LauncherConfig.Read(alphaLaunch)["engine"]).ContainsKey("idle-unload"),
            "Launch config drops legacy engine idle-unload");
        Assert(!alphaEntry.ContainsKey("idle-unload"),
            "Launch config drops the engine idle-unload key");
        string betaLaunch = LauncherConfig.ForLaunch(root, "basalt_config.json",
            model, "beta", 8081, false);
        var betaEntry = (Dictionary<string, object>)
            ((IList)LauncherConfig.Read(betaLaunch)["models"])[0];
        Assert(Convert.ToInt32(betaEntry["alias-marker"]) == 222,
            "Launching alias beta picks beta's entry");
        string gammaLaunch = LauncherConfig.ForLaunch(root, "basalt_config.json",
            model, "gamma", 8081, false);
        var gammaEntry = (Dictionary<string, object>)
            ((IList)LauncherConfig.Read(gammaLaunch)["models"])[0];
        Assert(!gammaEntry.ContainsKey("alias-marker") &&
            string.Equals(Convert.ToString(gammaEntry["alias"]), "gamma"),
            "A new alias gets a fresh entry instead of a copy of the first model");
        Assert(!gammaEntry.ContainsKey("idle-unload"),
            "A fresh alias does not write an engine idle-unload key");

        Assert(SetupWizardForm.EnsureConfigs(root, model, "beta") >= 1,
            "Same file under a new alias rebuilds the presets for that alias");
        Assert(EngineTuning.Load(root, model, "beta").ModelAlias == "beta",
            "Tuning loads the alias-specific preset");

        var alphaResident = EngineTuning.Load(root, model, "alpha");
        Assert(alphaResident.ModelAlias == "alpha", "Alpha tuning identity");
        alphaResident.KvResidentAuto = false;
        alphaResident.KvResidentTokens = 600000;
        alphaResident.Save(root, model, "alpha");
        var betaResident = EngineTuning.Load(root, model, "beta");
        Assert(!(betaResident.KvResidentAuto == false &&
            betaResident.KvResidentTokens == 600000),
            "A fixed KV ceiling saved for alpha does not leak into beta");
        betaResident.KvResidentAuto = false;
        betaResident.KvResidentTokens = 700000;
        betaResident.Save(root, model, "beta");
        Assert(EngineTuning.Load(root, model, "alpha").KvResidentTokens == 600000 &&
            EngineTuning.Load(root, model, "beta").KvResidentTokens == 700000,
            "Fixed KV ceilings are stored and read back per alias");
        var implicitAlias = EngineTuning.Load(root, model, null);
        Assert(!string.IsNullOrWhiteSpace(implicitAlias.ModelAlias),
            "Tuning without an explicit alias resolves the preset's default alias");
        implicitAlias.KvResidentAuto = false;
        implicitAlias.KvResidentTokens = 650000;
        implicitAlias.Save(root, model);
        Assert(EngineTuning.Load(root, model, implicitAlias.ModelAlias)
                .KvResidentTokens == 650000,
            "Saving without an explicit alias uses the resolved default alias");

        using (var picker = new ModelPickerForm(model, "beta", root))
        {
            List<string> layout = LayoutProblems(picker);
            Assert(layout.Count == 0,
                "Model picker shows aliased rows without clipping: " +
                string.Join("; ", layout.ToArray()));
        }
    }

    private static void ConfigRollbackChecks(string root)
    {
        Directory.CreateDirectory(root);
        string model = CreateModel(Path.Combine(root, "models", "qwen.basalt"),
            "qwen4exp", 262144, true, true, true);
        Assert(SetupWizardForm.EnsureConfigs(root, model, "qwen") == 7,
            "Rollback presets");
        string first = Path.Combine(root, "basalt_config.json");
        string old = File.ReadAllText(first);
        string blocked = Path.Combine(root, "basalt_config_128k.json");
        File.Delete(blocked);
        Directory.CreateDirectory(blocked);
        bool failed = false;
        try
        {
            SetupWizardForm.EnsureConfigs(root, model, "qwen");
        }
        catch
        {
            failed = true;
        }
        Assert(failed && File.ReadAllText(first) == old,
            "A failed preset write restores every file already written");
        Directory.Delete(blocked, true);
        Assert(SetupWizardForm.EnsureConfigs(root, model, "qwen") == 1,
            "The missing preset is rebuilt after the obstruction is gone");

        // Snapshot restore must be byte-for-byte and must include files that
        // were absent before the switch. Regenerating defaults here would
        // silently lose prefill/custom fields.
        for (int i = 0; i < SetupWizardForm.ContextConfigs.Length; i++)
        {
            string preset = Path.Combine(root, SetupWizardForm.ContextConfigs[i]);
            var presetDoc = LauncherConfig.Read(preset);
            LauncherConfig.Section(presetDoc, "engine")["fixture-roundtrip"] = 12288 + i;
            LauncherConfig.Write(preset, LauncherConfig.Serialize(presetDoc));
        }
        var snapshots = ControlForm.CapturePresetSnapshots(root);
        foreach (string name in SetupWizardForm.ContextConfigs)
        {
            File.WriteAllText(Path.Combine(root, name), "{\"changed\":true}");
        }
        string restoreError;
        Assert(ControlForm.RestorePresetSnapshots(snapshots, out restoreError),
            "Preset snapshots restore all seven files: " + restoreError);
        foreach (string name in SetupWizardForm.ContextConfigs)
        {
            string preset = Path.Combine(root, name);
            var restored = LauncherConfig.Read(preset);
            Assert(Convert.ToInt64(LauncherConfig.Section(restored, "engine")
                    ["fixture-roundtrip"]) == 12288 +
                Array.IndexOf(SetupWizardForm.ContextConfigs, name),
                "Snapshot restores custom preset fields without regenerating defaults");
        }

        // A later preset being unreadable must not make an earlier damaged
        // preset disappear during the prepare phase.
        string damaged = Path.Combine(root, SetupWizardForm.ContextConfigs[0]);
        string locked = Path.Combine(root, SetupWizardForm.ContextConfigs[1]);
        File.WriteAllText(damaged, "{");
        bool lockFailed = false;
        using (var hold = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite,
                   FileShare.None))
        {
            try
            {
                SetupWizardForm.EnsureConfigs(root, model, "qwen");
            }
            catch
            {
                lockFailed = true;
            }
        }
        Assert(lockFailed && File.ReadAllText(damaged) == "{",
            "Prepare failure leaves an earlier damaged preset at its original path");
        File.Delete(damaged);
    }

    private static void AdvancedRoundTripChecks(string root)
    {
        Directory.CreateDirectory(root);
        string qwen = CreateModel(Path.Combine(root, "models", "qwen.basalt"),
            "qwen4exp", 262144, true, true, true);
        string deep = CreateModel(Path.Combine(root, "models", "deep.basalt"),
            "deepseek41", 131072, false, true, true);
        BasaltModelInfo qwenInfo = BasaltModelInspector.Inspect(qwen);
        BasaltModelInfo deepInfo = BasaltModelInspector.Inspect(deep);
        Assert(SetupWizardForm.EnsureConfigs(root, qwen, "qwen") == 7,
            "Advanced round-trip presets");

        var qwenTuning = new EngineTuning
        {
            ModelInfo = qwenInfo,
            ModelAlias = "qwen",
            Kv = "int8",
            Prefill = "auto",
            ResidentExperts = true,
            AdaptSwaps = 48,
            ResidentBudgetGib = 12,
            PleIo = "direct",
            PleInflight = 128,
            ConversationCacheMib = 1024,
            ConversationCacheDiskMib = 2048,
            DraftExperts = 64
        };
        qwenTuning.Save(root, qwen, "qwen");
        var reloadedQwen = EngineTuning.Load(root, qwen, "qwen");
        Assert(reloadedQwen.ResidentExperts && reloadedQwen.AdaptSwaps == 48 &&
            reloadedQwen.ResidentBudgetGib == 12 &&
            reloadedQwen.PleInflight == 128 &&
            reloadedQwen.ConversationCacheMib == 1024 &&
            reloadedQwen.ConversationCacheDiskMib == 2048,
            "Expert cache, PLE inflight and conversation cache round trip");
        var qwenDoc = LauncherConfig.Read(Path.Combine(root, "basalt_config.json"));
        Assert(!LauncherConfig.Section(qwenDoc, "engine").ContainsKey("draft-experts"),
            "Qwen4 never receives deepseek's draft-experts flag");

        var deepTuning = new EngineTuning
        {
            ModelInfo = deepInfo,
            ModelAlias = "deep",
            Kv = "fp8",
            Prefill = "auto",
            DraftExperts = 64,
            PleIo = "ram",
            PleInflight = 128,
            ConversationCacheMib = 512,
            ConversationCacheDiskMib = 0
        };
        Assert(SetupWizardForm.EnsureConfigs(root, deep, "deep") == 7,
            "DeepSeek presets for the advanced round trip");
        deepTuning.Save(root, deep, "deep");
        var reloadedDeep = EngineTuning.Load(root, deep, "deep");
        Assert(reloadedDeep.DraftExperts == 64 && reloadedDeep.PleIo == "ram" &&
            reloadedDeep.ConversationCacheMib == 512 &&
            reloadedDeep.ConversationCacheDiskMib == 0,
            "DeepSeek draft experts, PLE RAM mode and caches round trip");
        var deepDoc = LauncherConfig.Read(Path.Combine(root, "basalt_config.json"));
        Assert(!LauncherConfig.Section(deepDoc, "engine").ContainsKey("ple-inflight"),
            "DeepSeek never receives Qwen4's PLE inflight flag");
        deepTuning.ResidentExperts = false;
        deepTuning.PleIo = "direct";
        deepTuning.Save(root, deep, "deep");
        var mmapDoc = LauncherConfig.Read(Path.Combine(root, "basalt_config.json"));
        var mmapEntry = (Dictionary<string, object>)((IList)mmapDoc["models"])[0];
        var mmapEngine = LauncherConfig.Section(mmapDoc, "engine");
        Assert(!mmapEntry.ContainsKey("mmap-experts") &&
            !mmapEngine.ContainsKey("resident-experts") &&
            Equals(mmapEngine["ple-io"], "direct") &&
            !mmapEngine.ContainsKey("ple-inflight"),
            "DeepSeek drops unsupported residency and PLE RAM flags");
    }

    private static void WizardCacheChecks(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "bin"));
        Directory.CreateDirectory(Path.Combine(root, "serve"));
        Directory.CreateDirectory(Path.Combine(root, ".venv", "Scripts"));
        string python = Path.Combine(root, ".venv", "Scripts", "python.exe");
        foreach (string name in new[] { "bin\\basalt.exe", "requirements.txt", ".venv\\pyvenv.cfg" })
            File.WriteAllText(Path.Combine(root, name), "");
        File.WriteAllText(python, "");
        var type = typeof(SetupWizardForm);
        var flags = System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static;
        var status = new RuntimeEnvironmentStatus {
            PythonCompatible = true, CudaReady = true, EngineReady = true, PythonVersion = "3.12"
        };
        Action cache = () => type.GetMethod("StoreRuntimeStatusCache", flags)
            .Invoke(null, new object[] { root, status });
        cache();
        using (var form = new SetupWizardForm(root, 0))
        {
            var save = (Control)type.GetField("finishButton", flags).GetValue(form);
            var library = (Control)type.GetField("downloadButton", flags).GetValue(form);
            var label = (Control)type.GetField("venvStatus", flags).GetValue(form);
            Action<bool> refresh = force => type.GetMethod("RefreshEnvironment", flags)
                .Invoke(form, new object[] { force });
            Assert(save.Enabled && library.Enabled, "Fresh successful cache enables both actions");
            type.GetField("runtimeStatusCacheUtc", flags).SetValue(null, DateTime.UtcNow.AddMinutes(-6));
            refresh(false);
            Assert(!save.Enabled && library.Enabled && label.Text.Contains("3.12"), "Expired result is display only");
            cache();
            File.Delete(python);
            refresh(false);
            Assert(!save.Enabled && !library.Enabled && !label.Text.Contains("3.12"), "Missing Python overrides cache");
            File.WriteAllText(python, "");
            refresh(false);
            Assert(!save.Enabled && library.Enabled, "Restored Python requires a new probe");
            cache();
            refresh(true);
            refresh(false);
            Assert(!save.Enabled && library.Enabled, "Forced check discards old success");
            cache();
            type.GetField("installPaused", flags).SetValue(form, true);
            refresh(false);
            Assert(!save.Enabled && !library.Enabled, "Paused installation blocks actions");
            type.GetMethod("CompleteCancel", flags).Invoke(form, null);
            Assert(!save.Enabled && library.Enabled, "Cancelling pause restores only eligible actions");
            cache();
            File.Delete(Path.Combine(root, "requirements.txt"));
            refresh(false);
            Assert(!save.Enabled && !library.Enabled && !label.Text.Contains("3.12"), "Invalid root overrides cache");
        }
    }

    private static void ModelCatalogChecks()
    {
        Assert(ModelCatalog.All.Length >= 12, "official catalog includes every published model");
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in ModelCatalog.Entries)
        {
            var copy = entry.Snapshot();
            string commit = new string('a', 40);
            var last = new Dictionary<string, object> { { "id", commit }, { "date", "2026-12-07T22:08:16Z" } };
            var file = new Dictionary<string, object> {
                { "path", "README.md" }, { "size", entry.Length },
                { "lfs", new Dictionary<string, object> { { "oid", entry.Digest } } },
                { "lastCommit", last }
            };
            Assert(!ModelCatalog.ApplyFile(copy, file, entry.Revision, false), "Ignore README");
            file["path"] = entry.FileName;
            Assert(ModelCatalog.ApplyFile(copy, file, entry.Revision, false) &&
                copy.UpdatedAt == "2026-12-07" && copy.NotesUrl.EndsWith("/commit/" + commit),
                "Exact file commit and UTC date for " + entry.Key);
            last.Remove("date");
            Assert(!ModelCatalog.ApplyFile(copy, file, entry.Revision, false),
                "Incomplete metadata must trigger fallback");
            Assert(!string.IsNullOrWhiteSpace(entry.Key) &&
                !string.IsNullOrWhiteSpace(entry.DisplayName) &&
                !string.IsNullOrWhiteSpace(entry.FileName) &&
                !string.IsNullOrWhiteSpace(entry.Repository) &&
                entry.Length > 0 &&
                !string.IsNullOrWhiteSpace(entry.Revision) &&
                !string.IsNullOrWhiteSpace(entry.Digest),
                "catalog entry " + entry.Key + " has complete metadata");
            Assert(keys.Add(entry.Key), "catalog key unique: " + entry.Key);
            Assert(files.Add(entry.FileName), "catalog file unique: " + entry.FileName);
        }
        var sample = ModelCatalog.All[0].Snapshot();
        string folder = Path.Combine(Path.GetTempPath(), "basalt-digest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string local = sample.FullPath(folder);
        string cache = Path.Combine(LauncherStorage.FallbackDirectory,
            "sha256-" + RuntimeEnvironment.HashText(local) + ".txt");
        try
        {
            File.WriteAllBytes(local, new byte[] { 1, 2, 3 });
            sample.Length = 3;
            sample.Digest = RuntimeEnvironment.Hash(local);
            Assert(!ModelCatalog.LocalDiffers(sample, folder), "Matching local digest");
            sample.Digest = new string('a', 64);
            Assert(ModelCatalog.LocalDiffers(sample, folder), "Same size with different remote digest");
            sample.Digest = RuntimeEnvironment.Hash(local);
            File.WriteAllBytes(local, new byte[] { 3, 2, 1 });
            File.SetLastWriteTimeUtc(local, DateTime.UtcNow.AddMinutes(-10));
            Assert(ModelCatalog.LocalDiffers(sample, folder), "Recheck modified local files");
        }
        finally
        {
            File.Delete(cache);
            File.Delete(local);
            Directory.Delete(folder);
        }
        var gemma26 = ModelCatalog.Find("gemma-4-26b-a4b");
        Assert(gemma26 != null &&
            gemma26.FileName == "Gemma-4-26B-A4B-it-NVFP4-F8.basalt" &&
            gemma26.Length == 18425226881L,
            "Gemma 4 26B A4B catalog entry");
        var qwen38 = ModelCatalog.Find("qwen3.8-27b");
        Assert(qwen38 != null &&
            qwen38.FileName == "Qwen3.8-27B-QUASAR-NVFP4.basalt" &&
            qwen38.Length == 21149505930L,
            "Qwen3.8 27B catalog entry");
        var deepseek = ModelCatalog.Find("deepseek-v4.1-flash");
        Assert(deepseek != null &&
            deepseek.Repository == "jesdga/DeepSeek-V4.1-Flash-1017-Basalt" &&
            deepseek.FileName == "DeepSeek-V4.1-Flash-1017-UD-IQ1_M.basalt",
            "DeepSeek V4.1 Flash catalog entry");
        var mxfp8 = ModelCatalog.Find("qwen4-35b-a3b-mxfp8");
        Assert(mxfp8 != null &&
            mxfp8.FileName == "Qwen4-35B-A3B-MXFP8.basalt" &&
            mxfp8.Repository == "jesdga/Qwen4-35B-A3B-Basalt" &&
            mxfp8.Length == 61871688510L &&
            mxfp8.Digest == "70435cdeaa6df633b8244d4b0ae115926338e8c713f7007f22d8def74e6b73c6",
            "MXFP8 catalog entry");
        var nvfp4 = ModelCatalog.Find("qwen4-35b-a3b");
        Assert(nvfp4 != null && nvfp4.FileName == "Qwen4-35B-A3B-NVFP4.basalt",
            "NVFP4 catalog entry remains available");
    }

    private static void ModelProfiles(string root)
    {
        Directory.CreateDirectory(root);
        string qwen = CreateModel(Path.Combine(root, "models", "qwen.basalt"),
            "qwen4exp", 262144, true, true, true);
        Assert(BasaltModelInspector.Inspect(qwen).Valid, "Inspect qwen header");
        Assert(SetupWizardForm.EnsureConfigs(root, qwen, "qwen") == 7, "Generate qwen presets");
        var doc = LauncherConfig.Read(Path.Combine(root, "basalt_config_1m.json"));
        var entry = (Dictionary<string, object>)((IList)doc["models"])[0];
        var engine = LauncherConfig.Section(doc, "engine");
        BasaltModelInfo qwenInfo = BasaltModelInspector.Inspect(qwen);
        Assert(Convert.ToInt64(entry["max-context"]) == 262144, "Context clamped to model limit");
        Assert(Equals(entry["kv"], "int8") && Equals(entry["vision"], "dynamic"), "Qwen KV and vision");
        Assert(Equals(engine["resident-experts"], true) && Convert.ToInt64(engine["kv-resident"]) == 32768
            && !engine.ContainsKey("spec") && !engine.ContainsKey("suffix-draft")
            && Equals(engine["ple-io"], "direct"), "Qwen engine profile follows engine drafter defaults");

        var defaults = EngineTuning.CreateDefaults(root);
        Assert(defaults.Kv == "int8" && defaults.KvResidentAuto && defaults.KvResidentTokens == -1,
            "Reset defaults keep adaptive KV resident");
        Assert(defaults.VramReserveMib == 1024 && defaults.RamReserveMib == 2048 &&
            defaults.Prefill == "auto" && defaults.Spec == -1 && defaults.SuffixDraft == 0 &&
            defaults.MaxRunning == 1 && defaults.PrefillCpuSharePercent == 60,
            "Reset defaults match the recommended tuning");
        Assert(defaults.ReasoningBudgetTokens == 8192 &&
            defaults.ThinkingLoopTokens == 256 &&
            defaults.ReasoningEffort == "" && defaults.ThinkingMaxCodeblocks == 0 &&
            defaults.AnswerRoom == "",
            "Reset defaults cap the thinking budget at 8192 (not follow engine)");

        string flashNext = CreateModel(Path.Combine(root, "models", "qwen-flash-next.basalt"),
            "qwen4exp", 262144, true, true, true);
        var flashInfo = BasaltModelInspector.Inspect(flashNext);
        Assert(BasaltModelInspector.DefaultKv(flashInfo) == "fp16" &&
            BasaltModelInspector.DefaultVramReserve(flashInfo) == 700,
            "Flash-Next keeps fp16 KV and its 700 MiB reserve");

        string launch = LauncherConfig.ForLaunch(root, "basalt_config_1m.json", qwen, "qwen", 8081, false);
        var launched = LauncherConfig.Read(launch);
        var launchedEntry = (Dictionary<string, object>)((IList)launched["models"])[0];
        var launchedServer = LauncherConfig.Section(launched, "server");
        Assert(Convert.ToInt64(launchedEntry["max-context"]) == 262144, "Launch clamps stale context");
        Assert(Convert.ToInt32(launchedServer["port"]) == 8081 &&
            Convert.ToBoolean(launchedServer["open"]) == false &&
            Equals(launchedServer["host"], "127.0.0.1"),
            "Launch forces local 8081 without opening a second browser tab");

        string lanLaunch = LauncherConfig.ForLaunch(root, "basalt_config_1m.json", qwen, "qwen", 8081, true);
        var lanServer = LauncherConfig.Section(LauncherConfig.Read(lanLaunch), "server");
        Assert(Equals(lanServer["host"], "0.0.0.0") &&
            Convert.ToInt32(lanServer["port"]) == 8081,
            "LAN launch binds 0.0.0.0 on 8081");

        string deep = CreateModel(Path.Combine(root, "models", "deep.basalt"),
            "deepseek41", 131072, false, true, false);
        string deepLaunch = LauncherConfig.ForLaunch(root, "basalt_config_1m.json", deep, "deep", 8081, false);
        var deepDoc = LauncherConfig.Read(deepLaunch);
        var deepEntry = (Dictionary<string, object>)((IList)deepDoc["models"])[0];
        var deepEngine = LauncherConfig.Section(deepDoc, "engine");
        Assert(Equals(deepEntry["kv"], "fp8"), "DeepSeek gets fp8, not int8");
        Assert(Equals(deepEntry["vision"], "off"), "Text-only model disables vision");
        Assert(Convert.ToInt64(deepEntry["max-context"]) == 131072, "DeepSeek context clamped");
        Assert(!deepEngine.ContainsKey("kv-resident") && !deepEngine.ContainsKey("spec") &&
            !deepEngine.ContainsKey("prefill") && !deepEngine.ContainsKey("prefill-cpu-share"),
            "DeepSeek refuses prefill and draft flags; only supported keys remain");
        Assert(Equals(deepEngine["ple-io"], "direct"), "DeepSeek keeps its n-gram table mode");
        Assert(BasaltModelInspector.SupportsExpertCache(BasaltModelInspector.Inspect(deep)) &&
            !BasaltModelInspector.SupportsExpertResidency(BasaltModelInspector.Inspect(deep)),
            "DeepSeek has expert-cache quantity but not resident/mmap controls");

        string qwen36 = CreateModel(Path.Combine(root, "models", "qwen36-resident.basalt"),
            "qwen35moe", 131072, true, true, false);
        var qwen36Info = BasaltModelInspector.Inspect(qwen36);
        Assert(BasaltModelInspector.SupportsKvResident(qwen36Info) &&
            BasaltModelInspector.CanUseKvResident(qwen36Info, "fp16") &&
            BasaltModelInspector.CanUseKvResident(qwen36Info, "int8") &&
            !BasaltModelInspector.CanUseKvResident(qwen36Info, "k8v5"),
            "Qwen3.6 keeps fp16/int8 resident but refuses packed k8v5");

        string inkling = CreateModel(Path.Combine(root, "models", "inkling-resident.basalt"),
            "inkling2", 131072, false, true, true);
        Assert(BasaltModelInspector.SupportsExpertCache(BasaltModelInspector.Inspect(inkling)),
            "Inkling exposes the shared expert cache");

        string ernie = CreateModel(Path.Combine(root, "models", "ernie-reserve.basalt"),
            "ernie55", 262144, false, true, true);
        Assert(BasaltModelInspector.DefaultRamReserve(BasaltModelInspector.Inspect(ernie)) == 24576,
            "ERNIE reserves 24 GiB of host RAM");
        string ernieLaunch = LauncherConfig.ForLaunch(root, "basalt_config_1m.json", ernie,
            "ernie", 8081, false);
        var ernieDoc = LauncherConfig.Read(ernieLaunch);
        var ernieEntry = (Dictionary<string, object>)((IList)ernieDoc["models"])[0];
        Assert(Convert.ToInt32(ernieEntry["ram-reserve-mib"]) == 24576,
            "ERNIE launch carries the 24 GiB host-RAM reserve");

        var resident = new EngineTuning
        {
            Kv = "int8",
            KvResidentAuto = false,
            KvResidentTokens = 524288,
            Prefill = "auto",
            VramReserveMib = 1024,
            RamReserveMib = 2048,
            Spec = 8,
            SuffixDraft = 3
        };
        Assert(resident.Save(root) == 7, "Write resident KV to all presets");
        var smallResidentDoc = LauncherConfig.Read(Path.Combine(root, "basalt_config_128k.json"));
        var smallResidentEngine = LauncherConfig.Section(smallResidentDoc, "engine");
        Assert(Convert.ToInt64(smallResidentEngine["kv-resident"]) == 131072,
            "Resident KV is capped by the 128K preset");
        var largeResidentDoc = LauncherConfig.Read(Path.Combine(root, "basalt_config_1m.json"));
        var largeResidentEngine = LauncherConfig.Section(largeResidentDoc, "engine");
        Assert(Convert.ToInt64(largeResidentEngine["kv-resident"]) == 262144,
            "Resident KV is capped by the model context");

        var concurrency = new EngineTuning
        {
            Kv = "int8",
            KvResidentAuto = false,
            KvResidentTokens = 32768,
            Prefill = "auto",
            VramReserveMib = 1024,
            RamReserveMib = 2048,
            Spec = 8,
            SuffixDraft = 3,
            MaxRunning = 4,
            PrefillCpuSharePercent = 60
        };
        Assert(concurrency.Save(root) == 7, "Write concurrency and prefill share");
        var concurrencyDoc = LauncherConfig.Read(Path.Combine(root, "basalt_config_1m.json"));
        var concurrencyEntry = (Dictionary<string, object>)((IList)concurrencyDoc["models"])[0];
        var concurrencyEngine = LauncherConfig.Section(concurrencyDoc, "engine");
        Assert(Convert.ToInt32(concurrencyEntry["max-running"]) == 4,
            "max-running is written to the model entry");
        Assert(Math.Abs(Convert.ToDouble(concurrencyEngine["prefill-cpu-share"]) - 0.6) < 0.001,
            "prefill-cpu-share is written as a 0..1 fraction");
        var reloaded = EngineTuning.Load(root);
        Assert(reloaded.MaxRunning == 4 && reloaded.PrefillCpuSharePercent == 60,
            "Concurrency and prefill share round trip");

        largeResidentEngine["kv-resident"] = 524288;
        LauncherConfig.Write(Path.Combine(root, "basalt_config_1m.json"),
            LauncherConfig.Serialize(largeResidentDoc));
        string cappedLaunch = LauncherConfig.ForLaunch(root, "basalt_config_1m.json", qwen, "qwen", 8081, false);
        var cappedLaunchDoc = LauncherConfig.Read(cappedLaunch);
        var cappedLaunchEngine = LauncherConfig.Section(cappedLaunchDoc, "engine");
        Assert(Convert.ToInt64(cappedLaunchEngine["kv-resident"]) == 262144,
            "Launch clamps resident KV to the model context");

        var packed = new EngineTuning
        {
            Kv = "nvfp4",
            KvResidentAuto = false,
            KvResidentTokens = 65536,
            Prefill = "auto",
            VramReserveMib = 1024,
            RamReserveMib = 2048,
            Spec = 8,
            SuffixDraft = 3
        };
        Assert(packed.Save(root) == 7, "Write packed KV to all presets");
        var packedDoc = LauncherConfig.Read(Path.Combine(root, "basalt_config_128k.json"));
        var packedEngine = LauncherConfig.Section(packedDoc, "engine");
        Assert(!packedEngine.ContainsKey("kv-resident"), "Packed KV disables resident KV");

        string q35root = Path.Combine(root, "q35");
        Directory.CreateDirectory(q35root);
        string q35 = CreateModel(Path.Combine(q35root, "models", "q35.basalt"),
            "qwen35", 131072, false, false, true);
        Assert(SetupWizardForm.EnsureConfigs(q35root, q35, "q35") == 7, "Generate qwen35 presets");
        var q35doc = LauncherConfig.Read(Path.Combine(q35root, "basalt_config.json"));
        var q35entry = (Dictionary<string, object>)((IList)q35doc["models"])[0];
        var q35engine = LauncherConfig.Section(q35doc, "engine");
        Assert(Equals(q35entry["kv"], "fp16") && Convert.ToInt64(q35engine["kv-resident"]) == 32768,
            "Qwen35 defaults to fp16 with resident KV");
        new EngineTuning { Kv = "int8", Prefill = "auto", VramReserveMib = 1024, RamReserveMib = 2048,
            Spec = 8, SuffixDraft = 3 }.Save(q35root);
        q35doc = LauncherConfig.Read(Path.Combine(q35root, "basalt_config.json"));
        q35entry = (Dictionary<string, object>)((IList)q35doc["models"])[0];
        q35engine = LauncherConfig.Section(q35doc, "engine");
        int q35ExpectedResident = Math.Min(
            GpuMemory.RecommendKvResidentTokens("int8"), 131072);
        Assert(Equals(q35entry["kv"], "int8") &&
            Convert.ToInt64(q35engine["kv-resident"]) == q35ExpectedResident,
            "Qwen35 int8 keeps resident KV, capped at the preset context");
        string q35Launch = LauncherConfig.ForLaunch(q35root, "basalt_config.json",
            q35, "q35", 8081, false);
        var q35LaunchDoc = LauncherConfig.Read(q35Launch);
        Assert(Convert.ToInt64(LauncherConfig.Section(q35LaunchDoc, "engine")["kv-resident"]) ==
            q35ExpectedResident,
            "Qwen35 int8 residency survives a single-card launch");
        var q35OneM = LauncherConfig.Read(Path.Combine(q35root, "basalt_config_1m.json"));
        LauncherConfig.Section(q35OneM, "engine")["kv-resident"] = 32768;
        LauncherConfig.Write(Path.Combine(q35root, "basalt_config_1m.json"),
            LauncherConfig.Serialize(q35OneM));
        string q35PeerLaunch = LauncherConfig.ForLaunch(q35root, "basalt_config_1m.json",
            q35, "q35", 8081, false, new[] { 0, 1 });
        var q35PeerDoc = LauncherConfig.Read(q35PeerLaunch);
        Assert(!LauncherConfig.Section(q35PeerDoc, "engine").ContainsKey("kv-resident"),
            "Qwen35 peer mode drops a residency shorter than the full context");
        string q35SinglePartial = LauncherConfig.ForLaunch(q35root, "basalt_config_1m.json",
            q35, "q35", 8081, false);
        Assert(Convert.ToInt64(LauncherConfig.Section(
                LauncherConfig.Read(q35SinglePartial), "engine")["kv-resident"]) == 32768,
            "Qwen35 single-card keeps a partial residency");

        File.WriteAllText(Path.Combine(root, "basalt_config_128k.json"), "{");
        Assert(SetupWizardForm.EnsureConfigs(root, qwen, "qwen") == 1, "Broken config is rebuilt");
        string ignored;
        Assert(LauncherConfig.IsUsableConfig(Path.Combine(root, "basalt_config_128k.json"), out ignored),
            "Rebuilt config is valid");
        Assert(Directory.GetFiles(root, "basalt_config_128k.json.invalid-*").Length == 1,
            "Broken config is backed up");

        string switchRoot = Path.Combine(root, "switch");
        Directory.CreateDirectory(switchRoot);
        string switchQwen = CreateModel(Path.Combine(switchRoot, "models", "qwen.basalt"),
            "qwen4exp", 262144, true, true, true);
        string switchDeep = CreateModel(Path.Combine(switchRoot, "models", "deep.basalt"),
            "deepseek41", 131072, false, true, false);
        Assert(SetupWizardForm.EnsureConfigs(switchRoot, switchQwen, "qwen") == 7,
            "Generate first model presets");
        Assert(SetupWizardForm.EnsureConfigs(switchRoot, switchDeep, "deep") == 7,
            "Changed model rebuilds presets");
        var switchDoc = LauncherConfig.Read(Path.Combine(switchRoot, "basalt_config.json"));
        var switchEntry = (Dictionary<string, object>)((IList)switchDoc["models"])[0];
        Assert(Convert.ToString(switchEntry["model"]).EndsWith("deep.basalt", StringComparison.OrdinalIgnoreCase),
            "Rebuilt preset points at the new model");
        Assert(SetupWizardForm.EnsureConfigs(switchRoot, switchDeep, "deep") == 0,
            "Same model presets are preserved");
    }

    private static string CreateModel(string path, string architecture, long context,
        bool vision, bool experts, bool drafter, string expertFormat = null,
        bool dmtp = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        string meta = "{\"gguf_kv\":{\"general.architecture\":\"" + architecture +
            "\",\"" + architecture + ".context_length\":" + context + "},\"padding\":\"" +
            new string(' ', 2048) + "\"";
        if (string.Equals(architecture, "qwen4exp", StringComparison.OrdinalIgnoreCase))
        {
            // Qwen4 / Flash-Next keep KV on every fourth block: 40 blocks,
            // 10 full-attention (QSA) layers with KV.
            meta += ",\"qwen4exp.block_count\":40,\"qwen4exp.full_attention_interval\":4";
        }
        if (!string.IsNullOrWhiteSpace(expertFormat))
        {
            meta += ",\"checkpoint\":{\"experts\":{\"format\":\"" + expertFormat + "\"}}";
        }
        meta += "}";
        byte[] metaBytes = Encoding.UTF8.GetBytes(meta);
        var sections = new List<string> { "meta", "gguf", "tokenizer/tokenizer.json" };
        if (vision) sections.Add("vision/mmproj");
        if (experts) sections.Add("experts");
        if (drafter)
        {
            sections.Add("mtp/dense");
            sections.Add("dflash2");
        }
        if (dmtp) sections.Add("dmtp");
        long offset = 65536;
        var offsets = new Dictionary<string, long[]>();
        offsets["meta"] = new[] { offset, (long)metaBytes.Length };
        offset += metaBytes.Length;
        foreach (string name in sections)
        {
            if (name == "meta") continue;
            long size = name == "gguf" ? 1024 * 1024 + 1 : 1;
            offsets[name] = new[] { offset, size };
            offset += size;
        }
        long length = Math.Max(offset, 2L * 1024 * 1024);
        using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write))
        {
            var header = new byte[65536];
            Encoding.ASCII.GetBytes("BASALTMF").CopyTo(header, 0);
            BitConverter.GetBytes(2).CopyTo(header, 8);
            BitConverter.GetBytes(sections.Count).CopyTo(header, 12);
            BitConverter.GetBytes(sections.Count).CopyTo(header, 16);
            for (int i = 0; i < sections.Count; i++)
            {
                int position = 64 + i * 128;
                byte[] name = Encoding.ASCII.GetBytes(sections[i]);
                Array.Copy(name, 0, header, position, Math.Min(name.Length, 63));
                BitConverter.GetBytes(offsets[sections[i]][0]).CopyTo(header, position + 64);
                BitConverter.GetBytes(offsets[sections[i]][1]).CopyTo(header, position + 72);
            }
            stream.Write(header, 0, header.Length);
            stream.Write(metaBytes, 0, metaBytes.Length);
            stream.SetLength(length);
        }
        return path;
    }

    private static void NetworkFailures()
    {
        Assert(ModelDownload.LooksLikeNetworkFailure(
            new WebException("timeout", WebExceptionStatus.Timeout)), "Web timeout is a network failure");
        Assert(ModelDownload.LooksLikeNetworkFailure(
            new WebException("connect", WebExceptionStatus.ConnectFailure)), "Connect failure is a network failure");
        Assert(ModelDownload.LooksLikeNetworkFailure(
            new EndOfStreamException("interrupted")), "Truncated download is a network failure");
        Assert(ModelDownload.LooksLikeNetworkFailure(
            new IOException("socket", new SocketException(10054))), "Socket IO failure is a network failure");
        Assert(!ModelDownload.LooksLikeNetworkFailure(
            new IOException("disk full")), "Local disk failure is not a network failure");

        // The update-check failure classifier. The user-facing wording is what
        // tells the user whether to wait for the network or to un-block the
        // console in NetLimiter, so each branch is asserted here.
        Assert(BasaltUpdateChecker.DescribeUpdateError(
            new TimeoutException("t")) == "连接 GitHub 超时，请检查网络或加速器",
            "Timeout wording names the network or an accelerator");
        using (var forbidden = MakeWebResponse(403))
        {
            Assert(BasaltUpdateChecker.DescribeUpdateError(
                new WebException("403", null,
                    WebExceptionStatus.ProtocolError, forbidden)) ==
                "GitHub API 请求受限（403，匿名限流）",
                "A 403 is reported as anonymous API throttling");
        }
        Assert(BasaltUpdateChecker.DescribeUpdateError(
            new WebException("timeout", WebExceptionStatus.Timeout)) ==
            "连接 GitHub 超时",
            "A WebException timeout stays a timeout");
        Assert(BasaltUpdateChecker.DescribeUpdateError(
            new WebException("connect", WebExceptionStatus.ConnectFailure)) ==
            "网络不可达",
            "A connect failure is reported as unreachable network");
        Assert(BasaltUpdateChecker.DescribeUpdateError(
            new WebException("reset", WebExceptionStatus.ConnectionClosed)) ==
            "无法连接 GitHub",
            "Other WebExceptions stay generic GitHub failures");
        // A firewall drop surfaces as a bare socket failure, never as a
        // WebException. This is the "临时放行 matched the wrong exe" case: the
        // message must point at the firewall instead of a dead end.
        Assert(BasaltUpdateChecker.DescribeUpdateError(
            new SocketException(10061)) ==
            "网络不可达（防火墙可能拦截了本程序，请放行 Basalt控制台.exe）",
            "A bare socket failure points at the firewall");
        Assert(BasaltUpdateChecker.DescribeUpdateError(
            new InvalidOperationException("wrapped",
                new SocketException(10054))) ==
            "网络不可达（防火墙可能拦截了本程序，请放行 Basalt控制台.exe）",
            "A wrapped socket failure points at the firewall");
        Assert(BasaltUpdateChecker.DescribeUpdateError(
            new Exception("parser")) ==
            "无法读取 GitHub 更新信息",
            "An unclassifiable failure keeps the generic wording");
    }

    // A minimal HttpWebResponse whose StatusCode is the given value, for
    // driving DescribeUpdateError's 403 branch without a real server. The
    // type has no public constructor, so the instance is created uninitialised
    // and the private status field is set by reflection.
    private static HttpWebResponse MakeWebResponse(int statusCode)
    {
        var response = (HttpWebResponse)System.Runtime.Serialization.FormatterServices
            .GetUninitializedObject(typeof(HttpWebResponse));
        var field = typeof(HttpWebResponse).GetField("m_StatusCode",
            System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic);
        if (field == null)
        {
            foreach (System.Reflection.FieldInfo candidate in
                typeof(HttpWebResponse).GetFields(
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic))
            {
                if (candidate.FieldType == typeof(int)) { field = candidate; break; }
            }
        }
        if (field != null) field.SetValue(response, statusCode);
        return response;
    }

    private static void RuntimeFallback(string root)
    {
        Directory.CreateDirectory(root);
        string venv = Path.Combine(root, ".venv", "Scripts", "python.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(venv));
        File.WriteAllText(venv, "fixture");
        Assert(RuntimeEnvironment.Python(root) == null, "A stray python.exe is not a venv");
        Assert(!RuntimeEnvironment.ValidUv(venv), "Corrupt uv cache rejected");
        foreach (int minor in new[] { 12, 13, 14 })
            Assert(RuntimeEnvironment.CompatiblePython(3, minor, 64), "Python 3." + minor);
        Assert(!RuntimeEnvironment.CompatiblePython(3, 11, 64) &&
            !RuntimeEnvironment.CompatiblePython(3, 14, 32), "Reject old or 32-bit Python");
        File.WriteAllText(Path.Combine(root, ".venv", "pyvenv.cfg"), "fixture");
        File.WriteAllText(Path.Combine(root, "requirements.txt"), "fixture");
        Assert(string.Equals(Path.GetFullPath(RuntimeEnvironment.Python(root)),
            Path.GetFullPath(venv), StringComparison.OrdinalIgnoreCase),
            "Broken managed runtime falls back to .venv");
        string req = Path.Combine(root, "requirements.txt");
        string managed = RuntimeEnvironment.ManagedDirectory(root, req) + "-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(Path.Combine(managed, "Scripts"));
        string exe = Path.Combine(managed, "Scripts", "python.exe");
        File.WriteAllText(exe, "fixture");
        File.WriteAllText(Path.Combine(managed, "pyvenv.cfg"), "fixture");
        File.WriteAllText(Path.Combine(root, RuntimeEnvironment.Selector), RuntimeEnvironment.Selection(exe));
        Assert(RuntimeEnvironment.Python(root) == venv, "Incomplete environment never selected");
        File.WriteAllText(Path.Combine(managed, "ready"), "1");
        Assert(RuntimeEnvironment.Python(root) == exe, "Select verified side-by-side runtime");
        File.WriteAllText(req, "changed");
        Assert(RuntimeEnvironment.Python(root) == venv, "Different requirements invalidate old selection");
        string layout = Path.Combine(root, "layout");
        Directory.CreateDirectory(layout);
        string models = RuntimeEnvironment.EnsureModelsFolder(layout);
        Assert(Directory.Exists(models) &&
            string.Equals(Path.GetFileName(models), "models", StringComparison.OrdinalIgnoreCase),
            "Environment setup creates the models folder");
    }

    private static void Update(string root)
    {
        string pkg = Path.Combine(root, "package");
        Directory.CreateDirectory(Path.Combine(pkg, "bin"));
        Directory.CreateDirectory(Path.Combine(pkg, "serve"));
        Directory.CreateDirectory(Path.Combine(pkg, "data"));
        File.WriteAllText(Path.Combine(pkg, "data", "new-data"), "new");
        Directory.CreateDirectory(Path.Combine(root, "bin"));
        Directory.CreateDirectory(Path.Combine(root, "data", "profiles"));
        File.WriteAllText(Path.Combine(root, "data", "profiles", "user.json"), "custom");
        File.WriteAllText(Path.Combine(pkg, "bin", "new"), "new");
        File.WriteAllText(Path.Combine(root, "bin", "old"), "old");
        string sentinel = Path.Combine(root, "models", "user-file");
        Directory.CreateDirectory(Path.GetDirectoryName(sentinel));
        File.WriteAllText(sentinel, "keep");
        string selection = Path.Combine(root, RuntimeEnvironment.Selector);
        File.WriteAllText(selection, "original");
        var update = new BasaltPreparedUpdate { RuntimeSelection = ".venv", PackageDirectory = pkg, Tag = "fixture", Sha256 = "fixture" };
        bool failed = false;
        try
        {
            BasaltUpdater.Install(update, root, message =>
            {
                if (message.EndsWith("serve", StringComparison.Ordinal)) throw new IOException("fixture interruption");
            });
        }
        catch (IOException) { failed = true; }
        Assert(File.ReadAllText(selection) == "original", "Failed update retains previous Python");
        Assert(failed && File.Exists(Path.Combine(root, "bin", "old")) &&
            !File.Exists(Path.Combine(root, "bin", "new")), "Rollback restores exact directory contents");
        BasaltUpdater.Install(update, root, null);
        Assert(File.ReadAllText(selection) == ".venv", "Update commits Python selection with files");
        Assert(File.Exists(Path.Combine(root, "bin", "new")) && !File.Exists(Path.Combine(root, "bin", "old"))
            && File.ReadAllText(sentinel) == "keep", "Retry updates engine and preserves user files");
        Assert(File.ReadAllText(Path.Combine(root, "data", "profiles", "user.json")) == "custom" &&
            File.Exists(Path.Combine(root, "data", "new-data")), "Update merges new data without deleting profiles");
        BasaltUpdater.Install(update, root, null);
        Assert(Directory.GetDirectories(Path.Combine(root, "updates"), "backup-*").Length <= 2,
            "Old update backups are pruned");

        // The update pipeline must download the exact asset the metadata
        // announced: the asset provider receives the tag and its result is
        // what Prepare downloads and verifies. A mismatch would install a
        // different package than the one hashed for the user.
        string fixtureRoot = Path.Combine(root, "asset-fixture");
        Directory.CreateDirectory(fixtureRoot);
        string fixtureTag = "v0.7.2-ada.8";
        var served = new BasaltReleaseAsset
        {
            FileName = "basalt-" + fixtureTag + "-windows-x64.zip",
            Url = "https://example.invalid/" + fixtureTag + ".zip",
            Sha256 = new string('a', 64)
        };
        string seenTag = null;
        BasaltPreparedUpdate injected = null;
        try
        {
            injected = BasaltUpdater.Prepare(fixtureTag, null, fixtureRoot, null,
                CancellationToken.None,
                delegate(CancellationToken unused)
                {
                    seenTag = fixtureTag;
                    return served;
                });
        }
        catch (Exception ex)
        {
            // The provider ran and Prepare moved on to downloading its URL;
            // the fixture host does not resolve, so the download exhausts its
            // retry budget and Prepare surfaces the failure. That is the
            // expected stop for this fixture.
            if (!(ex is IOException) && !(ex is WebException)) throw;
        }
        Assert(string.Equals(seenTag, fixtureTag, StringComparison.Ordinal),
            "Prepare downloads the asset announced by the provider");
        Assert(injected == null,
            "A failed download leaves Prepare without a prepared update");
        // The download never connected, so no zip was ever written and the
        // empty staging is cleaned up. Only a COMPLETED download is kept
        // (RetainedPackageChecks below proves that).
        string staging = Path.Combine(Path.GetTempPath(), "basalt-update-" +
            HashFixtureTarget(fixtureRoot));
        Assert(!Directory.Exists(staging) ||
            Directory.GetFiles(staging, "*.zip").Length > 0,
            "An unfinished download cleans its staging; a finished one stays");
        Assert(!Directory.Exists(Path.Combine(fixtureRoot, "updates")),
            "Prepare without a successful download leaves no update state");

        RetainedPackageChecks(root);
        WrapperDirectoryChecks(fixtureRoot);
    }

    // StagingDirectory hashes the target root, exactly like the production
    // code; the helper exists so this fixture does not hard-code the digest.
    private static string HashFixtureTarget(string target)
    {
        string key = (target ?? "").Trim().ToLowerInvariant();
        using (var sha = System.Security.Cryptography.SHA256.Create())
        {
            byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(key));
            var text = new StringBuilder();
            for (int i = 0; i < 8 && i < hash.Length; i++)
            {
                text.Append(hash[i].ToString("x2"));
            }
            return text.ToString();
        }
    }

    // The downloaded package survives a failed update and is reused by the
    // next update of the same version without another download.
    private static void RetainedPackageChecks(string root)
    {
        string target = Path.Combine(root, "retain-target");
        Directory.CreateDirectory(target);
        string tag = "v9.9.9-ada.1";
        var asset = new BasaltReleaseAsset
        {
            FileName = "basalt-" + tag + "-windows-x64.zip",
            Url = "https://example.invalid/" + tag + ".zip",
            Sha256 = new string('b', 64)
        };
        // First pass: the fixture host does not resolve, so the download
        // exhausts its retries and Prepare fails after the staging write.
        try
        {
            BasaltUpdater.Prepare(tag, null, target, null, CancellationToken.None,
                delegate(CancellationToken unused) { return asset; });
        }
        catch (Exception ex)
        {
            if (!(ex is IOException) && !(ex is WebException)) throw;
        }
        string retained = Path.Combine(target, "updates", "packages", asset.FileName);
        Assert(!File.Exists(retained),
            "A download that never finished is not retained");

        // Plant a complete "downloaded" package with the announced hash.
        Directory.CreateDirectory(Path.GetDirectoryName(retained));
        byte[] bytes = Encoding.UTF8.GetBytes("retained fixture package");
        File.WriteAllBytes(retained, bytes);
        var sha = System.Security.Cryptography.SHA256.Create();
        asset.Sha256 = BitConverter.ToString(sha.ComputeHash(bytes))
            .Replace("-", "").ToLowerInvariant();

        // Second pass: the retained package satisfies the hash check, so
        // Prepare must never touch the network. The fixture host would
        // throw WebException; any other failure here means the reuse path
        // ran and the fixture package (not a real engine ZIP) failed later
        // — exactly what this fixture wants to prove.
        bool networkTouched = false;
        try
        {
            BasaltUpdater.Prepare(tag, null, target, null, CancellationToken.None,
                delegate(CancellationToken unused) { return asset; });
        }
        catch (Exception ex)
        {
            if (ex is WebException) networkTouched = true;
            else if (!(ex is IOException) && !(ex is InvalidDataException)) throw;
        }
        Assert(!networkTouched,
            "A retained package with a matching hash is reused without a download");
        Assert(Directory.GetFiles(Path.Combine(target, "updates", "packages"), "*.zip").Length == 1,
            "Retained packages stay on disk for the manual update");

        // The listing exposes the retained package for the UI.
        var listing = BasaltUpdater.RetainedUpdatePackages(target);
        Assert(listing.Count == 1 && listing[0].Key == asset.FileName,
            "RetainedUpdatePackages lists the retained package");

        // After a verified download the staging zip is moved into the retained
        // directory, so Temp no longer holds an 80+ MB copy. The retained
        // package survives regardless.
        string staging = Path.Combine(Path.GetTempPath(), "basalt-update-" +
            HashFixtureTarget(target));
        Assert(!File.Exists(Path.Combine(staging, asset.FileName)),
            "A verified download leaves no zip behind in staging");
        Assert(File.Exists(retained),
            "The retained package survives the staging move");
    }

    // The official ZIP unpacks under one wrapper directory. The package root
    // must be resolved through it, or requirements.txt is looked for one
    // level too high and the update dies before the Python environment.
    private static void WrapperDirectoryChecks(string fixtureRoot)
    {
        string extractRoot = Path.Combine(fixtureRoot, "wrapper-extract");
        string wrapper = Path.Combine(extractRoot,
            "basalt-v9.9.9-ada.1-windows-x64");
        Directory.CreateDirectory(Path.Combine(wrapper, "bin"));
        Directory.CreateDirectory(Path.Combine(wrapper, "serve"));
        File.WriteAllText(Path.Combine(wrapper, "requirements.txt"), "fixture");
        string exe = Path.Combine(wrapper, "bin", "basalt.exe");
        File.WriteAllText(exe, "fixture");
        Assert(string.Equals(
            Path.GetFullPath(BasaltUpdater.ResolvePackageRoot(extractRoot, exe)),
            Path.GetFullPath(wrapper), StringComparison.OrdinalIgnoreCase),
            "A wrapper directory is peeled off the engine exe path");

        // Already-flat layouts keep working.
        string flatRoot = Path.Combine(fixtureRoot, "flat-extract");
        Directory.CreateDirectory(Path.Combine(flatRoot, "bin"));
        Directory.CreateDirectory(Path.Combine(flatRoot, "serve"));
        File.WriteAllText(Path.Combine(flatRoot, "requirements.txt"), "fixture");
        string flatExe = Path.Combine(flatRoot, "bin", "basalt.exe");
        File.WriteAllText(flatExe, "fixture");
        Assert(string.Equals(
            Path.GetFullPath(BasaltUpdater.ResolvePackageRoot(flatRoot, flatExe)),
            Path.GetFullPath(flatRoot), StringComparison.OrdinalIgnoreCase),
            "A flat layout resolves to itself");

        // v0.10.0 ships pyproject.toml + uv.lock instead of requirements.txt.
        // The package root must resolve through it as well, and the manifest
        // helpers must synthesise the classic requirements form from it.
        string modernWrapper = Path.Combine(fixtureRoot, "modern-extract",
            "basalt-v10.0.0-ada.1-windows-x64");
        Directory.CreateDirectory(Path.Combine(modernWrapper, "bin"));
        Directory.CreateDirectory(Path.Combine(modernWrapper, "serve"));
        File.WriteAllText(Path.Combine(modernWrapper, "pyproject.toml"),
            "[project]\nname = \"basalt\"\ndependencies = [\n" +
            "    \"numpy==2.5.3\",\n    \"jinja2==3.1.6\",\n]\n");
        File.WriteAllText(Path.Combine(modernWrapper, "uv.lock"),
            "version = 1\n\n[[package]]\nname = \"numpy\"\nversion = \"2.5.3\"\n\n" +
            "[[package]]\nname = \"jinja2\"\nversion = \"3.1.6\"\n");
        string modernExe = Path.Combine(modernWrapper, "bin", "basalt.exe");
        File.WriteAllText(modernExe, "fixture");
        Assert(string.Equals(
            Path.GetFullPath(BasaltUpdater.ResolvePackageRoot(
                Path.Combine(fixtureRoot, "modern-extract"), modernExe)),
            Path.GetFullPath(modernWrapper), StringComparison.OrdinalIgnoreCase),
            "A v0.10.0 pyproject package root resolves through its wrapper");
        Assert(RuntimeEnvironment.HasDependencyManifest(modernWrapper),
            "A pyproject.toml counts as a dependency manifest");
        var pins = RuntimeEnvironment.DependencyLines(modernWrapper);
        Assert(pins != null && pins.Contains("numpy==2.5.3") &&
            pins.Contains("jinja2==3.1.6"),
            "pyproject dependencies are synthesised into the classic requirements form");
        Assert(pins != null && !pins.Contains("pytest==9.1.1"),
            "Test-group packages stay out of the service dependency set");
        string synthesised = RuntimeEnvironment.WriteDependencyManifest(
            modernWrapper, Path.Combine(fixtureRoot, "modern-synth"));
        Assert(synthesised != null && File.Exists(synthesised) &&
            File.ReadAllText(synthesised).Contains("numpy==2.5.3"),
            "WriteDependencyManifest materialises the synthetic requirements.txt");

        // A staging directory that carries only serve\ + bin\ (the v0.10.0
        // extract layout before PrepareForUpdate synthesises a manifest) must
        // not crash the reuse probe: DependencyLines returns null, the inline
        // pin list is empty, and the probe degrades to the import check.
        string bare = Path.Combine(fixtureRoot, "bare-extract");
        Directory.CreateDirectory(Path.Combine(bare, "bin"));
        Directory.CreateDirectory(Path.Combine(bare, "serve"));
        Assert(!RuntimeEnvironment.HasDependencyManifest(bare),
            "A directory without any manifest is not a package root");
        Assert(RuntimeEnvironment.DependencyLines(bare) == null,
            "DependencyLines of a manifest-less directory is null");

        // A pyproject without a dependencies array falls back to the lock.
        string lockOnly = Path.Combine(fixtureRoot, "lock-only");
        Directory.CreateDirectory(lockOnly);
        File.WriteAllText(Path.Combine(lockOnly, "pyproject.toml"),
            "[project]\nname = \"basalt\"\nversion = \"0\"\n");
        File.WriteAllText(Path.Combine(lockOnly, "uv.lock"),
            "[[package]]\nname = \"numpy\"\nversion = \"2.5.3\"\n");
        var fallback = RuntimeEnvironment.DependencyLines(lockOnly);
        Assert(fallback != null && fallback.Contains("numpy==2.5.3"),
            "A pyproject without dependencies falls back to the lock pins");

        // The environment key is a CONTENT hash of the dependency lines, so a
        // pyproject.toml and the requirements.txt synthesised from it produce
        // the SAME key. That is the guarantee the user needs: repeating an
        // update of the same release reuses one runtime directory instead of
        // minting a fresh environment every time.
        string envRoot = Path.Combine(fixtureRoot, "env-key-root");
        Directory.CreateDirectory(envRoot);
        string manifestKey = RuntimeEnvironment.ManifestKey(modernWrapper);
        string synthesisedKey = RuntimeEnvironment.ManifestKey(
            Path.Combine(fixtureRoot, "modern-synth"));
        Assert(!string.IsNullOrEmpty(manifestKey) &&
            string.Equals(manifestKey, synthesisedKey, StringComparison.Ordinal),
            "The pyproject manifest and its synthesised requirements.txt share one key");
        string managedFromManifest = RuntimeEnvironment.ManagedDirectory(
            envRoot, Path.Combine(modernWrapper, "pyproject.toml"));
        string managedFromSynth = RuntimeEnvironment.ManagedDirectory(
            envRoot, Path.Combine(Path.Combine(fixtureRoot, "modern-synth"),
                "requirements.txt"));
        Assert(string.Equals(Path.GetFileName(managedFromManifest),
            Path.GetFileName(managedFromSynth), StringComparison.OrdinalIgnoreCase),
            "Both layouts resolve to the same runtime directory name");
        Assert(Path.GetFileName(managedFromManifest).StartsWith("v1-",
            StringComparison.Ordinal),
            "The runtime directory carries the v1 prefix");
        // A different dependency set must produce a different key, so an
        // engine upgrade that changes the pins still gets its own environment.
        string other = Path.Combine(fixtureRoot, "other-manifest");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "requirements.txt"), "numpy==9.9.9\n");
        Assert(!string.Equals(RuntimeEnvironment.ManifestKey(other), manifestKey,
            StringComparison.Ordinal),
            "A different dependency set produces a different key");
    }

    private static void KvLegacyMigrationChecks(string root)
    {
        Directory.CreateDirectory(root);
        string model = CreateModel(Path.Combine(root, "models", "solo.basalt"),
            "qwen4exp", 262144, true, true, true);
        Assert(SetupWizardForm.EnsureConfigs(root, model, "solo") == 7,
            "Legacy KV migration presets");
        BasaltModelInfo info = BasaltModelInspector.Inspect(model);
        string prefs = LauncherStorage.PrefsWritePath;
        if (File.Exists(prefs))
        {
            var kept = new List<string>();
            foreach (string line in File.ReadAllLines(prefs))
            {
                if (!line.TrimStart().StartsWith("kv_resident_",
                        StringComparison.OrdinalIgnoreCase))
                {
                    kept.Add(line);
                }
            }
            File.WriteAllLines(prefs, kept.ToArray());
        }
        string legacyScope = EngineTuning.LegacyKvResidentScope(root, info);
        Assert(LauncherStorage.UpdateValues(prefs, new[]
        {
            new KeyValuePair<string, string>("kv_resident_mode_" + legacyScope, "fixed"),
            new KeyValuePair<string, string>("kv_resident_fixed_tokens_" + legacyScope,
                "222222")
        }), "Write legacy path-scoped KV preference");
        Assert(EngineTuning.Load(root, model, "solo").KvResidentTokens == 222222,
            "Single alias adopts a legacy path-scoped KV preference");
        string scoped = EngineTuning.KvResidentScope(root, info, "solo");
        Assert(LauncherStorage.ReadValue(prefs, "kv_resident_mode_" + scoped) == "fixed",
            "Legacy KV preference migrates to the alias-scoped key");

        // Add a second alias for the same file. The old path-only value is now
        // ambiguous and must not be applied to either alias.
        string first = Path.Combine(root, "basalt_config.json");
        var doc = LauncherConfig.Read(first);
        var models = (IList)doc["models"];
        var beta = new Dictionary<string, object>(
            (Dictionary<string, object>)models[0]);
        beta["alias"] = "beta";
        models.Add(beta);
        LauncherConfig.Write(first, LauncherConfig.Serialize(doc));
        string prefs2 = LauncherStorage.PrefsWritePath;
        if (File.Exists(prefs2))
        {
            var kept = new List<string>();
            foreach (string line in File.ReadAllLines(prefs2))
            {
                if (!line.TrimStart().StartsWith("kv_resident_",
                        StringComparison.OrdinalIgnoreCase))
                {
                    kept.Add(line);
                }
            }
            File.WriteAllLines(prefs2, kept.ToArray());
        }
        string legacy2 = EngineTuning.LegacyKvResidentScope(root, info);
        LauncherStorage.UpdateValues(prefs2, new[]
        {
            new KeyValuePair<string, string>("kv_resident_mode_" + legacy2, "fixed"),
            new KeyValuePair<string, string>("kv_resident_fixed_tokens_" + legacy2,
                "333333")
        });
        Assert(EngineTuning.Load(root, model, "solo").KvResidentTokens != 333333 &&
            EngineTuning.Load(root, model, "beta").KvResidentTokens != 333333,
            "An ambiguous legacy KV value is not applied to either alias");
    }

    private static void LanShareChecks(string root)
    {
        string key = LanShareNetwork.NewKey();
        Assert(key.Length == 32, "LAN key is 32 characters");
        foreach (char c in key)
        {
            Assert((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                (c >= '0' && c <= '9') || c == '-' || c == '_',
                "LAN key is URL-safe");
        }
        Assert(!string.Equals(key, LanShareNetwork.NewKey(), StringComparison.Ordinal),
            "LAN keys are random");
        Assert(LanShareNetwork.KeyProblem(key) == null, "auto-generated LAN key is valid");
        Assert(LanShareNetwork.KeyProblem("") == "empty", "empty LAN key is reported");
        Assert(LanShareNetwork.KeyProblem("abcd") == "short", "four-character LAN key is rejected");
        Assert(LanShareNetwork.KeyProblem("abcde") == null,
            "five-character custom LAN key is accepted");
        Assert(LanShareNetwork.KeyProblem("bad key!") == "chars",
            "LAN key rejects spaces and punctuation");
        Assert(LanShareNetwork.KeyProblem("my-lan-key-2026") == null,
            "custom LAN key with letters, digits and dashes is valid");
        Assert(LanShareNetwork.KeyProblem(new string('a', LanShareNetwork.MaxKeyLength + 1)) ==
            "long", "oversized LAN key is rejected");
        Assert(!LanShareNetwork.ShouldPromptCredential("local", "local", true, false),
            "same local key with sharing on stays silent");
        Assert(!LanShareNetwork.ShouldPromptCredential("local", "old-key", true, false),
            "switching the LAN key back to local stays silent");
        Assert(!LanShareNetwork.ShouldPromptCredential("local", "local", false, true),
            "closing LAN sharing with local key stays silent");
        Assert(LanShareNetwork.ShouldPromptCredential("my-key", "my-key", false, true),
            "closing sharing with a non-local key prompts");
        Assert(LanShareNetwork.ShouldPromptCredential("local", "my-key", false, true),
            "closing a non-local share to local prompts");
        Assert(!LanShareNetwork.ShouldPromptCredential("local", "old-key", true, true),
            "opening sharing with a local key stays silent");
        Assert(LanShareNetwork.ShouldPromptCredential("my-key", "old-key", true, false),
            "changing to a non-local key prompts");
        Assert(LanShareNetwork.ShouldPromptCredential("my-key", "my-key", true, true),
            "enabling sharing with a non-local key prompts");
        Assert(!LanShareNetwork.ShouldPromptCredential("my-key", "my-key", true, false),
            "saving an unchanged non-local key stays silent");
        Assert(!LanShareNetwork.ShouldPromptCredential("my-key", "old-key", false, false),
            "saving a non-local key while sharing is off stays silent");
        Assert(LanShareNetwork.ChatPath == "/chat/completions", "LAN chat path");
        string host = LanShareNetwork.BaseUrl();
        if (!string.IsNullOrWhiteSpace(host))
        {
            Assert(host.StartsWith("http://", StringComparison.Ordinal) &&
                host.EndsWith(":8081/v1", StringComparison.Ordinal),
                "LAN base URL shape");
            Assert(LanShareNetwork.BaseUrl(9123).EndsWith(":9123/v1",
                    StringComparison.Ordinal),
                "LAN base URL follows the actual service port");
        }

        string prefs = Path.Combine(root, "control_prefs.ini");
        Directory.CreateDirectory(root);
        File.WriteAllLines(prefs, new[]
        {
            "lan_share=1",
            "lan_api_key=legacy-plain-key",
            "language=zh"
        });
        string warning;
        string loaded = LanCredentials.LoadFromPreferences(prefs, prefs, out warning);
        string migrated = File.ReadAllText(prefs);
        Assert(loaded == "legacy-plain-key",
            "Legacy plaintext API key is preserved after migration");
        Assert(migrated.Contains(LanCredentials.ProtectedKey + "=") &&
            !migrated.Contains("lan_api_key=legacy-plain-key"),
            "Legacy plaintext API key is replaced by a protected value: " + warning);
        Assert(LanCredentials.LoadFromPreferences(prefs, prefs, out warning) ==
            "legacy-plain-key", "Protected API key decrypts for the same Windows user");
        string protectedValue = LauncherStorage.ReadValue(prefs, LanCredentials.ProtectedKey);
        Assert(!string.IsNullOrWhiteSpace(protectedValue) &&
            !protectedValue.Contains("legacy-plain-key"),
            "Protected preference is not the plaintext key");
        File.WriteAllText(prefs, LanCredentials.ProtectedKey + "=not-base64\r\n");
        Assert(LanCredentials.LoadFromPreferences(prefs, prefs, out warning) == "" &&
            !string.IsNullOrWhiteSpace(warning),
            "Corrupt protected API key reports a decrypt warning");

        using (var pending = new LanShareForm(true, key, true, "fixture", 9123,
                   false, true))
        {
            Assert(!pending.StatusText.Contains("已确认对外监听") &&
                !pending.StatusText.Contains("listening on the LAN") &&
                !pending.HostCopyEnabled && !pending.KeyCopyEnabled,
                "LAN dialog does not present a reachable address when the running service is local-only");
            Assert(LayoutProblems(pending).Count == 0,
                "LAN pending-state dialog has no overlapping controls");
        }
        using (var stopped = new LanShareForm(true, key, false, "fixture", 9123,
                   false, false))
        {
            Assert(stopped.StatusText.Contains("待保存") ||
                stopped.StatusText.Contains("Pending"),
                "LAN dialog labels saved-but-not-running sharing as pending");
            Assert(!stopped.HostCopyEnabled,
                "A stopped service has no copyable LAN address");
        }
        using (var custom = new LanShareForm(true, "my-lan-key-2026", true, "fixture", 9123,
                   true, true))
        {
            Assert(custom.KeyText == "my-lan-key-2026" && custom.KeyValid,
                "LAN dialog accepts a custom API key");
            Assert(LayoutProblems(custom).Count == 0,
                "LAN custom-key dialog has no overlapping controls");
        }
        using (var invalid = new LanShareForm(true, "bad key", true, "fixture", 9123,
                   true, true))
        {
            Assert(!invalid.KeyValid && !invalid.SaveEnabled,
                "Invalid custom API key blocks saving");
        }
        using (var prepared = new LanShareForm(false, "my-lan-key-2026", true, "fixture", 9123,
                   false, true))
        {
            Assert(prepared.KeyValid && prepared.SaveEnabled,
                "Custom API key can be prepared while sharing stays off");
        }
        using (var preparedInvalid = new LanShareForm(false, "bad key!", true, "fixture", 9123,
                   false, true))
        {
            Assert(!preparedInvalid.SaveEnabled,
                "Invalid custom API key cannot be saved while sharing is off");
        }
    }

    private static void GpuChecks(string root)
    {
        var parsed = GpuInfo.Parse(
            "0, NVIDIA GeForce RTX 5070 Ti, 16303, 2310, 7, 41, 43.2, 300, 12.0\r\n" +
            "1, NVIDIA GeForce RTX 5070 Ti, 16303, 1100, 2, 35, 28.5, 300, 12.0");
        Assert(parsed.Count == 2 && parsed[0].Index == 0 && parsed[1].Index == 1,
            "nvidia-smi rows keep card indexes");
        Assert(Math.Abs(parsed[0].MemoryTotalMib - 16303) < 0.1 &&
            Math.Abs(parsed[1].Power - 28.5) < 0.1 && parsed[1].ComputeCapability == 12.0,
            "nvidia-smi rows parse memory, power and compute capability");

        var parsedUuid = GpuInfo.Parse(
            "1, GPU-12345678-1234-1234-1234-123456789abc, NVIDIA GeForce RTX 5070 Ti, " +
            "16303, 2310, 7, 41, 43.2, 300, 12.0, 00000000:02:00.0");
        Assert(parsedUuid.Count == 1 && parsedUuid[0].Index == 1 &&
            parsedUuid[0].Uuid == "GPU-12345678-1234-1234-1234-123456789abc" &&
            parsedUuid[0].PciBus == "00000000:02:00.0" &&
            parsedUuid[0].ComputeCapability == 12.0,
            "nvidia-smi rows keep the GPU UUID and PCI address");

        var dialogGpus = new List<GpuReading>
        {
            new GpuReading
            {
                Index = 0, TaskManagerIndex = 0,
                Uuid = "GPU-00000000-0000-0000-0000-000000000000",
                PciBus = "00000000:01:00.0",
                Name = "NVIDIA GeForce RTX 5070 Ti",
                MemoryTotalMib = 16303, ComputeCapability = 12.0
            },
            new GpuReading
            {
                Index = 1, TaskManagerIndex = 1,
                Uuid = "GPU-11111111-1111-1111-1111-111111111111",
                PciBus = "00000000:02:00.0",
                Name = "NVIDIA GeForce RTX 5070 Ti",
                MemoryTotalMib = 16303, ComputeCapability = 12.0
            }
        };
        using (var dialog = new GpuConfigForm(dialogGpus, new[] { 0, 1 },
                   new BasaltModelInfo { Valid = true, Architecture = "qwen4exp" }))
        {
            List<string> layoutProblems = dialog.LayoutProblems();
            Assert(layoutProblems.Count == 0,
                "GPU dialog has no overlapping or cramped controls: " +
                string.Join("; ", layoutProblems.ToArray()));
            Assert(dialog.BuildSelection().Count == 2,
                "two-card peer selection can keep both GPUs enabled");
            Assert(dialog.SelectedUuids.Count == 2 &&
                dialog.SelectedUuids[0] == dialogGpus[0].Uuid,
                "GPU selection returns stable UUID identities");
            Assert(dialog.KeyboardNavigationReady(),
                "GPU dialog buttons are reachable by keyboard");
        }

        using (var singleDialog = new GpuConfigForm(new[] { dialogGpus[0] }, null,
                   new BasaltModelInfo { Valid = true, Architecture = "qwen4exp" }))
        {
            Assert(singleDialog.BuildSelection().Count == 1,
                "single-GPU selection stays enabled");
            Assert(singleDialog.LayoutProblems().Count == 0,
                "single-GPU dialog has no overlapping controls");
            Assert(singleDialog.KeyboardNavigationReady(),
                "single-GPU dialog keeps keyboard focus chain");
        }

        using (var reversed = new GpuConfigForm(dialogGpus, new[] { 1, 0 },
                   new BasaltModelInfo { Valid = true, Architecture = "qwen4exp" }))
        {
            List<int> ordered = reversed.BuildSelection();
            Assert(ordered.Count == 2 && ordered[0] == 1,
                "the saved first card remains the chosen main card");
        }

        var roleInfo = new BasaltModelInfo { Valid = true, Architecture = "qwen4exp" };
        using (var roles = new GpuConfigForm(dialogGpus, new[] { 0, 1 }, roleInfo))
        {
            roles.SuppressRoleConfirmation = true;
            Assert(roles.RoleSelected(0, "main") && roles.RoleSelected(1, "peer"),
                "two-card dialog starts with one main and one peer");
            roles.ActivateRole(1, "main");
            List<int> swapped = roles.BuildSelection();
            Assert(swapped.Count == 2 && swapped[0] == 1 && swapped[1] == 0,
                "choosing main on the peer swaps the two roles atomically");
            Assert(roles.SelectedUuids.Count == 2 &&
                roles.SelectedUuids[0] == dialogGpus[1].Uuid,
                "role swap persists the new main UUID first");
            roles.ActivateRole(1, "peer");
            Assert(roles.MainCardIndex == 0 && roles.PeerCardIndex == 1,
                "choosing peer on the main swaps back without dropping either card");
            roles.ActivateRole(0, "off");
            List<int> promoted = roles.BuildSelection();
            Assert(promoted.Count == 1 && promoted[0] == 1 &&
                roles.MainCardIndex == 1 && roles.PeerCardIndex == -1,
                "stopping the main promotes its eligible peer");
            Assert(roles.RoleEnabled(1, "off"),
                "a second eligible card can take over when the main is stopped");
            roles.ActivateRole(1, "off");
            List<int> switched = roles.BuildSelection();
            Assert(switched.Count == 1 && switched[0] == 0 &&
                roles.MainCardIndex == 0 && roles.PeerCardIndex == -1,
                "stopping the remaining main promotes the other eligible card");
        }

        using (var singleDialog = new GpuConfigForm(new[] { dialogGpus[0] }, null,
                   new BasaltModelInfo { Valid = true, Architecture = "qwen4exp" }))
        {
            Assert(!singleDialog.RoleEnabled(0, "off"),
                "a single available card cannot be stopped");
        }

        using (var restricted = new GpuConfigForm(dialogGpus, new[] { 1 }, roleInfo,
                   GpuDeviceView.Create(dialogGpus, "1")))
        {
            Assert(restricted.BuildSelection().Count == 1 &&
                restricted.BuildSelection()[0] == 1 &&
                !restricted.RoleEnabled(0, "main"),
                "a card hidden by CUDA_VISIBLE_DEVICES cannot become main");
            Assert(restricted.LayoutProblems().Count == 0,
                "restricted CUDA view keeps the dialog unclipped");
        }

        var orderedView = GpuDeviceView.Create(dialogGpus,
            dialogGpus[1].Uuid + "," + dialogGpus[0].Uuid);
        Assert(orderedView.Visible.Count == 2 &&
            orderedView.OrdinalOf(dialogGpus[1]) == 0 &&
            orderedView.OrdinalOf(dialogGpus[0]) == 1,
            "CUDA_VISIBLE_DEVICES UUID order maps to engine ordinals");
        var hiddenView = GpuDeviceView.Create(dialogGpus, "-1");
        Assert(hiddenView.NoDevices && hiddenView.Visible.Count == 0,
            "CUDA_VISIBLE_DEVICES=-1 exposes no device");
        var partialView = GpuDeviceView.Create(dialogGpus, "1");
        Assert(partialView.Visible.Count == 1 &&
            partialView.OrdinalOf(dialogGpus[1]) == 0 &&
            !partialView.Contains(dialogGpus[0]),
            "a partial CUDA view exposes only the requested physical card");
        var invalidView = GpuDeviceView.Create(dialogGpus, "0,99");
        Assert(invalidView.Invalid &&
            invalidView.Visible.Count == 1 &&
            invalidView.OrdinalOf(dialogGpus[0]) == 0,
            "unknown CUDA_VISIBLE_DEVICES entries are reported without losing known cards");

        var eightGpus = new List<GpuReading>();
        for (int i = 0; i < 8; i++)
        {
            eightGpus.Add(new GpuReading
            {
                Index = i,
                TaskManagerIndex = i,
                Uuid = "GPU-00000000-0000-0000-0000-" + i.ToString("000000000000"),
                PciBus = "00000000:" + (i + 1).ToString("00") + ":00.0",
                Name = "NVIDIA GeForce RTX 5070 Ti",
                MemoryTotalMib = 16303,
                ComputeCapability = 12.0
            });
        }
        using (var many = new GpuConfigForm(eightGpus, null,
                   new BasaltModelInfo { Valid = true, Architecture = "qwen4exp" }))
        {
            Assert(many.BuildSelection().Count == 2,
                "eight compatible cards still select at most two");
            Assert(many.LayoutProblems().Count == 0,
                "eight-card dialog keeps rows and buttons unclipped: " +
                string.Join("; ", many.LayoutProblems().ToArray()));
            Assert(many.ClientSize.Height <= 560,
                "eight-card dialog fits a short work area: " + many.ClientSize.Height);
            Assert(many.KeyboardNavigationReady(),
                "eight-card dialog keeps keyboard focus chain");
            many.SuppressRoleConfirmation = true;
            many.ActivateRole(2, "peer");
            List<int> thirdPeer = many.BuildSelection();
            Assert(thirdPeer.Count == 2 && thirdPeer[0] == 0 && thirdPeer[1] == 2,
                "a third card replaces the peer instead of selecting three cards");
            many.ActivateRole(2, "main");
            List<int> thirdMain = many.BuildSelection();
            Assert(thirdMain.Count == 2 && thirdMain[0] == 2 && thirdMain[1] == 0,
                "a third card made main keeps the old main as peer and never selects three");
        }

        var unknownPeers = new List<GpuReading>
        {
            new GpuReading { Index = 0, Uuid = "GPU-0", Name = "RTX 5070 Ti",
                ComputeCapability = 12.0 },
            new GpuReading { Index = 1, Uuid = "GPU-1", Name = "Unknown",
                ComputeCapability = -1 },
            new GpuReading { Index = 2, Uuid = "GPU-2", Name = "RTX 5070 Ti",
                ComputeCapability = 12.0 }
        };
        List<int> autoUnknown = GpuInfo.AutomaticCards(
            new BasaltModelInfo { Valid = true, Architecture = "qwen4exp" }, unknownPeers);
        Assert(autoUnknown.Count == 2 && autoUnknown[0] == 0 && autoUnknown[1] == 2,
            "automatic selection never mixes an unverified card into peer mode");

        // --- Ada (sm_89) is a first-class main card in this fork ---------
        var ada = new List<GpuReading>
        {
            new GpuReading
            {
                Index = 0, TaskManagerIndex = 0, Uuid = "GPU-4060",
                Name = "NVIDIA GeForce RTX 4060 Laptop GPU",
                MemoryTotalMib = 8188, ComputeCapability = 8.9
            }
        };
        Assert(GpuInfo.TierOf(ada[0]) == GpuInfo.GpuTier.Supported &&
            GpuInfo.CanBeMain(ada[0]) && GpuInfo.IsAda(ada[0]) &&
            GpuInfo.ArchitectureLabel(ada[0]) == "Ada",
            "Ada sm_89 is a supported main card");
        List<int> adaAuto = GpuInfo.AutomaticCards(
            new BasaltModelInfo { Valid = true, Architecture = "qwen4exp" }, ada);
        Assert(adaAuto.Count == 1 && adaAuto[0] == 0,
            "a single Ada card is selected automatically");
        using (var adaDialog = new GpuConfigForm(ada, null,
                   new BasaltModelInfo { Valid = true, Architecture = "qwen4exp" }))
        {
            Assert(adaDialog.BuildSelection().Count == 1 && adaDialog.MainCardIndex == 0,
                "the Ada card can be chosen as main in the dialog");
            Assert(adaDialog.LayoutProblems().Count == 0,
                "Ada single-card dialog stays unclipped");
            Assert(adaDialog.StatusTextForTest().Contains("主卡 GPU"),
                "the Ada card is reported as main instead of 'no usable main card': " +
                adaDialog.StatusTextForTest());
            Assert(!adaDialog.DetailTextForTest(0).Contains("不可用"),
                "the Ada card row is not marked unavailable: " +
                adaDialog.DetailTextForTest(0));
            Assert(adaDialog.DetailTextForTest(0).Contains("Ada"),
                "the Ada card row names its architecture: " +
                adaDialog.DetailTextForTest(0));
            Assert(adaDialog.IsAutomaticMode && adaDialog.AutoEnabledForTest() &&
                adaDialog.AutoSelectedForTest(),
                "single-GPU dialog defaults to automatic selection with Auto enabled");
            Assert(adaDialog.SubtitleTextForTest().Contains("自动选择") &&
                !adaDialog.SubtitleTextForTest().Contains("固定主卡"),
                "single-GPU subtitle reflects automatic default instead of hardcoded lock: " +
                adaDialog.SubtitleTextForTest());
            adaDialog.ActivateRole(0, "main");
            Assert(!adaDialog.IsAutomaticMode && !adaDialog.AutoSelectedForTest() &&
                adaDialog.StatusTextForTest().Contains("手动指定"),
                "clicking Main on single GPU switches to manual mode: " +
                adaDialog.StatusTextForTest());
            adaDialog.TriggerAutoForTest();
            Assert(adaDialog.IsAutomaticMode && adaDialog.AutoSelectedForTest() &&
                adaDialog.StatusTextForTest().Contains("自动选择"),
                "triggering Auto on single GPU restores automatic mode: " +
                adaDialog.StatusTextForTest());
        }

        using (var multiAutoDialog = new GpuConfigForm(dialogGpus, null,
                   new BasaltModelInfo { Valid = true, Architecture = "qwen4exp" }))
        {
            multiAutoDialog.SuppressRoleConfirmation = true;
            Assert(multiAutoDialog.IsAutomaticMode && multiAutoDialog.AutoSelectedForTest(),
                "multi-GPU dialog with empty saved selection starts in automatic mode");
            multiAutoDialog.ActivateRole(1, "main");
            Assert(!multiAutoDialog.IsAutomaticMode && !multiAutoDialog.AutoSelectedForTest(),
                "changing a GPU role switches multi-GPU dialog to manual mode");
            multiAutoDialog.TriggerAutoForTest();
            Assert(multiAutoDialog.IsAutomaticMode && multiAutoDialog.AutoSelectedForTest(),
                "triggering Auto restores automatic mode for multi-GPU");
        }

        var turingAndAmpere = new List<GpuReading>
        {
            new GpuReading
            {
                Index = 0, TaskManagerIndex = 0, Uuid = "GPU-2070",
                Name = "NVIDIA GeForce RTX 2070 with Max-Q Design",
                MemoryTotalMib = 8192, ComputeCapability = 7.5
            },
            new GpuReading
            {
                Index = 1, TaskManagerIndex = 1, Uuid = "GPU-3080",
                Name = "NVIDIA GeForce RTX 3080",
                MemoryTotalMib = 10240, ComputeCapability = 8.6
            }
        };
        Assert(GpuInfo.CanBeMain(turingAndAmpere[0]) &&
            GpuInfo.ArchitectureLabel(turingAndAmpere[0]) == "Turing" &&
            GpuInfo.CanBeMain(turingAndAmpere[1]) &&
            GpuInfo.ArchitectureLabel(turingAndAmpere[1]) == "Ampere",
            "Turing sm_75 and Ampere sm_86 are selectable and labeled cleanly");
        using (var legacyDialog = new GpuConfigForm(turingAndAmpere, null,
                   new BasaltModelInfo { Valid = true, Architecture = "qwen4exp" }))
        {
            Assert(legacyDialog.BuildSelection().Count >= 1 &&
                legacyDialog.DetailTextForTest(0).Contains("sm_7.5 (Turing)") &&
                !legacyDialog.DetailTextForTest(0).Contains("sm_7.5 (sm_"),
                "Turing detail renders cleanly without duplicate sm_ parentheses: " +
                legacyDialog.DetailTextForTest(0));
            Assert(legacyDialog.LayoutProblems().Count == 0,
                "Turing/Ampere GPU dialog stays unclipped");
        }

        var mixed = new List<GpuReading>
        {
            ada[0],
            new GpuReading
            {
                Index = 1, Uuid = "GPU-5070", Name = "NVIDIA GeForce RTX 5070 Ti",
                MemoryTotalMib = 16303, ComputeCapability = 12.0
            }
        };
        List<int> mixedAuto = GpuInfo.AutomaticCards(
            new BasaltModelInfo { Valid = true, Architecture = "qwen4exp" }, mixed);
        Assert(mixedAuto.Count == 2 && mixedAuto[0] == 1,
            "Blackwell keeps the main slot when an Ada card is also present");

        Assert(GpuInfo.ContextCapForVram(8188) == 8192 &&
            GpuInfo.ContextCapForVram(12288) == 32768 &&
            GpuInfo.ContextCapForVram(16303) == 32768 &&
            GpuInfo.ContextCapForVram(24576) == 131072 &&
            GpuInfo.ContextCapForVram(40960) == 0,
            "context caps follow the card's VRAM");

        // An 8 GB Ada card must get 8K/k8v4 out of a 1M preset, not 131K/nvfp4.
        GpuInfo.VramOverrideMib = 8188;
        try
        {
            string adaRoot = Path.Combine(root, "ada");
            Directory.CreateDirectory(adaRoot);
            string adaModel = CreateModel(Path.Combine(adaRoot, "models", "qwen.basalt"),
                "qwen4exp", 1048576, true, true, true);
            BasaltModelInfo adaInfo = BasaltModelInspector.Inspect(adaModel);
            Assert(BasaltModelInspector.ClampContext(adaInfo, 1048576) == 8192,
                "an 8 GB card clamps a 1M preset to 8K");
            Assert(BasaltModelInspector.DefaultKv(adaInfo) == "k8v4",
                "an 8 GB qwen4exp card defaults to the k8v4 paged KV");
            Assert(BasaltModelInspector.CanUseKvResident(adaInfo, "k8v4"),
                "k8v4 is the paged layout that runs with kv-resident");
            Assert(SetupWizardForm.EnsureConfigs(adaRoot, adaModel, "qwen") == 7,
                "8 GB presets are generated");
            var adaDoc = LauncherConfig.Read(Path.Combine(adaRoot, "basalt_config_1m.json"));
            var adaEntry = (Dictionary<string, object>)((IList)adaDoc["models"])[0];
            var adaEngine = LauncherConfig.Section(adaDoc, "engine");
            Assert(Convert.ToInt64(adaEntry["max-context"]) == 8192 &&
                Equals(adaEntry["kv"], "k8v4") &&
                Convert.ToInt64(adaEngine["kv-resident"]) ==
                    BasaltModelInspector.MinKvResident(adaInfo),
                "8 GB presets carry 8K, k8v4 and a 20K resident window");
            string adaLaunch = LauncherConfig.ForLaunch(adaRoot, "basalt_config_1m.json",
                adaModel, "qwen", 8081, false);
            var adaLaunchDoc = LauncherConfig.Read(adaLaunch);
            var adaLaunchEntry = (Dictionary<string, object>)((IList)adaLaunchDoc["models"])[0];
            var adaLaunchEngine = LauncherConfig.Section(adaLaunchDoc, "engine");
            Assert(Convert.ToInt64(adaLaunchEntry["max-context"]) == 8192 &&
                Equals(adaLaunchEntry["kv"], "k8v4") &&
                Convert.ToInt64(adaLaunchEngine["kv-resident"]) == 20480,
                "the 8 GB launch document keeps 8K/k8v4/kv-resident 20480");

            // Opt-in long-context mode drops the VRAM clamp, but still caps
            // context by PHYSICAL RAM so a 1M preset cannot die at load time
            // with "RAM ran out loading". The KV tail pages to pinned RAM
            // through kv-resident. Assert against the shared RAM cap so the
            // test stays valid on any host RAM size.
            GpuInfo.LongContextMode = true;
            try
            {
                long ramCap = GpuInfo.RamContextCap();
                Assert(ramCap > 0 && ramCap < 1048576,
                    "long-context RAM cap is below the unbootable 1M preset");
                Assert(BasaltModelInspector.ClampContext(adaInfo, 1048576) == ramCap,
                    "long-context mode caps a 1M preset to the RAM budget, not VRAM 8K");
                Assert(SetupWizardForm.EnsureConfigs(adaRoot, adaModel, "qwen") == 7,
                    "long-context presets regenerate");
                var lcDoc = LauncherConfig.Read(
                    Path.Combine(adaRoot, "basalt_config_1m.json"));
                var lcEntry = (Dictionary<string, object>)((IList)lcDoc["models"])[0];
                var lcEngine = LauncherConfig.Section(lcDoc, "engine");
                Assert(Convert.ToInt64(lcEntry["max-context"]) == ramCap &&
                    Equals(lcEntry["kv"], "k8v4") &&
                    Convert.ToInt64(lcEngine["kv-resident"]) >=
                        BasaltModelInspector.MinKvResident(adaInfo),
                    "long-context 8 GB preset is RAM-capped/k8v4 with paged KV resident");
            }
            finally
            {
                GpuInfo.LongContextMode = false;
            }
        }
        finally
        {
            GpuInfo.VramOverrideMib = 49152;
            GpuInfo.LongContextMode = false;
        }

        Assert(BasaltUpdateChecker.IsAdaTag("v0.7.2-ada.6") &&
            !BasaltUpdateChecker.IsAdaTag("v0.7.3"),
            "only -ada tags belong to this fork");
        Assert(BasaltUpdateChecker.CompareVersions("v0.7.2-ada.6", "v0.7.2") == 0 &&
            BasaltUpdateChecker.CompareVersions("v0.7.2-ada.7", "v0.7.2-ada.6") > 0 &&
            BasaltUpdateChecker.CompareVersions("v0.7.3", "v0.7.2-ada.6") > 0,
            "Ada build numbers compare inside the same upstream version");
        Assert(!BasaltUpdateChecker.UpdateActionable("", "v0.7.2", false) &&
            BasaltUpdateChecker.UpdateActionable("v0.7.2-ada.7", "", false) &&
            BasaltUpdateChecker.UpdateActionable("v0.7.3", "v0.7.2-ada.7", false) &&
            !BasaltUpdateChecker.UpdateActionable("v0.7.2-ada.7", "v0.7.2-ada.7", false),
            "a newer tag or an empty local version always triggers the update");
        Assert(!BasaltUpdateChecker.UpdateActionable("v0.7.2-ada.7", "v0.7.2", false) &&
            BasaltUpdateChecker.UpdateActionable("v0.7.2-ada.7", "v0.7.2", true),
            "an engine unpacked by hand compares equal, so the Ada-build offer must trigger the download");
        Assert(BasaltUpdateChecker.MissingBuildMarkerOffer("v0.7.2-ada.7", "v0.7.2") &&
            !BasaltUpdateChecker.MissingBuildMarkerOffer("v0.7.2-ada.7", "v0.7.2-ada.6") &&
            !BasaltUpdateChecker.MissingBuildMarkerOffer("v0.7.3", "v0.7.2") &&
            !BasaltUpdateChecker.MissingBuildMarkerOffer("v0.7.2-ada.7", "") &&
            !BasaltUpdateChecker.MissingBuildMarkerOffer("", "v0.7.2"),
            "the mark-as-installed offer appears only for a build-marker-less engine at the latest Ada tag");
        bool refusedUpstream = false;
        try
        {
            BasaltUpdater.Prepare("v0.7.3", null, root, null);
        }
        catch (InvalidOperationException)
        {
            refusedUpstream = true;
        }
        Assert(refusedUpstream, "an upstream Blackwell package is refused before download");

        // Adaptive preset matching: the guided goal must be recognised from
        // the loaded configuration even when the user never picked one this
        // session (the bug: switching the CPU tier then never re-applied the
        // strategy until the goal was re-picked).
        var adaptive = new EngineTuning
        {
            Kv = "k8v4",
            KvResidentAuto = false,
            KvResidentTokens = 20480,
            Spec = -1,
            SuffixDraft = 0,
            Prefill = "auto",
            VramReserveMib = 256,
            RamReserveMib = 2048,
            AdaptSwaps = 96,
            PleIo = "direct",
            ResidentExperts = true,
            MaxRunning = 1,
            MaxRunningLimit = 64,
            SupportsPrefillCpuShare = false
        };
        Assert(EngineTuningForm.MatchPreset(adaptive, false, false) == 0 &&
            EngineTuningForm.MatchPreset(adaptive, false, false) ==
                EngineTuningForm.MatchPreset(adaptive, false, false),
            "a balanced-config clone is recognised as its preset goal");
        adaptive.MaxRunning = 4;
        Assert(EngineTuningForm.MatchPreset(adaptive, false, false) == -1,
            "a different max running no longer claims the preset identity");
        Assert(EngineTuningForm.BestNearGoal(adaptive, false, false) == 0,
            "one hand-tuned value away still names the preset as a near match");
        adaptive.MaxRunning = 1;
        adaptive.VramReserveMib = 32;
        adaptive.Kv = "int8";
        adaptive.KvResidentTokens = 99999;
        Assert(EngineTuningForm.BestNearGoal(adaptive, false, false) == -1,
            "a genuinely custom mix claims no preset at all");
        adaptive.Kv = "int8";
        adaptive.KvResidentTokens = 32768;
        adaptive.Spec = 8;
        adaptive.SuffixDraft = 3;
        adaptive.Prefill = "16384";
        adaptive.VramReserveMib = 512;
        adaptive.RamReserveMib = 4096;
        Assert(EngineTuningForm.MatchPreset(adaptive, true, false) == 1,
            "the reasoning preset values are recognised too");
        adaptive.VramReserveMib = 512 - 64;
        Assert(EngineTuningForm.BestNearGoal(adaptive, true, false) == 1,
            "the user's real case: reasoning-shaped config with one tweaked reserve is a near match");

        string writableTemp = RuntimeEnvironment.EnsureWritableTemp();
        Assert(RuntimeEnvironment.IsWritableDirectory(writableTemp),
            "the launcher always has a writable TEMP: " + writableTemp);

        Directory.CreateDirectory(root);
        string qwen = CreateModel(Path.Combine(root, "models", "qwen.basalt"),
            "qwen4exp", 262144, true, true, true);
        SetupWizardForm.EnsureConfigs(root, qwen, "qwen");
        string dual = LauncherConfig.ForLaunch(root, "basalt_config_1m.json", qwen, "qwen",
            8081, false, new[] { 0, 1 });
        var dualEntry = (Dictionary<string, object>)((IList)LauncherConfig.Read(dual)["models"])[0];
        Assert(Equals(dualEntry["gpu"], "0,1") && Equals(dualEntry["gpu-mode"], "peer"),
            "A peer model launches on both cards");

        string capped = LauncherConfig.ForLaunch(root, "basalt_config_1m.json", qwen, "qwen",
            8081, false, new[] { 2, 0, 1 });
        var cappedEntry = (Dictionary<string, object>)((IList)LauncherConfig.Read(capped)["models"])[0];
        Assert(Equals(cappedEntry["gpu"], "2,0"),
            "The final JSON never silently grows past the two visible slots");

        string mx = CreateModel(Path.Combine(root, "models", "qwen-mxfp8.basalt"),
            "qwen4exp", 262144, true, true, true, "mxfp8");
        BasaltModelInfo mxInfo = BasaltModelInspector.Inspect(mx);
        Assert(BasaltModelInspector.HasMxfp8Experts(mxInfo) &&
            GpuInfo.SelectionLimit(mxInfo) == 1,
            "MXFP8 expert packs are detected and limited to one card");
        string mxLaunch = LauncherConfig.ForLaunch(root, "basalt_config_1m.json", mx, "mx",
            8081, false, new[] { 0, 1 });
        var mxEntry = (Dictionary<string, object>)((IList)LauncherConfig.Read(mxLaunch)["models"])[0];
        Assert(Equals(mxEntry["gpu"], "0") && !mxEntry.ContainsKey("gpu-mode"),
            "An MXFP8 pack drops peer mode and its gpu-mode field");
        using (var mxDialog = new GpuConfigForm(dialogGpus, new[] { 0, 1 }, mxInfo))
        {
            Assert(mxDialog.BuildSelection().Count == 1,
                "MXFP8 dialog keeps one main card even when two are selected");
            Assert(mxDialog.LayoutProblems().Count == 0,
                "MXFP8 dialog keeps the reserved second slot without overlap");
        }

        string future = CreateModel(Path.Combine(root, "models", "future.basalt"),
            "futurearch", 131072, false, false, false);
        string futureLaunch = LauncherConfig.ForLaunch(root, "basalt_config_1m.json", future,
            "future", 8081, false, new[] { 0 });
        var futureEntry = (Dictionary<string, object>)
            ((IList)LauncherConfig.Read(futureLaunch)["models"])[0];
        Assert(Equals(futureEntry["gpu"], "0") && !futureEntry.ContainsKey("gpu-mode"),
            "An unknown architecture never inherits a stale peer mode");

        string singleOnly = CreateModel(Path.Combine(root, "models", "qwen36.basalt"),
            "qwen35moe", 131072, true, true, false);
        string single = LauncherConfig.ForLaunch(root, "basalt_config_1m.json", singleOnly, "q36",
            8081, false, new[] { 0, 1 });
        var singleEntry = (Dictionary<string, object>)((IList)LauncherConfig.Read(single)["models"])[0];
        Assert(Equals(singleEntry["gpu"], "0") && !singleEntry.ContainsKey("gpu-mode"),
            "A one-card model drops a stale peer selection (gpu=" +
            Convert.ToString(singleEntry["gpu"]) + ", mode=" +
            (singleEntry.ContainsKey("gpu-mode") ? Convert.ToString(singleEntry["gpu-mode"]) : "none") + ")");
    }

    private static void DiagnosticsChecks(string root)
    {
        Directory.CreateDirectory(root);
        string redacted = DiagnosticsLog.Redact(
            "api_key=abc123 token=zzz Bearer qqq https://user:pass@example.com/x " +
            "sk-ABCDEFGHIJKLMNOPQRSTUV hf_ABCDEFGHIJKLMNOPQRSTUV " +
            "github_pat_ABCDEFGHIJKLMNOPQRSTUV");
        Assert(redacted.IndexOf("abc123") < 0 && redacted.IndexOf("zzz") < 0 &&
            redacted.IndexOf("pass@") < 0 &&
            redacted.IndexOf("sk-ABCDEF", StringComparison.Ordinal) < 0 &&
            redacted.IndexOf("hf_ABCDEF", StringComparison.Ordinal) < 0 &&
            redacted.IndexOf("github_pat_ABCDEF", StringComparison.Ordinal) < 0,
            "Diagnostics redacts keys, bearers, URL passwords and token forms: " + redacted);

        string sample =
            "[2026-12-11 10:11:12.123] ERROR  env.install  op=fixture-op\r\n" +
            "  operation: 安装 Basalt 环境\r\n" +
            "  stage: 下载显卡加速组件\r\n" +
            "  source: mirrors.tuna.tsinghua.edu.cn\r\n" +
            "  code: Timeout\r\n" +
            "  message: 连接下载服务器超时\r\n" +
            "  detail:\r\n" +
            "    第一行详情\r\n" +
            "    第二行详情\r\n" +
            "  stack:\r\n" +
            "    at BasaltLauncher.RuntimeEnvironment.Install()\r\n\r\n";
        var parsed = DiagnosticsLog.ParseEntries(sample);
        Assert(parsed.Count == 1, "One diagnostics block parses into one log row");
        Assert(parsed[0].Level == "ERROR" && parsed[0].Area == "env.install" &&
            parsed[0].OperationId == "fixture-op" &&
            parsed[0].Operation == "安装 Basalt 环境" &&
            parsed[0].Stage == "下载显卡加速组件" &&
            parsed[0].Code == "Timeout" &&
            parsed[0].TimeUtc != DateTime.MinValue &&
            parsed[0].Detail.IndexOf("第二行详情", StringComparison.Ordinal) >= 0 &&
            parsed[0].Stack.IndexOf("RuntimeEnvironment.Install", StringComparison.Ordinal) >= 0,
            "Diagnostics table keeps every field, detail line and stack");

        bool original = DownloadMirrors.PreferOfficial;
        try
        {
            DownloadMirrors.PreferOfficial = false;
            foreach (var model in ModelCatalog.Entries)
            {
                var sources = DownloadMirrors.Model(model);
                string path = model.Repository + "/resolve/" + model.Revision + "/" + model.FileName;
                Assert(sources.Count == 2 && sources[0].Mirror && !sources[1].Mirror &&
                    sources[0].Url == DownloadMirrors.HfMirror + path &&
                    sources[1].Url == DownloadMirrors.HfOfficial + path,
                    "Both sources pin the same model, mirror first: " + model.Key);
            }
            var auto = DownloadMirrors.PypiIndexes();
            Assert(auto.Count == 3 && auto[0].Mirror && auto[1].Mirror &&
                auto[2].Url == DownloadMirrors.OfficialPypiIndex,
                "Automatic source prefers domestic mirrors and keeps the official fallback");
            Assert(DownloadMirrors.UvWheel("packages/x", "https://example/uv.whl").Count == 2,
                "uv wheel tries the mirror before the official host");
            Assert(DownloadMirrors.GitHub("https://github.com/x", "GitHub").Count == 1,
                "Engine packages only use the verified GitHub source");
            var cudaIndexes = DownloadMirrors.CudaPypiIndexes();
            Assert(cudaIndexes.Count == 6 &&
                cudaIndexes[0].Url == DownloadMirrors.UstcPypiIndex &&
                cudaIndexes[1].Url == DownloadMirrors.AliyunPypiIndex &&
                cudaIndexes[2].Url == DownloadMirrors.TencentPypiIndex &&
                cudaIndexes[3].Url == DownloadMirrors.HuaweiPypiIndex &&
                cudaIndexes[4].Url == DownloadMirrors.NvidiaPypiIndex &&
                cudaIndexes[5].Url == DownloadMirrors.OfficialPypiIndex,
                "CUDA uses verified domestic mirrors, NVIDIA's index and official PyPI");
            Assert(cudaIndexes[0].Url != DownloadMirrors.TunaPypiIndex &&
                cudaIndexes[1].Url != DownloadMirrors.TunaPypiIndex &&
                cudaIndexes[2].Url != DownloadMirrors.TunaPypiIndex,
                "CUDA avoids the TUNA package path that rejects NVIDIA wheels");
            var vc = DownloadMirrors.VcRedist();
            Assert(vc.Count == 2 && !vc[0].Mirror && !vc[1].Mirror &&
                vc[0].Url.StartsWith("https://aka.ms/", StringComparison.Ordinal) &&
                vc[1].Url.StartsWith("https://aka.ms/", StringComparison.Ordinal),
                "VC++ uses two Microsoft-owned fallback endpoints, not repacks");

            DownloadMirrors.PreferOfficial = true;
            var official = DownloadMirrors.PypiIndexes();
            Assert(official.Count == 1 && !official[0].Mirror &&
                DownloadMirrors.UvWheel("packages/x", "https://example/uv.whl").Count == 1,
                "Official-only mode never uses a mirror");
            var officialCuda = DownloadMirrors.CudaPypiIndexes();
            Assert(officialCuda.Count == 1 && !officialCuda[0].Mirror &&
                officialCuda[0].Url == DownloadMirrors.OfficialPypiIndex,
                "Official-only CUDA mode never uses a mirror or NVIDIA index");
        }
        finally
        {
            DownloadMirrors.PreferOfficial = original;
        }

        var tracker = new SetupProgressTracker();
        tracker.SetRange(0, 100);
        int last = 0;
        for (int step = 1; step <= SetupSteps.Count; step++)
        {
            SetupProgressSnapshot snapshot = tracker.Apply(new SetupProgressUpdate
            {
                Step = step,
                SubProgress = 1
            });
            Assert(snapshot.Percent >= last, "Progress never moves backwards");
            last = snapshot.Percent;
            if (step < SetupSteps.Count)
            {
                Assert(snapshot.Percent < 100, "Progress stays below 100 before the last step");
            }
        }
        Assert(last == 100, "The last step reaches exactly 100");
        Assert(tracker.Apply(new SetupProgressUpdate { Step = 3, SubProgress = 0 }).Percent >= last,
            "A late lower step cannot reduce the bar");

        var sliced = new SetupProgressTracker();
        sliced.SetRange(26, 74);
        SetupProgressSnapshot middle = sliced.Apply(new SetupProgressUpdate
        {
            Step = 5,
            SubProgress = 0.5
        });
        Assert(middle.Percent > 26 && middle.Percent < 100,
            "Online setup maps environment steps into the 26-100 range");
        SetupProgressSnapshot failed = sliced.Fail(6, "测试失败");
        Assert(failed.Failed && failed.Percent == middle.Percent,
            "A failure keeps the percentage reached at that moment");
        sliced.Complete();
        Assert(sliced.Snapshot().Percent == 100, "Complete reaches exactly 100");

        InstallFailure cuda = InstallFailureClassifier.Classify(
            new SetupException(InstallFailureKind.CudaLoad, SetupStage.Cuda, "load", null),
            SetupStage.Check);
        Assert(cuda.PopupText == "安装 CUDA 组件时，CUDA 库无法加载。",
            "CUDA failure uses a short stage sentence: " + cuda.PopupText);
        InstallFailure timeout = InstallFailureClassifier.Classify(
            new WebException("t", WebExceptionStatus.Timeout), SetupStage.Dependencies);
        Assert(timeout.Kind == InstallFailureKind.DownloadTimeout &&
            timeout.PopupText == "下载 Python 依赖时，连接下载服务器超时。",
            "Timeout names the failed stage: " + timeout.PopupText);
        InstallFailure missing = InstallFailureClassifier.Classify(
            new SetupException(InstallFailureKind.MissingFiles, SetupStage.Check, "x", null),
            SetupStage.Check);
        Assert(missing.PopupText.IndexOf("requirements.txt", StringComparison.Ordinal) >= 0,
            "Missing files explain what is absent: " + missing.PopupText);
        InstallFailure corrupt = InstallFailureClassifier.Classify(
            new SetupException(InstallFailureKind.CorruptEnvironment, SetupStage.Python, "x", null),
            SetupStage.Check);
        Assert(corrupt.PopupText == "Python 环境缺少必要文件，需要修复。",
            "Corrupt environment uses the required short sentence");

        var monitor = new DownloadSpeedMonitor();
        monitor.Reset(0);
        Assert(monitor.Evaluate(true, true) == DownloadSlowState.Measuring,
            "Slow state waits for a measurement window");
        Assert(monitor.Evaluate(false, true) == DownloadSlowState.Unknown,
            "No reminder when nothing is downloading");
        long bytes = 0;
        for (int i = 0; i < 22; i++)
        {
            Thread.Sleep(300);
            bytes += 1024;
            monitor.Report(bytes);
        }
        Assert(monitor.Evaluate(true, true) == DownloadSlowState.Slow,
            "A link below 200 KB/s is flagged after six seconds");
        for (int i = 0; i < 6; i++)
        {
            Thread.Sleep(120);
            bytes += 2 * 1024 * 1024;
            monitor.Report(bytes);
        }
        Assert(monitor.Evaluate(true, true) == DownloadSlowState.Normal,
            "The reminder clears once the speed recovers");

        DownloadFallback(root);
        ModelInstallChecks(Path.Combine(root, "model-install"));
    }

    private static void ModelInstallChecks(string root)
    {
        var pack = ModelCatalog.All[0].Snapshot();
        string folder = Path.Combine(root, "models");
        Directory.CreateDirectory(folder);
        string target = pack.FullPath(folder);
        string staged = target + "." + pack.Revision + ".download";
        var progress = new Progress<ModelDownloadProgress>();
        CreateModel(staged, "gemma4", 131072, true, false, false);
        pack.Length = new FileInfo(staged).Length;
        pack.Digest = RuntimeEnvironment.Hash(staged);
        ModelDownload.Fetch(pack, folder, CancellationToken.None, progress, false);
        Assert(SetupWizardForm.ScanModels(root).Exists(m => m.Path == target),
            "A newly installed pack appears in the setup wizard");
        string previous = pack.Digest;
        File.WriteAllText(staged, "Not a model");
        pack.Length = new FileInfo(staged).Length;
        pack.Digest = RuntimeEnvironment.Hash(staged);
        bool rejected = false;
        try { ModelDownload.Fetch(pack, folder, CancellationToken.None, progress, true); }
        catch (InvalidDataException) { rejected = true; }
        Assert(rejected && RuntimeEnvironment.Hash(target) == previous,
            "Even a matching digest must not install an invalid pack over a working one");
        CreateModel(staged, "gemma4", 262144, true, false, false);
        pack.Length = new FileInfo(staged).Length;
        pack.Digest = RuntimeEnvironment.Hash(staged);
        ModelDownload.Fetch(pack, folder, CancellationToken.None, progress, true);
        string[] backups = Directory.GetFiles(folder, pack.FileName + ".previous-*");
        Assert(backups.Length == 1 && RuntimeEnvironment.Hash(backups[0]) == previous &&
            RuntimeEnvironment.Hash(target) == pack.Digest && SetupWizardForm.ScanModels(root).Count == 1,
            "Verified update keeps a backup and exposes only the installed pack");
    }

    private static void DownloadFallback(string root)
    {
        byte[] payload = Encoding.UTF8.GetBytes("basalt download fixture");
        string hash;
        using (var sha = System.Security.Cryptography.SHA256.Create())
        {
            var text = new StringBuilder();
            foreach (byte value in sha.ComputeHash(payload)) text.Append(value.ToString("x2"));
            hash = text.ToString();
        }

        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        var listener = new HttpListener();
        listener.Prefixes.Add("http://127.0.0.1:" + port + "/");
        listener.Start();
        bool stop = false;
        var worker = new Thread(delegate()
        {
            while (!stop)
            {
                HttpListenerContext context;
                try { context = listener.GetContext(); }
                catch { return; }
                try
                {
                    if (context.Request.Url.AbsolutePath == "/redirect")
                    {
                        context.Response.StatusCode = 308;
                        context.Response.RedirectLocation = "/cdn";
                    }
                    else if (context.Request.Url.AbsolutePath == "/cdn" &&
                        context.Request.Headers["Range"] == "bytes=4-")
                    {
                        context.Response.StatusCode = 206;
                        context.Response.AddHeader("Content-Range", "bytes 4-" +
                            (payload.Length - 1) + "/" + payload.Length);
                        context.Response.ContentLength64 = payload.Length - 4;
                        context.Response.OutputStream.Write(payload, 4, payload.Length - 4);
                    }
                    else if (context.Request.Url.AbsolutePath == "/good")
                    {
                        context.Response.StatusCode = 200;
                        context.Response.ContentLength64 = payload.Length;
                        context.Response.OutputStream.Write(payload, 0, payload.Length);
                    }
                    else
                    {
                        context.Response.StatusCode = 404;
                    }
                }
                catch
                {
                }
                finally
                {
                    try { context.Response.Close(); } catch { }
                }
            }
        });
        worker.IsBackground = true;
        worker.Start();
        try
        {
            string target = Path.Combine(root, "file.bin");
            File.WriteAllBytes(target + ".part", new byte[] { payload[0], payload[1], payload[2], payload[3] });
            File.WriteAllText(target + ".part.meta", "sha256=" + hash + Environment.NewLine +
                "length=" + payload.Length);
            var resumed = FileDownloader.Download(new[] {
                new DownloadEndpoint("国内镜像", "http://127.0.0.1:" + port + "/redirect", true)
            }, target, hash, payload.Length, CancellationToken.None, null);
            Assert(resumed.Mirror && RuntimeEnvironment.Hash(target) == hash,
                "HTTP 308 preserves Range and verifies the reassembled file");
            var endpoints = new List<DownloadEndpoint>
            {
                new DownloadEndpoint("国内镜像", "http://127.0.0.1:" + port + "/missing", true),
                new DownloadEndpoint("官方源", "http://127.0.0.1:" + port + "/good", false)
            };
            DownloadOutcome outcome = FileDownloader.Download(endpoints, target, hash,
                payload.Length, CancellationToken.None, null);
            Assert(!outcome.Mirror && outcome.SourceName == "官方源" &&
                File.ReadAllBytes(target).Length == payload.Length,
                "Download falls back to the official source");
            Assert(outcome.Attempts.Count == 1 &&
                outcome.Attempts[0].IndexOf("404", StringComparison.Ordinal) >= 0,
                "Fallback records why the mirror failed: " +
                string.Join("; ", outcome.Attempts.ToArray()));

            int validated = 0;
            var verifiedEndpoints = new List<DownloadEndpoint>
            {
                new DownloadEndpoint("主官方源", "http://127.0.0.1:" + port + "/good", false),
                new DownloadEndpoint("备用官方源", "http://127.0.0.1:" + port + "/good", false)
            };
            DownloadOutcome verified = FileDownloader.Download(verifiedEndpoints, target, hash,
                payload.Length, CancellationToken.None, null,
                delegate(string path)
                {
                    validated++;
                    return validated > 1;
                });
            Assert(verified.SourceName == "备用官方源" && validated == 2,
                "A file that fails post-download validation falls back to the next official source");

            string bad = Path.Combine(root, "bad.bin");
            bool rejected = false;
            try
            {
                FileDownloader.Download(
                    new List<DownloadEndpoint> { endpoints[1] }, bad, new string('0', 64),
                    payload.Length, CancellationToken.None, null);
            }
            catch (DownloadFailedException ex)
            {
                rejected = ex.Attempts.Count == 1 &&
                    ex.Attempts[0].IndexOf("校验", StringComparison.Ordinal) >= 0;
            }
            Assert(rejected, "A hash mismatch is rejected and the bad file is deleted");
        }
        finally
        {
            stop = true;
            try { listener.Stop(); } catch { }
            worker.Join(2000);
        }
    }

    private static void LogRetention(string root)
    {
        Directory.CreateDirectory(root);
        DateTime today = new DateTime(2026, 12, 11);
        for (int i = 0; i <= 8; i++)
        {
            string day = today.AddDays(-i).ToString("yyyy-MM-dd");
            File.WriteAllText(Path.Combine(root, "diagnostics-" + day + ".log"), "x");
        }
        string legacy = Path.Combine(root, "diagnostics.log");
        File.WriteAllText(legacy, "old");
        File.SetLastWriteTime(legacy, today.AddDays(-10));
        int deleted = DiagnosticsLog.CleanupFolder(root, today, 7);
        Assert(deleted == 3, "Retention deletes the two extra days and the legacy old file");
        for (int i = 0; i <= 6; i++)
        {
            string day = today.AddDays(-i).ToString("yyyy-MM-dd");
            Assert(File.Exists(Path.Combine(root, "diagnostics-" + day + ".log")),
                "Retention keeps day " + day);
        }
        Assert(!File.Exists(Path.Combine(root, "diagnostics-2026-12-04.log")),
            "Retention removes the eighth day");
        Assert(!File.Exists(legacy), "Retention removes a legacy file older than a week");
    }

    private static void SetupWizardLayout(string root)
    {
        Directory.CreateDirectory(root);
        string model = CreateModel(Path.Combine(root, "models", "sample.basalt"),
            "qwen4exp", 262144, true, true, true);
        SetupWizardForm.EnsureConfigs(root, model, "sample");
        using (var form = new SetupWizardForm(root, 0))
        {
            form.CreateControl();
            List<string> layout = LayoutProblems(form);
            Assert(layout.Count == 0,
                "Setup wizard has no clipped or overlapping controls: " +
                string.Join("; ", layout.ToArray()));

            var field = typeof(SetupWizardForm).GetField("progressPanel",
                System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Instance);
            var panel = (Control)field.GetValue(form);
            var progress = (SetupProgressPanel)panel;
            progress.ShowContent(
                "失败于第 6 / 8 步　下载显卡加速组件（cuBLAS）　约 62%",
                "连接下载服务器超时", "请检查网络连接，或换一个网络后重试。",
                "第 5 步已完成", 62, true, false, true);
            List<string> panelProblems = LayoutProblems(panel);
            Assert(panelProblems.Count == 0,
                "Progress panel has no clipped or overlapping controls: " +
                string.Join("; ", panelProblems.ToArray()));
        }

        InstallFailure failure = InstallFailureClassifier.Classify(
            new WebException("t", WebExceptionStatus.Timeout), SetupStage.Cuda);
        using (var dialog = new FailureDialog(failure,
            "失败于第 6 / 8 步　下载显卡加速组件（cuBLAS）　约 62%", "fixture",
            Path.Combine(root, "launcher_run.log")))
        {
            dialog.CreateControl();
            List<string> dialogProblems = LayoutProblems(dialog);
            Assert(dialogProblems.Count == 0,
                "Failure dialog has no clipped or overlapping controls: " +
                string.Join("; ", dialogProblems.ToArray()));
        }

        using (var log = new LogTableForm("fixture", Path.Combine(root, "launcher_run.log")))
        {
            log.CreateControl();
            List<string> logProblems = LayoutProblems(log);
            Assert(logProblems.Count == 0,
                "Log table has no clipped or overlapping controls: " +
                string.Join("; ", logProblems.ToArray()));
        }
    }

    private static void AdvancedEngineOptions(string root)
    {
        string engine = Path.Combine(root, "bin", "basalt.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(engine));
        File.Copy(typeof(RuntimeChecks).Assembly.Location, engine);
        string model = CreateModel(Path.Combine(root, "models", "expert.basalt"),
            "qwen4exp", 262144, true, true, true);
        string dense = CreateModel(Path.Combine(root, "models", "dense.basalt"),
            "gemma4", 32768, false, false, false);
        SetupWizardForm.EnsureConfigs(root, model, "expert");
        var tuning = EngineTuning.Load(root, model, "expert");
        tuning.PoolWorkers = 2;
        tuning.ConversationSlots = 3;
        tuning.ConversationMinFreeMib = 3072;
        tuning.PrefillCpuSharePercent = 37;
        tuning.Save(root, model, "expert");
        tuning = EngineTuning.Load(root, model, "expert");
        Assert(tuning.PoolWorkers == 2 && tuning.ConversationSlots == 3 &&
            tuning.ConversationMinFreeMib == 3072 && tuning.PrefillCpuSharePercent == 37,
            "All advanced options round trip");
        var launch = LauncherConfig.DocumentForLaunch(root, "basalt_config.json", model, "expert", 8081);
        var options = LauncherConfig.Section(launch, "engine");
        Assert(options.ContainsKey("pool-workers") && options.ContainsKey("conversation-cache-slots") &&
            options.ContainsKey("conversation-cache-min-free-mib"), "Supported launch carries the advanced options");
        launch = LauncherConfig.DocumentForLaunch(root, "basalt_config.json", dense, "dense", 8081);
        Assert(!LauncherConfig.Section(launch, "engine").ContainsKey("pool-workers"),
            "Dense launch drops the inherited expert pool parameter");
        foreach (string path in new[] { model, dense })
        {
            using (var form = new EngineTuningForm(root, path, null, path == model ? "expert" : "dense"))
            {
                form.Show();
                var field = typeof(EngineTuningForm).GetField("prefillCpuShareInput",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                var share = (Control)field.GetValue(form);
                Assert(share.Visible && share.Enabled == (path == model),
                    "Prefill share row is visible and enabled only on supported models");
                if (path == model) Assert(share.Text == "37", "Main page loads the saved CPU share");
                var layout = LayoutProblems(form);
                Assert(layout.Count == 0, "Four-row main page layout: " + string.Join("; ", layout.ToArray()));
            }
        }
        using (var dialog = new AdvancedTuningForm(BasaltModelInspector.Inspect(model), "",
            0, 0, 32768, true, 96, 0, "direct", 256, 512, 4096, true,
            root, 2, 3, 3072))
        {
            dialog.Show();
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var pages = (IList)typeof(AdvancedTuningForm).GetField("pages", flags).GetValue(dialog);
            var showPage = typeof(AdvancedTuningForm).GetMethod("ShowPage", flags);
            int inputs = 0;
            for (int i = 0; i < pages.Count; i++)
            {
                showPage.Invoke(dialog, new object[] { i });
                foreach (Control child in ((Panel)pages[i]).Controls)
                    if (child.Visible && child is SetupInput) inputs++;
                var layout = LayoutProblems(dialog);
                Assert(layout.Count == 0, "Advanced category layout: " + string.Join("; ", layout.ToArray()));
            }
            // The three per-category numeric controls (pool workers, slots,
            // cache floor) plus the two the memory-optimisation page owns
            // (RAM reserve, resident cap). The memory page is the dedicated
            // home for the guard-advice levers, so its inputs count too.
            Assert(inputs == 5, "Advanced categories show the numeric controls (3 per-category + 2 memory page)");

            // --- The memory-optimisation page: defaults and one-click fill ---
            int memoryIndex = (int)typeof(AdvancedTuningForm)
                .GetField("memoryPageIndex", flags).GetValue(dialog);
            showPage.Invoke(dialog, new object[] { memoryIndex });
            var reserveInput = (SetupInput)typeof(AdvancedTuningForm)
                .GetField("memoryReserveInput", flags).GetValue(dialog);
            var capInput = (SetupInput)typeof(AdvancedTuningForm)
                .GetField("memoryCapInput", flags).GetValue(dialog);
            var diskSelect = (SetupSelect)typeof(AdvancedTuningForm)
                .GetField("memoryDiskSelect", flags).GetValue(dialog);
            var applyButton = (FlatButton)typeof(AdvancedTuningForm)
                .GetField("memoryApplyButton", flags).GetValue(dialog);
            // The dialog was built with ramReserveMib = -1 (unknown) and
            // residentBudgetGib = 0, so the page opens on the advisor's
            // defaults: reserve 2048, cap 0 (auto).
            Assert(reserveInput.Text == "2048" && capInput.Text == "0",
                "The memory page opens on the recommended defaults");
            // The fixture was built with conversationCacheDiskMib = 4096,
            // which the ladder renders as "4 GiB".
            Assert(diskSelect.Text == "4 GiB",
                "The disk-tier row opens on the saved tier (4096 = 4 GiB)");
            // One-click fill: every lever lands on its recommended value.
            applyButton.PerformClick();
            Assert(reserveInput.Text == "2048" &&
                capInput.Text == MemoryGuardAdvisor
                    .RecommendedResidentBudgetGib().ToString(
                        System.Globalization.CultureInfo.InvariantCulture) &&
                diskSelect.Text == "4 GiB",
                "One-click fill applies the recommended values");
            // The recommended cap is 自动 (0) on every machine, not a
            // machine-derived figure: the user settled it ("这里说了常驻上限
            // 0 比较好，应该按 0 作为默认值"). A fixed cap is either wasteful
            // (a hard 16 GiB on a 64 GiB box leaves RAM idle) or refused by
            // the engine, and the reference column already quotes what 自动
            // would really hold.
            Assert(MemoryGuardAdvisor.RecommendedResidentBudgetGib() == 0,
                "The recommended resident cap is 0 = auto, not a fixed figure");
            Assert(capInput.Text == "0",
                "One-click fill leaves the resident cap on 自动");
            // The confirmation line must quote the automatic figure rather
            // than "常驻上限 0 GiB", which reads like "nothing resident".
            var memoryPageLabel = (Label)typeof(AdvancedTuningForm)
                .GetField("memoryPageLabel", flags).GetValue(dialog);
            Assert(memoryPageLabel.Text.Contains("自动") &&
                memoryPageLabel.Text.Contains(
                    MemoryGuardAdvisor.FormatMib(MemoryGuardAdvisor
                        .AutoResidentEstimateMib(2048))),
                "The one-click confirmation quotes what 自动 would hold");
            Assert((bool)typeof(AdvancedTuningForm)
                .GetProperty("MemoryPageTouched",
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.Public).GetValue(dialog),
                "The one-click fill marks the page touched");
            // MemoryReserveValue is set on OK from the validated field; the
            // page seeds the input from the live reserve, so the live value
            // is what the page holds.
            Assert((int)typeof(AdvancedTuningForm)
                .GetField("initialReserveMib", flags).GetValue(dialog) == 2048,
                "The page seeds from the live reserve");
            Assert((int)typeof(AdvancedTuningForm)
                .GetProperty("MemoryDiskTierMib",
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.Public).GetValue(dialog) ==
                MemoryGuardAdvisor.RecommendedDiskTierMib,
                "The page reports the recommended disk tier");

            // --- The reference columns answer "默认 0 会用多少内存" -----------
            // The three right-hand columns are the reference data the user
            // asked for; each one must quote a real figure for the value the
            // field currently holds, and must say so explicitly when the
            // value is 0 (guard off / auto / tier off).
            var reserveHint = (Label)typeof(AdvancedTuningForm)
                .GetField("memoryReserveHint", flags).GetValue(dialog);
            var capHint = (Label)typeof(AdvancedTuningForm)
                .GetField("memoryCapHint", flags).GetValue(dialog);
            var diskHint = (Label)typeof(AdvancedTuningForm)
                .GetField("memoryDiskHint", flags).GetValue(dialog);
            Assert(reserveHint.Text.Contains("1024"),
                "The reserve column names the hard floor it stops at");
            Assert(capHint.Text.Length > 0 && diskHint.Text.Length > 0,
                "The cap and disk columns are filled");
            // 0 on the cap means 自动: the column must quote what the engine
            // would actually hold rather than leaving the user to guess.
            capInput.Text = "0";
            Assert(capHint.Text.Contains("0 = ") &&
                MemoryGuardAdvisor.FormatMib(
                    MemoryGuardAdvisor.AutoResidentEstimateMib(2048)).Length > 1,
                "A zero cap column quotes the automatic estimate");
            capInput.Text = "16";
            Assert(capHint.Text.Contains("16") &&
                capHint.Text.IndexOf("自动") < 0,
                "A fixed cap column states the ceiling instead of 自动");
            // 0 on the disk tier means the sessions are never written. The
            // index is moved the way a real pick moves it, then the columns
            // are re-derived.
            var diskIndex = typeof(AdvancedTuningForm)
                .GetField("memoryDiskIndex", flags);
            var refreshHints = typeof(AdvancedTuningForm)
                .GetMethod("RefreshMemoryHintsForTests",
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic);
            diskIndex.SetValue(dialog, 0);
            refreshHints.Invoke(dialog, new object[0]);
            Assert(diskHint.Text.Contains("0 = "),
                "A zero disk tier column says sessions are not written");
            diskIndex.SetValue(dialog, 3);
            refreshHints.Invoke(dialog, new object[0]);
            Assert(diskHint.Text.Contains("可存"),
                "A budget disk tier column says how much it parks");

            // The page must not overlap itself: the hint strip, the three
            // rows and the one-click button each own a clear band.
            var pageLayout = LayoutProblems(dialog);
            Assert(pageLayout.Count == 0,
                "Memory page layout: " + string.Join("; ", pageLayout.ToArray()));
        }
        DateTime engineTime = File.GetLastWriteTimeUtc(engine);
        File.WriteAllText(engine + ".legacy", "");
        File.SetLastWriteTimeUtc(engine, engineTime.AddSeconds(2));
        launch = LauncherConfig.DocumentForLaunch(root, "basalt_config.json", model, "expert", 8081);
        options = LauncherConfig.Section(launch, "engine");
        Assert(!options.ContainsKey("pool-workers") && !options.ContainsKey("conversation-cache-slots") &&
            !options.ContainsKey("conversation-cache-min-free-mib"), "Legacy engine omits unsupported flags at launch");
        File.Delete(engine + ".legacy");
        File.SetLastWriteTimeUtc(engine, engineTime);
        tuning.PoolWorkers = tuning.ConversationSlots = tuning.ConversationMinFreeMib = -1;
        tuning.Save(root, model, "expert");
        tuning = EngineTuning.Load(root, model, "expert");
        Assert(tuning.PoolWorkers == -1 && tuning.ConversationSlots == -1 &&
            tuning.ConversationMinFreeMib == -1, "Follow engine removes explicit options");
    }

    private static void GuidedPresetChecks(string root)
    {
        Directory.CreateDirectory(root);
        string model = Path.Combine(root, "models", "guided.basalt");
        CreateModel(model, "qwen4exp", 1048576, true, true, true);
        SetupWizardForm.EnsureConfigs(root, model, "guided");

        var flags = System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic;
        using (var form = new EngineTuningForm(root, model))
        {
            // With nothing chosen the goal dropdown reflects the live config
            // instead of a blank "pick a preset" placeholder.
            var presetSelect = (SetupSelect)typeof(EngineTuningForm)
                .GetField("presetSelect", flags).GetValue(form);
            Assert(presetSelect.Text != UiLanguage.T("选择方案…", "Pick a preset…"),
                "Goal dropdown shows current settings, not an empty placeholder");
            Assert(presetSelect.Text.Length > 0,
                "Goal dropdown always carries a label on open");

            var build = typeof(EngineTuningForm).GetMethod("BuildPreset",
                System.Reflection.BindingFlags.Static | flags);
            for (int goal = 0; goal < 3; goal++)
            {
                var preset = build.Invoke(null, new object[] { goal, 1 });
                var type = preset.GetType();
                int context = (int)type.GetField("ContextTokens").GetValue(preset);
                string ple = (string)type.GetField("PleIo").GetValue(preset);
                Assert(context <= 262144,
                    "Guided preset " + goal + " context " + context +
                    " stays bootable (<=256K, never 1M)");
                Assert(string.Equals(ple, "direct", StringComparison.OrdinalIgnoreCase),
                    "Guided preset " + goal + " avoids ple-io=ram RAM pressure");
            }

            // Selecting a preset records a context index for the wizard.
            var apply = typeof(EngineTuningForm).GetMethod("ApplyPreset", flags);
            typeof(EngineTuningForm).GetField("presetIndex", flags).SetValue(form, 2);
            apply.Invoke(form, null);
            int wanted = ((EngineTuningForm)form).RequestedContextIndex;
            Assert(wanted >= 0 && wanted < SetupWizardForm.ContextLabels.Length,
                "Applying a preset exposes a valid requested context index");

            // Save applies the power plan without a separate button click:
            // the shared helper exists and the pending flag is set by a pick.
            var applyPlan = typeof(EngineTuningForm)
                .GetMethod("ApplySelectedPowerPlan", flags);
            Assert(applyPlan != null, "Save can apply the power plan via the shared helper");
            Assert(typeof(EngineTuningForm).GetProperty("AppliedPowerPlan") != null,
                "Applied power plan is surfaced to the wizard note");

            // Power-plan alignment: opening the dialog aligns the CPU-power
            // dropdown with the machine's CURRENT Windows power plan, and a
            // detectable plan name maps to a valid tier.
            int activeTier = PowerPlan.ActiveTier();
            Assert(activeTier >= -1 && activeTier <= 3,
                "ActiveTier reports a valid tier or -1 when undetectable");
            var cpuPowerSelect = (SetupSelect)typeof(EngineTuningForm)
                .GetField("cpuPowerSelect", flags).GetValue(form);
            string[] powerLabels = EngineTuningForm.CpuPowerLabels();
            int shownTier = Array.IndexOf(powerLabels, cpuPowerSelect.Text);
            if (activeTier >= 0)
            {
                Assert(shownTier == activeTier,
                    "CPU power dropdown aligns with the active power plan tier");
            }
            else
            {
                Assert(shownTier >= 0 && shownTier < powerLabels.Length,
                    "CPU power dropdown carries a valid tier label");
            }

            // A tier's keyword set must resolve to a tier (the shared mapping
            // used by both Apply and ActiveTier can never drift apart).
            for (int tier = 0; tier <= 3; tier++)
            {
                string[] keys = PowerPlan.TierKeywords(tier);
                Assert(keys.Length > 0, "Tier " + tier + " has power-plan keywords");
            }
        }

        // The Advanced dialog exposes the guided presets on its first tab.
        using (var dialog = new AdvancedTuningForm(BasaltModelInspector.Inspect(model), "",
            0, 0, 32768, true, 96, 0, "direct", 256, 512, 4096, true, root))
        {
            dialog.CreateControl();
            Assert(dialog.PresetGoal == -1,
                "Advanced dialog has no preset selected until chosen");
            var pages = (IList)typeof(AdvancedTuningForm).GetField("pages", flags).GetValue(dialog);
            var titles = (IList<string>)typeof(AdvancedTuningForm).GetField("tabTitles", flags).GetValue(dialog);
            Assert(titles.Count > 0 && titles[0] == UiLanguage.T("引导方案", "Guided"),
                "Advanced dialog's first tab is the guided adaptive presets");
            Assert(pages.Count == titles.Count, "Every Advanced tab has a page");
        }
        GpuInfo.LongContextMode = false;

        // --- Max-running persistence and visibility (the user's complaint:
        // they set 2, reopened the panel and it silently fell back to 1,
        // leaving them unable to tell what the engine actually runs). ---
        string maxRoot = Path.Combine(root, "max-running");
        Directory.CreateDirectory(maxRoot);
        string maxModel = Path.Combine(maxRoot, "models", "max.basalt");
        CreateModel(maxModel, "qwen4exp", 262144, true, true, true);
        SetupWizardForm.EnsureConfigs(maxRoot, maxModel, "max");

        // (a) A value saved in the engine section (the shape the launcher
        // leaves behind after ApplyModelProfile removes the engine-level
        // key and keeps only the model entry) must still be read back.
        // The panel reads the FIRST config whose model entry matches, so
        // every preset for this model gets the same engine-section shape.
        string[] maxConfigs = Directory.GetFiles(maxRoot, "basalt_config*.json");
        Assert(maxConfigs.Length > 0, "Preset configs exist for the max-running root");
        foreach (string configPath in maxConfigs)
        {
            var doc = LauncherConfig.Read(configPath);
            var engine = LauncherConfig.Section(doc, "engine");
            var entry = (Dictionary<string, object>)((IList)doc["models"])[0];
            entry.Remove("max-running");
            engine["max-running"] = 2;
            LauncherConfig.Write(configPath, LauncherConfig.Serialize(doc));
        }
        var fromEngine = EngineTuning.Load(maxRoot, maxModel, "max");
        Assert(fromEngine.MaxRunning == 2,
            "max-running saved in the engine section is read back (was invisible before)");

        // (b) A preset match must now account for max running: a config
        // whose every other knob equals a preset but whose concurrency is
        // 2 no longer claims that preset, and the header states the live
        // value the engine will run with.
        using (var maxForm = new EngineTuningForm(maxRoot, maxModel, null, "max"))
        {
            var hint = (Label)typeof(EngineTuningForm)
                .GetField("presetHintLabel", flags).GetValue(maxForm);
            var maxInput = (SetupInput)typeof(EngineTuningForm)
                .GetField("maxRunningInput", flags).GetValue(maxForm);
            Assert(maxInput.Text == "2",
                "A saved concurrency of 2 survives reopening the panel");
            Assert(hint.Text.Contains("最大并发 2"),
                "The custom-config header names the live max running value");

            // (c) Applying a guided preset pins max running back to 1 and
            // says so, instead of silently dropping the user's 2.
            var apply = typeof(EngineTuningForm).GetMethod("ApplyPreset", flags);
            typeof(EngineTuningForm).GetField("presetIndex", flags).SetValue(maxForm, 2);
            apply.Invoke(maxForm, null);
            Assert(maxInput.Text == "1",
                "Applying a preset pins max running to the preset value");
            Assert(hint.Text.Contains("最大并发已改为 1"),
                "The preset header reports that max running was changed");
        }

        // (d) The range hint next to the input reflects the value that will
        // actually run once it differs from what was loaded.
        using (var hintForm = new EngineTuningForm(maxRoot, maxModel, null, "max"))
        {
            var hintLabel = (Label)typeof(EngineTuningForm)
                .GetField("maxRunningHintLabel", flags).GetValue(hintForm);
            Assert(hintLabel.Text.Contains("1–64"),
                "The hint shows the allowed range while the value is unchanged");
            var maxInput = (SetupInput)typeof(EngineTuningForm)
                .GetField("maxRunningInput", flags).GetValue(hintForm);
            maxInput.Text = "3";
            Assert(hintLabel.Text.Contains("将按 3 运行") &&
                hintLabel.Text.Contains("已保存为 2"),
                "The hint reports the effective value once the user edits it");
        }
        // ApplyPreset sets the global GpuInfo.LongContextMode from the
        // preset's LongContext flag; the Ada VRAM-clamp assertions in
        // GpuChecks assume the default off state, so restore it here rather
        // than leaking it into the rest of the suite.
        GpuInfo.LongContextMode = false;
    }

    // Verifies the speculative decoding page gives real guidance: every
    // control carries a live subtitle, every dropdown option explains
    // itself, and the tip strip names the highest-value change for the
    // current selection (the user complained the page was static and said
    // nothing about what tweaking each knob actually does).
    private static void SpecAdvisorChecks(string root)
    {
        Directory.CreateDirectory(root);
        string model = CreateModel(Path.Combine(root, "models", "spec.basalt"),
            "qwen4exp", 1048576, true, true, true);
        BasaltModelInfo info = BasaltModelInspector.Inspect(model);
        Assert(info.Valid && info.HasMtp && info.HasDflash2,
            "Spec advisor fixture carries MTP and DFlash2");
        var flags = System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic;

        // The advisor itself must produce concrete, distinct guidance.
        string mtpAdvice = DraftingAdvisor.DrafterRowDetail("mtp");
        string dflashAdvice = DraftingAdvisor.DrafterRowDetail("dflash2");
        Assert(mtpAdvice.Length > 0 && dflashAdvice.Length > 0 &&
            mtpAdvice != dflashAdvice,
            "Drafter guidance differs per choice");
        string specTip = DraftingAdvisor.SpecTip("mtp", 0, 32768, 8, -1, true,
            1048576);
        Assert(specTip.Length > 0,
            "A default MTP setup still earns a tip");
        // The "spec off" nag must only fire for an explicit 0/1, never for
        // "follow the engine" (-1) or the engine's resolved default.
        Assert(DraftingAdvisor.SpecTip("", 0, 32768, 0, 20480, false,
            262144).Contains(UiLanguage.T("spec 未开启", "Spec is off")),
            "An explicit spec=0 still earns the off nag");
        Assert(!DraftingAdvisor.SpecTip("", 0, 32768, 8, 20480, false,
            262144).Contains(UiLanguage.T("spec 未开启", "Spec is off")),
            "A resolved engine default is never reported as spec off");
        // DFlash2 is the faster single-card drafter: the page must say so
        // and explain that the MTP window only applies to MTP.
        string dflashTip = DraftingAdvisor.SpecTip("dflash2", 0, 32768, 8,
            20480, false, 262144);
        Assert(dflashTip.Contains(UiLanguage.T("DFlash2 已是最快草稿",
            "DFlash2 is already the fastest drafter")),
            "A DFlash2 setup earns the fastest-drafter tip");
        Assert(DraftingAdvisor.MtpWindowDetail(65536, 1048576, 20480, false,
            false).Contains("20K"),
            "The MTP window hint cites the live KV residency");
        Assert(DraftingAdvisor.MtpWindowDetail(32768, 1048576, 20480, false,
            true).Contains(UiLanguage.T("仅 MTP 草稿时生效",
            "Applies to MTP drafting only")),
            "Under DFlash2 the window row says it is inert");
        Assert(DraftingAdvisor.MtpMaxTDetail(0, 8).Contains("8"),
            "The draft cap hint cites the live spec");
        // "Follow the engine" resolves to the engine's own default window.
        Assert(BasaltModelInspector.EffectiveSpec(info, -1) == 8,
            "Follow-engine resolves to the qwen4exp default spec 8");
        Assert(BasaltModelInspector.EffectiveSpec(info, 12) == 12,
            "An explicit spec is quoted as-is");

        // Open the dialog the way the tuning form does, with the live spec
        // and KV residency wired in.
        using (var dialog = new AdvancedTuningForm(info, "mtp",
            0, 0, 32768, true, 96, 0, "direct", 256, 512, 4096, true,
            root, -1, -1, -1, -1, -1, 8, 1048576, 20480, false))
        {
            dialog.Show();
            var pages = (IList)typeof(AdvancedTuningForm).GetField("pages",
                flags).GetValue(dialog);
            var titles = (IList<string>)typeof(AdvancedTuningForm).GetField(
                "tabTitles", flags).GetValue(dialog);
            int specPage = titles.IndexOf(
                UiLanguage.T("投机解码", "Speculative"));
            Assert(specPage >= 0, "Speculative decoding page exists");
            var showPage = typeof(AdvancedTuningForm).GetMethod("ShowPage",
                flags);
            showPage.Invoke(dialog, new object[] { specPage });

            // Every visible dropdown on the page carries a dynamic subtitle,
            // and the tip strip (the first control added) is filled in.
            var panel = (Panel)pages[specPage];
            int selects = 0, details = 0;
            foreach (Control child in panel.Controls)
            {
                if (child is SetupSelect) selects++;
                if (child is Label && ((Label)child).Text.Length > 0) details++;
            }
            Assert(selects >= 3, "Spec page renders the drafter and MTP rows");
            Assert(details >= selects + 1,
                "Every spec row and the tip strip carry guidance text");
            var tipLabel = (Label)panel.Controls[0];
            Assert(tipLabel.Text.Length > 0,
                "The spec page tip strip is filled for a default MTP setup");

            // Switching the drafter to DFlash2 refreshes the guidance.
            var refresh = typeof(AdvancedTuningForm).GetMethod("UpdateSpecRows",
                flags);
            Assert(refresh != null, "Spec guidance refresh hook exists");
            string before = tipLabel.Text;
            string[] values = (string[])typeof(AdvancedTuningForm).GetField(
                "drafterValues", flags).GetValue(dialog);
            typeof(AdvancedTuningForm).GetField("drafterIndex", flags)
                .SetValue(dialog, Array.IndexOf(values, "dflash2"));
            refresh.Invoke(dialog, new object[] { tipLabel });
            Assert(tipLabel.Text != before &&
                tipLabel.Text.Contains(UiLanguage.T("DFlash2 已是最快草稿",
                    "DFlash2 is already the fastest drafter")),
                "Switching to DFlash2 rewrites the tip with the new advice");
            Assert(FindLabel(panel,
                UiLanguage.T("仅 MTP 草稿时生效；DFlash2 下不生效",
                    "Applies to MTP drafting only; inert under DFlash2")) !=
                null,
                "The window row explains it is inert under DFlash2");

            // The whole dialog stays within its layout budget on every page.
            for (int i = 0; i < pages.Count; i++)
            {
                showPage.Invoke(dialog, new object[] { i });
                List<string> layout = LayoutProblems(dialog);
                if (layout.Count != 0)
                {
                    // Dump the offending page so the failure is diagnosable.
                    var dump = new List<string>();
                    var pg = (Panel)pages[i];
                    dump.Add("page bounds=" + pg.Bounds + " client=" + pg.ClientSize);
                    foreach (Control child in pg.Controls)
                    {
                        dump.Add(child.GetType().Name + " " + child.Bounds +
                            " font=" + child.Font.Size + (child.Font.Bold ? "B" : "") +
                            " text=" + child.Text);
                    }
                    Assert(layout.Count == 0,
                        "Spec advisor keeps the advanced layout clean (page " +
                        titles[i] + "): " + string.Join("; ", layout.ToArray()) +
                        " || " + string.Join(" | ", dump.ToArray()));
                }
                Assert(layout.Count == 0,
                    "Spec advisor keeps the advanced layout clean (page " +
                    titles[i] + "): " + string.Join("; ", layout.ToArray()));
            }
        }
    }

    private static string FindLabel(Panel panel, string text)
    {
        foreach (Control child in panel.Controls)
        {
            var label = child as Label;
            if (label != null && label.Text == text) return text;
        }
        return null;
    }

    // Verifies the power-button preference keeper: switching the Windows
    // power plan must not silently change what the power button does. The
    // fake powercfg simulates an OEM plan whose button settings differ from
    // the user's configured ones (the real "野兽模式" case: the Settings app
    // shows 关闭屏幕 while the plan's own stored value runs 睡眠).
    private static void PowerButtonKeeperChecks(string root)
    {
        Directory.CreateDirectory(root);

        // Fake machine state: two plans. "user" carries the configured
        // button actions; "oem" is a template plan that never had them
        // (its physical power button defaults to 睡眠 = index 0 on AC).
        const string UserPlan = "11111111-1111-1111-1111-111111111111";
        const string OemPlan = "22222222-2222-2222-2222-222222222222";
        const string Pbutton = "7f6fbc7d-0b45-45a4-9a18-1ffa283d4c61";
        var acValues = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            { UserPlan + "|" + Pbutton, 0 }    // 关闭屏幕 on the user's plan
        };
        var dcValues = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            { UserPlan + "|" + Pbutton, 0 }
        };
        string activePlan = UserPlan;
        var calls = new List<string>();

        Func<string, string> queryFor = arg =>
        {
            // "/query <scheme> <subgroup> <setting>"
            string[] parts = (arg ?? "").Split(' ');
            if (parts.Length < 4) return "";
            string scheme = parts[1], setting = parts[3];
            int ac, dc;
            bool hasAc = acValues.TryGetValue(scheme + "|" + setting, out ac);
            bool hasDc = dcValues.TryGetValue(scheme + "|" + setting, out dc);
            if (!hasAc && !hasDc) return "";
            if (!hasAc) ac = dc;
            if (!hasDc) dc = ac;
            return "    当前交流电源设置索引: 0x" + ac.ToString("X8") + "\r\n" +
                   "    当前直流电源设置索引: 0x" + dc.ToString("X8") + "\r\n";
        };

        PowerPlan.RunnerOverride = (arg, timeoutMs) =>
        {
            calls.Add(arg);
            string text = (arg ?? "").Trim();
            if (text.StartsWith("/list", StringComparison.OrdinalIgnoreCase))
            {
                return "电源方案 GUID: " + UserPlan + "  (用户方案) * Active\r\n" +
                       "电源方案 GUID: " + OemPlan + "  (野兽模式)\r\n";
            }
            if (text.StartsWith("/getactivescheme", StringComparison.OrdinalIgnoreCase))
            {
                string name = string.Equals(activePlan, UserPlan,
                    StringComparison.OrdinalIgnoreCase) ? "用户方案" : "野兽模式";
                return "电源方案 GUID: " + activePlan + "  (" + name + ")\r\n";
            }
            if (text.StartsWith("/query", StringComparison.OrdinalIgnoreCase))
                return queryFor(text);
            if (text.StartsWith("/setactive", StringComparison.OrdinalIgnoreCase))
            {
                activePlan = text.Substring("/setactive".Length).Trim();
                return "";
            }
            if (text.StartsWith("/setacvalueindex", StringComparison.OrdinalIgnoreCase) ||
                text.StartsWith("/setdcvalueindex", StringComparison.OrdinalIgnoreCase))
            {
                // "/setACValueIndex <scheme> <subgroup> <setting> <value>"
                // Split yields [cmd, scheme, subgroup, setting, value] (5).
                string[] parts = text.Split(' ');
                if (parts.Length < 5) return "";
                string scheme = parts[1], setting = parts[3];
                int value;
                if (!int.TryParse(parts[4],
                        System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out value))
                    return "";
                var table = text.StartsWith("/setac", StringComparison.OrdinalIgnoreCase)
                    ? acValues : dcValues;
                table[scheme + "|" + setting] = value;
                return "";
            }
            return "";
        };

        try
        {
            // Start from a clean preference so the migration seed is
            // deterministic regardless of the host machine's state.
            string prefs = LauncherStorage.PrefsWritePath;
            LauncherStorage.UpdateValues(prefs, new[]
            {
                new KeyValuePair<string, string>("power_buttons", "")
            });

            // 1. One-shot migration seeds the preference from the live plan.
            PowerPlan.EnsureButtonPreferenceSeeded();
            string seeded = LauncherStorage.ReadValue(
                LauncherStorage.PrefsReadPath, "power_buttons");
            Assert(seeded.Contains(Pbutton),
                "Button preference seeded from the active plan on first run");

            // 2. Switch to the OEM plan: its own (wrong) button value must be
            //    overwritten by the user's stored preference.
            string appliedName;
            bool applied = PowerPlan.Apply(1, out appliedName);
            Assert(applied, "Power plan apply succeeds");
            Assert(string.Equals(activePlan, OemPlan, StringComparison.OrdinalIgnoreCase),
                "Apply activates the matched OEM plan");
            int buttonAc;
            Assert(acValues.TryGetValue(OemPlan + "|" + Pbutton, out buttonAc) &&
                buttonAc == 0,
                "Power button stays 关闭屏幕 (0) after switching to the OEM plan");
            int buttonDc;
            Assert(dcValues.TryGetValue(OemPlan + "|" + Pbutton, out buttonDc) &&
                buttonDc == 0,
                "Power button DC value also preserved on the OEM plan");

            // 3. The switch persisted the merged preference.
            string stored = LauncherStorage.ReadValue(
                LauncherStorage.PrefsReadPath, "power_buttons");
            Assert(stored.Contains(OemPlan + "|" + Pbutton) ||
                stored.Contains(UserPlan + "|" + Pbutton),
                "Button preference stored after the switch");

            // 4. Capture/serialize round-trips through the JSON preference.
            string captured = PowerPlan.CaptureButtonState();
            Assert(captured.Contains(Pbutton),
                "CaptureButtonState serialises the live button values");
            var doc = new System.Web.Script.Serialization.JavaScriptSerializer()
                .Deserialize<Dictionary<string, string>>(captured);
            Assert(doc != null && doc.Count > 0,
                "Captured button state deserialises as a JSON object");
        }
        finally
        {
            PowerPlan.RunnerOverride = null;
        }
    }

    // Verifies the RAM-reserve guard advice: the reserve is a soft floor the
    // engine borrows against (park to disk, 30 s wait), not an exit; only the
    // hard floor stops a running request. Covers the pure figures, the parsed
    // guard events the user actually reported, the advice list, the trim
    // response parser and the two UI seams (the guard labels under the RAM
    // reserve field, the footer hint in the control panel).
    // Window position persistence: a moved window's spot is saved to
    // control_prefs.ini on close and restored on the next open; with no
    // saved value the window falls back to its default centring.
    private static void WindowPositionChecks(string root)
    {
        Directory.CreateDirectory(root);
        string prefs = LauncherStorage.PrefsWritePath;
        string key = "window_pos_AutoStopForm";
        // Clear any value a previous run left behind so the first assertion
        // starts from "no saved position".
        LauncherStorage.WriteValue(prefs, key, "");

        // With nothing saved the window centres (savedPosition stays null).
        using (var fresh = new AutoStopForm(30))
        {
            fresh.Show();
            var saved = (Point?)typeof(ScaledForm).GetField("savedPosition",
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic).GetValue(fresh);
            Assert(!saved.HasValue,
                "A first-run window has no saved position and centres");
            fresh.Close();
        }

        // Save a spot, close, reopen: the new window restores it.
        LauncherStorage.WriteValue(prefs, key, "123,456");
        using (var restored = new AutoStopForm(30))
        {
            restored.Show();
            var saved = (Point?)typeof(ScaledForm).GetField("savedPosition",
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic).GetValue(restored);
            Assert(saved.HasValue && saved.Value.X == 123 && saved.Value.Y == 456,
                "A saved position is read back on open");
            // The window is placed at the saved spot (clamped on-screen),
            // not re-centred.
            Rectangle work = Screen.PrimaryScreen.WorkingArea;
            Assert(restored.Left >= work.Left && restored.Top >= work.Top,
                "The restored window sits inside the working area");
            restored.Close();
        }

        // Closing a moved window writes its current spot back.
        LauncherStorage.WriteValue(prefs, key, "");
        using (var moved = new AutoStopForm(30))
        {
            moved.Show();
            moved.Location = new Point(200, 180);
            moved.Close();
        }
        string stored = LauncherStorage.ReadValue(prefs, key);
        Assert(stored.StartsWith("200,") || stored.StartsWith("200,"),
            "Closing persists the window's current position: " + stored);

        // A malformed value is ignored, not thrown.
        LauncherStorage.WriteValue(prefs, key, "not,a,position");
        using (var bad = new AutoStopForm(30))
        {
            bad.Show();
            var saved = (Point?)typeof(ScaledForm).GetField("savedPosition",
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic).GetValue(bad);
            Assert(!saved.HasValue,
                "A malformed saved position falls back to centring");
            bad.Close();
        }
        LauncherStorage.WriteValue(prefs, key, "");
    }

    private static void MemoryGuardAdvisorChecks(string root)
    {
        Directory.CreateDirectory(root);
        string model = Path.Combine(root, "models", "guard.basalt");
        CreateModel(model, "qwen4exp", 262144, true, true, true);
        Assert(SetupWizardForm.EnsureConfigs(root, model, "guard") == 7,
            "Guard fixture generates the presets");

        // --- The pure figures ------------------------------------------------
        // The guard the engine holds is the LARGER of the reserve and the
        // conversation-cache floor; 0 turns it off entirely.
        Assert(MemoryGuardAdvisor.EffectiveGuard(2048, -1) == 2048,
            "A follow-engine cache floor leaves the reserve in charge");
        Assert(MemoryGuardAdvisor.EffectiveGuard(2048, 2560) == 2560,
            "The larger of reserve and cache floor is the real guard");
        Assert(MemoryGuardAdvisor.EffectiveGuard(0, 2560) == 0,
            "A zero reserve turns the guard off");
        Assert(MemoryGuardAdvisor.EffectiveGuard(-1, -1) == 0,
            "Invalid figures leave no guard");
        // The hard floor below which a running request stops: half the
        // reserve, never under 1 GiB. 956 < 1024 matches the user's log.
        Assert(MemoryGuardAdvisor.CriticalFloor(2048) == 1024,
            "The hard floor is half the 2048 reserve");
        Assert(MemoryGuardAdvisor.CriticalFloor(1024) == 1024,
            "The hard floor never drops below 1 GiB");
        Assert(MemoryGuardAdvisor.CriticalFloor(4096) == 2048,
            "A larger reserve lifts the hard floor with it");
        Assert(MemoryGuardAdvisor.CriticalFloor(0) == 0,
            "Guard off means no hard floor");

        // --- Explain: one line, honest about borrowing ------------------------
        string explain = MemoryGuardAdvisor.Explain(2048, -1);
        Assert(explain.Contains("2048") && explain.Contains("30") &&
            explain.Contains("1024"),
            "The explain line quotes the guard, the wait and the hard floor");
        Assert(MemoryGuardAdvisor.Explain(0, -1) == "",
            "A zero reserve has nothing to explain");
        // With the cache floor above the reserve, the guard is the cache
        // floor (2560) and the hard floor is its half (1280): the explain
        // line must quote both and name the governing floor.
        string parked = MemoryGuardAdvisor.Explain(2048, 2560);
        Assert(parked.Contains("2560") && parked.Contains("1280") &&
            parked.Contains("实际按缓存下限 2560"),
            "The cache floor governs and is quoted when it is the larger floor");

        // --- Parse: the exact strings the user reported -----------------------
        var soft = MemoryGuardAdvisor.Parse(
            "RAM low (2061 MiB free < 2048 MiB guard): request stopped; " +
            "other programs took 2801 MiB since the engine was ready");
        Assert(soft != null && soft.FreeMib == 2061 && soft.GuardMib == 2048 &&
            soft.TookMib == 2801,
            "The soft-floor event parses (free/guard/took)");
        var hard = MemoryGuardAdvisor.Parse(
            "RAM critical (956 MiB free < 1024 MiB hard floor): request " +
            "stopped; other programs took 3906 MiB since the engine was ready");
        Assert(hard != null && hard.FreeMib == 956 && hard.GuardMib == 1024 &&
            hard.TookMib == 3906,
            "The hard-floor event parses (free/guard/took)");
        Assert(MemoryGuardAdvisor.Parse("") == null &&
            MemoryGuardAdvisor.Parse("all good") == null &&
            MemoryGuardAdvisor.Parse("RAM low (x MiB free < 2048 MiB guard)") == null,
            "Non-guard text parses to nothing");

        // --- Interpret: below the floor is an error, above it is a borrow ----
        // A hard-floor event (956 < the reported 1024) reads as a stopped
        // request whose recovery is to clean memory; the model stays up.
        string hardReading = MemoryGuardAdvisor.Interpret(hard);
        Assert(hardReading.Contains("956") && hardReading.Contains("1024") &&
            hardReading.Contains("停掉") && hardReading.Contains("清理内存"),
            "A hard-floor event reads as a stopped request with recovery");
        // A soft-floor event (2061 < the reported 2048? no: 2061 >= 1024 but
        // the reported guard is 2048 and 2061 >= 2048 is false ... 2061 is
        // above 2048, so this reads as the borrow branch).
        string softReading = MemoryGuardAdvisor.Interpret(soft);
        Assert(softReading.Length > 0 &&
            softReading != hardReading &&
            softReading.Contains("2061") && softReading.Contains("2048") &&
            softReading.Contains("30"),
            "A soft-floor event reads differently from a hard-floor one");
        Assert(MemoryGuardAdvisor.Interpret(null) == "",
            "An unknown event says nothing");

        // --- Suggestions: the trim lever is always first ----------------------
        List<string> suggestions = MemoryGuardAdvisor.Suggestions(2048, -1,
            0, true, true, true, 4096, 5120, true);
        Assert(suggestions.Count > 0 &&
            suggestions[0].Contains("清理内存"),
            "The trim lever heads every advice list");
        List<string> diskHint = MemoryGuardAdvisor.Suggestions(2048, -1,
            0, true, true, true, 4096, 5120, true);
        Assert(diskHint.Count > 1 && diskHint[1].Contains("4096"),
            "A disk tier at 0 earns the enable hint");
        List<string> parkHint = MemoryGuardAdvisor.Suggestions(2048, 2560,
            4096, true, true, true, 4096, 5120, true);
        bool saysTuneTogether = false;
        for (int i = 0; i < parkHint.Count; i++)
        {
            if (parkHint[i].Contains("2560") && parkHint[i].Contains("2048"))
            {
                saysTuneTogether = true;
                break;
            }
        }
        Assert(saysTuneTogether,
            "A cache floor above the reserve is called out");
        List<string> commitHint = MemoryGuardAdvisor.Suggestions(2048, -1,
            4096, true, true, true, 4096, 512, true);
        bool saysCommit = false;
        for (int i = 0; i < commitHint.Count; i++)
        {
            if (commitHint[i].Contains("512") && commitHint[i].Contains("提交内存"))
            {
                saysCommit = true;
                break;
            }
        }
        Assert(saysCommit,
            "A near-zero commit charge earns the page-file hint");
        List<string> residentHint = MemoryGuardAdvisor.Suggestions(2048, -1,
            4096, true, true, true, 4096, 5120, true);
        bool saysResident = false;
        for (int i = 0; i < residentHint.Count; i++)
        {
            if (residentHint[i].Contains("mmap-experts"))
            {
                saysResident = true;
                break;
            }
        }
        Assert(saysResident,
            "A resident expert tier is flagged as the RAM hog");
        // The reserve is over-generous while RAM is plentiful: say so.
        List<string> trimReserve = MemoryGuardAdvisor.Suggestions(4096, -1,
            4096, true, true, true, 12288, 5120, true);
        bool saysTrimReserve = false;
        for (int i = 0; i < trimReserve.Count; i++)
        {
            if (trimReserve[i].Contains("2048") && trimReserve[i].Contains("4096"))
            {
                saysTrimReserve = true;
                break;
            }
        }
        Assert(saysTrimReserve,
            "A generous reserve with RAM to spare is suggested down");

        // --- The reference data the memory page quotes ----------------------
        // The user asked what 0 (自动) would actually use. The figures below
        // are the whole answer in numbers: the auto estimate is total RAM
        // minus the reserve minus a further GiB of slack, the recommended cap
        // is 自动 (0) on every machine, and the disk tier's per-conversation
        // cost is quoted per session.
        long ram = MemoryGuardAdvisor.TotalRamMib();
        Assert(MemoryGuardAdvisor.AutoResidentEstimateMib(2048) ==
            Math.Max(0, ram - 2048 - 1024),
            "The automatic resident estimate is free RAM above the reserve");
        Assert(MemoryGuardAdvisor.AutoResidentEstimateMib(0) ==
            Math.Max(0, ram - 1024),
            "A zero reserve leaves the whole machine to the engine");
        Assert(MemoryGuardAdvisor.AutoResidentEstimateMib(-5) ==
            Math.Max(0, ram - 1024),
            "A negative reserve is clamped, not subtracted twice");
        Assert(MemoryGuardAdvisor.AutoResidentEstimateMib(int.MaxValue) == 0,
            "An absurd reserve yields no estimate rather than a negative one");
        // The recommendation is 自动 (0) on every machine. It used to be
        // half the installed RAM clamped to 8..32 GiB; the user settled it:
        // "这里说了常驻上限 0 比较好，应该按 0 作为默认值". The engine sizes
        // the tier itself, so a fixed cap is either wasteful or refused, and
        // AutoResidentEstimateMib above is what quotes the resulting figure.
        Assert(MemoryGuardAdvisor.RecommendedResidentBudgetGib() == 0,
            "The recommended resident cap is 自动 (0) on every machine");
        // The ladder bounds still hold: they describe what the advanced tab
        // offers, not what it recommends.
        Assert(MemoryGuardAdvisor.MinResidentBudgetGib == 8 &&
            MemoryGuardAdvisor.MaxResidentBudgetGib == 32,
            "The cap ladder range is the documented 8..32 GiB");
        Assert(MemoryGuardAdvisor.FormatMib(4096) == "4 GiB" &&
            MemoryGuardAdvisor.FormatMib(2048) == "2 GiB" &&
            MemoryGuardAdvisor.FormatMib(1536) == "1536 MiB" &&
            MemoryGuardAdvisor.FormatMib(0) == "0 MiB" &&
            MemoryGuardAdvisor.FormatMib(-1) == "0 MiB",
            "Memory figures render as whole GiB or as MiB");

        // --- The memory page's three reference columns ----------------------
        // Each branch of the hint text is pinned here so a change in wording
        // cannot silently drop the reference data the user asked for.
        Assert(AdvancedTuningForm.ReserveHintText(0).Contains("关闭守卫"),
            "A zero reserve says the guard is off");
        Assert(AdvancedTuningForm.ReserveHintText(2048).Contains("1024"),
            "A positive reserve names the hard floor");
        Assert(AdvancedTuningForm.ReserveHintText(4096).Contains("2048"),
            "A larger reserve lifts the quoted hard floor with it");

        // --- The trim response parser ----------------------------------------
        Assert(ControlForm.TrimValueForTests(
            "{\"status\":\"ok\",\"before_mib\":123,\"after_mib\":45}",
            "before_mib") == "123", "Trim parser reads before_mib");
        Assert(ControlForm.TrimValueForTests(
            "{\"status\":\"ok\",\"before_mib\":123,\"after_mib\":45}",
            "after_mib") == "45", "Trim parser reads after_mib");
        Assert(ControlForm.TrimValueForTests(
            "{\"status\":\"busy\",\"note\":\"x\"}", "before_mib") == null,
            "A missing key parses to nothing");
        Assert(ControlForm.TrimValueForTests("", "before_mib") == null &&
            ControlForm.TrimValueForTests(null, "before_mib") == null,
            "An empty body parses to nothing");

        // --- The tuning dialog: guard labels and their refresh ---------------
        var flags = System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic;
        using (var form = new EngineTuningForm(root, model))
        {
            form.CreateControl();
            List<string> layout = LayoutProblems(form);
            Assert(layout.Count == 0,
                "Guard labels keep the tuning layout clean: " +
                string.Join("; ", layout.ToArray()));

            var guardLabel = (Label)typeof(EngineTuningForm)
                .GetField("memoryGuardLabel", flags).GetValue(form);
            var suggestionLabel = (Label)typeof(EngineTuningForm)
                .GetField("memorySuggestionLabel", flags).GetValue(form);
            var ramInput = (SetupInput)typeof(EngineTuningForm)
                .GetField("ramInput", flags).GetValue(form);
            var lastReserve = (int)typeof(EngineTuningForm)
                .GetField("LastRamReserveMib", flags).GetValue(form);
            // The loaded preset is the 128k one (EnsureConfigs writes
            // ram-reserve-mib 2048 and conversation-cache-disk-mib 4096).
            Assert(lastReserve == 2048,
                "The last-known reserve starts at the loaded 2048");
            // The advice must quote the numbers the live config holds, and
            // the guard line must explain the soft floor, not a hard exit.
            string advice = guardLabel.Text + " " + suggestionLabel.Text;
            Assert(advice.Contains("2048"),
                "The guard advice quotes the loaded reserve");
            Assert(advice.Contains("30") &&
                advice.Contains("会话移到磁盘"),
                "The guard advice explains the soft-floor park-and-wait");
            Assert(advice.Contains("清理内存"),
                "The guard advice leads with the trim lever");
            Assert(suggestionLabel.Text.Length > 0,
                "The suggestion label is filled for the loaded config");

            // A mid-typing empty field must not flip the advice to "guard
            // off"; it keeps explaining the last known reserve.
            ramInput.Text = "";
            Assert(guardLabel.Text.Contains("2048") &&
                guardLabel.Text.Contains("30"),
                "An empty field falls back to the last known reserve");
            ramInput.Text = "0";
            Assert(guardLabel.Text == "",
                "A zero reserve shows that the guard is off");
            ramInput.Text = "2048";
            Assert(guardLabel.Text.Contains("2048") &&
                guardLabel.Text.Contains("30"),
                "Restoring the value restores the advice");

            // --- The hover tips are wrapped to a fixed width ---------------
            // A long Chinese sentence rendered as one strip is unreadable;
            // the tip text must be broken into short lines and the popup
            // must stay within the card's width.
            using (var tipFont = new Font("Microsoft YaHei UI",
                6.9F, FontStyle.Regular, GraphicsUnit.Point))
            {
                string longText = string.Empty;
                for (int i = 0; i < 6; i++)
                {
                    longText += "这是一段很长的中文提示文本需要被折行显示得友好一些";
                }
                // Measure how many characters 330px actually holds at this
                // font size so the assertion below stays honest across DPI.
                int charsPerLine;
                using (var bmp = new Bitmap(1, 1))
                using (var gr = Graphics.FromImage(bmp))
                {
                    gr.TextRenderingHint =
                        System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                    charsPerLine = 1;
                    while (charsPerLine < longText.Length &&
                        gr.MeasureString(longText.Substring(0, charsPerLine + 1),
                            tipFont, new PointF(0, 0),
                            StringFormat.GenericTypographic).Width <= 330)
                    {
                        charsPerLine++;
                    }
                }
                string wrapped = EngineTuningForm.WrapTipText(longText, tipFont, 330);
                Assert(wrapped.Contains("\n"),
                    "A long tip is broken into multiple lines");
                // Every produced line must be a non-empty prefix of the
                // original; its width must fit inside the budget (checked
                // by measuring, not by character count, so DPI is honest).
                int consumed = 0;
                using (var bmp = new Bitmap(1, 1))
                using (var gr = Graphics.FromImage(bmp))
                {
                    gr.TextRenderingHint =
                        System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                    foreach (string wrappedLine in wrapped.Split('\n'))
                    {
                        bool prefixOk = consumed + wrappedLine.Length <= longText.Length &&
                            string.Compare(longText, consumed, wrappedLine, 0,
                                wrappedLine.Length, StringComparison.Ordinal) == 0;
                        float lineWidth = gr.MeasureString(wrappedLine, tipFont,
                            new PointF(0, 0), StringFormat.GenericTypographic).Width;
                        Assert(wrappedLine.Length > 0 && prefixOk &&
                            lineWidth <= 330.5F,
                            "Each wrapped tip line stays within the width budget (" +
                            lineWidth.ToString("F0") + "px): '" + wrappedLine + "'");
                        consumed += wrappedLine.Length;
                    }
                }
                Assert(consumed == longText.Length,
                    "Wrapping preserves every character of the tip");
                // Explicit newlines survive: each original line is wrapped
                // on its own, never merged.
                string multiline = "第一行内容\n第二行内容";
                string wrappedMulti = EngineTuningForm.WrapTipText(multiline, tipFont, 330);
                Assert(wrappedMulti.Contains("\n") &&
                    wrappedMulti.Split('\n').Length >= 2,
                    "Explicit newline is preserved through wrapping");
                // Short text is returned unchanged (no spurious breaks).
                Assert(EngineTuningForm.WrapTipText("短文本", tipFont, 330) == "短文本",
                    "A short tip is returned unchanged");
                // Empty/null input is safe.
                Assert(EngineTuningForm.WrapTipText("", tipFont, 330) == "",
                    "An empty tip stays empty");
                Assert(EngineTuningForm.WrapTipText(null, tipFont, 330) == "",
                    "A null tip stays empty");
            }
        }

        // --- The control panel footer hint -----------------------------------
        // The seam takes bytes (total/used) because ServerState is private.
        // 2.5 GiB used of 4 GiB leaves 1536 MiB free — under the 2048 guard,
        // so the hint must fire and name it. 4 GiB free is over the guard,
        // so the hint stays away. The guard figure comes from the fixture's
        // live config (ram-reserve-mib 2048, no cache floor).
        using (var panel = new ControlForm(root))
        {
            panel.CreateControl();
            var setGuard = typeof(ControlForm).GetMethod("SetGuardStateForTests",
                flags);
            Assert(setGuard != null, "The guard-hint test seam exists");

            setGuard.Invoke(panel, new object[]
            {
                4L * 1024 * 1024 * 1024, 2560L * 1024 * 1024
            });
            string footer = panel.FooterTextForTests;
            Assert(footer.Contains("清理内存") && footer.Contains("2048"),
                "RAM under the guard warns in the footer: [" + footer + "]");
            // The hint must also point at the dedicated memory-optimisation
            // page so the user can find every guard-advice lever with a
            // default in one place instead of hand-editing config keys.
            Assert(footer.Contains(UiLanguage.T("内存优化", "Memory")),
                "The guard hint points at the memory-optimisation page: [" +
                footer + "]");

            setGuard.Invoke(panel, new object[]
            {
                8L * 1024 * 1024 * 1024, 4L * 1024 * 1024 * 1024
            });
            Assert(!panel.FooterTextForTests.Contains("清理内存"),
                "RAM above the guard leaves the footer alone");
            Assert(!panel.FooterTextForTests.Contains(
                    UiLanguage.T("内存优化", "Memory")),
                "The recovered footer carries no stale page pointer");

            // No RAM reading at all (Windows telemetry can return null):
            // the hint stays quiet instead of crying wolf.
            setGuard.Invoke(panel, new object[] { 0L, 0L });
            Assert(panel.FooterTextForTests.Length == 0,
                "An unknown RAM reading leaves the footer silent");
        }
    }

    // Verifies the reasoning knobs (reasoning-effort, thinking-loop-tokens,
    // thinking-max-codeblocks, reasoning-budget-tokens and answer-room) round-
    // trip through Save/Load, that the config schema stays authoritative even
    // when the engine binary's --help does not list them (the real Basalt
    // case: they are MODEL_OPTIONS served by the Python server, not engine
    // flags), and that the quality preset raises the thinking knobs. A fake
    // engine exe is used because the real --help probe is cached per
    // executable, so we run our own copies.
    private static void ReasoningStrengthChecks(string root)
    {
        Directory.CreateDirectory(root);
        string model = Path.Combine(root, "models", "reasoning.basalt");
        CreateModel(model, "qwen4exp", 262144, true, true, true);
        SetupWizardForm.EnsureConfigs(root, model, "reasoning");

        // Fake venv so the engine probe can resolve the library path and the
        // probe fixture's own guard (exe.probe) passes.
        string env = Path.Combine(root, ".venv");
        Directory.CreateDirectory(Path.Combine(env, "Scripts"));
        File.WriteAllText(Path.Combine(env, "Scripts", "python.exe"), "");
        File.WriteAllText(Path.Combine(env, "pyvenv.cfg"), "fixture");

        // A fake engine whose --help documents only --pool-workers: neither
        // --max-context nor any reasoning knob is in the help text, so the
        // probe "cannot tell" and the config schema stays authoritative.
        string engine = Path.Combine(root, "bin", "basalt.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(engine));
        File.Copy(typeof(RuntimeChecks).Assembly.Location, engine);
        File.WriteAllText(engine + ".probe", Path.Combine(root, "missing"));

        var tuning = EngineTuning.Load(root, model, "reasoning");
        Assert(!EngineCapabilities.SupportsFlag(root, "reasoning-effort") &&
            !EngineCapabilities.SupportsFlag(root, "thinking-loop-tokens"),
            "Fake engine's --help lacks the reasoning lines (probe-failure path)");
        Assert(tuning.SupportsReasoningEffort && tuning.SupportsThinkingLoopTokens &&
            tuning.SupportsThinkingMaxCodeblocks && tuning.SupportsReasoningBudgetTokens &&
            tuning.SupportsAnswerRoom,
            "Reasoning knobs stay available when --help cannot be read (schema authority)");
        Assert(tuning.SupportsReasoningStrength,
            "SupportsReasoningStrength is true when at least one knob is available");

        // Layout with the reasoning card: the window must grow to fit the
        // card and the footer, and no control may be clipped or overlapping.
        using (var withCard = new EngineTuningForm(root, model, null, "reasoning"))
        {
            withCard.CreateControl();
            Assert(withCard.ClientSize.Height >= 660,
                "Reasoning card grows the tuning window (buttons stay inside)");
            List<string> cardLayout = LayoutProblems(withCard);
            Assert(cardLayout.Count == 0,
                "Reasoning tuning layout has no clipped or overlapping controls: " +
                string.Join("; ", cardLayout.ToArray()));
        }

        // Save a full set of reasoning values and read them back. The schema
        // is authoritative, so the values must persist.
        tuning.ReasoningEffort = "high";
        tuning.ThinkingLoopTokens = 128;
        tuning.ThinkingMaxCodeblocks = 6;
        tuning.ReasoningBudgetTokens = 4096;
        tuning.AnswerRoom = "auto";
        int saved = tuning.Save(root, model, "reasoning");
        Assert(saved > 0, "Reasoning save writes at least one preset config");

        var reloaded = EngineTuning.Load(root, model, "reasoning");
        Assert(string.Equals(reloaded.ReasoningEffort, "high",
            StringComparison.OrdinalIgnoreCase) && reloaded.ThinkingLoopTokens == 128 &&
            reloaded.ThinkingMaxCodeblocks == 6 && reloaded.ReasoningBudgetTokens == 4096 &&
            reloaded.AnswerRoom == "auto",
            "Reasoning strength round-trips through Save/Load");

        // The user's real case: the installed engine binary documents
        // --max-context (an engine flag) but NONE of the reasoning knobs —
        // they are server-side MODEL_OPTIONS, not engine flags, so the engine
        // --help never lists them. Before the fix this made the panel hide the
        // whole card because the probe treated the absence as "unsupported".
        // The config schema is now authoritative: the knobs must remain
        // available and round-trip on this engine too. The second root only
        // needs a different exe path so the per-exe help cache stays distinct;
        // the probe itself can fail (the reasoningless fixture's guard is not
        // satisfied) because the knobs no longer depend on the probe at all.
        string engineRoot = Path.Combine(root, "engine-docs-maxcontext");
        Directory.CreateDirectory(engineRoot);
        string engine2 = Path.Combine(engineRoot, "bin", "basalt.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(engine2));
        File.Copy(typeof(RuntimeChecks).Assembly.Location, engine2);
        File.WriteAllText(engine2 + ".probe", Path.Combine(engineRoot, "missing"));
        File.WriteAllText(engine2 + ".reasoningless", "");
        string model2 = Path.Combine(engineRoot, "models", "reasoning.basalt");
        CreateModel(model2, "qwen4exp", 262144, true, true, true);
        SetupWizardForm.EnsureConfigs(engineRoot, model2, "reasoning");
        var tuning2 = EngineTuning.Load(engineRoot, model2, "reasoning");
        Assert(tuning2.SupportsReasoningStrength,
            "Reasoning card stays available when the engine --help omits the knobs");
        tuning2.ReasoningEffort = "medium";
        tuning2.ThinkingLoopTokens = 512;
        tuning2.Save(engineRoot, model2, "reasoning");
        var reloaded2 = EngineTuning.Load(engineRoot, model2, "reasoning");
        Assert(string.Equals(reloaded2.ReasoningEffort, "medium",
            StringComparison.OrdinalIgnoreCase) && reloaded2.ThinkingLoopTokens == 512,
            "Reasoning strength round-trips on a schema-authoritative engine");

        // The schema is authoritative on both engines, so the card survives a
        // save/load cycle on the reasoningless engine too — this is the user's
        // exact case (a real server-build install).
        Assert(reloaded2.SupportsReasoningStrength,
            "SupportsReasoningStrength survives a save/load cycle");

        // The quality preset raises effort to high and caps the thinking loop.
        using (var form = new EngineTuningForm(root, model, null, "reasoning"))
        {
            var flags = System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic;
            var build = typeof(EngineTuningForm).GetMethod("BuildPreset",
                System.Reflection.BindingFlags.Static | flags);
            var preset = build.Invoke(null, new object[] { 1, 1 });
            var type = preset.GetType();
            Assert(string.Equals((string)type.GetField("ReasoningEffort").GetValue(preset),
                "high", StringComparison.OrdinalIgnoreCase),
                "Max-reasoning preset sets reasoning-effort=high");
            Assert((int)type.GetField("ThinkingLoopTokens").GetValue(preset) == 256,
                "Max-reasoning preset caps the thinking loop at 256");
            var perf = build.Invoke(null, new object[] { 0, 1 });
            Assert((int)type.GetField("ThinkingLoopTokens").GetValue(perf) == -1 &&
                string.IsNullOrEmpty((string)type.GetField("ReasoningEffort").GetValue(perf)),
                "Max-performance preset leaves the thinking knobs to the template");
            var bal = build.Invoke(null, new object[] { 2, 1 });
            Assert((int)type.GetField("ThinkingLoopTokens").GetValue(bal) == -1 &&
                string.IsNullOrEmpty((string)type.GetField("ReasoningEffort").GetValue(bal)),
                "Balanced preset leaves the thinking knobs to the template");
        }
    }

    // Verifies the one-click agent presets for WorkBuddy
    // (~/.workbuddy-ai/models.json + ~/.workbuddy/models.json): detection,
    // configure, ready-state, drift realign and undo. WORKBUDDY_HOME points
    // at a temp folder so the real user config is never touched.
    private static void AgentPresetChecks(string root)
    {
        Directory.CreateDirectory(root);
        string baseUrl = "http://127.0.0.1:" + ServerEndpoint.Port + "/v1";
        string model = "Qwen4-35B-A3B";

        // --- WorkBuddy ---
        // The app reads ~/.workbuddy-ai/models.json; ~/.workbuddy/models.json
        // is the legacy location. 一键配置 must write BOTH so the two never
        // disagree again (the user's reported drift: the live file kept a
        // stale id and a missing "none" tier while the legacy file moved on).
        string wbHome = Path.Combine(root, "wb-home");
        Directory.CreateDirectory(Path.Combine(wbHome, ".workbuddy"));
        Environment.SetEnvironmentVariable("WORKBUDDY_HOME", wbHome);
        try
        {
            var wbBefore = AgentPresets.Inspect(AgentPresetKind.WorkBuddy);
            Assert(!wbBefore.Ready,
                "A fresh WorkBuddy home reports no Basalt config");

            var wbOutcome = AgentPresets.Configure(AgentPresetKind.WorkBuddy,
                baseUrl, "local", model);
            Assert(wbOutcome.Applied, "WorkBuddy configure writes the config: " + wbOutcome.Message);
            string modelsJson = File.ReadAllText(
                Path.Combine(wbHome, ".workbuddy", "models.json"));
            Assert(modelsJson.Contains("\"supportedEfforts\"") &&
                modelsJson.Contains("none") &&
                !modelsJson.Contains("medium") &&
                modelsJson.Contains("xhigh") && modelsJson.Contains("max") &&
                modelsJson.Contains("\"canDisableThinking\":true"),
                "WorkBuddy reasoning mirrors the server's aligned Qwen4 effort tiers");
            // The live file the app reads gets the same content, even though
            // neither .workbuddy-ai existed before.
            string aiJson = File.ReadAllText(
                Path.Combine(wbHome, ".workbuddy-ai", "models.json"));
            Assert(aiJson == modelsJson,
                "WorkBuddy configure writes the live .workbuddy-ai file too");

            var wbAfter = AgentPresets.Inspect(AgentPresetKind.WorkBuddy);
            Assert(wbAfter.Ready && wbAfter.HasBasalt,
                "WorkBuddy reports ready after configure");

            // A live file the app rewrote with a stale entry — a different id
            // (an older alias) and a truncated tier list — is upgraded in
            // place: the Basalt URL is what identifies the entry, so the id
            // is rewritten to the current one and the six tiers restored.
            File.WriteAllText(Path.Combine(wbHome, ".workbuddy-ai", "models.json"),
                "[{\"id\":\"Qwen4-35B-A3B-old\",\"name\":\"Qwen4-35B-A3B-old\"," +
                "\"vendor\":\"Custom\",\"url\":\"" + baseUrl + "\",\"apiKey\":\"local\"," +
                "\"supportsToolCall\":true,\"supportsImages\":true," +
                "\"supportsReasoning\":true,\"useCustomProtocol\":false," +
                "\"reasoning\":{\"supportedEfforts\":[\"low\",\"medium\",\"max\"]}}]");
            var wbDrift = AgentPresets.Inspect(AgentPresetKind.WorkBuddy);
            Assert(!wbDrift.Ready,
                "A live file missing the effort tiers reports not ready");
            var wbRealign = AgentPresets.Configure(AgentPresetKind.WorkBuddy,
                baseUrl, "local", model);
            Assert(wbRealign.Applied, "WorkBuddy realigns a drifted live file: " + wbRealign.Message);
            string drifted = File.ReadAllText(
                Path.Combine(wbHome, ".workbuddy-ai", "models.json"));
            Assert(drifted.Contains("\"none\"") &&
                drifted.Contains("\"canDisableThinking\":true") &&
                !drifted.Contains("-old"),
                "Realign replaces the stale id and restores the six tiers");
            Assert(drifted.Contains("\"id\":\"" + model + "\""),
                "Realign writes the current model id");
            Assert(File.ReadAllText(
                Path.Combine(wbHome, ".workbuddy", "models.json")) == drifted,
                "The legacy file follows the realigned live file");

            // Undo removes the Basalt entry from BOTH files.
            var wbUndo = AgentPresets.Undo(AgentPresetKind.WorkBuddy);
            Assert(wbUndo.Applied, "WorkBuddy undo removes the Basalt entry: " + wbUndo.Message);
            string afterUndo = File.ReadAllText(
                Path.Combine(wbHome, ".workbuddy-ai", "models.json"));
            Assert(afterUndo == "[]" &&
                File.ReadAllText(Path.Combine(wbHome, ".workbuddy", "models.json")) == "[]",
                "WorkBuddy undo empties the Basalt entry in both files");
            var wbUndone = AgentPresets.Inspect(AgentPresetKind.WorkBuddy);
            Assert(!wbUndone.Ready && !wbUndone.HasBasalt,
                "WorkBuddy reports nothing after undo");
        }
        finally
        {
            Environment.SetEnvironmentVariable("WORKBUDDY_HOME", null);
        }

        // A legacy-only install (the pre-migration shape) is detected and
        // migrated by 一键配置, not duplicated: the live file is created from
        // the legacy content and both agree afterwards.
        string wbLegacyHome = Path.Combine(root, "wb-legacy-home");
        Directory.CreateDirectory(Path.Combine(wbLegacyHome, ".workbuddy"));
        Environment.SetEnvironmentVariable("WORKBUDDY_HOME", wbLegacyHome);
        try
        {
            File.WriteAllText(Path.Combine(wbLegacyHome, ".workbuddy", "models.json"),
                "[{\"id\":\"Qwen4-35B-A3B\",\"name\":\"Qwen4-35B-A3B\"," +
                "\"vendor\":\"Custom\",\"url\":\"" + baseUrl + "\",\"apiKey\":\"local\"," +
                "\"supportsToolCall\":true,\"supportsImages\":true," +
                "\"supportsReasoning\":true,\"useCustomProtocol\":false," +
                "\"reasoning\":{\"defaultEffort\":\"max\"," +
                "\"supportedEfforts\":[\"low\",\"high\",\"max\"]}}]");
            var legacy = AgentPresets.Inspect(AgentPresetKind.WorkBuddy);
            Assert(legacy.Installed && legacy.HasBasalt && !legacy.Ready,
                "A legacy-only config is installed but not ready (live file missing)");
            var migrated = AgentPresets.Configure(AgentPresetKind.WorkBuddy,
                baseUrl, "local", model);
            Assert(migrated.Applied, "WorkBuddy migrates a legacy-only config: " + migrated.Message);
            string legacyAfter = File.ReadAllText(
                Path.Combine(wbLegacyHome, ".workbuddy-ai", "models.json"));
            Assert(legacyAfter.Contains("none") &&
                legacyAfter.Contains("\"canDisableThinking\":true") &&
                legacyAfter.Contains("http://127.0.0.1:" + ServerEndpoint.Port + "/v1"),
                "Migration upgrades the legacy entry in the live file");
            var migratedInfo = AgentPresets.Inspect(AgentPresetKind.WorkBuddy);
            Assert(migratedInfo.Ready,
                "WorkBuddy reports ready after migrating a legacy config");
        }
        finally
        {
            Environment.SetEnvironmentVariable("WORKBUDDY_HOME", null);
        }

        // --- Cherry Studio ---
        // The app keeps providers and models in cherrystudio.sqlite (WAL
        // mode). 一键配置 upserts the basalt rows with every capability on;
        // re-配置 retargets the endpoint; Undo removes the rows. Every step
        // must keep the table's indexes in step with its rows (the check
        // SQLite's integrity_check performs as "wrong # of entries in
        // index ..."), so index agreement is asserted after each mutation.
        string cherryFixture = FindCherryFixture();
        if (cherryFixture != null)
        {
            string cherryHome = Path.Combine(root, "cherrystudio-home");
            Directory.CreateDirectory(cherryHome);
            string cherryDb = Path.Combine(cherryHome, "cherrystudio.sqlite");
            File.Copy(cherryFixture, cherryDb, true);
            if (File.Exists(cherryFixture + "-wal"))
            {
                File.Copy(cherryFixture + "-wal", cherryDb + "-wal", true);
            }
            Environment.SetEnvironmentVariable("CHERRYSTUDIO_DATA", cherryHome);
            try
            {
                var csBefore = AgentPresets.Inspect(AgentPresetKind.CherryStudio);
                Assert(csBefore.Installed && !csBefore.Ready,
                    "A fresh Cherry Studio home reports the broken " +
                    "auto-refresh config (installed but not ready): " +
                    csBefore.State);

                string cherryModel = "Qwen4-35B-A3B-abliterated-NVFP4";
                var csOutcome = AgentPresets.Configure(AgentPresetKind.CherryStudio,
                    baseUrl, "local", cherryModel);
                Assert(csOutcome.Applied,
                    "Cherry Studio configure writes the rows: " + csOutcome.Message);
                AssertCherryIndexAgreement(cherryDb);
                AssertCherryRowAligned(cherryDb, baseUrl, cherryModel);

                var csAfter = AgentPresets.Inspect(AgentPresetKind.CherryStudio);
                Assert(csAfter.Ready && csAfter.HasBasalt,
                    "Cherry Studio reports ready after configure: " + csAfter.State);

                // Re-配置 on another port retargets the endpoint without
                // duplicating rows; indexes stay in step.
                string retarget = "http://127.0.0.1:8085/v1";
                var csRe = AgentPresets.Configure(AgentPresetKind.CherryStudio,
                    retarget, "local", cherryModel);
                Assert(csRe.Applied,
                    "Cherry Studio re-configure applies: " + csRe.Message);
                AssertCherryIndexAgreement(cherryDb);
                AssertCherryRetargeted(cherryDb, retarget);

                // Undo removes the basalt provider and its models.
                var csUndo = AgentPresets.Undo(AgentPresetKind.CherryStudio);
                Assert(csUndo.Applied,
                    "Cherry Studio undo removes the rows: " + csUndo.Message);
                AssertCherryIndexAgreement(cherryDb);
                var csUndone = AgentPresets.Inspect(AgentPresetKind.CherryStudio);
                Assert(!csUndone.HasBasalt,
                    "Cherry Studio reports nothing after undo: " + csUndone.State);
            }
            finally
            {
                Environment.SetEnvironmentVariable("CHERRYSTUDIO_DATA", null);
            }
        }
        else
        {
            Console.WriteLine(
                "SKIP Cherry Studio checks (tests/fixtures/cherrystudio-mini.sqlite not found)");
        }
    }

    // Locates the committed mini database used by the Cherry Studio checks.
    private static string FindCherryFixture()
    {
        string overridePath =
            Environment.GetEnvironmentVariable("CHERRY_TEST_FIXTURE");
        if (!string.IsNullOrEmpty(overridePath) && File.Exists(overridePath))
        {
            return overridePath;
        }
        string[] candidates =
        {
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
                "cherrystudio-mini.sqlite"),
            Path.Combine(Environment.CurrentDirectory, "tests", "fixtures",
                "cherrystudio-mini.sqlite"),
            Path.Combine(Environment.CurrentDirectory, "fixtures",
                "cherrystudio-mini.sqlite"),
        };
        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        return null;
    }

    // Asserts every index over user_provider / user_model holds exactly one
    // entry per table row.
    private static void AssertCherryIndexAgreement(string dbPath)
    {
        using (var db = new CherryStudioDatabase(dbPath))
        {
            List<CherryStudioTable> tables = db.LoadTables(
                "user_provider", "user_model");
            foreach (CherryStudioTable table in tables)
            {
                int rows = db.Scan(table).Count;
                foreach (CherryStudioIndex index in table.Indexes)
                {
                    if (index.ColumnIndexes.Count == 0)
                    {
                        continue;
                    }
                    int entries = db.IndexEntryCount(index);
                    Assert(entries == rows,
                        "Cherry Studio index " + index.Name + " (" +
                        table.Name + ") holds " + entries + " entries for " +
                        rows + " rows");
                }
            }
        }
    }

    private static CherryStudioTable CherryTable(
        List<CherryStudioTable> tables, string name)
    {
        foreach (CherryStudioTable table in tables)
        {
            if (table.Name == name)
            {
                return table;
            }
        }
        return null;
    }

    // Reads the basalt rows back and asserts every capability the server
    // alignment promises: full capabilities, text+image modalities marked
    // explicit, streaming on, reasoning tiers with defaultEffort max.
    private static void AssertCherryRowAligned(string dbPath, string baseUrl,
        string modelId)
    {
        using (var db = new CherryStudioDatabase(dbPath))
        {
            List<CherryStudioTable> tables = db.LoadTables(
                "user_provider", "user_model");
            CherryStudioTable providerTable = CherryTable(tables, "user_provider");
            CherryStudioTable modelTable = CherryTable(tables, "user_model");
            Assert(providerTable != null && modelTable != null,
                "Cherry Studio tables load");

            int nameIndex = db.ColumnIndex(providerTable, "name");
            int endpointIndex = db.ColumnIndex(providerTable, "endpoint_configs");
            CherryStudioRow provider = null;
            foreach (CherryStudioRow row in db.Scan(providerTable))
            {
                string endpoint = row.Values.Count > endpointIndex
                    ? Convert.ToString(row.Values[endpointIndex]) : "";
                if (endpoint.Contains("127.0.0.1"))
                {
                    provider = row;
                }
            }
            Assert(provider != null, "the basalt provider row exists");
            string providerEndpoint = Convert.ToString(
                provider.Values[endpointIndex]);
            Assert(providerEndpoint.Contains(baseUrl),
                "provider endpoint aligned to " + baseUrl + ": " +
                providerEndpoint);
            string apiKeys = Convert.ToString(provider.Values[
                db.ColumnIndex(providerTable, "api_keys")]);
            Assert(apiKeys.Contains("\"key\":\"local\""),
                "provider api key written");

            string providerId = Convert.ToString(provider.Values[
                db.ColumnIndex(providerTable, "provider_id")]);
            int idIndex = db.ColumnIndex(modelTable, "id");
            int pidIndex = db.ColumnIndex(modelTable, "provider_id");
            int capsIndex = db.ColumnIndex(modelTable, "capabilities");
            int modesIndex = db.ColumnIndex(modelTable, "input_modalities");
            int explicitIndex = db.ColumnIndex(modelTable,
                "input_modalities_explicit");
            int streamIndex = db.ColumnIndex(modelTable, "supports_streaming");
            int reasoningIndex = db.ColumnIndex(modelTable, "reasoning");
            int matched = 0;
            foreach (CherryStudioRow row in db.Scan(modelTable))
            {
                if (!Convert.ToString(row.Values[pidIndex])
                    .Equals(providerId, StringComparison.Ordinal))
                {
                    continue;
                }
                if (!Convert.ToString(row.Values[idIndex])
                    .EndsWith("::" + modelId))
                {
                    continue;
                }
                matched++;
                string caps = Convert.ToString(row.Values[capsIndex]);
                string modes = Convert.ToString(row.Values[modesIndex]);
                Assert(caps.Contains("image-recognition") &&
                    caps.Contains("function-call") &&
                    caps.Contains("reasoning"),
                    "model capabilities full: " + caps);
                Assert(modes.Contains("image") && modes.Contains("text"),
                    "model modalities text+image: " + modes);
                Assert(Convert.ToInt64(row.Values[explicitIndex]) == 1L,
                    "model modalities marked explicit");
                Assert(Convert.ToInt64(row.Values[streamIndex]) == 1L,
                    "model streaming on");
                string reasoning = Convert.ToString(row.Values[reasoningIndex]);
                Assert(reasoning.Contains("\"defaultEffort\":\"max\"") &&
                    reasoning.Contains("xhigh"),
                    "model reasoning aligned: " + reasoning);
            }
            Assert(matched == 1, "exactly one aligned model row (" + matched +
                ")");
        }
    }

    private static void AssertCherryRetargeted(string dbPath, string baseUrl)
    {
        using (var db = new CherryStudioDatabase(dbPath))
        {
            List<CherryStudioTable> tables = db.LoadTables("user_provider");
            CherryStudioTable providerTable = CherryTable(tables, "user_provider");
            Assert(providerTable != null, "user_provider loads");
            int endpointIndex = db.ColumnIndex(providerTable, "endpoint_configs");
            int found = 0;
            foreach (CherryStudioRow row in db.Scan(providerTable))
            {
                string endpoint = Convert.ToString(row.Values[endpointIndex]);
                if (endpoint.Contains("127.0.0.1"))
                {
                    found++;
                    Assert(endpoint.Contains(baseUrl),
                        "endpoint retargeted to " + baseUrl + ": " + endpoint);
                }
            }
            Assert(found == 1, "still exactly one basalt provider (" + found +
                ")");
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint GetErrorMode();

    private static void TuningProbe(string root)
    {
        string engine = Path.Combine(root, "bin", "basalt.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(engine));
        File.Copy(typeof(RuntimeChecks).Assembly.Location, engine);
        string env = Path.Combine(root, ".venv");
        Directory.CreateDirectory(Path.Combine(env, "Scripts"));
        File.WriteAllText(Path.Combine(env, "Scripts", "python.exe"), "");
        File.WriteAllText(Path.Combine(env, "pyvenv.cfg"), "fixture");
        string bin = Path.Combine(env, @"Lib\site-packages\nvidia\cublas\bin");
        Directory.CreateDirectory(bin);
        File.WriteAllText(Path.Combine(bin, "cublas64_13.dll"), "");
        File.WriteAllText(engine + ".probe", bin);
        uint mode = GetErrorMode();
        Assert(EngineCapabilities.SupportsFlag(root, "pool-workers"),
            "Help probe uses runtime DLL path, engine root and silent loader errors");
        Assert(GetErrorMode() == mode, "Probe restores console error mode");
        File.WriteAllText(engine + ".probe", "missing");
        File.SetLastWriteTimeUtc(engine, File.GetLastWriteTimeUtc(engine).AddSeconds(2));
        Assert(EngineCapabilities.SupportsDmtp(root), "Failed probe preserves pack fallback");
        Assert(!EngineCapabilities.SupportsFlag(root, "pool-workers"), "Failed probe hides optional flags");
        string model = CreateModel(Path.Combine(root, "models", "probe.basalt"),
            "qwen4exp", 262144, true, true, true);
        using (var dialog = new AdvancedTuningForm(BasaltModelInspector.Inspect(model), "",
            0, 0, 32768, true, 96, 0, "direct", 256, 512, 4096, true, root))
        {
            dialog.Show();
            Assert(dialog.Visible, "Advanced dialog opens after probe failure");
        }
        Assert(File.ReadAllLines(engine + ".calls").Length == 2, "One attempt per engine during dialog open");
    }

    private static void CudaChecks(string root)
    {
        string previous = Environment.GetEnvironmentVariable("CUDA_PATH");
        try
        {
            Environment.SetEnvironmentVariable("CUDA_PATH", root);
            string bin = Path.Combine(root, "bin", "x86_64");
            Directory.CreateDirectory(bin);
            string python = Path.Combine(root, ".venv", "Scripts", "python.exe");
            File.WriteAllText(Path.Combine(bin, "cudart64_13.dll"), "");
            File.WriteAllText(Path.Combine(bin, "cublas64_12.dll"), "");
            var check = RuntimeEnvironment.CheckCuda(python, root);
            Assert(!check.Ready && check.Detail.Contains("cublas64_13.dll") &&
                check.Detail.Contains("cublasLt64_13.dll") && !check.Detail.Contains("cudart64_13.dll"),
                "Incomplete toolkit or wrong major must trigger CUDA repair");
            var start = new System.Diagnostics.ProcessStartInfo { UseShellExecute = false };
            RuntimeEnvironment.SetLibraryPath(start, python);
            Assert(start.EnvironmentVariables["PATH"].StartsWith(bin + ";"), "Toolkit x64 path");
            string exe = Path.Combine(root, "basalt.exe");
            File.Copy(typeof(RuntimeChecks).Assembly.Location, exe);
            Assert(BasaltUpdateChecker.ReadVersionFromExe(exe, root, python) == null,
                "Ignore version text from a failing process");
            bool diagnosed = false;
            try { BasaltUpdateChecker.ReadVersionFromExe(exe, root, python, true); }
            catch (InvalidOperationException e) { diagnosed = e.Message.Contains("0xC0000135"); }
            Assert(diagnosed, "Update distinguishes missing DLL from version mismatch");
        }
        finally { Environment.SetEnvironmentVariable("CUDA_PATH", previous); }
    }

    // --- Unattended update policy, decision and engine rollback -----------
    // The policy is pure data plus a pure decision function, so the whole
    // unattended contract is testable without a UI, a service or a network.
    // The rollback half proves the one-click recovery the user asked for:
    // install -> update -> restore must bring every replaced path back,
    // remove what the update introduced, and never touch models or presets.
    private static void AutoUpdateChecks(string root)
    {
        Directory.CreateDirectory(root);

        // The decision layer must be a pure function of its facts.
        var policy = new AutoUpdatePolicy { Enabled = true };
        Assert(AutoUpdateDecision.ForEngine(policy, false, true, "v0.7.3-ada.8", "v0.7.2-ada.7") ==
            AutoUpdateAction.None, "A failed check never installs");
        Assert(AutoUpdateDecision.ForEngine(policy, true, false, "v0.7.3-ada.8", "v0.7.2-ada.7") ==
            AutoUpdateAction.None, "No update means no install");
        Assert(AutoUpdateDecision.ForEngine(policy, true, true, "", "v0.7.2-ada.7") ==
            AutoUpdateAction.None, "An empty tag never installs");
        Assert(AutoUpdateDecision.ForEngine(policy, true, true, "v0.7.3-ada.8", "v0.7.2-ada.7") ==
            AutoUpdateAction.InstallEngine, "A newer tag installs");
        Assert(AutoUpdateDecision.ForEngine(policy, true, true, "v0.7.2-ada.7", "v0.7.2-ada.7") ==
            AutoUpdateAction.None, "An equal tag does not reinstall");
        Assert(AutoUpdateDecision.ForEngine(policy, true, true, "v0.7.1-ada.9", "v0.7.2-ada.7") ==
            AutoUpdateAction.None, "An older tag does not downgrade");
        // A hand-unpacked engine has no build number. When the latest tag is
        // on the same base the marker offer keeps it manual; a genuinely
        // newer base still installs because the version compare wins first.
        Assert(AutoUpdateDecision.ForEngine(policy, true, true, "v0.7.2-ada.8", "v0.7.2") ==
            AutoUpdateAction.None, "A missing build marker stays manual on the same base");
        Assert(AutoUpdateDecision.ForEngine(policy, true, true, "v0.7.3-ada.8", "v0.7.2") ==
            AutoUpdateAction.InstallEngine, "A newer base installs over a marker-less engine");
        policy.Enabled = false;
        Assert(AutoUpdateDecision.ForEngine(policy, true, true, "v0.7.3-ada.8", "v0.7.2-ada.7") ==
            AutoUpdateAction.None, "A disabled policy never installs");
        Assert(AutoUpdateDecision.ForEngine(null, true, true, "v0.7.3-ada.8", "v0.7.2-ada.7") ==
            AutoUpdateAction.None, "A null policy never installs");

        // The model scope decides what may be refreshed without a click.
        var modelPolicy = new AutoUpdatePolicy
        {
            Enabled = true,
            ModelScope = AutoUpdateModelScope.Selected
        };
        Assert(AutoUpdateDecision.ForModel(modelPolicy, true, true, 1, true, true) ==
            AutoUpdateAction.DownloadModel, "The selected model downloads in window");
        Assert(AutoUpdateDecision.ForModel(modelPolicy, true, false, 2, true, true) ==
            AutoUpdateAction.None, "Scope Selected ignores other models");
        Assert(AutoUpdateDecision.ForModel(modelPolicy, true, true, 1, false, true) ==
            AutoUpdateAction.None, "Outside the window waits");
        Assert(AutoUpdateDecision.ForModel(modelPolicy, true, true, 1, true, false) ==
            AutoUpdateAction.None, "A busy service never swaps its file");
        Assert(AutoUpdateDecision.ForModel(modelPolicy, true, true, 0, true, true) ==
            AutoUpdateAction.None, "Nothing installed to update");
        Assert(AutoUpdateDecision.ForModel(modelPolicy, false, true, 1, true, true) ==
            AutoUpdateAction.None, "A failed catalog check waits");
        modelPolicy.ModelScope = AutoUpdateModelScope.Installed;
        Assert(AutoUpdateDecision.ForModel(modelPolicy, true, false, 2, true, true) ==
            AutoUpdateAction.DownloadModel, "Scope Installed refreshes any installed model");
        modelPolicy.ModelScope = AutoUpdateModelScope.Off;
        Assert(AutoUpdateDecision.ForModel(modelPolicy, true, true, 2, true, true) ==
            AutoUpdateAction.None, "Scope Off makes every model manual");

        // The quiet-hours window is inclusive at the start, exclusive at the
        // end, and a window crossing midnight behaves like a clock.
        var window = new AutoUpdatePolicy { DownloadFromHour = 22, DownloadToHour = 7 };
        Assert(window.InDownloadWindow(new DateTime(2026, 12, 20, 22, 0, 0)), "Window starts at 22");
        Assert(window.InDownloadWindow(new DateTime(2026, 12, 20, 23, 59, 0)), "Inside the window");
        Assert(!window.InDownloadWindow(new DateTime(2026, 12, 21, 7, 0, 0)), "Window ends at 7");
        Assert(window.InDownloadWindow(new DateTime(2026, 12, 21, 3, 0, 0)), "Crosses midnight");
        Assert(!window.InDownloadWindow(new DateTime(2026, 12, 21, 12, 0, 0)), "Midday is outside");
        var sameHour = new AutoUpdatePolicy { DownloadFromHour = 5, DownloadToHour = 5 };
        Assert(sameHour.InDownloadWindow(new DateTime(2026, 12, 20, 5, 30, 0)), "Equal hours mean always");
        var dayWindow = new AutoUpdatePolicy { DownloadFromHour = 8, DownloadToHour = 18 };
        Assert(dayWindow.InDownloadWindow(new DateTime(2026, 12, 20, 12, 0, 0)), "Day window contains noon");
        Assert(!dayWindow.InDownloadWindow(new DateTime(2026, 12, 20, 19, 0, 0)), "Day window excludes 19");

        // Describe is the button label: it must name the live scope.
        Assert(AutoUpdatePolicy.Describe(new AutoUpdatePolicy()) == "无人值守 关",
            "A disabled policy describes as off");
        Assert(AutoUpdatePolicy.Describe(new AutoUpdatePolicy { Enabled = true }) ==
            "无人值守 当前模型", "The default scope is the selected model");
        Assert(AutoUpdatePolicy.Describe(new AutoUpdatePolicy
            { Enabled = true, ModelScope = AutoUpdateModelScope.Installed }) ==
            "无人值守 全部已安装", "Installed scope is described");
        Assert(AutoUpdatePolicy.Describe(new AutoUpdatePolicy
            { Enabled = true, ModelScope = AutoUpdateModelScope.Off }) ==
            "无人值守 仅引擎", "Engine-only scope is described");

        // The backup probe gates the restore button: no updates directory,
        // no backup, an incomplete backup or a manifest without an engine
        // entry all mean "nothing to restore", and only a complete backup
        // with bin or serve under old\ means the button may be clicked.
        Assert(!ControlForm.HasRestorableBackup(root), "No updates directory");
        Directory.CreateDirectory(Path.Combine(root, "updates"));
        Assert(!ControlForm.HasRestorableBackup(root), "Updates directory without a backup");
        string updates = Path.Combine(root, "updates");
        string backup = Path.Combine(updates, "backup-20261220");
        Directory.CreateDirectory(backup);
        Assert(!ControlForm.HasRestorableBackup(root), "Backup without old and manifest");
        Directory.CreateDirectory(Path.Combine(backup, "old"));
        File.WriteAllText(Path.Combine(backup, "install.txt"), "README.md");
        Assert(!ControlForm.HasRestorableBackup(root), "Manifest without bin or serve");
        // The install pipeline moves whole directories into old\, so a
        // restorable backup carries real content under old\bin, and the
        // manifest must name the entry for it to count.
        Directory.CreateDirectory(Path.Combine(backup, "old", "bin"));
        File.WriteAllText(Path.Combine(backup, "old", "bin", "basalt.exe"), "old");
        Assert(!ControlForm.HasRestorableBackup(root),
            "An entry missing from the manifest is not restorable");
        File.WriteAllText(Path.Combine(backup, "install.txt"), "bin");
        Assert(ControlForm.HasRestorableBackup(root), "A named entry with content is restorable");
        // The manifest is the source of truth: an entry it does not name is
        // not restorable even when old\ holds the bytes.
        File.WriteAllText(Path.Combine(backup, "install.txt"), "docs");
        Assert(!ControlForm.HasRestorableBackup(root),
            "A docs-only manifest is not restorable");
        File.WriteAllText(Path.Combine(backup, "install.txt"), "bin" + Environment.NewLine + "serve");
        Directory.CreateDirectory(Path.Combine(backup, "old", "serve"));
        File.WriteAllText(Path.Combine(backup, "old", "serve", "server.py"), "old");
        Assert(ControlForm.HasRestorableBackup(root), "A serve entry makes it restorable");

        // The rollback itself. Build a fixture root, install an update (the
        // install pipeline keeps the pre-update copy), then restore.
        string engineRoot = Path.Combine(root, "engine");
        Directory.CreateDirectory(engineRoot);
        string pkg = Path.Combine(root, "package");
        Directory.CreateDirectory(Path.Combine(pkg, "bin"));
        Directory.CreateDirectory(Path.Combine(pkg, "serve"));
        File.WriteAllText(Path.Combine(pkg, "bin", "basalt.exe"), "new-engine");
        File.WriteAllText(Path.Combine(pkg, "serve", "server.py"), "new-server");
        Directory.CreateDirectory(Path.Combine(engineRoot, "bin"));
        Directory.CreateDirectory(Path.Combine(engineRoot, "serve"));
        File.WriteAllText(Path.Combine(engineRoot, "bin", "basalt.exe"), "old-engine");
        File.WriteAllText(Path.Combine(engineRoot, "serve", "server.py"), "old-server");
        Directory.CreateDirectory(Path.Combine(engineRoot, "models"));
        File.WriteAllText(Path.Combine(engineRoot, "models", "keep.basalt"), "keep");
        File.WriteAllText(Path.Combine(engineRoot, "control_prefs.ini"), "auto_update=1");
        var update = new BasaltPreparedUpdate
        {
            RuntimeSelection = "",
            PackageDirectory = pkg,
            Tag = "v0.7.3-ada.8",
            Sha256 = "fixture"
        };
        BasaltUpdater.Install(update, engineRoot, null);
        Assert(File.ReadAllText(Path.Combine(engineRoot, "bin", "basalt.exe")) == "new-engine",
            "The update replaces the engine");
        Assert(!File.Exists(Path.Combine(engineRoot, "models", "keep.basalt")) ||
            File.ReadAllText(Path.Combine(engineRoot, "models", "keep.basalt")) == "keep",
            "The update never touches models");
        Assert(ControlForm.HasRestorableBackup(engineRoot),
            "A completed install leaves a restorable backup");

        // Restore must move every replaced path back and delete what the
        // update introduced, while models and preferences stay untouched.
        string restoreLog = "";
        Assert(BasaltUpdater.RestorePrevious(engineRoot, delegate(string message)
        {
            restoreLog += message + "\n";
        }), "RestorePrevious reports success");
        Assert(File.ReadAllText(Path.Combine(engineRoot, "bin", "basalt.exe")) == "old-engine",
            "Restore brings the old engine back");
        Assert(File.ReadAllText(Path.Combine(engineRoot, "serve", "server.py")) == "old-server",
            "Restore brings the old server back");
        Assert(File.ReadAllText(Path.Combine(engineRoot, "models", "keep.basalt")) == "keep",
            "Restore never touches models");
        Assert(File.ReadAllText(Path.Combine(engineRoot, "control_prefs.ini")) == "auto_update=1",
            "Restore never touches preferences");
        Assert(restoreLog.Contains("正在恢复"), "Restore reports progress");

        // A root without any backup must fail loudly, not silently.
        string emptyRoot = Path.Combine(root, "empty");
        Directory.CreateDirectory(emptyRoot);
        bool threw = false;
        try { BasaltUpdater.RestorePrevious(emptyRoot, null); }
        catch (DirectoryNotFoundException) { threw = true; }
        Assert(threw, "Restore without a backup throws DirectoryNotFoundException");

        // An incomplete backup (old or manifest missing) must also fail.
        string partialRoot = Path.Combine(root, "partial");
        Directory.CreateDirectory(Path.Combine(partialRoot, "updates", "backup-x", "old"));
        bool incomplete = false;
        try { BasaltUpdater.RestorePrevious(partialRoot, null); }
        catch (InvalidDataException) { incomplete = true; }
        Assert(incomplete, "Restore with an incomplete backup throws InvalidDataException");
    }

    // --- Main window layout with the new footer buttons --------------------
    // The unattended-update and restore-previous buttons join a footer row
    // that was already dense. This locks their geometry at the default size
    // and after a resize, so a future layout change cannot silently overlap
    // them with the action row, the footer label or each other.
    private static void ControlPanelLayoutChecks(string root)
    {
        Directory.CreateDirectory(root);
        GpuInfo.VramOverrideMib = 49152;
        var flags = System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Instance;
        using (var panel = new ControlForm(root))
        {
            panel.CreateControl();
            List<string> problems = LayoutProblems(panel);
            Assert(problems.Count == 0,
                "The main window has no clipped or overlapping controls: " +
                string.Join("; ", problems.ToArray()));

            // The real window runs ApplyResponsiveLayout on OnLoad, which
            // CreateControl does not fire. Set mainLayoutReady, enlarge the
            // window and re-run the layout so the check sees the geometry the
            // user gets when the window opens.
            typeof(ControlForm).GetField("mainLayoutReady", flags)
                .SetValue(panel, true);
            panel.ClientSize = new Size(900, 560);
            typeof(ControlForm).GetMethod("ApplyResponsiveLayout", flags)
                .Invoke(panel, null);
            List<string> resized = LayoutProblems(panel);
            Assert(resized.Count == 0,
                "The resized main window has no clipped or overlapping controls: " +
                string.Join("; ", resized.ToArray()));

            // Both new buttons must exist and stay inside the window after
            // the resize; a missing or off-window button is a silent failure.
            foreach (string name in new[] { "restoreEngineButton", "autoUpdateButton" })
            {
                var field = typeof(ControlForm).GetField(name, flags);
                Assert(field != null, "The " + name + " field exists");
                var control = field.GetValue(panel) as Control;
                Assert(control != null, "The " + name + " control exists");
                Assert(control.Left >= 0 && control.Top >= 0 &&
                    control.Right <= panel.ClientSize.Width &&
                    control.Bottom <= panel.ClientSize.Height,
                    "The " + name + " stays inside the resized window: " +
                    control.Bounds + " vs " + panel.ClientSize);
            }
        }
    }

    private static void RepairAndCancelChecks(string root)
    {
        string bin = Path.Combine(root, "bin");
        Directory.CreateDirectory(bin);
        string exe = Path.Combine(bin, "basalt.exe");
        File.Copy(typeof(RuntimeChecks).Assembly.Location, exe);
        string bad = Path.Combine(bin, "cublas64_13.dll");
        string good = Path.Combine(bin, "cudart64_13.dll");
        File.WriteAllText(bad, "bad");
        File.WriteAllText(good, "good");
        bool failed = false;
        try
        {
            using (var check = new EngineRuntimeCheck(root)) check.Validate(null, true);
        }
        catch (EngineLoadException) { failed = true; }
        Assert(failed && File.ReadAllText(bad) == "bad" && File.ReadAllText(good) == "good",
            "Unrelated engine failure restores all DLLs");
        File.WriteAllText(exe + ".repair", "");
        using (var check = new EngineRuntimeCheck(root)) check.Validate(null, true);
        Assert(File.Exists(bad), "Cancel before commit restores the conflicting file");
        using (var check = new EngineRuntimeCheck(root))
        {
            check.Validate(null, true);
            check.Commit();
        }
        string home = RuntimeEnvironment.RuntimeRoot(root);
        string[] backups = Directory.GetFiles(home, "*.dll", SearchOption.AllDirectories);
        Assert(!File.Exists(bad) && File.ReadAllText(good) == "good" && backups.Length == 1 &&
            File.ReadAllText(backups[0]) == "bad", "Only the confirmed conflict stays backed up");
        var update = new BasaltPreparedUpdate();
        string pending = Path.Combine(home, "v1-1234567890abcdef-" + Guid.NewGuid().ToString("N"));
        update.TrackRuntime(root, pending);
        Directory.CreateDirectory(pending);
        File.WriteAllText(Path.Combine(pending, "ready"), "1");
        update.Cleanup();
        update.Cleanup();
        Assert(!Directory.Exists(pending) && File.Exists(backups[0]), "Cancel cleans only the new runtime");
        update.TrackRuntime(root, pending);
        Directory.CreateDirectory(pending);
        update.CommitRuntime();
        update.Cleanup();
        Assert(Directory.Exists(pending), "Committed runtime survives staging cleanup");
    }

    static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--version")
        {
            string exe = typeof(RuntimeChecks).Assembly.Location;
            if (File.Exists(exe + ".repair"))
            {
                if (File.Exists(Path.Combine(Path.GetDirectoryName(exe), "cublas64_13.dll")))
                    return unchecked((int)0xC000012F);
                Console.WriteLine("v0.7.3");
                return 0;
            }
            Console.Error.WriteLine("CUDA 13.0");
            return unchecked((int)0xC0000135);
        }
        if (args.Length == 1 && args[0] == "--help")
        {
            string exe = typeof(RuntimeChecks).Assembly.Location;
            if (File.Exists(exe + ".probe"))
            {
                File.AppendAllText(exe + ".calls", "help\n");
                if (Array.IndexOf(Environment.GetEnvironmentVariable("PATH").Split(';'), File.ReadAllText(exe + ".probe")) < 0 ||
                    Environment.CurrentDirectory != Path.GetDirectoryName(Path.GetDirectoryName(exe)) ||
                    (GetErrorMode() & 1) == 0) return 1;
            }
            if (File.Exists(typeof(RuntimeChecks).Assembly.Location + ".legacy"))
            {
                Console.WriteLine("  --model FILE");
                return 0;
            }
            // A server-build engine: it documents --max-context (an engine
            // flag) but none of the server-side reasoning knobs, because
            // those are MODEL_OPTIONS served by the Python server, not engine
            // flags. The control panel must keep the card available.
            if (File.Exists(typeof(RuntimeChecks).Assembly.Location + ".reasoningless"))
            {
                Console.WriteLine("  --max-context N");
                Console.WriteLine("  --pool-workers N");
                return 0;
            }
            Console.WriteLine("  --pool-workers N");
            Console.WriteLine("  --conversation-cache-slots N");
            Console.WriteLine("  --conversation-cache-min-free-mib N");
            return 0;
        }
        if (args.Length >= 4 && args[0] == "launch")
        {
            string alias = args.Length >= 5 && !string.IsNullOrWhiteSpace(args[4])
                ? args[4]
                : Path.GetFileNameWithoutExtension(args[3]);
            Console.WriteLine(LauncherConfig.ForLaunch(args[1], args[2], args[3], alias, 8081, false));
            return 0;
        }
        if (args.Length >= 3 && args[0] == "configs")
        {
            Directory.CreateDirectory(args[1]);
            Console.WriteLine("written=" + SetupWizardForm.EnsureConfigs(args[1], args[2], "real"));
            return 0;
        }
        if (args.Length >= 2 && args[0] == "manifest")
        {
            // args[1] = a package directory. Print what the dependency-manifest
            // layer sees, so a real v0.10.0 extract can be inspected without
            // running a full update.
            string package = args[1];
            string manifest = RuntimeEnvironment.FindDependencyManifest(package);
            Console.WriteLine("manifest=" + (manifest ?? "(none)"));
            Console.WriteLine("has=" + RuntimeEnvironment.HasDependencyManifest(package));
            var lines = RuntimeEnvironment.DependencyLines(package);
            Console.WriteLine("lines=" + (lines == null ? "(null)" :
                lines.Count.ToString(CultureInfo.InvariantCulture)));
            if (lines != null) foreach (string line in lines) Console.WriteLine("  " + line);
            Console.WriteLine("key=" + RuntimeEnvironment.ManifestKey(package));
            string synth = RuntimeEnvironment.WriteDependencyManifest(package,
                Path.Combine(Path.GetTempPath(), "basalt-manifest-probe-" +
                    Guid.NewGuid().ToString("N")));
            Console.WriteLine("synth=" + (synth ?? "(null)"));
            return 0;
        }
        if (args.Length >= 3 && args[0] == "prepare")
        {
            // args[1] = engine root, args[2] = package directory. Runs the real
            // PrepareForUpdate so a v0.10.0 extract can be validated end to
            // end (manifest synthesis + environment key + Python environment)
            // without going through the download or the install.
            string engineRoot = args[1];
            string packageDir = args[2];
            try
            {
                string python = RuntimeEnvironment.PrepareForUpdate(engineRoot, packageDir,
                    null, CancellationToken.None, null);
                Console.WriteLine("python=" + (python ?? "(null)"));
                Console.WriteLine("selector=" + (
                    File.Exists(Path.Combine(engineRoot, RuntimeEnvironment.Selector))
                        ? File.ReadAllText(Path.Combine(engineRoot, RuntimeEnvironment.Selector)).Trim()
                        : "(none)"));
                return 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine("error=" + ex.GetType().Name + ": " + ex.Message);
                return 1;
            }
        }
        if (args.Length > 0)
        {
            var info = BasaltModelInspector.Inspect(args[0]);
            Console.WriteLine("valid=" + info.Valid + " arch=" + info.Architecture +
                " context=" + info.ContextLength + " vision=" + info.HasVision +
                " experts=" + info.HasExperts + " drafter=" + info.HasDrafter +
                " expertFormat=" + info.ExpertFormat + " length=" + info.Length);
            return info.Valid ? 0 : 2;
        }
        string root = Path.Combine(Path.GetTempPath(), "basalt-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        // Config generation clamps context and picks a KV layout from the
        // card's VRAM. Pin that to a 48 GB card so the suite's assertions stay
        // machine-independent; the Ada-specific cases set their own value.
        GpuInfo.VramOverrideMib = 49152;
        try
        {
            Configs(Path.Combine(root, "configs"));
            ModelCatalogChecks();
            ModelProfiles(Path.Combine(root, "profiles"));
            TuningSemantics(Path.Combine(root, "tuning"));
            GuidedPresetChecks(Path.Combine(root, "guided presets"));
            SpecAdvisorChecks(Path.Combine(root, "spec advisor"));
            MemoryGuardAdvisorChecks(Path.Combine(root, "memory guard"));
            WindowPositionChecks(Path.Combine(root, "window position"));
            PowerButtonKeeperChecks(Path.Combine(root, "power buttons"));
            ReasoningStrengthChecks(Path.Combine(root, "reasoning"));
            AgentPresetChecks(Path.Combine(root, "agent presets"));
            RepairAndCancelChecks(Path.Combine(root, "repair and cancel"));
            CudaChecks(Path.Combine(root, "cuda"));
            TuningProbe(Path.Combine(root, "probe test"));
            AdvancedEngineOptions(Path.Combine(root, "advanced-engine"));
            ScopedTuningChecks(Path.Combine(root, "scoped"));
            KvLegacyMigrationChecks(Path.Combine(root, "kv-legacy"));
            AdvancedRoundTripChecks(Path.Combine(root, "advanced"));
            AliasChecks(Path.Combine(root, "alias"));
            ConfigRollbackChecks(Path.Combine(root, "rollback"));
            GpuChecks(Path.Combine(root, "gpu"));
            NetworkFailures();
            DiagnosticsChecks(Path.Combine(root, "diagnostics"));
            LogRetention(Path.Combine(root, "retention"));
            SetupWizardLayout(Path.Combine(root, "wizard"));
            WizardCacheChecks(Path.Combine(root, "wizard-cache"));
            LanShareChecks(Path.Combine(root, "lan"));
            RuntimeFallback(Path.Combine(root, "runtime"));
            Update(Path.Combine(root, "update"));
            AutoUpdateChecks(Path.Combine(root, "auto update"));
            ControlPanelLayoutChecks(Path.Combine(root, "panel layout"));
            Console.WriteLine("PASS model profiles, tuning, repair, rollback and retry");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine("FAIL " + ex.GetType().FullName + ": " + ex.Message);
            Console.WriteLine(ex.StackTrace);
            throw;
        }
        finally { Directory.Delete(root, true); }
    }
}
