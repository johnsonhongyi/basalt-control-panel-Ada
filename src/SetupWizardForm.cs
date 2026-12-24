using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace BasaltLauncher
{
    internal sealed class SetupWizardForm : ScaledForm
    {
        internal static readonly string[] ContextLabels =
            { "128K", "192K", "256K", "384K", "512K", "768K", "1M" };
        internal static readonly string[] ContextConfigs =
        {
            "basalt_config_128k.json",
            "basalt_config_192k.json",
            "basalt_config_256k.json",
            "basalt_config_384k.json",
            "basalt_config.json",
            "basalt_config_768k.json",
            "basalt_config_1m.json"
        };
        internal static readonly long[] ContextTokens =
            { 131072, 196608, 262144, 393216, 524288, 786432, 1048576 };
        internal const int DefaultContextIndex = 4;

        internal static long ContextTokensForConfig(string config)
        {
            if (string.IsNullOrWhiteSpace(config)) return 0;
            for (int i = 0; i < ContextConfigs.Length; i++)
            {
                if (string.Equals(ContextConfigs[i], config, StringComparison.OrdinalIgnoreCase))
                {
                    return ContextTokens[i];
                }
            }
            return 0;
        }

        private readonly string launcherDir;
        private readonly SetupInput rootBox;
        private readonly Label exeStatus;
        private readonly Label serveStatus;
        private readonly Label venvStatus;
        private readonly Label configStatus;
        private readonly SetupSelect modelSelect;
        private readonly Label modelStatus;
        private readonly Label progressLabel;
        private readonly Label progressDetailLabel;
        private readonly SetupProgressBar progressBar;
        private readonly FlatButton inlinePauseButton;
        private readonly FlatButton inlineCancelButton;
        private readonly SetupProgressPanel progressPanel;
        private FlatButton checkButton;
        private SetupOperation setupOperation;
        private bool installPaused;
        private bool installCanceled;
        private int pausedInstallKind;
        private string pausedTarget;
        private Label envNoteLabel;
        private Label envDownloadLink;
        private readonly FlatButton installButton;
        private readonly FlatButton finishButton;
        private readonly FlatButton browseButton;
        private readonly FlatButton rescanButton;
        private readonly FlatButton openRootButton;
        private readonly FlatButton langButton;
        private readonly FlatButton tuningButton;
        private readonly FlatButton downloadButton;
        private readonly System.Windows.Forms.Timer resultTimer;
        private List<SetupModelEntry> models = new List<SetupModelEntry>();
        private SetupModelEntry selectedModel;
        private string preferredModel;
        private string preferredAlias;
        private int selectedContext;
        private bool installing;
        private bool committingEngine;
        private bool resolvingRootFolder;
        private LocalBasaltPackage localPackage;
        private bool installCompleted;
        private SetupProgressTracker tracker;
        private InstallFailure lastInstallFailure;
        private string lastInstallOperationId = "";
        private string lastFailureHeader = "";
        private int lastInstallStep = 1;
        private int currentEnginePercent;
        private string installTarget = "";
        public bool TuningChanged { get; private set; }
        private OptionPopup modelMenu;

        public string SelectedRoot { get; private set; }
        public string SelectedModelPath { get; private set; }
        public string SelectedModelAlias { get; private set; }
        public int SelectedContextIndex { get; private set; }
        public bool HasModel { get; private set; }
        public int GeneratedConfigCount { get; private set; }

        public SetupWizardForm(string initialRoot, int initialContext, string initialModel = null,
            string initialAlias = null)
        {
            launcherDir = LauncherStorage.LauncherDirectory;
            DownloadMirrors.UseAutomatic();
            SelectedRoot = initialRoot;
            preferredModel = initialModel;
            preferredAlias = initialAlias;
            SelectedContextIndex = initialContext;

            Text = "配置 Basalt";
            ClientSize = new Size(760, 470);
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

            AddLabel(this, "配置 Basalt", 28, 14, 420, 38, 20F,
                Color.FromArgb(246, 248, 251), true);
            AddLabel(this, "BASALT CONTROL PANEL", 430, 22, 180, 18,
                7.0F, Color.FromArgb(94, 107, 121), true).TextAlign = ContentAlignment.MiddleRight;

            langButton = MakeLanguageButton("中文", 650, 17, 64);
            langButton.Click += delegate { SetLanguage(!UiLanguage.English); };
            Controls.Add(langButton);

            var envCard = new CardPanel();
            envCard.Location = new Point(28, 62);
            envCard.Size = new Size(704, 184);
            envCard.BackColor = Color.FromArgb(19, 25, 33);
            envCard.BorderColor = Color.FromArgb(40, 51, 63);
            envCard.Radius = 16;
            Controls.Add(envCard);

            AddStep(envCard, "1", 22, 14);
            AddLabel(envCard, "运行环境", 56, 12, 240, 28, 11.5F,
                Color.FromArgb(239, 243, 247), true);
            var envHelpLink = AddLabel(envCard, "手动配置说明  ›", 520, 15, 156, 22,
                7.4F, Color.FromArgb(201, 161, 96), false);
            envHelpLink.Cursor = Cursors.Hand;
            envHelpLink.Click += delegate { ShowManualSetupHelp(); };
            AddLabel(envCard, "先选一个固定目录，放入官方 ZIP 或解压后的目录；也可以直接在线配置。", 56, 40, 620, 18,
                7.7F, Color.FromArgb(126, 139, 153), false);

            rootBox = new SetupInput();
            rootBox.Location = new Point(56, 66);
            rootBox.Size = new Size(498, 30);
            rootBox.Font = new Font("Microsoft YaHei UI", 8.8F, FontStyle.Regular, GraphicsUnit.Point);
            rootBox.Text = initialRoot ?? "";
            envCard.Controls.Add(rootBox);

            browseButton = MakeButton("选择目录…", 566, 66, 112, 30, false);
            browseButton.Click += delegate { BrowseRoot(); };
            envCard.Controls.Add(browseButton);

            exeStatus = AddStatus(envCard, "bin\\basalt.exe", 56, 100, 148);
            serveStatus = AddStatus(envCard, "serve", 212, 100, 92);
            venvStatus = AddStatus(envCard, ".venv", 312, 100, 110);
            configStatus = AddStatus(envCard, "配置文件", 430, 100, 224);

            installButton = MakeButton("立即在线配置", 56, 128, 154, 30, true);
            installButton.Click += async delegate { await InstallEnvironmentAsync(); };
            envCard.Controls.Add(installButton);

            var checkButtonLocal = MakeButton("重新检查", 220, 128, 96, 30, false);
            checkButton = checkButtonLocal;
            checkButton.Click += delegate { RefreshEnvironment(true); };
            envCard.Controls.Add(checkButton);

            openRootButton = MakeButton("打开目录", 326, 128, 92, 30, false);
            openRootButton.Click += delegate { OpenFolder(rootBox.Text.Trim()); };
            envCard.Controls.Add(openRootButton);

            progressLabel = AddLabel(envCard, "", 56, 123, 464, 18,
                7.5F, Color.FromArgb(198, 209, 222), false);
            progressLabel.TextAlign = ContentAlignment.MiddleLeft;
            progressLabel.AutoEllipsis = true;
            progressLabel.Visible = false;

            progressDetailLabel = AddLabel(envCard, "", 56, 142, 464, 16,
                7.1F, Color.FromArgb(126, 139, 153), false);
            progressDetailLabel.AutoEllipsis = true;
            progressDetailLabel.Visible = false;

            progressBar = new SetupProgressBar();
            progressBar.Location = new Point(56, 159);
            progressBar.Size = new Size(464, 6);
            progressBar.Visible = false;
            envCard.Controls.Add(progressBar);

            inlinePauseButton = MakeButton("暂停", 536, 122, 64, 26, false);
            inlinePauseButton.Font = new Font("Microsoft YaHei UI", 7.4F,
                FontStyle.Regular, GraphicsUnit.Point);
            inlinePauseButton.Visible = false;
            inlinePauseButton.Click += async delegate
            {
                if (installPaused)
                {
                    await ResumeInstallAsync();
                }
                else
                {
                    PauseInstall();
                }
            };
            envCard.Controls.Add(inlinePauseButton);

            inlineCancelButton = MakeButton("取消", 608, 122, 64, 26, false);
            inlineCancelButton.Font = new Font("Microsoft YaHei UI", 7.4F,
                FontStyle.Regular, GraphicsUnit.Point);
            inlineCancelButton.Visible = false;
            inlineCancelButton.Click += delegate { CancelInstall(); };
            envCard.Controls.Add(inlineCancelButton);

            progressPanel = new SetupProgressPanel();
            // Kept as a state helper for the old failure copy, but deliberately
            // not added to the form: progress is now inline in the environment
            // card instead of a floating window.

            progressLabel.Cursor = Cursors.Hand;
            progressLabel.Click += delegate
            {
                if (lastInstallFailure != null)
                {
                    OpenLog();
                }
            };

            resultTimer = new System.Windows.Forms.Timer();
            resultTimer.Interval = 3200;
            resultTimer.Tick += delegate
            {
                resultTimer.Stop();
                if (!installing) HideProgressPanel();
            };

            envNoteLabel = AddLabel(envCard, "修复环境会保留模型和模型配置。", 56, 166, 236, 18,
                7.1F, Color.FromArgb(96, 109, 123), false);
            envDownloadLink = AddLabel(envCard, "Ada 下载：github.com/KurrynDev13/Basalt-Ada/releases  ›",
                300, 166, 360, 18, 7.1F, Color.FromArgb(201, 161, 96), false);
            envDownloadLink.Cursor = Cursors.Hand;
            envDownloadLink.Click += delegate { OpenExternal("https://github.com/KurrynDev13/Basalt-Ada/releases"); };

            var modelCard = new CardPanel();
            modelCard.Location = new Point(28, 256);
            modelCard.Size = new Size(704, 156);
            modelCard.BackColor = Color.FromArgb(19, 25, 33);
            modelCard.BorderColor = Color.FromArgb(40, 51, 63);
            modelCard.Radius = 16;
            Controls.Add(modelCard);

            AddStep(modelCard, "2", 22, 14);
            AddLabel(modelCard, "模型", 56, 12, 240, 28, 11.5F,
                Color.FromArgb(239, 243, 247), true);
            AddLabel(modelCard, "支持 Basalt 模型；可下载 Qwen4-35B-A3B-NVFP4 / MXFP8 等文件，放入 models 文件夹。", 56, 40, 640, 18,
                7.7F, Color.FromArgb(126, 139, 153), false);

            modelSelect = new SetupSelect();
            modelSelect.Location = new Point(56, 66);
            modelSelect.Size = new Size(498, 30);
            modelSelect.Font = new Font("Microsoft YaHei UI", 8.4F, FontStyle.Regular, GraphicsUnit.Point);
            modelSelect.Text = "正在扫描模型…";
            modelSelect.Click += delegate { ShowModelMenu(); };
            modelCard.Controls.Add(modelSelect);

            rescanButton = MakeButton("重新扫描", 566, 65, 112, 30, false);
            rescanButton.Click += delegate { RefreshModelChoices(); };
            modelCard.Controls.Add(rescanButton);

            modelStatus = AddLabel(modelCard, "", 56, 96, 640, 28,
                7.4F, Color.FromArgb(126, 139, 153), false);

            downloadButton = MakeButton("模型库", 56, 126, 128, 26, false);
            downloadButton.Font = new Font("Microsoft YaHei UI", 7.6F, FontStyle.Regular, GraphicsUnit.Point);
            downloadButton.Click += delegate { ShowModelLibrary(); };
            modelCard.Controls.Add(downloadButton);

            AddLabel(modelCard, "推荐模型下载：", 272, 128, 80, 22,
                7.5F, Color.FromArgb(126, 139, 153), false);

            var downloadLink = AddLabel(modelCard, "Hugging Face  ›", 360, 128, 86, 22,
                7.5F, Color.FromArgb(201, 161, 96), false);
            downloadLink.Cursor = Cursors.Hand;
            downloadLink.Click += delegate { OpenExternal("https://huggingface.co/jesdga/Qwen4-35B-A3B-Basalt"); };

            var modelScopeLink = AddLabel(modelCard, "ModelScope  ›", 454, 128, 80, 22,
                7.5F, Color.FromArgb(201, 161, 96), false);
            modelScopeLink.Cursor = Cursors.Hand;
            modelScopeLink.Click += delegate { OpenExternal("https://www.modelscope.cn/models"); };

            tuningButton = MakeButton("性能调优", 540, 124, 140, 28, false);
            tuningButton.Font = new Font("Microsoft YaHei UI", 7.6F, FontStyle.Regular, GraphicsUnit.Point);
            tuningButton.Click += delegate { ShowEngineTuning(); };
            modelCard.Controls.Add(tuningButton);

            int requestedContext = (initialContext >= 0 && initialContext < ContextLabels.Length)
                ? initialContext : DefaultContextIndex;
            selectedContext = requestedContext;

            var log = MakeButton("运行日志", 28, 424, 112, 30, false);
            log.Icon = FlatIcon.Document;
            log.Click += delegate { OpenLog(); };
            Controls.Add(log);

            var cancel = MakeButton("取消", 482, 424, 80, 30, false);
            cancel.Click += delegate
            {
                DialogResult = DialogResult.Cancel;
                Close();
            };
            Controls.Add(cancel);

            finishButton = MakeButton("保存配置", 574, 423, 158, 32, true);
            finishButton.Click += delegate
            {
                try { FinishSetup(); }
                catch (Exception ex) { MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            };
            Controls.Add(finishButton);

            rootBox.TextChanged += delegate { RefreshEnvironment(); RefreshModelChoices(); };
            FormClosing += delegate(object sender, FormClosingEventArgs e) { if (installing) { e.Cancel = true; } };

            RefreshEnvironment();
            RefreshModelChoices();
            SyncButtonBackgrounds(this);
            UiLanguage.Apply(this);
            UpdateLanguageButton();
            Shown += delegate
            {
                RefreshEnvironment();
                Activate();
                BringToFront();
                if (rootBox != null)
                {
                    rootBox.SelectionStart = rootBox.Text.Length;
                    rootBox.SelectionLength = 0;
                }
                BeginInvoke(new Action(delegate
                {
                    Activate();
                    BringToFront();
                }));
            };
        }

        internal static bool HasUsableModel(string root)
        {
            return ScanModels(root).Count > 0;
        }

        internal static string FindModelsFolder(string root, bool create)
        {
            try
            {
                string folder = Path.Combine(root, "models");
                if (Directory.Exists(folder))
                {
                    return folder;
                }
                string upper = Path.Combine(root, "Models");
                if (Directory.Exists(upper))
                {
                    return upper;
                }
                if (create)
                {
                    Directory.CreateDirectory(folder);
                    return folder;
                }
                return folder;
            }
            catch
            {
                return Path.Combine(root, "models");
            }
        }

        internal static List<SetupModelEntry> ScanModels(string root)
        {
            var result = new List<SetupModelEntry>();
            try
            {
                string folder = FindModelsFolder(root, false);
                if (!Directory.Exists(folder))
                {
                    return result;
                }
                var aliases = ReadModelAliases(root);
                var files = new List<KeyValuePair<string, long>>();
                foreach (string path in Directory.GetFiles(folder, "*.basalt", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        string full = Path.GetFullPath(path);
                        if (!BasaltModelValidator.IsUsable(full))
                        {
                            continue;
                        }
                        files.Add(new KeyValuePair<string, long>(full,
                            new FileInfo(full).Length));
                    }
                    catch
                    {
                    }
                }
                files.Sort(delegate(KeyValuePair<string, long> a, KeyValuePair<string, long> b)
                {
                    return string.Compare(Path.GetFileName(a.Key), Path.GetFileName(b.Key),
                        StringComparison.OrdinalIgnoreCase);
                });
                foreach (var file in files)
                {
                    List<string> names;
                    if (!aliases.TryGetValue(file.Key, out names) || names.Count == 0)
                    {
                        names = new List<string>
                        {
                            Path.GetFileNameWithoutExtension(file.Key)
                        };
                    }
                    foreach (string alias in names)
                    {
                        result.Add(new SetupModelEntry(file.Key, alias, file.Value));
                    }
                }
            }
            catch
            {
            }
            result.Sort(delegate(SetupModelEntry a, SetupModelEntry b)
            {
                int byName = string.Compare(a.Alias, b.Alias, StringComparison.OrdinalIgnoreCase);
                if (byName != 0) return byName;
                return string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
            });
            return result;
        }

        /// <summary>
        /// Reads the aliases each model file already uses in the context
        /// presets. A file referenced under two aliases is two selectable
        /// identities, each with its own conversation cache and tuning.
        /// </summary>
        internal static Dictionary<string, List<string>> ReadModelAliases(string root)
        {
            var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(root)) return result;
            foreach (string name in ContextConfigs)
            {
                string path = Path.Combine(root, name);
                if (!File.Exists(path)) continue;
                try
                {
                    var doc = LauncherConfig.Read(path);
                    foreach (object item in (IList)doc["models"])
                    {
                        var entry = item as Dictionary<string, object>;
                        if (entry == null) continue;
                        object model;
                        if (!entry.TryGetValue("model", out model)) continue;
                        string full = ModelIdentity.FullPath(root, Convert.ToString(model));
                        if (string.IsNullOrWhiteSpace(full)) continue;
                        string alias = ModelIdentity.AliasOf(entry, root);
                        if (string.IsNullOrWhiteSpace(alias)) continue;
                        List<string> list;
                        if (!result.TryGetValue(full, out list))
                        {
                            list = new List<string>();
                            result[full] = list;
                        }
                        if (list.FindIndex(x => string.Equals(x, alias,
                                StringComparison.OrdinalIgnoreCase)) < 0)
                        {
                            list.Add(alias);
                        }
                    }
                }
                catch
                {
                }
            }
            return result;
        }

        internal static bool HasAliasForModel(string root, string modelPath, string alias)
        {
            if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(modelPath) ||
                string.IsNullOrWhiteSpace(alias))
            {
                return false;
            }
            string target = ModelIdentity.FullPath(root, modelPath);
            var aliases = ReadModelAliases(root);
            List<string> list;
            if (!aliases.TryGetValue(target, out list)) return false;
            return list.Exists(x => string.Equals(x, alias.Trim(),
                StringComparison.OrdinalIgnoreCase));
        }

        internal static string FindAliasForModel(string root, string modelPath)
        {
            if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(modelPath))
            {
                return "";
            }
            string target = ModelIdentity.FullPath(root, modelPath);
            var aliases = ReadModelAliases(root);
            List<string> list;
            if (aliases.TryGetValue(target, out list) && list.Count > 0)
            {
                return list[0];
            }
            return Path.GetFileNameWithoutExtension(modelPath);
        }

        private int environmentGeneration;
        private const int RuntimeStatusRecheckSeconds = 300;
        private static string runtimeStatusCacheRoot;
        private static RuntimeEnvironmentStatus runtimeStatusCache;
        private static DateTime runtimeStatusCacheUtc;

        private static bool TryGetRuntimeStatusCache(string root,
            out RuntimeEnvironmentStatus status, out int ageSeconds)
        {
            status = null;
            ageSeconds = 0;
            if (string.IsNullOrWhiteSpace(root) || runtimeStatusCache == null ||
                string.IsNullOrWhiteSpace(runtimeStatusCacheRoot))
            {
                return false;
            }
            bool same;
            try
            {
                same = string.Equals(
                    Path.GetFullPath(root).TrimEnd('\\'),
                    Path.GetFullPath(runtimeStatusCacheRoot).TrimEnd('\\'),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                same = string.Equals(root.Trim(), runtimeStatusCacheRoot.Trim(),
                    StringComparison.OrdinalIgnoreCase);
            }
            if (!same) return false;
            status = runtimeStatusCache;
            ageSeconds = Math.Max(0, (int)(DateTime.UtcNow - runtimeStatusCacheUtc).TotalSeconds);
            return true;
        }

        private static void StoreRuntimeStatusCache(string root, RuntimeEnvironmentStatus status)
        {
            if (string.IsNullOrWhiteSpace(root) || status == null) return;
            runtimeStatusCacheRoot = root.Trim();
            runtimeStatusCache = status;
            runtimeStatusCacheUtc = DateTime.UtcNow;
        }

        private static void InvalidateRuntimeStatusCache()
        {
            runtimeStatusCacheRoot = null;
            runtimeStatusCache = null;
            runtimeStatusCacheUtc = default(DateTime);
        }

        private async void CheckEnvironmentAsync(string root, int generation, bool silent)
        {
            await Task.Delay(silent ? 120 : 350);
            if (IsDisposed || Disposing || installing || installPaused || generation != environmentGeneration) return;
            var status = await Task.Run(() => RuntimeEnvironment.Inspect(root, root, true));
            if (IsDisposed || Disposing || installing || installPaused || generation != environmentGeneration) return;
            if (!IsBasaltRoot(root) || !File.Exists(RuntimeEnvironment.Python(root)))
            {
                RefreshEnvironment();
                return;
            }
            StoreRuntimeStatusCache(root, status);
            ApplyEnvironmentStatus(status, true);
        }

        private void ApplyEnvironmentStatus(RuntimeEnvironmentStatus status, bool fresh)
        {
            if (status == null) return;
            bool ok = status.PythonCompatible && status.CudaReady && status.EngineReady;
            SetStatus(venvStatus, ok, ok ? "Python " + status.PythonVersion :
                UiLanguage.T("环境需要修复", "Repair needed"), true);
            finishButton.Enabled = ok && fresh;
            if (!ok)
            {
                envNoteLabel.Text = !status.PythonCompatible
                    ? UiLanguage.T("请修复 Python 环境（需 3.12+ x64）", "Repair Python (3.12+ x64 required)")
                    : !status.CudaReady
                        ? UiLanguage.T("请修复依赖或 CUDA 运行库", "Repair dependencies or CUDA")
                        : UiLanguage.T("引擎无法启动，请修复环境", "Engine failed. Repair runtime.");
                envNoteLabel.ForeColor = Color.FromArgb(240, 188, 116);
            }
            else if (envNoteLabel.Text.StartsWith("引擎无法启动") || envNoteLabel.Text.StartsWith("Engine failed.") || envNoteLabel.Text.StartsWith("请修复") || envNoteLabel.Text.StartsWith("Repair "))
                envNoteLabel.Text = "";
        }

        private void RefreshEnvironment(bool forceCheck = false)
        {
            if (rootBox == null || exeStatus == null || resolvingRootFolder)
            {
                return;
            }

            string root = rootBox.Text.Trim();
            bool valid = IsBasaltRoot(root);
            if (!valid)
            {
                string nested = FindNestedBasaltRoot(root);
                if (!string.IsNullOrWhiteSpace(nested))
                {
                    resolvingRootFolder = true;
                    try
                    {
                        rootBox.Text = nested;
                    }
                    finally
                    {
                        resolvingRootFolder = false;
                    }
                    root = nested;
                    valid = true;
                }
            }
            bool hasServe = valid && Directory.Exists(Path.Combine(root, "serve"));
            int generation = ++environmentGeneration;
            bool hasVenv = valid && File.Exists(RuntimeEnvironment.Python(root));
            localPackage = valid ? null : LocalBasaltPackage.Find(root);
            int configs = 0;
            int invalid = 0;
            if (valid)
            {
                foreach (string name in ContextConfigs)
                {
                    string path = Path.Combine(root, name);
                    if (!File.Exists(path)) continue;
                    string reason;
                    if (LauncherConfig.IsUsableConfig(path, out reason)) configs++;
                    else invalid++;
                }
            }

            SetStatus(exeStatus, valid, "bin\\basalt.exe", true);
            SetStatus(serveStatus, hasServe, "serve", true);
            SetStatus(venvStatus, hasVenv, UiLanguage.T("Python 环境", "Python runtime"), true);
            if (!valid && localPackage != null)
            {
                exeStatus.Text = "○ 待解压 ZIP";
                exeStatus.ForeColor = Color.FromArgb(240, 188, 116);
                serveStatus.Text = "○ 解压后检查";
                serveStatus.ForeColor = Color.FromArgb(150, 162, 176);
                venvStatus.Text = "○ 解压后检查";
                venvStatus.ForeColor = Color.FromArgb(150, 162, 176);
            }

            if (configs >= ContextConfigs.Length)
            {
                configStatus.Text = UiLanguage.English
                    ? "✓ " + ContextConfigs.Length + " context configs"
                    : "✓ " + ContextConfigs.Length + " 个上下文配置";
                configStatus.ForeColor = Color.FromArgb(78, 211, 154);
            }
            else if (configs > 0 || invalid > 0)
            {
                int missing = ContextConfigs.Length - configs - invalid;
                configStatus.Text = UiLanguage.English
                    ? "△ " + configs + "/" + ContextConfigs.Length + " usable; " +
                      invalid + " broken, " + missing + " missing"
                    : "△ " + configs + "/" + ContextConfigs.Length + " 可用；" +
                      invalid + " 个损坏，" + missing + " 个缺失";
                configStatus.ForeColor = Color.FromArgb(240, 188, 116);
            }
            else
            {
                configStatus.Text = valid
                    ? UiLanguage.T("△ 将生成 7 个配置",
                        "△ " + ContextConfigs.Length + " configs will be created")
                    : UiLanguage.T("✗ 配置文件", "✗ Config files");
                configStatus.ForeColor = valid
                    ? Color.FromArgb(240, 188, 116)
                    : Color.FromArgb(224, 132, 132);
            }

            installButton.Text = valid && hasServe && RuntimeEnvironment.HasDependencyManifest(root)
                ? (hasServe && !hasVenv
                    ? UiLanguage.T("安装 Python 环境", "Install Python runtime")
                    : UiLanguage.T("修复 / 更新环境", "Repair / update runtime"))
                : (localPackage != null
                    ? UiLanguage.T("解压本地包并配置", "Extract local ZIP")
                    : UiLanguage.T("立即在线配置", "Install online"));
            finishButton.Enabled = false;
            bool readyForCheck = valid && hasServe && hasVenv && !installing && !installPaused;
            if (downloadButton != null)
            {
                // The model library only needs a usable runtime folder, not the
                // deep CUDA/engine probe below. Keeping it enabled avoids the
                // button flashing grey every time this page is opened.
                downloadButton.Enabled = readyForCheck;
            }

            RuntimeEnvironmentStatus cachedStatus;
            int cacheAgeSeconds;
            bool hasCachedStatus = TryGetRuntimeStatusCache(root, out cachedStatus, out cacheAgeSeconds);

            if (hasCachedStatus && (!readyForCheck || forceCheck))
            {
                InvalidateRuntimeStatusCache();
                hasCachedStatus = false;
            }
            bool fresh = hasCachedStatus && cacheAgeSeconds < RuntimeStatusRecheckSeconds;
            if (readyForCheck)
            {
                if (forceCheck)
                {
                    // Only an explicit re-check shows the probing state; opening
                    // the page keeps the last known (or basic) status on screen.
                    venvStatus.Text = UiLanguage.T("正在检查环境…", "Checking runtime…");
                    venvStatus.ForeColor = Color.FromArgb(150, 162, 176);
                }
                else if (!hasCachedStatus)
                {
                    venvStatus.Text = UiLanguage.T("验证中…", "Verifying…");
                    venvStatus.ForeColor = Color.FromArgb(240, 188, 116);
                }
                if (Visible && !fresh)
                {
                    // A cached result is refreshed quietly in the background:
                    // the old value stays on screen until a new one arrives.
                    CheckEnvironmentAsync(root, generation, hasCachedStatus);
                }
            }
            if (envNoteLabel != null)
            {
                if (!valid)
                {
                    if (localPackage != null)
                    {
                        envNoteLabel.Text = UiLanguage.T(
                            "已检测到 ZIP，点左侧按钮解压",
                            "ZIP found; use the button on the left.");
                        envNoteLabel.ForeColor = Color.FromArgb(240, 188, 116);
                    }
                    else
                    {
                        envNoteLabel.Text = UiLanguage.T("目录无效，可立即在线配置。",
                            "Invalid folder; install online.");
                        envNoteLabel.ForeColor = Color.FromArgb(224, 158, 126);
                    }
                }
                else
                {
                    if (envNoteLabel.Text.IndexOf("目录无效", StringComparison.Ordinal) >= 0 ||
                        envNoteLabel.Text.IndexOf("检测到官方 ZIP", StringComparison.Ordinal) >= 0 ||
                        envNoteLabel.Text.IndexOf("已检测到 ZIP", StringComparison.Ordinal) >= 0 ||
                        envNoteLabel.Text.IndexOf("Official ZIP found", StringComparison.Ordinal) >= 0 ||
                        envNoteLabel.Text.IndexOf("正在解压", StringComparison.Ordinal) >= 0 ||
                        envNoteLabel.Text.IndexOf("Extracting the local", StringComparison.Ordinal) >= 0)
                    {
                        envNoteLabel.Text = "";
                    }

                    if (configs < ContextConfigs.Length || invalid > 0)
                    {
                        envNoteLabel.Text = invalid > 0
                            ? UiLanguage.T("保存时修复无效配置并补齐缺失项",
                                "Broken configs are rebuilt and missing ones added on save.")
                            : UiLanguage.T("保存时补齐缺失的上下文配置",
                                "Missing context configs will be added on save.");
                        envNoteLabel.ForeColor = Color.FromArgb(150, 162, 176);
                    }
                }
            }

            if (readyForCheck && hasCachedStatus)
            {
                // Reuse the last result so reopening the page paints the final
                // state immediately instead of showing a grey "checking" line.
                // Applied after the notes above so a repair warning stays visible.
                ApplyEnvironmentStatus(cachedStatus, fresh);
            }
        }

        private void RefreshModelChoices()
        {
            if (modelSelect == null)
            {
                return;
            }

            string root = rootBox.Text.Trim();
            models = ScanModels(root);
            selectedModel = null;
            if (!string.IsNullOrWhiteSpace(preferredModel))
            {
                foreach (SetupModelEntry item in models)
                {
                    if (!string.Equals(item.Path, preferredModel,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (string.IsNullOrWhiteSpace(preferredAlias) ||
                        string.Equals(item.Alias, preferredAlias,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        selectedModel = item;
                        if (!string.IsNullOrWhiteSpace(preferredAlias)) break;
                    }
                }
            }
            if (selectedModel == null && models.Count > 0)
            {
                selectedModel = models[0];
            }
            modelSelect.Text = selectedModel == null
                ? UiLanguage.T("未找到可用模型", "No usable model found")
                : selectedModel.ToString();

            string folder = FindModelsFolder(root, IsBasaltRoot(root));
            if (!IsBasaltRoot(root))
            {
                modelStatus.Text = UiLanguage.T(
                    "选择运行目录后，这里会自动读取 models 文件夹。",
                    "Choose the runtime folder to scan the models folder automatically.");
                modelStatus.ForeColor = Color.FromArgb(126, 139, 153);
                return;
            }
            if (models.Count > 0)
            {
                modelStatus.Text = UiLanguage.English
                    ? "✓ Found " + models.Count + " model entr" + (models.Count == 1 ? "y" : "ies") + "."
                    : "✓ 已找到 " + models.Count + " 个模型条目。";
                modelStatus.ForeColor = Color.FromArgb(78, 211, 154);
                return;
            }

            bool hadFiles = false;
            try
            {
                hadFiles = Directory.Exists(folder) &&
                    Directory.GetFiles(folder, "*.basalt", SearchOption.TopDirectoryOnly).Length > 0;
            }
            catch
            {
            }
            if (hadFiles)
            {
                modelStatus.Text = UiLanguage.T(
                    "△ models 里有 .basalt 文件，但没有通过 Basalt v2 文件头校验。",
                    "△ The models folder has .basalt files, but none passed the Basalt v2 header check.");
                modelStatus.ForeColor = Color.FromArgb(240, 188, 116);
            }
            else
            {
                modelStatus.Text = UiLanguage.T(
                    "△ 还没有模型。请把 .basalt 放到：",
                    "△ No model yet. Put a .basalt file in: ") + folder;
                modelStatus.ForeColor = Color.FromArgb(240, 188, 116);
            }
        }

        private void ShowModelMenu()
        {
            if (installing)
            {
                return;
            }
            if (modelMenu != null && !modelMenu.IsDisposed)
            {
                modelMenu.Close();
                modelMenu = null;
                return;
            }

            string[] labels;
            string[] details;
            int selectedIndex = -1;
            if (models.Count == 0)
            {
                labels = new[] { UiLanguage.T("没有可用模型", "No model available") };
                details = new[] { UiLanguage.T("把 .basalt 文件放进 models 文件夹", "Put a .basalt file in the models folder") };
            }
            else
            {
                labels = new string[models.Count];
                details = new string[models.Count];
                for (int i = 0; i < models.Count; i++)
                {
                    labels[i] = models[i].ToString();
                    details[i] = string.Empty;
                    if (models[i] == selectedModel)
                    {
                        selectedIndex = i;
                    }
                }
            }

            var popup = new OptionPopup(modelSelect, labels, details, selectedIndex,
                delegate(int index)
                {
                    if (index >= 0 && index < models.Count)
                    {
                        selectedModel = models[index];
                        preferredModel = selectedModel.Path;
                        preferredAlias = selectedModel.Alias;
                        modelSelect.Text = models[index].ToString();
                    }
                });
            popup.FormClosed += delegate
            {
                if (modelMenu == popup)
                {
                    modelMenu = null;
                }
            };
            modelMenu = popup;
            popup.Show(this);
            popup.BringToFront();
            popup.Activate();
        }

        private void BrowseRoot()
        {
            DialogResult choice = MessageBox.Show(this,
                "选择已解压目录请点“是”，选择 Basalt ZIP 请点“否”。",
                "选择 Basalt 安装来源", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (choice == DialogResult.Cancel) return;
            if (choice == DialogResult.No)
            {
                using (var zip = new OpenFileDialog { Filter = "Basalt ZIP (*.zip)|*.zip" })
                {
                    if (zip.ShowDialog(this) == DialogResult.OK) rootBox.Text = zip.FileName;
                }
                return;
            }

            using (var dialog = new FolderBrowserDialog())
            {
                dialog.Description = "选择 Basalt 根目录（包含 bin\\basalt.exe）或放入官方 ZIP 的安装目录";
                dialog.ShowNewFolderButton = true;
                dialog.SelectedPath = rootBox.Text.Trim();
                if (dialog.ShowDialog(this) == DialogResult.OK)
                {
                    rootBox.Text = dialog.SelectedPath;
                    RefreshEnvironment();
                    RefreshModelChoices();
                }
            }
        }

        private void OpenModelsFolder()
        {
            string root = rootBox.Text.Trim();
            if (!IsBasaltRoot(root))
            {
                MessageBox.Show(this, "请先选择有效的 Basalt 目录。", "配置 Basalt",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            string folder = FindModelsFolder(root, true);
            OpenFolder(folder);
        }

        private void FinishSetup()
        {
            if (installing || installPaused || !finishButton.Enabled) return;
            string root = rootBox.Text.Trim();
            if (!IsBasaltRoot(root) || !File.Exists(RuntimeEnvironment.Python(root)))
            {
                RefreshEnvironment();
                MessageBox.Show(this,
                    UiLanguage.T("运行目录或 Python 环境已发生变化，请重新检查或修复环境。",
                        "The runtime folder or Python environment has changed. Recheck or repair it."),
                    Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            SetupModelEntry entry = selectedModel;
            if (entry == null)
            {
                DialogResult answer = MessageBox.Show(this,
                    "还没有找到可用的 .basalt 模型。\n可以先保存目录，之后再把模型放进 models；现在保存吗？",
                    "配置 Basalt", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (answer != DialogResult.Yes)
                {
                    return;
                }
            }

            string modelPath = entry == null ? null : entry.Path;
            string alias = entry == null ? "local-model" : entry.Alias;

            int contextIndex = selectedContext;
            BasaltModelInfo info = modelPath == null ? null : BasaltModelInspector.Inspect(modelPath);
            if (info != null && info.Valid && info.ContextLength > 0)
            {
                while (contextIndex > 0 && ContextTokens[contextIndex] > info.ContextLength)
                {
                    contextIndex--;
                }
            }
            if (contextIndex != selectedContext)
            {
                selectedContext = contextIndex;
            }
            int generated = modelPath == null ? 0 : EnsureConfigs(root, modelPath, alias);

            SelectedRoot = Path.GetFullPath(root);
            SelectedModelPath = modelPath;
            SelectedModelAlias = modelPath == null ? null : alias;
            HasModel = modelPath != null;
            SelectedContextIndex = contextIndex;
            if (SelectedContextIndex < 0 || SelectedContextIndex >= ContextLabels.Length)
            {
                SelectedContextIndex = DefaultContextIndex;
            }
            GeneratedConfigCount = generated;

            DialogResult = DialogResult.OK;
            Close();
        }

        private void ShowEngineTuning()
        {
            string target = rootBox == null ? SelectedRoot : rootBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(target))
            {
                target = SelectedRoot;
            }
            try
            {
                using (var dialog = new EngineTuningForm(target,
                    selectedModel == null ? null : selectedModel.Path, delegate
                {
                    if (selectedModel != null) EnsureConfigs(target, selectedModel.Path, selectedModel.Alias);
                }, selectedModel == null ? null : selectedModel.Alias))
                {
                    if (dialog.ShowDialog(this) == DialogResult.OK)
                    {
                        // A guided preset picks a context that fits physical
                        // RAM. Move the global context chip so the config the
                        // wizard regenerates matches the parameters we saved.
                        int wanted = dialog.RequestedContextIndex;
                        if (wanted >= 0 && wanted < ContextLabels.Length &&
                            wanted != selectedContext)
                        {
                            selectedContext = wanted;
                            SelectedContextIndex = wanted;
                        }
                        TuningChanged = true;
                        if (envNoteLabel != null)
                        {
                            string note = UiLanguage.T("性能参数已保存，重启服务后生效",
                                "Settings saved; restart the service.");
                            if (!string.IsNullOrEmpty(dialog.AppliedPowerPlan))
                            {
                                note += " · " + UiLanguage.T("电源模式", "Power plan") + " " +
                                    dialog.AppliedPowerPlan;
                            }
                            envNoteLabel.Text = note;
                            envNoteLabel.ForeColor = Color.FromArgb(78, 211, 154);
                        }
                    }
                }
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }

        private void ShowModelLibrary()
        {
            string root = rootBox.Text.Trim();
            string reason = null;
            if (!IsBasaltRoot(root))
            {
                reason = UiLanguage.T("请先选择有效的 Basalt 运行目录。",
                    "Choose a valid Basalt runtime folder first.");
            }
            else if (!Directory.Exists(Path.Combine(root, "serve")))
            {
                reason = UiLanguage.T("运行环境缺少 serve 目录，请先完成在线配置。",
                    "The runtime is missing the serve folder; finish the online setup first.");
            }
            else if (!File.Exists(RuntimeEnvironment.Python(root)))
            {
                reason = UiLanguage.T("运行环境缺少 Python 环境，请先完成在线配置。",
                    "The runtime is missing Python; finish the online setup first.");
            }
            if (reason != null)
            {
                MessageBox.Show(this, reason + Environment.NewLine +
                    UiLanguage.T("环境就绪后才能下载模型。",
                        "Models can be downloaded after the runtime is ready."),
                    Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            string folder = FindModelsFolder(root, true);
            using (var library = new ModelLibraryForm(folder))
            {
                library.ShowDialog(this);
            }
            RefreshModelChoices();
        }

        internal static int EnsureConfigs(string root, string modelPath, string alias)
        {
            string modelRelative = ModelRelative(root, modelPath);
            string expectedAlias = string.IsNullOrWhiteSpace(alias)
                ? Path.GetFileNameWithoutExtension(modelPath)
                : alias.Trim();
            string cacheDir = CacheDir(root, expectedAlias);
            BasaltModelInfo info = BasaltModelInspector.Inspect(modelPath);
            var planned = new List<PlannedConfig>();
            for (int i = 0; i < ContextConfigs.Length; i++)
            {
                string path = Path.Combine(root, ContextConfigs[i]);
                string previous = null;
                if (File.Exists(path))
                {
                    // Keep the exact bytes, valid or not: a failed write must
                    // put the original file back, not leave a gap.
                    previous = File.ReadAllText(path);
                    string reason;
                    bool usable = LauncherConfig.IsUsableConfig(path, out reason);
                    if (usable && ConfigUsesModel(root, path, modelPath,
                            BasaltModelInspector.ClampContext(info, ContextTokens[i]),
                            expectedAlias))
                    {
                        continue;
                    }
                    if (usable)
                    {
                        // Keep a copy before replacing a valid config that
                        // belongs to another model; never delete user edits.
                        try
                        {
                            File.Copy(path, path + ".previous-" + Guid.NewGuid().ToString("N"));
                        }
                        catch (IOException)
                        {
                        }
                        catch (UnauthorizedAccessException)
                        {
                        }
                    }
                    else
                    {
                        string backup = path + ".invalid-" + Guid.NewGuid().ToString("N");
                        bool backedUp = false;
                        try
                        {
                            // Prepare only: copy the damaged preset aside and
                            // leave its original path in place until the whole
                            // batch commits. A later read failure must not make
                            // an earlier preset disappear.
                            File.Copy(path, backup, true);
                            backedUp = true;
                        }
                        catch
                        {
                        }
                        if (!backedUp)
                        {
                            throw new IOException("无法备份损坏的配置：" + path);
                        }
                    }
                }
                planned.Add(new PlannedConfig(path, previous, BuildConfig(
                    modelRelative, expectedAlias, cacheDir,
                    BasaltModelInspector.ClampContext(info, ContextTokens[i]), info)));
            }

            // Write only after every preset has been built and read. A failure
            // halfway through restores the previous bytes, so a model switch
            // can never leave the seven presets in a mixed state.
            var written = new List<PlannedConfig>();
            try
            {
                foreach (PlannedConfig item in planned)
                {
                    // Include the file before writing: a failed WriteAllText
                    // may already have truncated it, and that file needs the
                    // same byte-for-byte rollback as the earlier ones.
                    written.Add(item);
                    LauncherConfig.Write(item.Path, item.Text);
                }
            }
            catch
            {
                foreach (PlannedConfig item in written)
                {
                    try
                    {
                        if (item.Previous == null) File.Delete(item.Path);
                        else LauncherConfig.Write(item.Path, item.Previous);
                    }
                    catch
                    {
                    }
                }
                throw;
            }
            return planned.Count;
        }

        private sealed class PlannedConfig
        {
            internal readonly string Path;
            internal readonly string Previous;
            internal readonly string Text;

            internal PlannedConfig(string path, string previous, string text)
            {
                Path = path;
                Previous = previous;
                Text = text;
            }
        }

        private static bool ConfigUsesModel(string root, string configPath, string modelPath,
            long expectedContext, string alias)
        {
            try
            {
                var doc = LauncherConfig.Read(configPath);
                var models = doc["models"] as IList;
                if (models == null || models.Count != 1)
                {
                    // Multi-model configs are intentionally left alone; the
                    // launch adapter applies the selected model capability
                    // profile without discarding the other entries.
                    return true;
                }
                var entry = models[0] as Dictionary<string, object>;
                if (entry == null)
                {
                    return false;
                }
                string configured = Convert.ToString(entry["model"]);
                if (string.IsNullOrWhiteSpace(configured))
                {
                    return false;
                }
                string full = Path.GetFullPath(Path.Combine(root, configured.Replace('/', '\\')));
                if (!string.Equals(full, Path.GetFullPath(modelPath),
                    StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                string currentAlias = ModelIdentity.AliasOf(entry, root);
                if (!string.Equals(currentAlias, alias,
                        StringComparison.OrdinalIgnoreCase))
                {
                    // Same file under another alias is a different identity:
                    // it needs its own cache directory and preset text.
                    return false;
                }
                object context;
                if (entry.TryGetValue("max-context", out context) &&
                    Convert.ToInt64(context) != expectedContext)
                {
                    return false;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string ModelRelative(string root, string modelPath)
        {
            if (string.IsNullOrWhiteSpace(modelPath))
            {
                return "models/your-model.basalt";
            }
            string rootFull = Path.GetFullPath(root).TrimEnd('\\') + "\\";
            string modelFull = Path.GetFullPath(modelPath);
            if (modelFull.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
            {
                return modelFull.Substring(rootFull.Length).Replace('\\', '/');
            }
            return modelFull.Replace('\\', '/');
        }

        private static string CacheDir(string root, string alias)
        {
            return Path.Combine(root, "cache", "conversations", SafeName(alias));
        }

        private static string BuildConfig(string model, string alias, string cacheDir,
            long context, BasaltModelInfo info)
        {
            long maxContext = BasaltModelInspector.ClampContext(info, context);
            string kv = BasaltModelInspector.DefaultKv(info);
            bool vision = info != null && info.Valid && info.HasVision;
            bool expertProfile = BasaltModelInspector.SupportsExpertResidency(info);

            var sb = new StringBuilder();
            sb.AppendLine("{");
            sb.AppendLine("  \"version\": 2,");
            sb.AppendLine("  \"models\": [");
            sb.AppendLine("    {");

            var modelLines = new List<string>();
            modelLines.Add("      \"model\": " + JsonText(model));
            modelLines.Add("      \"alias\": " + JsonText(alias));
            modelLines.Add("      \"gpu\": \"0\"");
            modelLines.Add("      \"max-context\": " + maxContext);
            if (BasaltModelInspector.MaxRunning(info) > 1)
            {
                modelLines.Add("      \"max-running\": 1");
            }
            if (!string.IsNullOrWhiteSpace(kv))
            {
                modelLines.Add("      \"kv\": " + JsonText(kv));
            }
            modelLines.Add("      \"vision\": " + JsonText(vision ? "dynamic" : "off"));
            modelLines.Add("      \"fit-max-tokens\": true");
            modelLines.Add("      \"conversation-cache-dir\": " + JsonText(cacheDir));
            sb.AppendLine(string.Join(",\r\n", modelLines.ToArray()));
            sb.AppendLine("    }");
            sb.AppendLine("  ],");
            sb.AppendLine("  \"engine\": {");

            var engineLines = new List<string>();
            if (expertProfile)
            {
                engineLines.Add("    \"resident-experts\": true");
                engineLines.Add("    \"adapt-swaps\": 96");
            }
            engineLines.Add("    \"vram-reserve-mib\": " +
                BasaltModelInspector.DefaultVramReserve(info));
            engineLines.Add("    \"ram-reserve-mib\": " +
                BasaltModelInspector.DefaultRamReserve(info));
            if (BasaltModelInspector.SupportsPleIo(info))
            {
                engineLines.Add("    \"ple-io\": \"direct\"");
            }
            if (BasaltModelInspector.SupportsPrefill(info))
            {
                engineLines.Add("    \"prefill\": \"auto\"");
                if (BasaltModelInspector.SupportsPrefillCpuShare(info))
                {
                    engineLines.Add("    \"prefill-cpu-share\": 0.6");
                }
            }
            if (!string.IsNullOrWhiteSpace(kv) &&
                BasaltModelInspector.CanUseKvResident(info, kv))
            {
                long resident = Math.Min(32768L, maxContext);
                int minimum = BasaltModelInspector.MinKvResident(info);
                if (minimum > 0)
                {
                    // qwen4exp's paged KV needs a resident budget larger than
                    // a small context. It is a VRAM figure, not the context
                    // length: clamping it to an 8K context would drop the
                    // flag and push the whole cache to the SSD.
                    resident = Math.Max(resident, minimum);
                }
                if (resident > 0)
                {
                    engineLines.Add("    \"kv-resident\": " + resident);
                }
            }
            engineLines.Add("    \"conversation-cache-disk-mib\": 4096");
            sb.AppendLine(string.Join(",\r\n", engineLines.ToArray()));
            sb.AppendLine("  },");
            sb.AppendLine("  \"server\": {");
            sb.AppendLine("    \"host\": \"127.0.0.1\",");
            sb.AppendLine("    \"port\": " + ServerEndpoint.Port + ",");
            sb.AppendLine("    \"lazy\": false,");
            sb.AppendLine("    \"open\": false");
            sb.AppendLine("  }");
            sb.AppendLine("}");
            return sb.ToString();
        }

        private static string JsonText(string value)
        {
            string text = value ?? "";
            return "\"" + text
                .Replace("\\", "\\\\")
                .Replace("\"", "\\\"")
                .Replace("\r", "\\r")
                .Replace("\n", "\\n") + "\"";
        }

        private static string SafeName(string value)
        {
            string text = string.IsNullOrWhiteSpace(value) ? "local-model" : value.Trim();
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

        private async Task<bool> ExtractLocalPackageAsync(LocalBasaltPackage package)
        {
            if (package == null) return false;
            string selected = rootBox == null ? "" : rootBox.Text.Trim();
            string destination;
            try
            {
                destination = package.Destination(selected);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "无法确定解压目录：" + ex.Message, "配置 Basalt",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }

            DialogResult answer = MessageBox.Show(this,
                "检测到本地 Basalt 安装包：\n" + package.FileName +
                "\n\n将解压到：\n" + destination +
                "\n\n解压后会继续配置 Python 和 CUDA 环境，不会重新下载 Basalt 引擎。继续吗？",
                "配置 Basalt · 本地安装包",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (answer != DialogResult.Yes || installing) return false;

            installing = true;
            installCompleted = false;
            installPaused = false;
            installCanceled = false;
            installTarget = destination;
            currentEnginePercent = 0;
            lastInstallFailure = null;
            lastFailureHeader = "";
            lastInstallOperationId = "";
            SetInstalling(true);
            if (envNoteLabel != null)
            {
                envNoteLabel.Text = UiLanguage.T("正在解压本地 Basalt 安装包…",
                    "Extracting the local Basalt ZIP…");
                envNoteLabel.ForeColor = Color.FromArgb(198, 209, 222);
            }

            try
            {
                string root = await Task.Run(delegate
                {
                    return package.Extract(destination);
                });
                if (rootBox != null) rootBox.Text = root;
                RefreshEnvironment();
                RefreshModelChoices();
                return IsBasaltRoot(root);
            }
            catch (Exception ex)
            {
                ShowFailure(ex, SetupStage.Check, "解压本地 Basalt 安装包", null);
                return false;
            }
            finally
            {
                installing = false;
                if (!installPaused) SetInstalling(false);
                InvalidateRuntimeStatusCache();
                RefreshEnvironment();
            }
        }

        private async Task InstallEnvironmentAsync()
        {
            await InstallEnvironmentAsync(false);
        }

        private async Task InstallEnvironmentAsync(bool resume)
        {
            string target = rootBox == null ? null : rootBox.Text.Trim();
            if (!resume && !IsBasaltRoot(target))
            {
                LocalBasaltPackage package = localPackage ?? LocalBasaltPackage.Find(target);
                if (package != null && !await ExtractLocalPackageAsync(package))
                {
                    return;
                }
                target = rootBox == null ? null : rootBox.Text.Trim();
            }

            bool canUsePython = IsBasaltRoot(target) &&
                Directory.Exists(Path.Combine(target, "serve")) &&
                RuntimeEnvironment.HasDependencyManifest(target);
            if (!canUsePython)
            {
                await InstallOnlineAsync(resume);
                return;
            }
            if (installing)
            {
                return;
            }

            if (!resume)
            {
                DialogResult answer = MessageBox.Show(this,
                    "将检查并配置这个 Basalt 目录的 Python 与 CUDA 环境：\n" + target +
                    "\n\n会检查 Python、服务依赖和 CUDA。环境不兼容时将另建独立环境（可能下载数百 MB），" +
                    "会验证引擎启动。如发现 bin 内有冲突的 CUDA 13 DLL，将移至 .basalt-runtime\\dll-backups 备份。修复失败会尝试还原。\n\n保留你的 .venv、模型和模型配置。\n\n继续吗？",
                    "配置 Basalt · Python 环境",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (answer != DialogResult.Yes) return;
            }

            installTarget = target;
            pausedInstallKind = 1;
            BeginInstall(0, 100);
            ShowInlineProgress("第 1 / 8 步 · 检查安装目录和已有环境 · 0%",
                "正在检查已有组件", null, 0, false, false);
            try
            {
                SetupOperation operation = setupOperation;
                string python = await Task.Run(delegate
                {
                    return RuntimeEnvironment.Prepare(target, target,
                        delegate(SetupProgressUpdate update) { PostSetupUpdate(update); },
                        operation == null ? CancellationToken.None : operation.Token);
                });
                if (tracker != null) tracker.Complete();
                ShowCompleted("环境已就绪，引擎启动验证通过",
                    "下一步：选择模型，然后点“保存配置”。");
                lastInstallFailure = null;
                lastFailureHeader = "";
                DiagnosticsLog.Info(DiagnosticsArea.Environment, "安装 Basalt 环境", "完成",
                    "python=" + python);
                resultTimer.Start();
            }
            catch (OperationCanceledException)
            {
                if (installCanceled)
                {
                    CompleteCancel();
                }
                else if (installPaused)
                {
                    ShowPausedState();
                }
                else
                {
                    ShowFailure(new OperationCanceledException("环境配置已取消。"),
                        SetupStage.Check, null, null);
                }
            }
            catch (Exception ex)
            {
                ShowFailure(ex, SetupStage.Check, null, null);
            }
            finally
            {
                installing = false;
                if (!installPaused) SetInstalling(false);
                InvalidateRuntimeStatusCache();
                RefreshEnvironment();
                RefreshModelChoices();
            }
        }

        private async Task InstallOnlineAsync()
        {
            await InstallOnlineAsync(false);
        }

        private async Task InstallOnlineAsync(bool resume)
        {
            if (installing)
            {
                return;
            }

            string target = ResolveInstallTarget();
            if (string.IsNullOrWhiteSpace(target))
            {
                return;
            }
            if (PortOpen())
            {
                MessageBox.Show(this,
                    "端口 " + ServerEndpoint.Port + " 上已有程序在监听。\n如果这是正在运行的 Basalt，请先在主窗口点“停止服务”；否则请先关闭占用该端口的程序，再回来在线安装或更新。",
                    "配置 Basalt", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            installTarget = target;
            lastFailureHeader = "";
            currentEnginePercent = 0;
            tracker = null;
            progressPanel.ShowContent("正在读取官方最新版本", "连接 GitHub 发布页", null, null,
                null, false, false, false);
            ShowInlineProgress("正在读取官方最新版本", "连接 GitHub 发布页", null, null, false, false);

            BasaltReleaseInfo release;
            try
            {
                release = await Task.Run(() => BasaltUpdateChecker.FetchLatestRelease());
            }
            catch (Exception ex)
            {
                ShowReleaseFailure(ex);
                return;
            }

            bool isUpdate = IsBasaltRoot(target);
            string action = isUpdate ? "更新 / 修复" : "安装";
            if (!resume)
            {
                DialogResult answer = MessageBox.Show(this,
                    "将" + action + " Basalt " + release.Tag + " 到：\n" + target +
                    "\n\n将校验官方引擎包，并检查已有的 Python、CUDA 环境；只下载缺失的组件（首次数百 MB）。" +
                    "\n只替换 bin、serve 等引擎文件，不会修改 models、模型文件或已有配置。" +
                    "\n模型可在向导第二步下载，也可使用本地模型。\n\n继续吗？",
                    "配置 Basalt · 在线安装",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (answer != DialogResult.Yes)
                {
                    RestoreEnvironmentActions();
                    return;
                }
            }

            pausedInstallKind = 2;
            BeginInstall(26, 74);
            currentEnginePercent = 0;
            BasaltPreparedUpdate prepared = null;
            var engineMonitor = new DownloadSpeedMonitor();
            try
            {
                engineMonitor.Reset(0);
                engineMonitor.SourceName = "GitHub";
                progressPanel.ShowContent("正在下载 Basalt 引擎 " + release.Tag + "　约 0%",
                    "准备连接 GitHub", null, null, 0, false, false, false);
                ShowInlineProgress("正在下载 Basalt 引擎 " + release.Tag + " · 0%",
                    "准备连接 GitHub", null, 0, false, false);

                Action<int, long, long> progress = delegate(int percent, long received, long total)
                {
                    if (IsDisposed) return;
                    try
                    {
                        BeginInvoke(new Action(delegate
                        {
                            if (committingEngine || installPaused || installCanceled) return;
                            progressPanel.SetPausable(percent >= 0 && percent < 100);
                            engineMonitor.Report(received);
                            DownloadSlowState slow = engineMonitor.Evaluate(percent >= 0, received >= 0);
                            // Single-connection GitHub download: show the measured
                            // speed so a slow link is distinguishable from a stall.
                            string speedText = engineMonitor.BytesPerSecond > 0
                                ? " · " + SetupFormat.Speed(engineMonitor.BytesPerSecond)
                                : "";
                            if (percent >= 100)
                            {
                                currentEnginePercent = 24;
                                progressPanel.ShowContent(
                                    "正在校验并解压 Basalt 引擎 " + release.Tag + "　约 24%",
                                    "下载完成 " + SetupFormat.Bytes(received), null, null, 24,
                                    false, false, false);
                                ShowInlineProgress("正在校验并解压 Basalt 引擎 · 24%",
                                    "下载完成 " + SetupFormat.Bytes(received), null, 24,
                                    false, false);
                                return;
                            }
                            int mapped = percent >= 0 ? (int)Math.Round(percent * 0.22) : currentEnginePercent;
                            currentEnginePercent = Math.Max(currentEnginePercent, mapped);
                            string hint = slow == DownloadSlowState.Slow
                                ? "当前下载速度较慢（单线程直连 GitHub）。可换个网络，或开启网络加速工具后重试。"
                                : "";
                            string sourceLine = " · 来源 GitHub" + speedText;
                            progressPanel.ShowContent(
                                "正在下载 Basalt 引擎 " + release.Tag + "　约 " + mapped + "%",
                                "更新包 " + SetupFormat.Bytes(received) +
                                (total > 0 ? " / " + SetupFormat.Bytes(total) : "") +
                                sourceLine,
                                hint, null, mapped, false, false, false);
                            ShowInlineProgress("正在下载 Basalt 引擎 " + release.Tag + " · " + mapped + "%",
                                "更新包 " + SetupFormat.Bytes(received) +
                                (total > 0 ? " / " + SetupFormat.Bytes(total) : "") +
                                sourceLine,
                                hint, mapped, false, true);
                        }));
                    }
                    catch
                    {
                    }
                };

                Action<SetupProgressUpdate> dependencyProgress = delegate(SetupProgressUpdate update)
                {
                    PostSetupUpdate(update);
                };

                prepared = await Task.Run(
                    () => BasaltUpdater.Prepare(release.Tag, progress, target, dependencyProgress,
                        setupOperation == null ? CancellationToken.None : setupOperation.Token));

                setupOperation.Token.ThrowIfCancellationRequested();
                committingEngine = true;
                ShowInlineProgress("正在写入 Basalt 引擎文件 · 98%",
                    "正在完成安装，请稍候。", null, 98, false, false);
                Action<string> status = delegate(string message)
                {
                    if (IsDisposed || string.IsNullOrWhiteSpace(message)) return;
                    try
                    {
                        BeginInvoke(new Action(delegate
                        {
                            progressPanel.ShowContent("正在写入 Basalt 引擎文件　约 98%", message,
                                null, "环境配置已完成", 98, false, false, false);
                            ShowInlineProgress("正在写入 Basalt 引擎文件 · 98%", message,
                                null, 98, false, false);
                        }));
                    }
                    catch
                    {
                    }
                };
                BasaltPreparedUpdate pending = prepared;
                await Task.Run(() => BasaltUpdater.Install(pending, target, status));

                rootBox.Text = target;
                RefreshEnvironment();
                RefreshModelChoices();
                if (tracker != null) tracker.Complete();
                ShowCompleted("已安装 Basalt " + release.Tag,
                    "下一步：在“模型”里下载或选择本地模型，然后点“保存配置”。");
                lastInstallFailure = null;
                lastFailureHeader = "";
                resultTimer.Start();
            }
            catch (OperationCanceledException)
            {
                if (installCanceled)
                {
                    CompleteCancel();
                }
                else if (installPaused)
                {
                    ShowPausedState();
                }
                else
                {
                    ShowFailure(new OperationCanceledException("在线安装已取消。"),
                        SetupStage.Check, "下载 Basalt 引擎", null);
                }
            }
            catch (Exception ex)
            {
                bool environmentRun = lastInstallStep > 0 && tracker != null;
                if (environmentRun)
                {
                    ShowFailure(ex, SetupStage.Check, null, null);
                }
                else
                {
                    ShowFailure(ex, SetupStage.Check, "下载 Basalt 引擎", null);
                }
            }
            finally
            {
                committingEngine = false;
                if (prepared != null)
                {
                    prepared.Cleanup();
                }
                installing = false;
                if (!installPaused) SetInstalling(false);
                InvalidateRuntimeStatusCache();
                RefreshEnvironment();
            }
        }

        private void ShowInlineProgress(string header, string detail, string hint,
            int? percent, bool paused, bool pausable)
        {
            if (progressLabel == null) return;
            installButton.Visible = false;
            if (checkButton != null) checkButton.Visible = false;
            if (openRootButton != null) openRootButton.Visible = false;
            if (envNoteLabel != null) envNoteLabel.Visible = false;
            if (envDownloadLink != null) envDownloadLink.Visible = false;

            progressLabel.Visible = true;
            progressLabel.Text = header ?? "";
            progressLabel.ForeColor = paused
                ? Color.FromArgb(226, 180, 108)
                : Color.FromArgb(198, 209, 222);
            progressDetailLabel.Visible = true;
            progressDetailLabel.Text = string.IsNullOrWhiteSpace(hint) ? (detail ?? "") : hint;
            progressDetailLabel.ForeColor = string.IsNullOrWhiteSpace(hint)
                ? Color.FromArgb(126, 139, 153)
                : Color.FromArgb(224, 180, 114);
            progressBar.Visible = true;
            progressBar.ShowProgress(percent);
            inlinePauseButton.Visible = pausable;
            inlinePauseButton.Text = paused ? "继续" : "暂停";
            inlineCancelButton.Visible = !committingEngine;
        }

        private void ShowInlineSnapshot(SetupProgressSnapshot snapshot, bool pausable)
        {
            if (snapshot == null) return;
            if (snapshot.Failed || snapshot.Completed)
            {
                return;
            }
            string action = snapshot.Header ?? "";
            int stepMark = action.IndexOf("步　", StringComparison.Ordinal);
            if (stepMark >= 0) action = action.Substring(stepMark + 2);
            int percentMark = action.LastIndexOf("　约 ", StringComparison.Ordinal);
            if (percentMark > 0) action = action.Substring(0, percentMark);
            string header = "第 " + snapshot.Step + " / " + SetupSteps.Count +
                " 步 · " + action.Trim() + " · " + snapshot.Percent + "%";
            ShowInlineProgress(header, snapshot.Detail, snapshot.Hint,
                snapshot.BarPercent, false, pausable);
            inlinePauseButton.Visible = pausable;
            inlineCancelButton.Visible = !committingEngine;
        }

        private void RestoreEnvironmentActions()
        {
            if (progressLabel != null) progressLabel.Visible = false;
            if (progressDetailLabel != null) progressDetailLabel.Visible = false;
            if (progressBar != null)
            {
                progressBar.Visible = false;
                progressBar.HideProgress();
            }
            if (inlinePauseButton != null) inlinePauseButton.Visible = false;
            if (inlineCancelButton != null) inlineCancelButton.Visible = false;
            if (installButton != null) installButton.Visible = true;
            if (checkButton != null) checkButton.Visible = true;
            if (openRootButton != null) openRootButton.Visible = true;
            if (envNoteLabel != null) envNoteLabel.Visible = true;
            if (envDownloadLink != null) envDownloadLink.Visible = true;
        }

        private void BeginInstall(double offset, double span)
        {
            installing = true;
            installCompleted = false;
            installPaused = false;
            installCanceled = false;
            if (setupOperation != null)
            {
                setupOperation.Dispose();
            }
            setupOperation = new SetupOperation();
            SetInstalling(true);
            resultTimer.Stop();
            tracker = new SetupProgressTracker();
            tracker.SetRange(offset, span);
            lastInstallStep = 0;
            lastInstallFailure = null;
            lastInstallOperationId = "";
            ShowInlineProgress("正在准备配置…", "读取安装目标与已有环境", null, null, false, false);
        }

        private void PostSetupUpdate(SetupProgressUpdate update)
        {
            if (IsDisposed) return;
            try
            {
                BeginInvoke(new Action(delegate { ApplySetupUpdate(update); }));
            }
            catch
            {
            }
        }

        private void ApplySetupUpdate(SetupProgressUpdate update)
        {
            if (IsDisposed || tracker == null || lastInstallFailure != null ||
                installCompleted || committingEngine || installPaused || installCanceled) return;
            SetupProgressSnapshot snapshot = tracker.Apply(update);
            lastInstallStep = snapshot.Step;
            currentEnginePercent = Math.Max(currentEnginePercent, snapshot.Percent);
            ShowInlineSnapshot(snapshot, update.Received >= 0 && !update.Paused);
        }

        private void ShowCompleted(string detail, string nextStep)
        {
            installCompleted = true;
            ShowInlineProgress("配置完成 · 100%", detail, null, 100, false, false);
            progressBar.ShowProgress(100);
            inlinePauseButton.Visible = false;
            inlineCancelButton.Visible = false;
            progressLabel.ForeColor = Color.FromArgb(78, 211, 154);
            progressDetailLabel.ForeColor = Color.FromArgb(126, 139, 153);
        }

        private void ShowReleaseFailure(Exception ex)
        {
            InstallFailure failure = InstallFailureClassifier.Classify(ex, SetupStage.Check);
            failure.StageAction = "读取官方版本信息";
            lastInstallFailure = failure;
            lastInstallOperationId = DiagnosticsLog.LastOperationId;
            lastFailureHeader = "失败于读取官方版本信息";
            DiagnosticsLog.Error(DiagnosticsArea.Environment, "在线安装", "读取官方版本",
                failure.PopupText, ex, failure.Domain, failure.Code, failure.DiagnosticSummary(),
                lastInstallOperationId);
            FailureDialog.Show(this, failure, lastFailureHeader, lastInstallOperationId,
                DiagnosticsLog.LauncherLogPath(installTarget));
            RestoreEnvironmentActions();
        }

        private void ShowFailure(Exception ex, SetupStage fallbackStage, string actionOverride,
            int? stepOverride)
        {
            InstallFailure failure = InstallFailureClassifier.Classify(ex, fallbackStage);
            if (!string.IsNullOrWhiteSpace(actionOverride))
            {
                failure.StageAction = actionOverride;
            }
            if (stepOverride.HasValue)
            {
                failure.Stage = (SetupStage)stepOverride.Value;
            }

            lastInstallFailure = failure;
            if (string.IsNullOrWhiteSpace(lastInstallOperationId))
            {
                lastInstallOperationId = DiagnosticsLog.LastOperationId;
            }
            int percent = currentEnginePercent;
            string previous = null;
            bool environmentFailure = string.IsNullOrWhiteSpace(actionOverride);
            if (environmentFailure && tracker != null)
            {
                SetupProgressSnapshot snapshot = tracker.Fail((int)failure.Stage, failure.PopupText);
                percent = snapshot.Percent;
                previous = snapshot.Previous;
                lastInstallStep = (int)failure.Stage;
            }
            string header = environmentFailure
                ? "失败于第 " + (int)failure.Stage + " / " + SetupSteps.Count + " 步　" +
                    SetupSteps.FailedAction((int)failure.Stage) + "　约 " + percent + "%"
                : "失败于" + actionOverride + "　约 " + percent + "%";
            lastFailureHeader = header;
            DiagnosticsLog.Error(DiagnosticsArea.Environment,
                environmentFailure ? "安装 Basalt 环境" : "在线安装",
                failure.StageTitle, failure.PopupText, ex, failure.Domain, failure.Code,
                failure.DiagnosticSummary(), lastInstallOperationId);
            FailureDialog.Show(this, failure, header, lastInstallOperationId,
                DiagnosticsLog.LauncherLogPath(installTarget));
            RestoreEnvironmentActions();
        }

        private void PauseInstall()
        {
            if (!installing || committingEngine || setupOperation == null || installPaused || installCanceled) return;
            installPaused = true;
            pausedTarget = installTarget;
            setupOperation.Pause();
            ShowInlineProgress("正在暂停 · " + currentEnginePercent + "%",
                "正在停止接收数据，已下载的部分会保留。", null,
                currentEnginePercent, false, false);
        }

        private async Task ResumeInstallAsync()
        {
            if (!installPaused || installing) return;
            installPaused = false;
            if (installButton != null) installButton.Enabled = true;
            if (!string.IsNullOrWhiteSpace(pausedTarget) && rootBox != null)
            {
                rootBox.Text = pausedTarget;
            }
            ShowInlineProgress("正在继续配置…", "重新连接下载源", null,
                currentEnginePercent, false, false);
            if (pausedInstallKind == 1)
            {
                await InstallEnvironmentAsync(true);
            }
            else
            {
                await InstallOnlineAsync(true);
            }
        }

        private void ShowPausedState()
        {
            installing = false;
            installPaused = true;
            SetInstalling(false);
            if (installButton != null) installButton.Enabled = false;
            ShowInlineProgress("配置已暂停 · " + currentEnginePercent + "%",
                "下载进度会保留。点“继续”从当前步骤重新开始，点“取消”放弃本次配置。",
                null, currentEnginePercent, true, true);
        }

        private void CancelInstall()
        {
            if (committingEngine || (!installing && !installPaused)) return;
            installCanceled = true;
            installPaused = false;
            if (setupOperation != null) setupOperation.Cancel();
            ShowInlineProgress("正在取消配置…", "正在停止任务并清理临时文件", null,
                null, false, false);
            if (!installing)
            {
                CompleteCancel();
            }
        }

        private void CompleteCancel()
        {
            bool wasRunning = installing;
            installCanceled = false;
            installPaused = false;
            installing = false;
            SetInstalling(false);
            if (installButton != null) installButton.Enabled = true;
            RestoreEnvironmentActions();
            // Active installs refresh in finally. Cancelling a paused install has no pending finally.
            if (!wasRunning) RefreshEnvironment();
            if (progressLabel != null) progressLabel.Visible = false;
            if (progressBar != null) progressBar.Visible = false;
            lastInstallFailure = null;
            lastFailureHeader = "";
            if (!string.IsNullOrWhiteSpace(installTarget))
            {
                BasaltUpdater.DiscardStaging(installTarget);
            }
            DiagnosticsLog.Info(DiagnosticsArea.Environment, "配置 Basalt", "取消",
                string.IsNullOrWhiteSpace(installTarget) ? "用户取消了本次配置" : installTarget);
        }

        private void HideProgressPanel()
        {
            if (!installing && !installPaused)
            {
                RestoreEnvironmentActions();
            }
        }

        private string ResolveInstallTarget()
        {
            string target = rootBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(target))
            {
                using (var dialog = new FolderBrowserDialog())
                {
                    dialog.Description = "选择 Basalt 安装目录（建议空目录）";
                    dialog.ShowNewFolderButton = true;
                    dialog.SelectedPath = launcherDir;
                    if (dialog.ShowDialog(this) != DialogResult.OK)
                    {
                        return null;
                    }
                    target = dialog.SelectedPath;
                    rootBox.Text = target;
                }
            }

            try
            {
                target = Path.GetFullPath(target);
                if (File.Exists(target))
                {
                    MessageBox.Show(this, "这个路径是文件，不是目录。", "配置 Basalt",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return null;
                }
                if (Directory.Exists(target) && !IsBasaltRoot(target))
                {
                    string nested = FindNestedBasaltRoot(target);
                    if (!string.IsNullOrWhiteSpace(nested))
                    {
                        target = nested;
                        resolvingRootFolder = true;
                        try
                        {
                            rootBox.Text = nested;
                        }
                        finally
                        {
                            resolvingRootFolder = false;
                        }
                    }
                    else
                    {
                        int entries = Directory.GetFileSystemEntries(target).Length;
                        if (entries > 0)
                        {
                            DialogResult answer = MessageBox.Show(this,
                                "所选目录不是空的，也不是 Basalt 目录：\n" + target +
                                "\n\n是否在它下面创建 Basalt 子目录再安装？",
                                "配置 Basalt", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                            if (answer == DialogResult.Cancel)
                            {
                                return null;
                            }
                            if (answer == DialogResult.No)
                            {
                                return null;
                            }
                            target = Path.Combine(target, "Basalt");
                        }
                    }
                }
                Directory.CreateDirectory(target);
                return target;
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "无法使用这个目录：" + ex.Message, "配置 Basalt",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return null;
            }
        }

        private void SetInstalling(bool value)
        {
            if (browseButton != null) browseButton.Enabled = !value;
            if (installButton != null) installButton.Enabled = !value;
            if (rescanButton != null) rescanButton.Enabled = !value;
            if (openRootButton != null) openRootButton.Enabled = !value;
            if (modelSelect != null) modelSelect.Enabled = !value;
            if (value)
            {
                ++environmentGeneration;
                InvalidateRuntimeStatusCache();
            }
            if (downloadButton != null) downloadButton.Enabled = false;
            if (finishButton != null) finishButton.Enabled = false;
            if (rootBox != null) rootBox.ReadOnly = value;
            if (tuningButton != null) tuningButton.Enabled = !value;
            if (langButton != null) langButton.Enabled = !value;
            if (progressBar != null)
            {
                if (value) progressBar.ShowProgress(null);
                else if (!installCompleted && !installPaused) progressBar.HideProgress();
            }
        }

        private void ShowProgress(int? percent)
        {
            if (progressBar == null)
            {
                return;
            }
            progressBar.ShowProgress(percent);
        }

        private static void SetStatus(Label label, bool ok, string text, bool required)
        {
            if (label == null)
            {
                return;
            }
            if (ok)
            {
                label.Text = "✓ " + text;
                label.ForeColor = Color.FromArgb(78, 211, 154);
            }
            else
            {
                label.Text = (required ? "✗ " : "○ ") + text;
                label.ForeColor = required
                    ? Color.FromArgb(224, 132, 132)
                    : Color.FromArgb(150, 162, 176);
            }
        }

        private static bool IsBasaltRoot(string path)
        {
            try
            {
                return !string.IsNullOrWhiteSpace(path) &&
                    File.Exists(Path.Combine(Path.GetFullPath(path), "bin", "basalt.exe")) &&
                    Directory.Exists(Path.Combine(path, "serve")) &&
                    File.Exists(Path.Combine(path, "requirements.txt"));
            }
            catch
            {
                return false;
            }
        }

        private static string FindNestedBasaltRoot(string parent)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(parent)) return null;
                string full = Path.GetFullPath(parent);
                if (!Directory.Exists(full)) return null;
                string volumeRoot = Path.GetPathRoot(full);
                if (!string.IsNullOrWhiteSpace(volumeRoot) &&
                    string.Equals(full.TrimEnd('\\'), volumeRoot.TrimEnd('\\'),
                        StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                var candidates = new List<string>();
                CollectNestedBasaltRoots(full, 0, candidates);
                if (candidates.Count == 0) return null;

                foreach (string child in candidates)
                {
                    if (string.Equals(Path.GetFileName(child), "Basalt",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        return child;
                    }
                }
                return candidates.Count == 1 ? candidates[0] : null;
            }
            catch
            {
                return null;
            }
        }

        private static void CollectNestedBasaltRoots(string dir, int depth, List<string> candidates)
        {
            if (depth > 4 || candidates.Count > 8) return;

            string[] children;
            try
            {
                children = Directory.GetDirectories(dir);
            }
            catch
            {
                return;
            }

            bool singleChild = children.Length == 1;
            foreach (string child in children)
            {
                if (IsBasaltRoot(child))
                {
                    if (!candidates.Contains(child)) candidates.Add(child);
                    continue;
                }
                if (depth >= 4) continue;

                string name = Path.GetFileName(child);
                bool namedBasalt = name.IndexOf("basalt",
                    StringComparison.OrdinalIgnoreCase) >= 0;
                if (!singleChild && !namedBasalt) continue;

                try
                {
                    if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }
                }
                catch
                {
                    continue;
                }
                CollectNestedBasaltRoots(child, depth + 1, candidates);
            }
        }

        private static bool PortOpen()
        {
            try
            {
                using (var client = new TcpClient())
                {
                    IAsyncResult ar = client.BeginConnect("127.0.0.1", ServerEndpoint.Port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(700))
                    {
                        return false;
                    }
                    client.EndConnect(ar);
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        private void ShowManualSetupHelp()
        {
            string root = rootBox.Text.Trim();
            string models = string.IsNullOrWhiteSpace(root)
                ? "<Basalt 根目录>\\models"
                : Path.Combine(root, "models");
            MessageBox.Show(this,
                "手动配置建议按这个顺序：\n\n" +
                "1. 先新建或选一个固定目录作为 Basalt 根目录，例如 D:\\Basalt。\n" +
                "   不要直接用下载文件夹或临时目录，后面也不要再移动、改名，\n" +
                "   否则配置里保存的路径会失效。\n\n" +
                "2. 下载 Basalt Windows x64 压缩包，直接放进刚才确定的目录即可。\n" +
                "   向导会自动检测并解压官方 ZIP；也可以手动解压。\n" +
                "   压缩包可能自带一层 basalt-v... 目录，向导会自动向下识别；\n" +
                "   只要最终能找到 bin\\basalt.exe 即可，不要手动再套一层。\n\n" +
                "3. 配置 Python 环境：\n" +
                "   回到本窗口点“安装 Python 环境”或“修复 / 更新环境”；\n" +
                "   也可以自行准备 Python 3.12 或更高版本（x64）和 requirements.txt 里的依赖，\n" +
                "   放在该目录的 .venv 下。\n\n" +
                "4. 把 .basalt 模型文件放进该目录的 models 文件夹。\n" +
                "   不需要手动修改 JSON 配置。\n\n" +
                "5. 回到本窗口，在“运行环境”里选择这个目录；\n" +
                "   模型会自动出现在列表里，保存配置即可。\n\n" +
                "当前模型目录：\n" + models,
                "手动配置说明", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private static void OpenExternal(string url)
        {
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch
            {
            }
        }

        private void OpenLog()
        {
            try
            {
                string root = rootBox == null ? "" : rootBox.Text.Trim();
                LogTableForm.Show(this, null, DiagnosticsLog.LauncherLogPath(root));
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Basalt 控制台",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void OpenFolder(string path)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
                {
                    MessageBox.Show(this, "目录不存在。", "配置 Basalt",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "配置 Basalt",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private static string DescribeInstallError(Exception exception)
        {
            Exception current = exception;
            while (current != null)
            {
                var web = current as WebException;
                if (web != null)
                {
                    var response = web.Response as HttpWebResponse;
                    if (response != null && response.StatusCode == HttpStatusCode.Forbidden)
                    {
                        return "GitHub 请求受限（403，匿名限流）";
                    }
                    if (web.Status == WebExceptionStatus.Timeout)
                    {
                        return "连接 GitHub 超时";
                    }
                    if (web.Status == WebExceptionStatus.NameResolutionFailure ||
                        web.Status == WebExceptionStatus.ConnectFailure ||
                        web.Status == WebExceptionStatus.ProxyNameResolutionFailure)
                    {
                        return "网络不可达，无法连接 GitHub";
                    }
                    return "无法连接 GitHub";
                }
                current = current.InnerException;
            }
            return exception == null ? "未知错误" : exception.Message;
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

        private Label AddStatus(Control parent, string text, int x, int y, int w)
        {
            return AddLabel(parent, text, x, y, w, 20, 7.3F,
                Color.FromArgb(126, 139, 153), false);
        }

        private void AddStep(Control parent, string number, int x, int y)
        {
            Label label = AddLabel(parent, number, x, y, 24, 24, 12F,
                Color.FromArgb(240, 166, 58), true);
            label.TextAlign = ContentAlignment.MiddleCenter;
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
            Rectangle rect = ClientRectangle;
            if (rect.Width <= 0 || rect.Height <= 0)
            {
                return;
            }
            using (var backdrop = new LinearGradientBrush(rect,
                       Color.FromArgb(11, 15, 21), Color.FromArgb(16, 22, 30), 90f))
            {
                e.Graphics.FillRectangle(backdrop, rect);
            }
            using (var glowPath = new GraphicsPath())
            {
                glowPath.AddEllipse(-210, -260, 760, 560);
                using (var glow = new PathGradientBrush(glowPath))
                {
                    glow.CenterColor = Color.FromArgb(26, 240, 166, 58);
                    glow.SurroundColors = new[] { Color.Transparent };
                    e.Graphics.FillPath(glow, glowPath);
                }
            }
        }

        private FlatButton MakeLanguageButton(string text, int x, int y, int width)
        {
            var button = new FlatButton();
            button.Location = new Point(x, y);
            button.Size = new Size(width, 24);
            button.Font = new Font("Microsoft YaHei UI", 8.1F,
                FontStyle.Bold, GraphicsUnit.Point);
            button.NormalBack = Color.FromArgb(15, 21, 29);
            button.HoverBack = Color.FromArgb(29, 38, 48);
            button.PressedBack = Color.FromArgb(12, 17, 23);
            button.BorderColor = Color.FromArgb(44, 55, 68);
            button.ForeColor = Color.FromArgb(150, 162, 175);
            button.Text = text;
            button.Cursor = Cursors.Hand;
            return button;
        }

        private void SetLanguage(bool english)
        {
            if (UiLanguage.English == english)
            {
                return;
            }
            UiLanguage.English = english;
            UiLanguage.Apply(this);
            RefreshEnvironment();
            RefreshModelChoices();
            UpdateLanguageButton();
            UiLanguage.Save(LauncherStorage.PrefsWritePath);
        }

        private void UpdateLanguageButton()
        {
            if (langButton == null)
            {
                return;
            }
            langButton.Text = UiLanguage.English ? "EN" : "中文";
            langButton.NormalBack = Color.FromArgb(240, 166, 58);
            langButton.HoverBack = Color.FromArgb(247, 181, 80);
            langButton.PressedBack = Color.FromArgb(224, 150, 43);
            langButton.BorderColor = Color.FromArgb(246, 181, 84);
            langButton.ForeColor = Color.FromArgb(27, 20, 9);
            langButton.Invalidate();
        }
    }

    internal sealed class SetupSelect : Control
    {
        private bool pressed;
        private float hoverT;
        private float pressT;

        public SetupSelect()
        {
            SetStyle(ControlStyles.UserPaint |
                     ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw |
                     ControlStyles.SupportsTransparentBackColor |
                     ControlStyles.Selectable, true);
            BackColor = Color.Transparent;
            TabStop = true;
            Cursor = Cursors.Hand;
            Size = new Size(240, 30);
        }

        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            UiMotion.Animate(this, "select-hover", hoverT, 1f, 140, delegate(float value)
            {
                hoverT = value;
                Invalidate();
            });
            base.OnMouseEnter(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            pressed = false;
            UiMotion.Animate(this, "select-hover", hoverT, 0f, 180, delegate(float value)
            {
                hoverT = value;
                Invalidate();
            });
            UiMotion.Animate(this, "select-press", pressT, 0f, 110, delegate(float value)
            {
                pressT = value;
                Invalidate();
            });
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs mevent)
        {
            if (mevent.Button == MouseButtons.Left)
            {
                pressed = true;
                UiMotion.Animate(this, "select-press", pressT, 1f, 80, delegate(float value)
                {
                    pressT = value;
                    Invalidate();
                });
            }
            base.OnMouseDown(mevent);
        }

        protected override void OnMouseUp(MouseEventArgs mevent)
        {
            if (mevent.Button == MouseButtons.Left)
            {
                pressed = false;
                UiMotion.Animate(this, "select-press", pressT, 0f, 130, delegate(float value)
                {
                    pressT = value;
                    Invalidate();
                });
            }
            base.OnMouseUp(mevent);
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            if (!Capture && (pressed || pressT > 0.01f))
            {
                pressed = false;
                UiMotion.Animate(this, "select-press", pressT, 0f, 130, delegate(float value)
                {
                    pressT = value;
                    Invalidate();
                });
            }
            base.OnMouseCaptureChanged(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            float scale = UiScale.For(this);
            Rectangle rect = new Rectangle(0, 0, Width - 1, Height - 1);
            int radius = Math.Max(7, (int)Math.Round(9 * scale));
            Color back;
            Color border;
            if (!Enabled)
            {
                back = Color.FromArgb(20, 26, 33);
                border = Color.FromArgb(37, 46, 57);
            }
            else
            {
                back = UiMotion.Blend(Color.FromArgb(13, 19, 26),
                    Color.FromArgb(22, 30, 39), hoverT);
                if (pressT > 0f)
                {
                    back = UiMotion.Blend(back, Color.FromArgb(23, 31, 40), pressT);
                }
                border = UiMotion.Blend(Color.FromArgb(48, 61, 75),
                    Color.FromArgb(74, 92, 111), hoverT);
                if (pressT > 0f)
                {
                    border = UiMotion.Blend(border, Color.FromArgb(58, 73, 90), pressT);
                }
            }

            using (GraphicsPath path = CardPanel.RoundRect(rect, radius))
            using (var fill = new SolidBrush(back))
            using (var pen = new Pen(border, Math.Max(1f, scale * 0.9f)))
            {
                e.Graphics.FillPath(fill, path);
                e.Graphics.DrawPath(pen, path);
            }

            int arrowWidth = (int)Math.Round(28 * scale);
            Rectangle textRect = new Rectangle(
                (int)Math.Round(12 * scale),
                (int)Math.Round(2 * scale),
                Math.Max(10, Width - arrowWidth - (int)Math.Round(16 * scale)),
                Height - (int)Math.Round(4 * scale));
            TextRenderer.DrawText(e.Graphics, Text, Font, textRect,
                Enabled ? Color.FromArgb(231, 237, 243) : Color.FromArgb(96, 108, 122),
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix |
                TextFormatFlags.SingleLine);

            int cx = Width - (int)Math.Round(14 * scale);
            int cy = Height / 2;
            int half = Math.Max(3, (int)Math.Round(4 * scale));
            using (var pen = new Pen(Enabled ? Color.FromArgb(174, 186, 199) : Color.FromArgb(88, 100, 114),
                       Math.Max(1.4f, scale * 1.1f)))
            {
                e.Graphics.DrawLine(pen, cx - half, cy - half / 2, cx, cy + half / 2 + 1);
                e.Graphics.DrawLine(pen, cx, cy + half / 2 + 1, cx + half, cy - half / 2);
            }
        }
    }

    internal sealed class SetupProgressBar : Control
    {
        private readonly System.Windows.Forms.Timer timer;
        private const int SweepDuration = 1400;
        private long sweepTick;
        private double sweepElapsed;
        private int? percent;
        private float displayValue;

        internal bool FailureTint { get; set; }

        public SetupProgressBar()
        {
            SetStyle(ControlStyles.UserPaint |
                     ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw |
                     ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Height = 8;
            timer = new System.Windows.Forms.Timer();
            timer.Interval = 16;
            timer.Tick += delegate
            {
                long now = Stopwatch.GetTimestamp();
                double step = (now - sweepTick) * 1000.0 / Stopwatch.Frequency;
                sweepTick = now;
                sweepElapsed = (sweepElapsed + Math.Min(step, 26)) % SweepDuration;
                Invalidate();
            };
        }

        internal void ShowProgress(int? next)
        {
            if (next.HasValue) next = Math.Max(0, Math.Min(100, next.Value));
            bool modeChanged = next.HasValue != percent.HasValue;
            bool valueChanged = next != percent;
            bool firstFrame = !Visible;
            percent = next;
            if (modeChanged || firstFrame)
            {
                UiMotion.Stop(this, "setup-progress");
                displayValue = next.GetValueOrDefault();
                sweepElapsed = 0;
                Visible = true;
                SyncSweep();
                Invalidate();
            }
            else if (next.HasValue && valueChanged)
            {
                UiMotion.Animate(this, "setup-progress", displayValue, next.Value, 190,
                    delegate(float progress)
                    {
                        displayValue = progress;
                        Invalidate();
                    });
            }
        }

        internal void HideProgress()
        {
            UiMotion.Stop(this, "setup-progress");
            Visible = false;
            percent = null;
            displayValue = 0;
            sweepElapsed = 0;
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (!Visible)
            {
                UiMotion.Stop(this, "setup-progress");
                displayValue = percent.GetValueOrDefault();
            }
            SyncSweep();
        }

        private void SyncSweep()
        {
            if (timer == null) return;
            if (!percent.HasValue && Visible && UiMotion.Enabled)
            {
                sweepTick = Stopwatch.GetTimestamp();
                timer.Start();
            }
            else
            {
                timer.Stop();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width <= 1 || Height <= 1) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle rect = new Rectangle(0, 0, Width - 1, Height - 1);
            int radius = Math.Max(3, Height / 2);
            using (GraphicsPath path = CardPanel.RoundRect(rect, radius))
            using (var track = new SolidBrush(Color.FromArgb(36, 46, 58)))
            {
                e.Graphics.FillPath(track, path);
                e.Graphics.SetClip(path);

                float segment = percent.HasValue
                    ? (Width - 1) * (displayValue / 100f)
                    : Math.Min(Width - 1, Math.Max(30f, Width * 0.28f));
                float x = 0;
                if (!percent.HasValue)
                {
                    x = timer.Enabled
                        ? (float)(sweepElapsed / SweepDuration) * (Width + segment) - segment
                        : (Width - segment) / 2f;
                }
                if (segment > 0)
                {
                    var fill = new RectangleF(x, 1, segment, Math.Max(1, Height - 2));
                    using (var brush = new LinearGradientBrush(
                        new Rectangle(0, 0, Math.Max(1, Width), Math.Max(1, Height)),
                        FailureTint ? Color.FromArgb(170, 92, 92) : Color.FromArgb(201, 161, 96),
                        FailureTint ? Color.FromArgb(214, 122, 122) : Color.FromArgb(240, 183, 92),
                        LinearGradientMode.Horizontal))
                    {
                        e.Graphics.FillRectangle(brush, fill);
                    }
                }
                e.Graphics.ResetClip();
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && timer != null)
            {
                UiMotion.Stop(this, "setup-progress");
                timer.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class SetupInput : Control
    {
        private static readonly Color InputBack = Color.FromArgb(22, 30, 39);
        private readonly TextBox textBox;
        private float hoverT;
        private float focusT;

        public SetupInput()
        {
            SetStyle(ControlStyles.UserPaint |
                     ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw |
                     ControlStyles.SupportsTransparentBackColor |
                     ControlStyles.Selectable, true);
            BackColor = Color.Transparent;
            TabStop = true;
            Cursor = Cursors.IBeam;
            Size = new Size(240, 30);

            textBox = new TextBox();
            textBox.AutoSize = false;
            textBox.BorderStyle = BorderStyle.None;
            textBox.BackColor = InputBack;
            textBox.ForeColor = Color.FromArgb(231, 237, 243);
            textBox.Font = new Font("Microsoft YaHei UI", 8.8F,
                FontStyle.Regular, GraphicsUnit.Point);
            textBox.TabStop = true;
            textBox.GotFocus += delegate
            {
                UiMotion.Animate(this, "input-focus", focusT, 1f, 160, delegate(float value)
                {
                    focusT = value;
                    Invalidate();
                });
            };
            textBox.LostFocus += delegate
            {
                UiMotion.Animate(this, "input-focus", focusT, 0f, 200, delegate(float value)
                {
                    focusT = value;
                    Invalidate();
                });
            };
            textBox.TextChanged += delegate { OnTextChanged(EventArgs.Empty); Invalidate(); };
            Controls.Add(textBox);
            textBox.Visible = true;
        }

        public override string Text
        {
            get { return textBox.Text; }
            set { textBox.Text = value; }
        }

        public int SelectionStart
        {
            get { return textBox.SelectionStart; }
            set { textBox.SelectionStart = value; }
        }

        public int SelectionLength
        {
            get { return textBox.SelectionLength; }
            set { textBox.SelectionLength = value; }
        }

        public bool ReadOnly
        {
            get { return textBox.ReadOnly; }
            set { textBox.ReadOnly = value; }
        }

        public int MaxLength
        {
            get { return textBox.MaxLength; }
            set { textBox.MaxLength = value; }
        }

        public void RefreshLayout()
        {
            LayoutTextBox();
        }

        protected override void OnFontChanged(EventArgs e)
        {
            base.OnFontChanged(e);
            if (textBox != null)
            {
                textBox.Font = Font;
                LayoutTextBox();
            }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            LayoutTextBox();
        }

        protected override void ScaleControl(SizeF factor, BoundsSpecified specified)
        {
            base.ScaleControl(factor, specified);
            if (textBox != null)
            {
                LayoutTextBox();
            }
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            if (textBox != null)
            {
                textBox.Enabled = Enabled;
                textBox.BackColor = Enabled
                    ? InputBack
                    : Color.FromArgb(20, 26, 33);
            }
            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            UiMotion.Animate(this, "input-hover", hoverT, 1f, 140, delegate(float value)
            {
                hoverT = value;
                Invalidate();
            });
            base.OnMouseEnter(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            UiMotion.Animate(this, "input-hover", hoverT, 0f, 180, delegate(float value)
            {
                hoverT = value;
                Invalidate();
            });
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            textBox.Visible = true;
            textBox.Focus();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            float scale = UiScale.For(this);
            Rectangle rect = new Rectangle(0, 0, Width - 1, Height - 1);
            int radius = Math.Max(7, (int)Math.Round(9 * scale));
            Color back = !Enabled
                ? Color.FromArgb(20, 26, 33)
                : InputBack;
            Color border;
            if (!Enabled)
            {
                border = Color.FromArgb(37, 46, 57);
            }
            else
            {
                border = UiMotion.Blend(Color.FromArgb(48, 61, 75),
                    Color.FromArgb(74, 92, 111), hoverT);
                border = UiMotion.Blend(border,
                    Color.FromArgb(201, 161, 96), focusT);
            }

            using (GraphicsPath path = CardPanel.RoundRect(rect, radius))
            using (var fill = new SolidBrush(back))
            using (var pen = new Pen(border, Math.Max(1f, scale * 0.9f)))
            {
                e.Graphics.FillPath(fill, path);
                e.Graphics.DrawPath(pen, path);
            }
        }

        private void LayoutTextBox()
        {
            if (textBox == null || Width <= 0 || Height <= 0)
            {
                return;
            }
            float scale = UiScale.For(this);
            int pad = Math.Max(8, (int)Math.Round(8 * scale));
            int maxBoxHeight = Math.Max(20, Height - Math.Max(2, (int)Math.Round(2 * scale)));
            int boxHeight = Math.Min(Math.Max(20, textBox.PreferredHeight + 2), maxBoxHeight);
            textBox.Height = boxHeight;
            int top = Math.Max(0, (Height - boxHeight) / 2);
            textBox.Location = new Point(pad, top);
            textBox.Width = Math.Max(10, Width - pad * 2 - Math.Max(2, (int)Math.Round(2 * scale)));
        }
    }

    internal sealed class SetupModelEntry
    {
        public readonly string Path;
        public readonly string Alias;
        public readonly long Size;

        public SetupModelEntry(string path, string alias, long size)
        {
            Path = path;
            Alias = alias;
            Size = size;
        }

        public override string ToString()
        {
            double gib = Size / 1024d / 1024d / 1024d;
            string size = gib >= 1 ? gib.ToString("F1") + " GB" : (Size / 1048576d).ToString("F0") + " MB";
            return Alias + "   ·   " + size;
        }
    }
}
