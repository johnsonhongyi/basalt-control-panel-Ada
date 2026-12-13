using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace BasaltLauncher
{
    /// <summary>
    /// The advanced page of the performance tuning dialog. The window is
    /// intentionally the same size as the old spec-only dialog; categories
    /// switch in place so the main tuning page stays compact.
    /// </summary>
    internal sealed class AdvancedTuningForm : ScaledForm
    {
        private static readonly int[] DraftExpertBase = { 0, 32, 64, 96, 128 };
        private static readonly int[] MtpMaxTBase = { 0, 4, 8, 12, 16 };
        private static readonly int[] MtpWindowBase =
            { 0, 16384, 32768, 65536, 131072, 262144, 524288, 1048576 };
        private static readonly int[] AdaptSwapBase = { 0, 32, 64, 96, 128, 192 };
        private static readonly int[] ResidentBudgetBase = { 0, 8, 16, 24, 32, 48, 64 };
        private static readonly int[] PleInflightBase = { 64, 128, 256, 512, 1024 };
        private static readonly int[] ConversationRamBase = { 0, 512, 1024, 2048, 4096 };
        private static readonly int[] ConversationDiskBase =
            { 0, 1024, 2048, 4096, 8192, 16384, 32768 };

        private readonly BasaltModelInfo info;
        private readonly bool supportsDrafterChoice;
        private readonly bool supportsDraftExperts;
        private readonly bool supportsMtpMaxT;
        private readonly bool supportsMtpWindow;
        private readonly bool supportsExpertCache;
        private readonly bool supportsPleIo;
        private readonly bool supportsPleInflight;
        private readonly bool supportsConversationCache;
        private readonly int defaultDraftExperts;

        private readonly string[] drafterValues;
        private readonly string[] drafterLabels;
        private readonly string[] draftExpertLabels;
        private readonly int[] draftExpertValues;
        private readonly string[] mtpMaxTLabels;
        private readonly int[] mtpMaxTValues;
        private readonly string[] mtpWindowLabels;
        private readonly int[] mtpWindowValues;
        private readonly string[] drafterDetails;
        private readonly string[] draftExpertDetails;
        private readonly string[] mtpMaxTDetails;
        private readonly string[] mtpWindowDetails;
        private readonly int kvResident;
        private readonly bool kvResidentAuto;
        private readonly int spec;
        private readonly int[] adaptValues;
        private readonly int[] residentBudgetValues;
        private readonly int[] pleInflightValues;
        private readonly int[] conversationRamValues;
        private readonly int[] conversationDiskValues;

        private readonly List<Panel> pages = new List<Panel>();
        private readonly List<string> tabTitles = new List<string>();
        private readonly List<FlatButton> tabs = new List<FlatButton>();

        private int drafterIndex;
        private int draftExpertIndex;
        private int mtpMaxTIndex;
        private int mtpWindowIndex;
        private Label drafterDetailLabel;
        private Label draftExpertDetailLabel;
        private Label mtpMaxTDetailLabel;
        private Label mtpWindowDetailLabel;
        private int residentModeIndex;
        private int adaptIndex;
        private int residentBudgetIndex;
        private int pleIoIndex;
        private int pleInflightIndex;
        private int conversationRamIndex;
        private int conversationDiskIndex;
        private OptionPopup activePopup;
        private SetupSelect adaptSelect;
        private SetupSelect residentBudgetSelect;
        private SetupSelect pleInflightSelect;

        public string DrafterValue = "";
        public int DraftExpertsValue;
        public int MtpMaxTValue;
        public int MtpWindowValue = 32768;
        public bool ResidentExpertsValue = true;
        public int AdaptSwapsValue = 96;
        public int ResidentBudgetGibValue;
        public string PleIoValue = "direct";
        public int PleInflightValue = 256;
        private SetupInput poolWorkersInput, slotsInput, minFreeInput;
        public int PoolWorkersValue, ConversationSlotsValue, ConversationMinFreeMibValue;
        public int ConversationCacheMibValue;
        public int ConversationCacheDiskMibValue;

        // Guided preset chosen on the "引导" tab; -1 means the advanced values
        // below are authoritative. When set, the parent EngineTuningForm
        // re-applies the full goal x power preset after this dialog closes.
        public int PresetGoal = -1;
        public int PresetPower = -1;

        public AdvancedTuningForm(BasaltModelInfo info, string drafter,
            int draftExperts, int mtpMaxT, int mtpWindow, bool residentExperts,
            int adaptSwaps, int residentBudgetGib, string pleIo, int pleInflight,
            int conversationCacheMib, int conversationCacheDiskMib,
            bool dmtpSupported = true, string root = null,
            int poolWorkers = -1, int slots = -1, int minFreeMib = -1,
            int presetGoal = -1, int presetPower = -1, int spec = 8,
            int contextLength = 0, int kvResident = -1,
            bool kvResidentAuto = true)
        {
            this.info = info;
            // Seed the guided tab from the parent's live alignment so its
            // dropdowns open on the current goal/power instead of a placeholder.
            PresetGoal = presetGoal;
            PresetPower = presetPower;
            // Speculative decoding guidance reads the live verification
            // window, the model's context ceiling and the KV-residency state
            // so the tips reflect reality, not a hard-coded default. Spec -1
            // means "follow the engine": resolve it to the engine's own
            // default so the advice never claims spec is off.
            this.spec = BasaltModelInspector.EffectiveSpec(info, spec);
            this.kvResident = kvResident > 0 ? kvResident : -1;
            this.kvResidentAuto = kvResidentAuto;
            PoolWorkersValue = poolWorkers;
            ConversationSlotsValue = slots;
            ConversationMinFreeMibValue = minFreeMib;
            supportsDrafterChoice = BasaltModelInspector.SupportsDrafterChoice(info);
            supportsDraftExperts = BasaltModelInspector.SupportsDraftExperts(info);
            supportsMtpMaxT = BasaltModelInspector.SupportsMtpMaxT(info);
            supportsMtpWindow = BasaltModelInspector.SupportsMtpWindow(info);
            supportsExpertCache = BasaltModelInspector.SupportsExpertResidency(info);
            supportsPleIo = BasaltModelInspector.SupportsPleIo(info);
            supportsPleInflight = BasaltModelInspector.SupportsPleInflight(info);
            supportsConversationCache = info != null && info.Valid;
            defaultDraftExperts = BasaltModelInspector.DefaultDraftExperts(info);

            var drafterValueList = new List<string> { "" };
            var drafterLabelList = new List<string> { UiLanguage.T("自动", "Auto") };
            if (info != null && info.Valid && info.HasDflash2)
            {
                drafterValueList.Add("dflash2");
                drafterLabelList.Add("DFlash2");
            }
            if (info != null && info.Valid && info.HasMtp)
            {
                drafterValueList.Add("mtp");
                drafterLabelList.Add("MTP");
            }
            if (info != null && info.Valid && info.HasDmtp && dmtpSupported)
            {
                drafterValueList.Add("dmtp");
                drafterLabelList.Add("DMTP");
            }
            drafterValues = drafterValueList.ToArray();
            drafterLabels = drafterLabelList.ToArray();
            if (drafterValues.Length <= 2)
            {
                // No real choice (one explicit drafter or none): leave the
                // engine's auto decision alone, as before.
                supportsDrafterChoice = false;
            }

            DrafterValue = drafter ?? "";
            DraftExpertsValue = draftExperts;
            MtpMaxTValue = mtpMaxT;
            MtpWindowValue = mtpWindow;
            ResidentExpertsValue = residentExperts;
            AdaptSwapsValue = adaptSwaps;
            ResidentBudgetGibValue = residentBudgetGib;
            PleIoValue = string.Equals(pleIo, "ram", StringComparison.OrdinalIgnoreCase)
                ? "ram" : "direct";
            PleInflightValue = pleInflight;
            ConversationCacheMibValue = conversationCacheMib;
            ConversationCacheDiskMibValue = conversationCacheDiskMib;

            draftExpertValues = BuildIntValues(DraftExpertBase, draftExperts);
            draftExpertLabels = new string[draftExpertValues.Length];
            for (int i = 0; i < draftExpertValues.Length; i++)
            {
                draftExpertLabels[i] = DraftExpertsLabel(draftExpertValues[i]);
            }
            draftExpertDetails = DraftingAdvisor.DraftExpertsOptionDetails(
                draftExpertValues, defaultDraftExperts);

            mtpMaxTValues = BuildIntValues(MtpMaxTBase, Math.Max(0, Math.Min(16, mtpMaxT)));
            mtpMaxTLabels = new string[mtpMaxTValues.Length];
            for (int i = 0; i < mtpMaxTValues.Length; i++)
            {
                mtpMaxTLabels[i] = mtpMaxTValues[i] == 0
                    ? UiLanguage.T("跟随 spec", "Follow spec")
                    : mtpMaxTValues[i].ToString();
            }
            mtpMaxTDetails = DraftingAdvisor.MtpMaxTOptionDetails(spec);

            mtpWindowValues = BuildIntValues(MtpWindowBase,
                Math.Max(0, Math.Min(1048576, mtpWindow)));
            mtpWindowLabels = new string[mtpWindowValues.Length];
            for (int i = 0; i < mtpWindowValues.Length; i++)
            {
                mtpWindowLabels[i] = MtpWindowLabel(mtpWindowValues[i]);
            }
            int context = info != null && info.Valid
                ? (int)Math.Min(int.MaxValue, info.ContextLength)
                : contextLength;
            mtpWindowDetails = DraftingAdvisor.MtpWindowOptionDetails(context,
                kvResident, kvResidentAuto);
            drafterDetails = DraftingAdvisor.DrafterOptionDetails(
                info != null && info.Valid && info.HasDflash2,
                info != null && info.Valid && info.HasMtp,
                info != null && info.Valid && info.HasDmtp && dmtpSupported,
                drafter);

            adaptValues = BuildIntValues(AdaptSwapBase,
                Math.Max(0, Math.Min(4096, adaptSwaps)));
            residentBudgetValues = BuildIntValues(ResidentBudgetBase,
                Math.Max(0, Math.Min(1024, residentBudgetGib)));
            pleInflightValues = BuildIntValues(PleInflightBase,
                Math.Max(1, Math.Min(4096, pleInflight)));
            conversationRamValues = BuildIntValues(ConversationRamBase,
                Math.Max(0, Math.Min(1048576, conversationCacheMib)));
            conversationDiskValues = BuildIntValues(ConversationDiskBase,
                Math.Max(0, Math.Min(1048576, conversationCacheDiskMib)));

            drafterIndex = Math.Max(0, IndexOf(drafterValues, drafter));
            draftExpertIndex = IndexOf(draftExpertValues,
                IsDraftExpertsChoice(draftExperts) ? draftExperts : defaultDraftExperts);
            mtpMaxTIndex = IndexOf(mtpMaxTValues, Math.Max(0, Math.Min(16, mtpMaxT)));
            mtpWindowIndex = IndexOf(mtpWindowValues,
                Math.Max(0, Math.Min(1048576, mtpWindow)));
            residentModeIndex = residentExperts ? 0 : 1;
            adaptIndex = IndexOf(adaptValues, Math.Max(0, Math.Min(4096, adaptSwaps)));
            residentBudgetIndex = IndexOf(residentBudgetValues,
                Math.Max(0, Math.Min(1024, residentBudgetGib)));
            pleIoIndex = string.Equals(PleIoValue, "ram", StringComparison.OrdinalIgnoreCase)
                ? 1 : 0;
            pleInflightIndex = IndexOf(pleInflightValues,
                Math.Max(1, Math.Min(4096, pleInflight)));
            conversationRamIndex = IndexOf(conversationRamValues,
                Math.Max(0, Math.Min(1048576, conversationCacheMib)));
            conversationDiskIndex = IndexOf(conversationDiskValues,
                Math.Max(0, Math.Min(1048576, conversationCacheDiskMib)));

            Text = UiLanguage.T("性能调优 · 高级", "Performance · advanced");
            ClientSize = new Size(470, 318);
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            BackColor = Color.FromArgb(12, 16, 22);
            ForeColor = Color.FromArgb(235, 239, 244);
            Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular,
                GraphicsUnit.Point);
            AutoScaleMode = AutoScaleMode.None;
            DoubleBuffered = true;

            var accent = new Panel();
            accent.Dock = DockStyle.Top;
            accent.Height = 3;
            accent.BackColor = Color.FromArgb(240, 166, 58);
            Controls.Add(accent);

            AddLabel(this, UiLanguage.T("性能调优 · 高级", "Performance · advanced"),
                18, 8, 360, 26, 14.5F, Color.FromArgb(246, 248, 251), true);
            AddLabel(this,
                UiLanguage.T("按分类调整高级参数；仅显示当前模型支持的项。",
                    "Advanced tuning by category; only flags this model supports."),
                20, 38, 430, 18, 7.2F, Color.FromArgb(126, 139, 153), false);

            // Guided presets live on the first tab so the "advanced" page also
            // exposes the adaptive 1/2/3 goals and CPU power tier, not just raw
            // switches. Selecting one fills every parameter via the parent.
            AddPage(UiLanguage.T("引导方案", "Guided"), BuildGuidedPage);

            if (supportsDrafterChoice || supportsDraftExperts ||
                supportsMtpMaxT || supportsMtpWindow)
            {
                AddPage(UiLanguage.T("投机解码", "Speculative"), BuildSpecPage);
            }
            if (supportsExpertCache)
            {
                AddPage(UiLanguage.T("专家缓存", "Experts"), BuildExpertPage);
            }
            if (EngineTuning.SupportsPoolWorkers(info, root))
            {
                AddPage("CPU", page =>
                {
                    poolWorkersInput = AddNumber(page, 0, 1,
                            UiLanguage.T("CPU 专家线程数", "CPU expert threads"),
                            UiLanguage.T("留空跟随引擎；最多 ", "Blank = default; max ") +
                                Math.Max(Environment.ProcessorCount, poolWorkers), poolWorkers);
                });
            }
            if (supportsPleIo)
            {
                AddPage(UiLanguage.T("表读取", "PLE"), BuildPlePage);
            }
            if (supportsConversationCache)
            {
                bool slotsSupported = EngineCapabilities.SupportsFlag(root, "conversation-cache-slots");
                bool minFreeSupported = EngineCapabilities.SupportsFlag(root, "conversation-cache-min-free-mib");
                AddPage(UiLanguage.T("会话缓存", "Sessions"),
                    page => BuildConversationPage(page, slotsSupported, minFreeSupported));
            }

            BuildTabs();

            var cancel = MakeButton(UiLanguage.T("取消", "Cancel"),
                286, 272, 76, 30, false);
            cancel.Click += delegate { DialogResult = DialogResult.Cancel; Close(); };
            Controls.Add(cancel);
            var save = MakeButton(UiLanguage.T("确定", "OK"),
                382, 272, 70, 30, true);
            save.Click += delegate
            {
                if (!ReadNumber(poolWorkersInput, 1, Math.Max(Environment.ProcessorCount, poolWorkers), true, ref PoolWorkersValue) ||
                    !ReadNumber(slotsInput, 0, int.MaxValue, true, ref ConversationSlotsValue) ||
                    !ReadNumber(minFreeInput, 0, int.MaxValue, true, ref ConversationMinFreeMibValue))
                    return;
                if (supportsDrafterChoice)
                {
                    DrafterValue = drafterValues[drafterIndex];
                }
                if (supportsDraftExperts)
                {
                    DraftExpertsValue = draftExpertValues[draftExpertIndex];
                }
                if (supportsMtpMaxT)
                {
                    MtpMaxTValue = mtpMaxTValues[mtpMaxTIndex];
                }
                if (supportsMtpWindow)
                {
                    MtpWindowValue = mtpWindowValues[mtpWindowIndex];
                }
                if (supportsExpertCache)
                {
                    ResidentExpertsValue = residentModeIndex == 0;
                    AdaptSwapsValue = adaptValues[adaptIndex];
                    ResidentBudgetGibValue = residentBudgetValues[residentBudgetIndex];
                }
                if (supportsPleIo)
                {
                    PleIoValue = pleIoIndex == 1 ? "ram" : "direct";
                    PleInflightValue = supportsPleInflight
                        ? pleInflightValues[pleInflightIndex]
                        : 0;
                }
                if (supportsConversationCache)
                {
                    ConversationCacheMibValue = conversationRamValues[conversationRamIndex];
                    ConversationCacheDiskMibValue =
                        conversationDiskValues[conversationDiskIndex];
                }
                DialogResult = DialogResult.OK;
                Close();
            };
            Controls.Add(save);
        }

        private void AddPage(string title, Action<Panel> build)
        {
            var page = new Panel();
            page.Location = new Point(18, 94);
            page.Size = new Size(434, 150);
            page.BackColor = Color.FromArgb(12, 16, 22);
            page.Visible = false;
            Controls.Add(page);
            build(page);
            pages.Add(page);
            tabTitles.Add(title);
        }

        private void BuildTabs()
        {
            if (pages.Count == 0)
            {
                return;
            }
            if (pages.Count == 1)
            {
                pages[0].Bounds = new Rectangle(18, 70, 434, 174);
                pages[0].Visible = true;
                return;
            }

            int gap = 6;
            int width = (434 - gap * (pages.Count - 1)) / pages.Count;
            for (int i = 0; i < pages.Count; i++)
            {
                int page = i;
                var tab = new FlatButton();
                tab.Text = tabTitles[i];
                tab.Location = new Point(18 + i * (width + gap), 62);
                tab.Size = new Size(width, 26);
                tab.Font = new Font("Microsoft YaHei UI", 7.8F,
                    FontStyle.Regular, GraphicsUnit.Point);
                tab.BorderColor = Color.FromArgb(44, 55, 68);
                tab.Cursor = Cursors.Hand;
                tab.Click += delegate { ShowPage(page); };
                Controls.Add(tab);
                tabs.Add(tab);
            }
            ShowPage(0);
        }

        private void ShowPage(int index)
        {
            if (index < 0 || index >= pages.Count)
            {
                return;
            }
            for (int i = 0; i < pages.Count; i++)
            {
                pages[i].Visible = i == index;
            }
            for (int i = 0; i < tabs.Count; i++)
            {
                bool selected = i == index;
                FlatButton tab = tabs[i];
                tab.NormalBack = selected
                    ? Color.FromArgb(240, 166, 58)
                    : Color.FromArgb(24, 31, 39);
                tab.HoverBack = selected
                    ? Color.FromArgb(247, 183, 89)
                    : Color.FromArgb(42, 53, 65);
                tab.PressedBack = selected
                    ? Color.FromArgb(219, 148, 46)
                    : Color.FromArgb(23, 30, 38);
                tab.ForeColor = selected
                    ? Color.FromArgb(27, 20, 9)
                    : Color.FromArgb(190, 200, 211);
                tab.Invalidate();
            }
        }

        private void BuildGuidedPage(Panel page)
        {
            string[] goals = EngineTuningForm.PresetLabels();
            string[] powers = EngineTuningForm.CpuPowerShortLabels();

            // Power: align with the machine's CURRENT Windows power plan, so
            // the dropdown reflects reality instead of a stale default. An
            // unknown plan falls back to the parent's value. The plan NAME is
            // surfaced in the wide subtitle, not the narrow dropdown, so the
            // dropdown text stays within its width budget.
            int power = PresetPower >= 0 ? PresetPower : 1;
            int activeTier = PowerPlan.ActiveTier();
            string powerPlanName = PowerPlan.ActiveName();
            if (activeTier >= 0) power = activeTier;

            AddLabel(page,
                UiLanguage.T("选好目标与功耗后点“确定”，自动填入全部参数并切换上下文。",
                    "Pick a goal and power tier, then OK to fill all parameters and switch context.")
                + (string.IsNullOrEmpty(powerPlanName) ? "" :
                    " · " + UiLanguage.T("当前电源模式", "current power plan") +
                    " " + powerPlanName),
                0, 2, 434, 18, 7.4F, Color.FromArgb(126, 139, 153), false);

            // Goal: show the currently aligned goal, or an explicit "current
            // settings" placeholder when nothing is aligned. PresetGoal stays
            // -1 until the user actually picks, so merely opening the dialog
            // never re-applies a preset on OK.
            string goalText = PresetGoal >= 0 && PresetGoal < goals.Length
                ? goals[PresetGoal]
                : UiLanguage.T("当前设置", "Current settings");
            AddRow(page, 0, 2, UiLanguage.T("优化目标", "Goal"),
                UiLanguage.T("性能 / 推理 / 均衡", "Speed / quality / balanced"),
                goals, PresetGoal, goalText, delegate(int index)
                {
                    PresetGoal = index;
                });

            AddRow(page, 1, 2, UiLanguage.T("CPU 功耗", "CPU power"),
                string.IsNullOrEmpty(powerPlanName)
                    ? UiLanguage.T("联动电源模式", "Switches power plan")
                    : UiLanguage.T("联动电源模式", "Switches power plan") +
                        " · " + UiLanguage.T("当前", "current") + " " + powerPlanName,
                powers, power, null, delegate(int index)
                {
                    PresetPower = index;
                });
        }

        private void BuildSpecPage(Panel page)
        {
            // A live tip strip on top of the rows: it names the single
            // highest-value change for the CURRENT selection, so the page
            // answers "what should I tweak?" instead of listing switches.
            Label tip = AddLabel(page, "", 0, 0, 434, 30, 7.2F,
                Color.FromArgb(214, 178, 120), false);
            int total = (supportsDrafterChoice ? 1 : 0) +
                (supportsDraftExperts ? 1 : 0) +
                (supportsMtpMaxT ? 1 : 0) +
                (supportsMtpWindow ? 1 : 0);
            int step = total >= 4 ? 28 : total >= 3 ? 34 : total == 2 ? 44 : 48;
            int firstRow = 34;
            int row = 0;
            if (supportsDrafterChoice)
            {
                AddRow(page, row, total, UiLanguage.T("草稿器", "Drafter"),
                    "", drafterLabels, drafterIndex, null, delegate(int index)
                    {
                        drafterIndex = index;
                        UpdateSpecRows(tip);
                    }, drafterDetails, firstRow, step, out drafterDetailLabel);
                row++;
            }
            if (supportsDraftExperts)
            {
                AddRow(page, row, total, UiLanguage.T("草稿专家", "Draft experts"),
                    "", draftExpertLabels, draftExpertIndex, null,
                    delegate(int index)
                    {
                        draftExpertIndex = index;
                        UpdateSpecRows(tip);
                    }, draftExpertDetails, firstRow, step,
                    out draftExpertDetailLabel);
                row++;
            }
            if (supportsMtpMaxT)
            {
                AddRow(page, row, total, UiLanguage.T("MTP 草稿上限", "MTP draft cap"),
                    "", mtpMaxTLabels, mtpMaxTIndex, null, delegate(int index)
                    {
                        mtpMaxTIndex = index;
                        UpdateSpecRows(tip);
                    }, mtpMaxTDetails, firstRow, step, out mtpMaxTDetailLabel);
                row++;
            }
            if (supportsMtpWindow)
            {
                AddRow(page, row, total,
                    UiLanguage.T("MTP 注意力窗口", "MTP attention window"),
                    "", mtpWindowLabels, mtpWindowIndex, null, delegate(int index)
                    {
                        mtpWindowIndex = index;
                        UpdateSpecRows(tip);
                    }, mtpWindowDetails, firstRow, step, out mtpWindowDetailLabel);
                row++;
            }
            UpdateSpecRows(tip);
        }

        // Refreshes every dynamic piece of the speculative decoding page:
        // the per-row guidance next to each dropdown, the per-option details
        // shown inside the popup, and the tip strip that names the best next
        // move for the current selection.
        private void UpdateSpecRows(Label tip)
        {
            if (tip == null || tip.IsDisposed) return;
            if (drafterDetailLabel != null && !drafterDetailLabel.IsDisposed)
            {
                drafterDetailLabel.Text = DraftingAdvisor.DrafterRowDetail(
                    drafterValues[Math.Max(0, Math.Min(drafterValues.Length - 1,
                        drafterIndex))]);
            }
            if (draftExpertDetailLabel != null && !draftExpertDetailLabel.IsDisposed)
            {
                draftExpertDetailLabel.Text = DraftingAdvisor.DraftExpertsDetail(
                    draftExpertValues[Math.Max(0, Math.Min(
                        draftExpertValues.Length - 1, draftExpertIndex))],
                    defaultDraftExperts);
            }
            if (mtpMaxTDetailLabel != null && !mtpMaxTDetailLabel.IsDisposed)
            {
                mtpMaxTDetailLabel.Text = DraftingAdvisor.MtpMaxTDetail(
                    mtpMaxTValues[Math.Max(0, Math.Min(
                        mtpMaxTValues.Length - 1, mtpMaxTIndex))], spec);
            }
            if (mtpWindowDetailLabel != null && !mtpWindowDetailLabel.IsDisposed)
            {
                mtpWindowDetailLabel.Text = DraftingAdvisor.MtpWindowDetail(
                    mtpWindowValues[Math.Max(0, Math.Min(
                        mtpWindowValues.Length - 1, mtpWindowIndex))],
                    ContextTokens(), kvResident, kvResidentAuto,
                    CurrentDrafter() == "dflash2");
            }
            string advice = DraftingAdvisor.SpecTip(CurrentDrafter(),
                mtpMaxTValues[Math.Max(0, Math.Min(
                    mtpMaxTValues.Length - 1, mtpMaxTIndex))],
                mtpWindowValues[Math.Max(0, Math.Min(
                    mtpWindowValues.Length - 1, mtpWindowIndex))],
                spec, kvResident, kvResidentAuto, ContextTokens());
            tip.Text = string.IsNullOrEmpty(advice)
                ? UiLanguage.T("当前组合已是合理起点；下拉里有逐项说明",
                    "Current combination is a sensible start; each dropdown lists its options.")
                : advice;
        }

        private int ContextTokens()
        {
            return info != null && info.Valid
                ? (int)Math.Min(int.MaxValue, info.ContextLength) : 0;
        }

        private string CurrentDrafter()
        {
            return drafterValues == null || drafterValues.Length == 0 ? ""
                : drafterValues[Math.Max(0, Math.Min(
                    drafterValues.Length - 1, drafterIndex))];
        }

        private void BuildExpertPage(Panel page)
        {
            int total = 3;
            residentModeIndex = ResidentExpertsValue ? 0 : 1;
            AddRow(page, 0, total,
                UiLanguage.T("专家缓存", "Expert cache"),
                UiLanguage.T("常驻内存换入更快；文件映射更省内存",
                    "Resident RAM swaps faster; mapping saves memory"),
                new[]
                {
                    UiLanguage.T("常驻内存", "Resident RAM"),
                    UiLanguage.T("文件映射", "File mapping")
                }, residentModeIndex, delegate(int index)
                {
                    residentModeIndex = index;
                    UpdateExpertRows();
                });
            adaptSelect = AddRow(page, 1, total,
                UiLanguage.T("换入批量", "Swap batch"),
                UiLanguage.T("0 = 关闭；默认 96", "0 = off; default 96"),
                AdaptSwapLabels(adaptValues), adaptIndex, delegate(int index)
                {
                    adaptIndex = index;
                });
            residentBudgetSelect = AddRow(page, 2, total,
                UiLanguage.T("常驻上限", "Resident cap"),
                UiLanguage.T("0=自动；过高会启动失败",
                    "0=auto; too high is refused"),
                ResidentBudgetLabels(residentBudgetValues), residentBudgetIndex,
                delegate(int index)
                {
                    residentBudgetIndex = index;
                });
            UpdateExpertRows();
        }

        private void UpdateExpertRows()
        {
            bool resident = residentModeIndex == 0;
            if (adaptSelect != null)
            {
                adaptSelect.Enabled = resident;
            }
            if (residentBudgetSelect != null)
            {
                residentBudgetSelect.Enabled = resident;
            }
        }

        private void BuildPlePage(Panel page)
        {
            int total = supportsPleInflight ? 2 : 1;
            AddRow(page, 0, total, UiLanguage.T("表读取方式", "Table reads"),
                UiLanguage.T("direct 直接读盘；ram 锁定到内存",
                    "direct reads SSD; ram locks the table"),
                new[]
                {
                    UiLanguage.T("直接读盘", "Direct SSD"),
                    UiLanguage.T("锁定内存", "Lock in RAM")
                }, pleIoIndex, delegate(int index)
                {
                    pleIoIndex = index;
                    UpdatePleRows();
                });
            if (supportsPleInflight)
            {
                pleInflightSelect = AddRow(page, 1, total,
                    UiLanguage.T("并行读取", "Parallel reads"),
                    UiLanguage.T("direct 时有效；默认 256",
                        "Direct only; default 256"),
                    PleInflightLabels(pleInflightValues), pleInflightIndex,
                    delegate(int index)
                    {
                        pleInflightIndex = index;
                    });
            }
            UpdatePleRows();
        }

        private void UpdatePleRows()
        {
            if (pleInflightSelect != null)
            {
                pleInflightSelect.Enabled = pleIoIndex == 0;
            }
        }

        private void BuildConversationPage(Panel page, bool slotsSupported, bool minFreeSupported)
        {
            int total = 2 + (slotsSupported ? 1 : 0) + (minFreeSupported ? 1 : 0);
            AddRow(page, 0, total, UiLanguage.T("内存缓存", "RAM cache"),
                UiLanguage.T("0 = 关闭；运行中切回先前会话更快",
                    "0 = off; faster when switching back while running"),
                ConversationRamLabels(conversationRamValues), conversationRamIndex,
                delegate(int index)
                {
                    conversationRamIndex = index;
                });
            AddRow(page, 1, total, UiLanguage.T("磁盘缓存", "Disk cache"),
                UiLanguage.T("0 = 关闭；符合条件的会话可跨重启恢复",
                    "0 = off; eligible conversations survive restarts"),
                ConversationDiskLabels(conversationDiskValues), conversationDiskIndex,
                delegate(int index)
                {
                    conversationDiskIndex = index;
                });
            if (slotsSupported)
                slotsInput = AddNumber(page, 2, total,
                    UiLanguage.T("最多保留会话数", "Max parked sessions"),
                    UiLanguage.T("留空跟随引擎；0 = 无额外保留", "Blank = engine default; 0 = no extra slots"), ConversationSlotsValue);
            if (minFreeSupported)
                minFreeInput = AddNumber(page, slotsSupported ? 3 : 2, total,
                    UiLanguage.T("最低可用内存 (MiB)", "Free RAM floor (MiB)"),
                    UiLanguage.T("低于此值不缓存；留空跟随引擎", "Below this, skip parking; blank = default"), ConversationMinFreeMibValue);
        }

        private SetupInput AddNumber(Panel page, int index, int count, string title, string detail, int value)
        {
            int top = RowTop(index, count);
            AddLabel(page, title, 0, top, 148, 18, 8.8F, Color.FromArgb(226, 233, 241), true);
            var input = new SetupInput
            {
                Location = new Point(150, top - 2),
                Size = new Size(154, 28),
                Text = value < 0 ? "" : value.ToString(System.Globalization.CultureInfo.InvariantCulture),
                AccessibleName = title
            };
            page.Controls.Add(input);
            AddLabel(page, detail, 312, top - 2, 122, 30, 6.8F, Color.FromArgb(126, 139, 153), false);
            return input;
        }

        private bool ReadNumber(SetupInput input, int min, int max, bool optional, ref int value)
        {
            if (input == null) return true;
            string text = input.Text.Trim();
            if (optional && text.Length == 0)
            {
                value = -1;
                return true;
            }
            int number;
            if (int.TryParse(text, out number) && number >= min && number <= max)
            {
                value = number;
                return true;
            }
            ShowPage(pages.IndexOf((Panel)input.Parent));
            input.Focus();
            MessageBox.Show(this, input.AccessibleName + " · " + min + "–" + max,
                UiLanguage.T("请输入有效整数", "Enter a valid integer"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }

        private static int RowTop(int index, int count)
        {
            int step = count >= 4 ? 36 : 48;
            return Math.Max(2, (150 - count * step) / 2) + index * step;
        }

        private SetupSelect AddRow(Panel page, int index, int count, string title,
            string detail, string[] labels, int selected, Action<int> changed)
        {
            return AddRow(page, index, count, title, detail, labels, selected,
                null, changed);
        }

        private SetupSelect AddRow(Panel page, int index, int count, string title,
            string detail, string[] labels, int selected, string displayText,
            Action<int> changed)
        {
            Label detailLabel;
            return AddRow(page, index, count, title, detail, labels, selected,
                displayText, changed, null, 0, 0, out detailLabel);
        }

        // Full row builder. The extra parameters power the speculative
        // decoding page: a caller-supplied top offset and row pitch (the tip
        // strip occupies the top of the page), a detail label captured for
        // later refresh, and per-option popup explanations.
        private SetupSelect AddRow(Panel page, int index, int count, string title,
            string detail, string[] labels, int selected, string displayText,
            Action<int> changed, string[] optionDetails, int topOverride,
            int stepOverride, out Label detailLabel)
        {
            int top = topOverride > 0
                ? topOverride + index * stepOverride
                : RowTop(index, count);
            AddLabel(page, title, 0, top, 148, 18, 8.8F,
                Color.FromArgb(226, 233, 241), true);
            var select = new SetupSelect();
            select.Location = new Point(150, top - 2);
            select.Size = new Size(154, 28);
            select.Font = new Font("Microsoft YaHei UI", 8.2F, FontStyle.Regular,
                GraphicsUnit.Point);
            // displayText lets the caller show an aligned label (e.g. the
            // current power plan name) that is not one of the dropdown items.
            select.Text = string.IsNullOrEmpty(displayText)
                ? labels[Math.Max(0, Math.Min(labels.Length - 1, selected))]
                : displayText;
            select.MouseUp += delegate(object sender, MouseEventArgs args)
            {
                if (args.Button != MouseButtons.Left || !select.Enabled)
                {
                    return;
                }
                ShowChoice(select, labels, selected, delegate(int choice)
                {
                    selected = choice;
                    select.Text = labels[choice];
                    changed(choice);
                }, optionDetails);
            };
            page.Controls.Add(select);
            detailLabel = AddLabel(page, detail, 312, top - 2, 122, 28, 6.7F,
                Color.FromArgb(106, 119, 133), false);
            return select;
        }

        private void ShowChoice(SetupSelect anchor, string[] labels, int selected,
            Action<int> chosen, string[] optionDetails)
        {
            if (activePopup != null && !activePopup.IsDisposed)
            {
                activePopup.Close();
                activePopup = null;
                return;
            }
            var details = new string[labels.Length];
            for (int i = 0; i < details.Length; i++)
            {
                details[i] = optionDetails != null &&
                    i < optionDetails.Length ? optionDetails[i] : "";
            }
            var popup = new OptionPopup(anchor, labels, details, selected, chosen);
            popup.FormClosed += delegate
            {
                if (activePopup == popup)
                {
                    activePopup = null;
                }
            };
            activePopup = popup;
            popup.Show(this);
        }

        private string DraftExpertsLabel(int value)
        {
            if (value == defaultDraftExperts)
            {
                return UiLanguage.T("默认 ", "Default ") + value;
            }
            if (value == 0)
            {
                string arch = (info == null ? "" : info.Architecture ?? "")
                    .Trim().ToLowerInvariant();
                return arch == "ernie55"
                    ? UiLanguage.T("CPU 模式（0）", "CPU only (0)")
                    : UiLanguage.T("全部（0）", "All (0)");
            }
            return value.ToString();
        }

        private static string[] AdaptSwapLabels(int[] values)
        {
            var labels = new string[values.Length];
            for (int i = 0; i < values.Length; i++)
            {
                labels[i] = values[i] == 0
                    ? UiLanguage.T("0（关闭）", "0 (off)")
                    : values[i].ToString();
            }
            return labels;
        }

        private static string[] ResidentBudgetLabels(int[] values)
        {
            var labels = new string[values.Length];
            for (int i = 0; i < values.Length; i++)
            {
                labels[i] = values[i] == 0
                    ? UiLanguage.T("自动", "Auto")
                    : values[i] + " GiB";
            }
            return labels;
        }

        private static string[] PleInflightLabels(int[] values)
        {
            var labels = new string[values.Length];
            for (int i = 0; i < values.Length; i++)
            {
                labels[i] = values[i].ToString();
            }
            return labels;
        }

        private static string[] ConversationRamLabels(int[] values)
        {
            var labels = new string[values.Length];
            for (int i = 0; i < values.Length; i++)
            {
                labels[i] = MemoryLabel(values[i]);
            }
            return labels;
        }

        private static string[] ConversationDiskLabels(int[] values)
        {
            var labels = new string[values.Length];
            for (int i = 0; i < values.Length; i++)
            {
                labels[i] = MemoryLabel(values[i]);
            }
            return labels;
        }

        private static string MemoryLabel(int mib)
        {
            if (mib <= 0)
            {
                return UiLanguage.T("关闭", "Off");
            }
            if (mib >= 1024 && mib % 1024 == 0)
            {
                return (mib / 1024) + " GiB";
            }
            return mib + " MiB";
        }

        private static string MtpWindowLabel(int value)
        {
            if (value <= 0) return UiLanguage.T("全部", "All");
            if (value >= 1048576) return "1M";
            return (value / 1024) + "K";
        }

        private static int[] BuildIntValues(int[] baseline, int current)
        {
            var values = new List<int>();
            for (int i = 0; i < baseline.Length; i++)
            {
                AddInt(values, baseline[i]);
            }
            AddInt(values, current);
            values.Sort();
            return values.ToArray();
        }

        private static bool IsDraftExpertsChoice(int value)
        {
            return EngineTuning.IsDraftExpertsChoice(value);
        }

        private static int IndexOf(string[] values, string value)
        {
            if (values == null) return 0;
            for (int i = 0; i < values.Length; i++)
            {
                if (string.Equals(values[i], value ?? "",
                        StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
            return 0;
        }

        private static int IndexOf(int[] values, int value)
        {
            if (values == null) return 0;
            for (int i = 0; i < values.Length; i++)
            {
                if (values[i] == value) return i;
            }
            return 0;
        }

        private static void AddInt(List<int> values, int value)
        {
            if (!values.Contains(value)) values.Add(value);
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

        private FlatButton MakeButton(string text, int x, int y, int w, int h,
            bool accent)
        {
            var button = new FlatButton();
            button.Text = text;
            button.Location = new Point(x, y);
            button.Size = new Size(w, h);
            button.Font = new Font("Microsoft YaHei UI", 8.1F,
                accent ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Point);
            button.NormalBack = accent
                ? Color.FromArgb(240, 166, 58)
                : Color.FromArgb(29, 37, 46);
            button.HoverBack = accent
                ? Color.FromArgb(247, 183, 89)
                : Color.FromArgb(42, 53, 65);
            button.PressedBack = accent
                ? Color.FromArgb(219, 148, 46)
                : Color.FromArgb(23, 30, 38);
            button.BorderColor = accent
                ? Color.Transparent
                : Color.FromArgb(44, 55, 68);
            button.ForeColor = accent
                ? Color.FromArgb(27, 20, 9)
                : Color.FromArgb(190, 200, 211);
            button.BackColor = Color.Transparent;
            button.Cursor = Cursors.Hand;
            return button;
        }
    }
}
