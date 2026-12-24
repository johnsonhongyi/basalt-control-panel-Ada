using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

[assembly: AssemblyTitle("Basalt Control Panel")]
[assembly: AssemblyDescription("Start, stop, switch context, unload and monitor Basalt Qwen4-35B-A3B")]
[assembly: AssemblyProduct("Basalt")]
[assembly: AssemblyCompany("Local")]
[assembly: AssemblyVersion("3.2.0.0")]
[assembly: AssemblyFileVersion("3.2.0.0")]

namespace BasaltLauncher
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            TryEnablePerMonitorDpi();
            // Must run before anything writes to Path.GetTempPath(): a
            // read-only system TEMP would otherwise break downloads, the LAN
            // key file and the CUDA probe with access-denied errors.
            RuntimeEnvironment.EnsureWritableTemp();
            try
            {
                // Windows 10/11 .NET 4.8 usually defaults to system TLS, but
                // some managed/older images still start at TLS 1.0. GitHub,
                // Hugging Face and PyPI all require TLS 1.2+.
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            }
            catch
            {
            }

            bool created;
            string mutexName = "BasaltControlPanel_SingleInstance_v3";
#if BASALT_GPU_SIMULATION
            mutexName += "_gpu_sim";
            GpuInfo.SimulationMode = true;
#endif
            using (var mutex = new Mutex(true, mutexName, out created))
            {
                if (!created)
                {
                    BringExistingToFront();
                    return;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e)
                {
                    HandleUnhandled(e.Exception, "界面线程");
                };
                AppDomain.CurrentDomain.UnhandledException +=
                    delegate(object sender, UnhandledExceptionEventArgs e)
                    {
                        HandleUnhandled(e.ExceptionObject as Exception, "后台线程");
                    };
                DiagnosticsLog.Info(DiagnosticsArea.Startup, "启动控制台", "版本",
                    "Basalt 控制台 " + LauncherUpdateChecker.CurrentVersion +
                    " · 会话 " + DiagnosticsLog.SessionId);
                Application.Run(new ControlForm());
            }
        }

        private static void HandleUnhandled(Exception error, string thread)
        {
            try
            {
                DiagnosticsLog.Error(DiagnosticsArea.Ui, "未处理异常", thread,
                    error == null ? "未知异常" : error.Message, error);
            }
            catch
            {
            }
            if (error == null) return;
            try
            {
                MessageBox.Show(
                    "程序遇到一个未处理的错误：" + error.Message +
                    "\n\n详细信息已写入运行日志。可以打开“配置向导”，点“运行日志”查看。",
                    "Basalt 控制台", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            catch
            {
            }
        }

        private static void TryEnablePerMonitorDpi()
        {
            try
            {
                SetProcessDpiAwarenessContext(new IntPtr(-4)); // PER_MONITOR_AWARE_V2
            }
            catch
            {
            }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

        internal static void OpenBrowser()
        {
            try
            {
                var psi = new ProcessStartInfo(ServerEndpoint.BaseUrl + "/");
                psi.UseShellExecute = true;
                Process.Start(psi);
            }
            catch
            {
            }
        }

        private static void BringExistingToFront()
        {
            IntPtr hwnd = FindWindow(null, "Basalt 控制台");
            if (hwnd == IntPtr.Zero)
            {
                hwnd = FindWindow(null, "Basalt 512K 控制台");
            }
            if (hwnd != IntPtr.Zero)
            {
                ShowWindow(hwnd, 9);
                SetForegroundWindow(hwnd);
            }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Auto)]
        private static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);
    }

    internal sealed class ControlForm : ScaledForm
    {
        private readonly List<ContextOption> Contexts = BuildContextOptions();

        private static List<ContextOption> BuildContextOptions()
        {
            var list = new List<ContextOption>();
            for (int i = 0; i < SetupWizardForm.ContextLabels.Length; i++)
            {
                list.Add(new ContextOption(
                    SetupWizardForm.ContextLabels[i],
                    SetupWizardForm.ContextConfigs[i],
                    SetupWizardForm.ContextTokens[i]));
            }
            return list;
        }

        private string root;
        private readonly string launcherDir;
        private readonly string prefsPath;
        private readonly string pathsPath;
        private readonly Label detailLabel;
        private readonly Label prefillNoteLabel;
        private readonly StartupProgressBar startupProgress;
        private readonly PhaseReadout phaseReadout;
        private readonly StatusDot statusDot;
        private readonly Label titleLabel;
        private readonly Panel headerDivider;
        private readonly CardPanel mainCard;
        private readonly Panel mainCardDivider;
        private readonly Label addressLabel;
        private readonly MetricTile ramMetric;
        private readonly MetricTile expertMetric;
        private readonly MetricTile backgroundMetric;
        private readonly MetricTile cpuMetric;
        private readonly MetricTile vramMetric;
        private readonly MetricTile gpuMetric;
        private readonly MetricTile gpuPowerMetric;
        private readonly MetricTile gpuTempMetric;
        private readonly GpuMonitorTile gpuMonitor;
        private bool dualGpuView;
        private readonly MiniToggle openWebToggle;
        private readonly FlatButton lanShareButton;
        private readonly Label footerLabel;
        private readonly ToolTip footerTip;
        private readonly Label modelSubtitle;
        private readonly FlatButton startButton;
        private readonly FlatButton gpuButton;
        private readonly FlatButton agentButton;
        private readonly FlatButton openButton;
        private readonly FlatButton launcherUpdateButton;
        private readonly FlatButton updateButton;
        private readonly LinkLabel launcherUpdateNotice;
        private readonly FlatButton autoUpdateButton;
        private readonly FlatButton restoreEngineButton;
        private readonly FlatButton autoStopButton;
        private readonly FlatButton memoryCleanButton;
        private readonly FlatButton setupButton;
        private readonly ContextChip contextChip;
        private readonly FlatButton modelButton;
        private ContextSelectorPopup contextPopup;
        private readonly System.Windows.Forms.Timer pollTimer;
        private string localBasaltVersion;
        private string latestReleaseTag;
        private DateTime? latestBasaltPublishedAt;
        private bool basaltUpdateAvailable;
        private DateTime lastBasaltUpdateCheckUtc;
        private static readonly TimeSpan BasaltUpdateCheckInterval = TimeSpan.FromHours(24);
        private const int BasaltUpdateCheckTimeoutMs = 15000;
        private const int LauncherUpdateCheckTimeoutMs = 12000;
        private LauncherReleaseInfo pendingLauncherUpdate;
        private bool updateCheckRunning;
        private bool updateCheckFailed;
        private bool updateInProgress;
        private bool launcherUpdateCheckRunning;
        private bool launcherUpdateInProgress;
        private bool launcherUpdateButtonActive;
        private bool launcherUpdateCheckFailed;
        private int launcherStatusRevision;
        private int basaltStatusRevision;

        private bool refreshing;
        private bool busy;
        private bool running;
        private bool loaded;
        private bool requestBusy;
        private bool idleMetricsInitialized;
        private int selectedContext = SetupWizardForm.DefaultContextIndex;
        private string modelId = "Qwen4-35B-A3B";
        private string modelDisplayName = "Qwen4-35B-A3B-NVFP4";
        private string selectedModelPath;
        private bool openWebOnStart;
        private bool lanShareEnabled;
        private string lanApiKey;
        private string lanCredentialWarning;
        private bool lanServiceShareEnabled;
        private string lanServiceApiKey;
        private bool lanServiceStateKnown;
        private List<int> gpuCardPreference;
        private List<string> gpuCardUuidPreference;
        private string gpuPreferenceWarning = "";
        private string lanKeyFilePath;
        private bool lanDialogOpening;
        private string selectedModelAlias;
        private int autoStopMinutes;
        private DateTime lastServiceActivityUtc;
        private DateTime nextModelCheckUtc;
        private bool checkingModels;
        private string modelNoticeFolder;

        // Unattended update state. The policy is loaded once; the runner flags
        // keep a background pass from colliding with a manual update, the
        // setup wizard, or another background pass.
        private AutoUpdatePolicy autoUpdatePolicy;
        private bool autoUpdateEngineRunning;
        private bool autoUpdateModelRunning;
        private DateTime nextEngineUpdateCheckUtc = DateTime.MinValue;
        private bool restoreEngineRunning;
        private bool restoreBackupAvailable;
        private Process serverProcess;
        private ServerState lastState;
        private AgentConfigForm agentDialog;
        private bool agentDialogOpening;
        private ModelPickerForm modelPicker;
        private bool modelPickerOpening;
        private bool setupOpen;
        private bool mainLayoutReady;
        private bool serviceDiscoveryDone;
        private Task initialRefreshTask;
        private bool initialRefreshComplete;

        public ControlForm()
            : this(null)
        {
        }

        // Test seam: the suite drives the guard hint against a fixture root
        // (a real basalt_config.json tree) without touching the user's real
        // one. A null override keeps the production resolution.
        internal ControlForm(string rootOverride)
        {
            launcherDir = LauncherStorage.LauncherDirectory;
            prefsPath = LauncherStorage.PrefsWritePath;
            pathsPath = LauncherStorage.PathsWritePath;
            root = string.IsNullOrWhiteSpace(rootOverride)
                ? ResolveBasaltRoot()
                : Path.GetFullPath(rootOverride);
            LoadPreferences();
            LoadAutoStopPreference();
            LoadAutoUpdatePolicy();
            // One-shot migration for builds without the button keeper: seed
            // the stored power-button preference from the current plan so the
            // user's configured actions survive the first plan switch.
            PowerPlan.EnsureButtonPreferenceSeeded();
            Text = "Basalt 控制台";
#if BASALT_GPU_SIMULATION
            Text = "Basalt 控制台 · GPU 模拟测试";
#endif
            ClientSize = new Size(760, 496);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.Sizable;
            MaximizeBox = true;
            MinimizeBox = true;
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

            var logoBox = new PictureBox();
            logoBox.Location = new Point(28, 15);
            logoBox.Size = new Size(60, 60);
            logoBox.SizeMode = PictureBoxSizeMode.Zoom;
            logoBox.BackColor = Color.Transparent;
            Controls.Add(logoBox);

            try
            {
                var asm = Assembly.GetExecutingAssembly();
                using (var stream = asm.GetManifestResourceStream("BasaltLauncher.icon.png"))
                {
                    if (stream != null)
                    {
                        logoBox.Image = Image.FromStream(stream);
                    }
                }
            }
            catch
            {
            }

            titleLabel = new Label();
            titleLabel.AutoSize = false;
            titleLabel.Location = new Point(104, 8);
            titleLabel.Size = new Size(470, 38);
            titleLabel.Font = new Font("Microsoft YaHei UI", 18.5F, FontStyle.Bold, GraphicsUnit.Point);
            titleLabel.ForeColor = Color.FromArgb(246, 248, 251);
            titleLabel.BackColor = Color.Transparent;
            titleLabel.Text = "Basalt 控制台";
#if BASALT_GPU_SIMULATION
            titleLabel.Text = "Basalt 控制台 · GPU 模拟";
#endif
            Controls.Add(titleLabel);

            modelSubtitle = new Label();
            modelSubtitle.AutoSize = false;
            modelSubtitle.Location = new Point(104, 46);
            modelSubtitle.Size = new Size(470, 20);
            modelSubtitle.Font = new Font("Microsoft YaHei UI", 8.5F, FontStyle.Regular, GraphicsUnit.Point);
            modelSubtitle.ForeColor = Color.FromArgb(136, 148, 162);
            modelSubtitle.BackColor = Color.Transparent;
            modelSubtitle.AutoEllipsis = true;
            modelSubtitle.Text = "Qwen4-35B-A3B   ·   NVFP4   ·   本地推理";
            if (!string.IsNullOrWhiteSpace(selectedModelPath))
            {
                modelSubtitle.Text = ModelSubtitleText();
            }
            Controls.Add(modelSubtitle);

            launcherUpdateNotice = new LinkLabel();
            launcherUpdateNotice.AutoSize = false;
            launcherUpdateNotice.AutoEllipsis = true;
            launcherUpdateNotice.Location = new Point(104, 67);
            launcherUpdateNotice.Size = new Size(470, 16);
            launcherUpdateNotice.Font = new Font("Microsoft YaHei UI", 8.0F, FontStyle.Regular, GraphicsUnit.Point);
            launcherUpdateNotice.ForeColor = Color.FromArgb(201, 161, 96);
            launcherUpdateNotice.LinkColor = Color.FromArgb(240, 166, 58);
            launcherUpdateNotice.ActiveLinkColor = Color.FromArgb(247, 183, 89);
            launcherUpdateNotice.VisitedLinkColor = Color.FromArgb(240, 166, 58);
            launcherUpdateNotice.DisabledLinkColor = Color.FromArgb(146, 158, 172);
            launcherUpdateNotice.LinkBehavior = LinkBehavior.HoverUnderline;
            launcherUpdateNotice.BackColor = Color.Transparent;
            launcherUpdateNotice.TextAlign = ContentAlignment.MiddleLeft;
            launcherUpdateNotice.Visible = false;
            launcherUpdateNotice.LinkClicked += OnUpdateNoticeLinkClicked;
            Controls.Add(launcherUpdateNotice);

            headerDivider = new Panel();
            headerDivider.Location = new Point(28, 87);
            headerDivider.Size = new Size(704, 1);
            headerDivider.BackColor = Color.FromArgb(36, 45, 56);
            Controls.Add(headerDivider);

            contextChip = new ContextChip();
            contextChip.Location = new Point(596, 10);
            contextChip.Size = new Size(136, 42);
            contextChip.Text = ContextChipLabel();
            contextChip.Cursor = Cursors.Hand;
            contextChip.Click += delegate { ShowContextMenu(); };
            Controls.Add(contextChip);



            modelButton = new FlatButton();
            modelButton.Location = new Point(596, 57);
            modelButton.Size = new Size(136, 21);
            modelButton.Font = new Font("Microsoft YaHei UI", 7.8F, FontStyle.Regular, GraphicsUnit.Point);
            modelButton.NormalBack = Color.FromArgb(12, 16, 22);
            modelButton.HoverBack = Color.FromArgb(23, 30, 38);
            modelButton.PressedBack = Color.FromArgb(17, 23, 30);
            modelButton.BorderColor = Color.Transparent;
            modelButton.ForeColor = Color.FromArgb(201, 161, 96);
            modelButton.Text = "切换模型   ›";
            modelButton.Cursor = Cursors.Hand;
            modelButton.Click += delegate { ShowModelSwitchMenu(modelButton); };
            Controls.Add(modelButton);

            mainCard = new CardPanel();
            mainCard.Location = new Point(28, 94);
            mainCard.Size = new Size(704, 272);
            mainCard.BackColor = Color.FromArgb(19, 25, 33);
            mainCard.BorderColor = Color.FromArgb(40, 51, 63);
            mainCard.Radius = 16;
            Controls.Add(mainCard);

            statusDot = new StatusDot();
            statusDot.Location = new Point(21, 27);
            statusDot.Size = new Size(20, 20);
            statusDot.DotColor = Color.FromArgb(142, 154, 168);
            mainCard.Controls.Add(statusDot);

            phaseReadout = new PhaseReadout();
            phaseReadout.Location = new Point(48, 7);
            phaseReadout.Size = new Size(664, 54);
            mainCard.Controls.Add(phaseReadout);

            detailLabel = new Label();
            detailLabel.AutoSize = false;
            detailLabel.AutoEllipsis = true;
            detailLabel.Location = new Point(48, 65);
            detailLabel.Size = new Size(299, 16);
            detailLabel.Font = new Font("Microsoft YaHei UI", 7.5F, FontStyle.Regular, GraphicsUnit.Point);
            detailLabel.ForeColor = Color.FromArgb(118, 131, 146);
            detailLabel.BackColor = Color.Transparent;
            detailLabel.Text = "正在读取 " + ServerEndpoint.Port + " 状态…";
            mainCard.Controls.Add(detailLabel);

            int prefillLeft = 48 + (int)Math.Round(664 * 280f / 590f) + 16;
            prefillNoteLabel = new Label();
            prefillNoteLabel.AutoSize = false;
            prefillNoteLabel.Location = new Point(prefillLeft, 65);
            prefillNoteLabel.Size = new Size(48 + 664 - prefillLeft, 16);
            prefillNoteLabel.Font = new Font("Microsoft YaHei UI", 7.5F, FontStyle.Regular, GraphicsUnit.Point);
            prefillNoteLabel.ForeColor = Color.FromArgb(128, 140, 153);
            prefillNoteLabel.BackColor = Color.Transparent;
            prefillNoteLabel.TextAlign = ContentAlignment.MiddleLeft;
            prefillNoteLabel.Text = "";
            mainCard.Controls.Add(prefillNoteLabel);
            prefillNoteLabel.BringToFront();

            startupProgress = new StartupProgressBar();
            startupProgress.Location = new Point(48, 82);
            startupProgress.Size = new Size(664, 3);
            startupProgress.Visible = false;
            mainCard.Controls.Add(startupProgress);

            mainCardDivider = new Panel();
            mainCardDivider.Location = new Point(24, 87);
            mainCardDivider.Size = new Size(656, 1);
            mainCardDivider.BackColor = Color.FromArgb(34, 44, 55);
            mainCard.Controls.Add(mainCardDivider);

            cpuMetric = new MetricTile("CPU 占用", "CPU");
            cpuMetric.ShowRatio = false;
            cpuMetric.ShowSparkline = true;
            cpuMetric.SparkMax = 100;
            cpuMetric.Location = new Point(24, 92);
            cpuMetric.Size = new Size(155, 72);
            mainCard.Controls.Add(cpuMetric);

            ramMetric = new MetricTile("内存", "RAM");
            ramMetric.Location = new Point(191, 92);
            ramMetric.Size = new Size(155, 72);
            mainCard.Controls.Add(ramMetric);

            gpuTempMetric = new MetricTile("GPU 温度", "GPU TEMP");
            gpuTempMetric.ShowRatio = false;
            gpuTempMetric.ShowSparkline = true;
            gpuTempMetric.SparkMax = 100;
            gpuTempMetric.Location = new Point(358, 92);
            gpuTempMetric.Size = new Size(155, 72);
            mainCard.Controls.Add(gpuTempMetric);

            backgroundMetric = new MetricTile("上下文占用", "CONTEXT USED");
            backgroundMetric.Location = new Point(525, 92);
            backgroundMetric.Size = new Size(155, 72);
            mainCard.Controls.Add(backgroundMetric);

            gpuMetric = new MetricTile("GPU 占用", "GPU");
            gpuMetric.ShowRatio = false;
            gpuMetric.ShowSparkline = true;
            gpuMetric.SparkMax = 100;
            gpuMetric.Location = new Point(24, 172);
            gpuMetric.Size = new Size(155, 72);
            mainCard.Controls.Add(gpuMetric);

            vramMetric = new MetricTile("显存", "VRAM");
            vramMetric.Location = new Point(191, 172);
            vramMetric.Size = new Size(155, 72);
            mainCard.Controls.Add(vramMetric);

            gpuPowerMetric = new MetricTile("GPU 功耗", "GPU POWER");
            gpuPowerMetric.ShowRatio = false;
            gpuPowerMetric.ShowSparkline = true;
            gpuPowerMetric.SparkMax = 300;
            gpuPowerMetric.Location = new Point(358, 172);
            gpuPowerMetric.Size = new Size(155, 72);
            mainCard.Controls.Add(gpuPowerMetric);

            expertMetric = new MetricTile("专家", "EXPERTS");
            expertMetric.Location = new Point(525, 172);
            expertMetric.Size = new Size(155, 72);
            mainCard.Controls.Add(expertMetric);

            gpuMonitor = new GpuMonitorTile();
            gpuMonitor.Location = new Point(358, 92);
            gpuMonitor.Size = new Size(310, 148);
            gpuMonitor.Visible = false;
            mainCard.Controls.Add(gpuMonitor);

            addressLabel = new Label();
            addressLabel.AutoSize = false;
            addressLabel.Location = new Point(24, 252);
            addressLabel.Size = new Size(440, 16);
            addressLabel.Font = new Font("Microsoft YaHei UI", 7.4F, FontStyle.Regular, GraphicsUnit.Point);
            addressLabel.ForeColor = Color.FromArgb(91, 103, 117);
            addressLabel.BackColor = Color.Transparent;
            addressLabel.Text = UiLanguage.T(
                ServerEndpoint.ApiBaseUrl + "    ·    关闭窗口不会释放模型",
                ServerEndpoint.ApiBaseUrl + "    ·    Closing the window keeps the model loaded");
            mainCard.Controls.Add(addressLabel);

            openWebToggle = new MiniToggle("启动时打开 Web UI");
            openWebToggle.Location = new Point(480, 240);
            openWebToggle.Size = new Size(200, 24);
            openWebToggle.Checked = openWebOnStart;
            openWebToggle.CheckedChanged += delegate
            {
                openWebOnStart = openWebToggle.Checked;
                SavePreferences();
            };
            mainCard.Controls.Add(openWebToggle);

            lanShareButton = new FlatButton();
            lanShareButton.Location = new Point(356, 240);
            lanShareButton.Size = new Size(104, 24);
            lanShareButton.Font = new Font("Microsoft YaHei UI", 7.2F, FontStyle.Regular, GraphicsUnit.Point);
            lanShareButton.NormalBack = Color.FromArgb(25, 33, 42);
            lanShareButton.HoverBack = Color.FromArgb(35, 45, 57);
            lanShareButton.PressedBack = Color.FromArgb(20, 27, 35);
            lanShareButton.BorderColor = Color.FromArgb(45, 57, 71);
            lanShareButton.ForeColor = Color.FromArgb(166, 178, 191);
            lanShareButton.Cursor = Cursors.Hand;
            lanShareButton.Click += async delegate { await ShowLanShareDialogAsync(); };
            mainCard.Controls.Add(lanShareButton);
            UpdateLanShareButton();

            startButton = MakeButton(UiLanguage.T("启动服务", "Start service"), 28, 388, 168, Color.FromArgb(240, 166, 58), Color.FromArgb(27, 20, 9));
            startButton.BorderColor = Color.Transparent;
            startButton.Icon = FlatIcon.Play;
            startButton.Click += async delegate { await ToggleServiceAsync(); };
            Controls.Add(startButton);

            gpuButton = MakeButton("多卡配置", 206, 388, 168, Color.FromArgb(33, 41, 51), Color.FromArgb(229, 235, 241));
            gpuButton.BorderColor = Color.FromArgb(46, 58, 71);
            gpuButton.Icon = FlatIcon.Sliders;
            gpuButton.Click += async delegate { await ShowGpuConfigAsync(); };
            Controls.Add(gpuButton);

            agentButton = MakeButton("Agent 配置", 384, 388, 168, Color.FromArgb(33, 41, 51), Color.FromArgb(229, 235, 241));
            agentButton.BorderColor = Color.FromArgb(46, 58, 71);
            agentButton.Icon = FlatIcon.Sliders;
            agentButton.Click += async delegate { await ShowAgentConfigAsync(); };
            Controls.Add(agentButton);

            openButton = MakeButton("打开 Web UI", 562, 388, 168, Color.FromArgb(33, 41, 51), Color.FromArgb(229, 235, 241));
            openButton.BorderColor = Color.FromArgb(46, 58, 71);
            openButton.Icon = FlatIcon.Globe;
            openButton.Click += delegate { Program.OpenBrowser(); };
            Controls.Add(openButton);

            launcherUpdateButton = MakeButton(LauncherUpdateLabel(), 28, 444, 160, Color.FromArgb(15, 21, 29), Color.FromArgb(146, 158, 172));
            launcherUpdateButton.BorderColor = Color.Transparent;
            launcherUpdateButton.Font = new Font("Microsoft YaHei UI", 7.2F, FontStyle.Regular, GraphicsUnit.Point);
            launcherUpdateButton.Height = 26;
            launcherUpdateButton.Click += async delegate { await OnLauncherUpdateButtonClickAsync(); };
            Controls.Add(launcherUpdateButton);

            updateButton = MakeButton(BasaltVersionLabel(), 196, 444, 160, Color.FromArgb(15, 21, 29), Color.FromArgb(146, 158, 172));
            updateButton.BorderColor = Color.Transparent;
            updateButton.Font = new Font("Microsoft YaHei UI", 7.2F, FontStyle.Regular, GraphicsUnit.Point);
            updateButton.Height = 26;
            updateButton.Click += async delegate { await OnUpdateButtonClickAsync(); };
            Controls.Add(updateButton);

            autoStopButton = MakeButton("自动停止服务", 364, 444, 112, Color.FromArgb(15, 21, 29), Color.FromArgb(146, 158, 172));
            autoStopButton.BorderColor = Color.Transparent;
            autoStopButton.Font = new Font("Microsoft YaHei UI", 7.0F, FontStyle.Regular, GraphicsUnit.Point);
            autoStopButton.Height = 26;
            autoStopButton.Click += delegate { ShowAutoStopDialog(); };
            Controls.Add(autoStopButton);
            UpdateAutoStopButton();

            // Unattended update entry. The label carries the live policy scope
            // (AutoUpdatePolicy.Describe) so the button doubles as a status
            // readout; clicking it opens the policy dialog.
            autoUpdateButton = MakeButton("无人值守 关", 484, 444, 112, Color.FromArgb(15, 21, 29), Color.FromArgb(146, 158, 172));
            autoUpdateButton.BorderColor = Color.Transparent;
            autoUpdateButton.Font = new Font("Microsoft YaHei UI", 7.0F, FontStyle.Regular, GraphicsUnit.Point);
            autoUpdateButton.Height = 26;
            autoUpdateButton.Click += delegate { ShowAutoUpdateDialog(); };
            Controls.Add(autoUpdateButton);

            // One-click engine rollback. The button is only enabled while a
            // complete pre-update backup exists under updates\backup-*; the
            // availability is refreshed by RefreshRestoreEngineButton after
            // every install, restore and startup, so the button never offers
            // a restore that would fail.
            restoreEngineButton = MakeButton(UiLanguage.T("恢复更新前引擎", "Restore previous engine"),
                28, 416, 130, Color.FromArgb(15, 21, 29), Color.FromArgb(146, 158, 172));
            restoreEngineButton.BorderColor = Color.Transparent;
            restoreEngineButton.Font = new Font("Microsoft YaHei UI", 7.0F, FontStyle.Regular, GraphicsUnit.Point);
            restoreEngineButton.Height = 24;
            restoreEngineButton.Enabled = false;
            restoreEngineButton.Click += async delegate { await RestoreEngineAsync(); };
            Controls.Add(restoreEngineButton);

            // The reserve is a soft floor, not an exit: this button is the
            // first lever when free RAM dips under it. POST /v1/trim moves
            // parked conversations to disk and gives the working set back
            // without reloading the model. ApplyResponsiveLayout repositions
            // it with the rest of the footer row.
            memoryCleanButton = MakeButton(UiLanguage.T("清理内存", "Clean memory"),
                604, 444, 84, Color.FromArgb(15, 21, 29), Color.FromArgb(146, 158, 172));
            memoryCleanButton.BorderColor = Color.Transparent;
            memoryCleanButton.Font = new Font("Microsoft YaHei UI", 7.0F, FontStyle.Regular, GraphicsUnit.Point);
            memoryCleanButton.Height = 26;
            memoryCleanButton.Click += async delegate { await OnCleanMemoryClickAsync(); };
            Controls.Add(memoryCleanButton);

            footerLabel = new Label();
            footerLabel.AutoSize = false;
            // Long status lines wrap to a second line instead of being clipped
            // with an ellipsis; the footer row is tall enough for two lines.
            footerLabel.AutoEllipsis = false;
            footerLabel.Location = new Point(604, 436);
            footerLabel.Size = new Size(90, 34);
            footerLabel.Font = new Font("Microsoft YaHei UI", 7.0F, FontStyle.Regular, GraphicsUnit.Point);
            footerLabel.ForeColor = Color.FromArgb(88, 101, 116);
            footerLabel.BackColor = Color.FromArgb(15, 21, 29);
            footerLabel.TextAlign = ContentAlignment.MiddleRight;
            footerLabel.Text = "";
            Controls.Add(footerLabel);
            footerTip = new ToolTip();
            footerLabel.TextChanged += delegate
            {
                footerTip.SetToolTip(footerLabel, footerLabel.Text);
            };

            setupButton = MakeButton("配置向导", 622, 444, 110, Color.FromArgb(15, 21, 29), Color.FromArgb(201, 161, 96));
            setupButton.BorderColor = Color.Transparent;
            setupButton.Font = new Font("Microsoft YaHei UI", 7.5F, FontStyle.Regular, GraphicsUnit.Point);
            setupButton.Height = 26;
            setupButton.Icon = FlatIcon.Sliders;
            setupButton.Click += async delegate { await ShowSetupWizardAsync(); };
            Controls.Add(setupButton);

            pollTimer = new System.Windows.Forms.Timer();
            // Match the web UI's cadence: about one refreshed frame a second.
            // The guard below keeps a slow read from overlapping the next tick.
            pollTimer.Interval = 1000;
            pollTimer.Tick += async delegate
            {
                if (initialRefreshComplete && !checkingModels && !setupOpen && !busy &&
                    DateTime.UtcNow >= nextModelCheckUtc)
                    CheckCatalogOnTimer();
                // Unattended engine check runs on its own cadence (every 6h)
                // and never while a manual update, the wizard or another
                // background pass is already running.
                if (initialRefreshComplete && !updateInProgress && !updateCheckRunning &&
                    !autoUpdateEngineRunning && !setupOpen && !busy &&
                    DateTime.UtcNow >= nextEngineUpdateCheckUtc)
                    CheckEngineUpdateOnTimer();
                if (!busy && !refreshing)
                {
                    await RefreshAsync(false);
                    await CheckAutoStopAsync();
                }
            };
            pollTimer.Start();
            FormClosing += delegate(object sender, FormClosingEventArgs e)
            {
                // Do not dispose the form while an async start/stop or update
                // is still using its controls and child process handle.
                if (updateInProgress || busy || setupOpen) e.Cancel = true;
            };

            SyncButtonBackgrounds(this);
            UpdateContextSelection();
            ApplyLanguage();
            SetInitializingState();
            Shown += async delegate
            {
                try
                {
                    if (NeedsSetup())
                    {
                        await ShowSetupWizardAsync();
                    }
                    // Local CPU/GPU values do not depend on the service and
                    // can paint immediately, so the first frame is not a grey
                    // empty grid while the status request is in flight.
                    initialRefreshTask = RefreshAsync(true);
                    UpdateLocalMetricsForFirstFrame();
                    await initialRefreshTask;
                }
                finally
                {
                    initialRefreshComplete = true;
                    RefreshRestoreEngineButton();
                }
                await RefreshLocalBasaltVersionAsync();
                await CheckForUpdatesAsync(false);
                await CheckLauncherUpdateAsync(false);
            };
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            mainLayoutReady = true;
            ApplyResponsiveLayout();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (mainLayoutReady && IsHandleCreated)
            {
                ApplyResponsiveLayout();
            }
        }

        private int Px(float value)
        {
            return (int)Math.Round(value * EffectiveScale);
        }

        private void ApplyResponsiveLayout()
        {
            if (mainCard == null || titleLabel == null || headerDivider == null ||
                WindowState == FormWindowState.Minimized)
            {
                return;
            }

            int clientWidth = ClientSize.Width;
            int extraWidth = Math.Max(0, clientWidth - Px(760));
            int extraHeight = Math.Max(0, ClientSize.Height - Px(496));
            int left = Px(28);
            int contentWidth = clientWidth - left - Px(28);

            // Header: the context chip stays pinned to the right while the
            // title column absorbs the extra width.
            int contextX = clientWidth - Px(28) - Px(136);
            contextChip.SetBounds(contextX, Px(10), Px(136), Px(42));
            modelButton.SetBounds(contextX, Px(57), Px(136), Px(21));
            int titleWidth = Math.Max(Px(180), contextX - Px(104) - Px(16));
            titleLabel.SetBounds(Px(104), Px(8), titleWidth, Px(38));
            modelSubtitle.SetBounds(Px(104), Px(46), titleWidth, Px(20));
            launcherUpdateNotice.SetBounds(Px(104), Px(67), titleWidth, Px(16));
            headerDivider.SetBounds(left, Px(87), contentWidth, Px(1));

            // Main card grows in both directions. The extra height is given
            // to the two metric rows so the card does not become an empty box.
            int cardWidth = contentWidth;
            int cardHeight = Px(272) + extraHeight;
            mainCard.SetBounds(left, Px(94), cardWidth, cardHeight);
            int innerLeft = Px(24);
            int innerWidth = cardWidth - Px(48);
            mainCardDivider.SetBounds(innerLeft, Px(87), innerWidth, Px(1));

            statusDot.SetBounds(Px(21), Px(27), Px(20), Px(20));
            int readoutWidth = Math.Max(Px(200), cardWidth - Px(56));
            phaseReadout.SetBounds(Px(48), Px(7), readoutWidth, Px(54));
            detailLabel.SetBounds(Px(48), Px(65), readoutWidth, Px(16));
            startupProgress.SetBounds(Px(48), Px(82), readoutWidth, Px(3));

            int metricGap = Px(12);
            int metricWidth = Math.Max(Px(80), (innerWidth - metricGap * 3) / 4);
            int metricHeight = Px(68) + extraHeight / 2;
            int rowOne = Px(92);
            int rowTwo = rowOne + metricHeight + Px(8);
            SetMetricBounds(cpuMetric, innerLeft, rowOne, metricWidth, metricHeight);
            SetMetricBounds(ramMetric, innerLeft + metricWidth + metricGap, rowOne, metricWidth, metricHeight);
            if (dualGpuView)
            {
                SetMetricBounds(backgroundMetric, innerLeft, rowTwo, metricWidth, metricHeight);
                SetMetricBounds(expertMetric, innerLeft + metricWidth + metricGap, rowTwo, metricWidth, metricHeight);
                SetMetricBounds(gpuMonitor, innerLeft + (metricWidth + metricGap) * 2, rowOne,
                    metricWidth * 2 + metricGap, metricHeight * 2 + metricGap);
            }
            else
            {
                SetMetricBounds(gpuTempMetric, innerLeft + (metricWidth + metricGap) * 2, rowOne,
                    metricWidth, metricHeight);
                SetMetricBounds(backgroundMetric, innerLeft + (metricWidth + metricGap) * 3, rowOne,
                    metricWidth, metricHeight);
                SetMetricBounds(gpuMetric, innerLeft, rowTwo, metricWidth, metricHeight);
                SetMetricBounds(vramMetric, innerLeft + metricWidth + metricGap, rowTwo,
                    metricWidth, metricHeight);
                SetMetricBounds(gpuPowerMetric, innerLeft + (metricWidth + metricGap) * 2, rowTwo,
                    metricWidth, metricHeight);
                SetMetricBounds(expertMetric, innerLeft + (metricWidth + metricGap) * 3, rowTwo,
                    metricWidth, metricHeight);
            }
            gpuMonitor.Visible = dualGpuView;
            gpuTempMetric.Visible = !dualGpuView;
            gpuMetric.Visible = !dualGpuView;
            gpuPowerMetric.Visible = !dualGpuView;
            vramMetric.Visible = !dualGpuView;

            addressLabel.SetBounds(innerLeft, cardHeight - Px(18),
                Math.Max(Px(140), cardWidth - Px(24) - Px(200) - Px(10) - Px(104) - Px(8) - innerLeft),
                Px(15));
            lanShareButton.SetBounds(
                cardWidth - Px(24) - Px(200) - Px(10) - Px(104),
                cardHeight - Px(28), Px(104), Px(22));
            openWebToggle.SetBounds(cardWidth - Px(24) - Px(200), cardHeight - Px(28), Px(200), Px(22));

            // Action row and footer stay anchored to the bottom edge.
            int actionY = Px(388) + extraHeight;
            int actionGap = Px(10);
            int actionWidth = Math.Max(Px(100), (contentWidth - actionGap * 3) / 4);
            startButton.SetBounds(left, actionY, actionWidth, Px(38));
            gpuButton.SetBounds(left + actionWidth + actionGap, actionY, actionWidth, Px(38));
            agentButton.SetBounds(left + (actionWidth + actionGap) * 2, actionY, actionWidth, Px(38));
            openButton.SetBounds(left + (actionWidth + actionGap) * 3, actionY, actionWidth, Px(38));

            int footerY = Px(444) + extraHeight;
            int gap = Px(8);
            launcherUpdateButton.SetBounds(left, footerY, Px(160), Px(26));
            updateButton.SetBounds(left + Px(160) + gap, footerY, Px(160), Px(26));
            int autoStopX = left + Px(160) + gap + Px(160) + gap;
            autoStopButton.SetBounds(autoStopX, footerY, Px(112), Px(26));
            int autoUpdateX = autoStopX + Px(112) + gap;
            autoUpdateButton.SetBounds(autoUpdateX, footerY, Px(112), Px(26));
            int setupX = clientWidth - Px(28) - Px(110);
            setupButton.SetBounds(setupX, footerY, Px(110), Px(26));
            int cleanX = autoUpdateX + Px(112) + gap;
            memoryCleanButton.SetBounds(cleanX, footerY, Px(84), Px(26));
            footerLabel.SetBounds(cleanX + Px(84) + Px(8), footerY - Px(8),
                Math.Max(Px(20), setupX - Px(8) - cleanX - Px(84) - Px(8)), Px(34));

            // The rollback button sits above the footer row, left-aligned with
            // the action column. It moves with the footer so a taller window
            // never overlaps the metric card.
            restoreEngineButton.SetBounds(left, Px(416) + extraHeight, Px(130), Px(24));
        }

        private static void SetMetricBounds(Control control, int x, int y, int width, int height)
        {
            if (control != null)
            {
                control.SetBounds(x, y, width, height);
            }
        }

        private void UpdateLanShareButton()
        {
            if (lanShareButton == null)
            {
                return;
            }
            bool known = running && lanServiceStateKnown;
            bool effective = known && lanServiceShareEnabled;
            bool pending = lanShareEnabled &&
                (!known || lanServiceShareEnabled != lanShareEnabled);
            lanShareButton.Text = effective
                ? (pending
                    ? UiLanguage.T("局域网共享 · 开（待应用）", "LAN share · on (pending)")
                    : UiLanguage.T("局域网共享 · 开", "LAN share · on"))
                : (pending
                    ? UiLanguage.T("局域网共享 · 待生效", "LAN share · pending")
                    : UiLanguage.T("局域网共享", "LAN share"));
            lanShareButton.ForeColor = effective || pending
                ? Color.FromArgb(240, 166, 58)
                : Color.FromArgb(166, 178, 191);
            lanShareButton.Invalidate();
        }

        private bool NeedsSetup()
        {
            if (!IsBasaltRoot(root))
            {
                return true;
            }
            try
            {
                if (!File.Exists(RuntimeEnvironment.Python(root)) || !Directory.Exists(Path.Combine(root, "serve")) ||
                    !File.Exists(Path.Combine(root, Contexts[selectedContext].Config)))
                {
                    return true;
                }
                return !SetupWizardForm.HasUsableModel(root);
            }
            catch
            {
                return true;
            }
        }

        private async Task ShowSetupWizardAsync()
        {
            if (busy || setupOpen)
            {
                return;
            }

            setupOpen = true;
            setupButton.Enabled = false;
            try
            {
                using (var wizard = new SetupWizardForm(root, selectedContext,
                    selectedModelPath, selectedModelAlias))
                {
                    if (wizard.ShowDialog(this) != DialogResult.OK)
                    {
                        return;
                    }

                    string newRoot = wizard.SelectedRoot;
                    if (string.IsNullOrWhiteSpace(newRoot))
                    {
                        return;
                    }
                    newRoot = Path.GetFullPath(newRoot);

                    bool change = !string.Equals(Path.GetFullPath(root), newRoot, StringComparison.OrdinalIgnoreCase) ||
                        selectedContext != wizard.SelectedContextIndex ||
                        !string.Equals(selectedModelPath, wizard.SelectedModelPath, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(selectedModelAlias ?? "", wizard.SelectedModelAlias ?? "",
                            StringComparison.OrdinalIgnoreCase);
                    bool restart = running && (change || wizard.TuningChanged);
                    if (restart)
                    {
                        if (MessageBox.Show(this, "应用新配置需要重启正在运行的服务，继续吗？", Text,
                            MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                        bool stopped = await StopServerInternalAsync();
                        if (!stopped)
                        {
                            MessageBox.Show(this,
                                "无法停止当前 " + ServerEndpoint.Port + " 服务，配置没有切换。请先点“停止服务”再试。",
                                "配置向导", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                            return;
                        }
                        running = false;
                        loaded = false;
                    }

                    bool sameRoot = string.Equals(
                        Path.GetFullPath(root).TrimEnd('\\'), newRoot.TrimEnd('\\'),
                        StringComparison.OrdinalIgnoreCase);
                    SaveLauncherRoot(pathsPath, newRoot);
                    root = newRoot;
                    localBasaltVersion = null;
                    latestReleaseTag = null;
                    selectedContext = wizard.SelectedContextIndex;
                    if (selectedContext < 0 || selectedContext >= Contexts.Count)
                    {
                        selectedContext = SetupWizardForm.DefaultContextIndex;
                    }

                    if (!string.IsNullOrWhiteSpace(wizard.SelectedModelPath))
                    {
                        selectedModelPath = wizard.SelectedModelPath;
                        selectedModelAlias = wizard.SelectedModelAlias;
                    }
                    else if (sameRoot)
                    {
                        // Saving only the runtime folder must not erase a model
                        // that is still present and selected on this root.
                        EnsureModelFallback();
                    }
                    else
                    {
                        selectedModelPath = null;
                        selectedModelAlias = null;
                    }

                    if (!string.IsNullOrWhiteSpace(selectedModelPath))
                    {
                        ApplyModelSelection(selectedModelPath, selectedModelAlias);
                    }
                    else
                    {
                        ApplyModelSelection(null, null);
                    }
                    LoadAutoStopPreference();
                    if (!SavePreferences()) throw new IOException("无法保存控制台配置，请检查目录写入权限。");

                    UpdateContextSelection();
                    SetStopped();
                    if (wizard.GeneratedConfigCount > 0)
                    {
                        footerLabel.Text = "配置完成 · 已生成 " + wizard.GeneratedConfigCount + " 个配置文件";
                        footerLabel.ForeColor = Color.FromArgb(78, 211, 154);
                    }
                    else if (!wizard.HasModel)
                    {
                        footerLabel.Text = "已保存目录 · 请放入模型后重开向导";
                        footerLabel.ForeColor = Color.FromArgb(201, 161, 96);
                    }
                    else
                    {
                        footerLabel.Text = UiLanguage.T("配置完成 · 可以启动服务",
                            "Setup complete · ready to start");
                        footerLabel.ForeColor = Color.FromArgb(78, 211, 154);
                    }

                    if (restart && wizard.HasModel)
                    {
                        await StartServiceAsync();
                    }
                }
            }
            catch (Exception ex) { SetError(ex.Message); }
            finally
            {
                LoadAutoStopPreference();
                setupOpen = false;
                if (!string.IsNullOrWhiteSpace(root))
                    modelNoticeFolder = SetupWizardForm.FindModelsFolder(root, false);
                nextModelCheckUtc = DateTime.MinValue;
                RefreshUpdateNotice();
                setupButton.Enabled = true;
            }
            try
            {
                await RefreshAsync(false);
            }
            catch
            {
            }
            if (!IsBasaltRoot(root))
            {
                footerLabel.Text = "默认目录已设置 · 点“配置向导”";
                footerLabel.ForeColor = Color.FromArgb(201, 161, 96);
            }
            ApplyLanguage();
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
                    glow.CenterColor = Color.FromArgb(30, 240, 166, 58);
                    glow.SurroundColors = new[] { Color.Transparent };
                    e.Graphics.FillPath(glow, glowPath);
                }
            }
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

        private static Label MakeMetric(Control parent, int x, int y, int width)
        {
            var label = new Label();
            label.AutoSize = false;
            label.Location = new Point(x, y);
            label.Size = new Size(width, 21);
            label.Font = new Font("Microsoft YaHei UI", 8.8F, FontStyle.Regular, GraphicsUnit.Point);
            label.ForeColor = Color.FromArgb(166, 177, 190);
            label.BackColor = Color.Transparent;
            label.Text = "—";
            parent.Controls.Add(label);
            return label;
        }

        private static FlatButton MakeButton(string text, int x, int y, int width, Color back, Color fore)
        {
            var button = new FlatButton();
            button.Text = text;
            button.Location = new Point(x, y);
            button.Size = new Size(width, 40);
            button.NormalBack = back;
            button.HoverBack = ControlPaint.Light(back, 0.16f);
            button.PressedBack = ControlPaint.Dark(back, 0.10f);
            button.BorderColor = Color.FromArgb(45, 56, 69);
            button.BackColor = back;
            button.ForeColor = fore;
            button.Font = new Font("Microsoft YaHei UI", 9.5F, FontStyle.Bold, GraphicsUnit.Point);
            button.Cursor = Cursors.Hand;
            return button;
        }

        private void UpdateContextSelection()
        {
            if (contextChip != null)
            {
                contextChip.Text = ContextChipLabel();
                contextChip.Invalidate();
            }
        }

        /// <summary>
        /// The preset the user picked, clamped to this card's VRAM. The chip
        /// says "128K → 8K" when the machine cannot hold the preset, instead
        /// of writing a context the engine will spill to the SSD.
        /// </summary>
        private long EffectiveTokens(int index)
        {
            if (index < 0 || index >= Contexts.Count)
            {
                return 0;
            }
            long requested = Contexts[index].Tokens;
            // VRAM only: reading the model header here would touch the pack
            // file on every repaint. The preset index itself is already
            // reduced to the model's own context limit by the wizard.
            long cap = GpuInfo.ContextCapMib();
            return cap > 0 && requested > cap ? cap : requested;
        }

        private string ContextChipLabel()
        {
            string label = Contexts[selectedContext].Label;
            long effective = EffectiveTokens(selectedContext);
            long requested = Contexts[selectedContext].Tokens;
            if (effective > 0 && effective < requested)
            {
                return label + " → " + FormatTokenCount(effective);
            }
            return label;
        }

        private static string FormatTokenCount(long tokens)
        {
            if (tokens >= 1024 * 1024 && tokens % (1024 * 1024) == 0)
            {
                return (tokens / (1024 * 1024)).ToString(CultureInfo.InvariantCulture) + "M";
            }
            if (tokens >= 1024 && tokens % 1024 == 0)
            {
                return (tokens / 1024).ToString(CultureInfo.InvariantCulture) + "K";
            }
            return tokens.ToString(CultureInfo.InvariantCulture);
        }

        private void ShowContextMenu()
        {
            if (busy || contextChip == null)
            {
                return;
            }

            if (contextPopup != null && !contextPopup.IsDisposed && contextPopup.Visible)
            {
                ContextSelectorPopup openPopup = contextPopup;
                contextPopup = null;
                openPopup.Close();
                return;
            }

            var items = new List<ContextSelectorItem>();
            for (int i = 0; i < Contexts.Count; i++)
            {
                items.Add(new ContextSelectorItem(i, Contexts[i].Label, EffectiveTokens(i)));
            }
            if (items.Count == 0)
            {
                return;
            }

            float scale = UiScale.For(contextChip);

            var popup = new ContextSelectorPopup(
                items, ContextChipLabel(), EffectiveTokens(selectedContext), scale,
                contextChip);
            popup.ContextChosen += async delegate(int index)
            {
                await OnContextClickedAsync(index);
            };
            popup.FormClosed += delegate
            {
                if (contextPopup == popup) contextPopup = null;
            };
            contextPopup = popup;

            int gap = (int)Math.Round(8 * scale);
            Rectangle working = Screen.FromControl(contextChip).WorkingArea;
            Point point = contextChip.PointToScreen(new Point(contextChip.Width, contextChip.Height));
            point.X -= popup.Width;
            point.Y += gap;

            if (point.X < working.Left + gap)
            {
                point.X = working.Left + gap;
            }
            if (point.X + popup.Width > working.Right - gap)
            {
                point.X = working.Right - popup.Width - gap;
            }
            if (point.Y + popup.Height > working.Bottom - gap)
            {
                Point above = contextChip.PointToScreen(new Point(contextChip.Width, 0));
                point.Y = above.Y - popup.Height - gap;
            }

            popup.Location = point;
            popup.Show(this);
        }

        private int ContextIndexFor(long tokens)
        {
            for (int i = 0; i < Contexts.Count; i++)
            {
                if (Contexts[i].Tokens == tokens)
                {
                    return i;
                }
            }
            int best = 0;
            long bestDiff = Math.Abs(tokens - Contexts[0].Tokens);
            for (int i = 1; i < Contexts.Count; i++)
            {
                long diff = Math.Abs(tokens - Contexts[i].Tokens);
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    best = i;
                }
            }
            return best;
        }

        private static string ReasoningLevelsForModel(string model)
        {
            if (!string.IsNullOrWhiteSpace(model) &&
                model.IndexOf("Qwen4", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "off / low / high / max";
            }
            return "none / low / medium / high / max";
        }

        private async Task RefreshAsync(bool initial, bool force = false, bool restoreUi = false)
        {
            if (busy && !force)
            {
                return;
            }
            if (refreshing)
            {
                return;
            }
            refreshing = true;
            bool wasRunning = running;
            try
            {
                if (initial && !serviceDiscoveryDone)
                {
                    serviceDiscoveryDone = true;
                    int discovered = await Task.Run(() => DiscoverServicePort());
                    if (discovered > 0)
                    {
                        if (discovered != ServerEndpoint.Port)
                        {
                            int previousPort = ServerEndpoint.Port;
                            ServerEndpoint.Use(discovered);
                            await Task.Run(() => AgentPresets.Retarget(previousPort, discovered));
                            UpdateEndpointText();
                        }
                        SavePreferences();
                    }
                }
                bool portOpen = await Task.Run(() => PortOpen());
                if (busy && !force)
                {
                    return;
                }
                if (!portOpen)
                {
                    running = false;
                    loaded = false;
                    requestBusy = false;
                    lastState = null;
                    lanServiceShareEnabled = false;
                    lanServiceApiKey = null;
                    lanServiceStateKnown = false;
                    if (wasRunning || !idleMetricsInitialized || restoreUi || !startButton.Enabled)
                    {
                        SetStopped();
                    }
                    idleMetricsInitialized = true;
                    await UpdateLocalMetricsAsync();
                    return;
                }

                ServerState state = await Task.Run(() => FetchState());
                if (busy && !force)
                {
                    return;
                }
                if (state == null)
                {
                    running = false;
                    loaded = false;
                    requestBusy = false;
                    lastState = null;
                    ClearActualLanState();
                    // A listener that is not Basalt looks identical to a hung
                    // Basalt at the socket level. Keep the console in a clean
                    // stopped state either way; Start will skip the busy port.
                    SetStopped();
                    detailLabel.Text = UiLanguage.T(
                        "已停止 · " + ServerEndpoint.Port + " 被占用或 Basalt 未响应，启动时会自动换端口。",
                        "Stopped · " + ServerEndpoint.Port + " is busy or Basalt is not responding; a free port will be picked on start.");
                    return;
                }

                running = true;
                idleMetricsInitialized = false;
                lanServiceStateKnown = true;
                lanServiceShareEnabled = ListeningOnAnyAddress(ServerEndpoint.Port);
                lanServiceApiKey = lanServiceShareEnabled ? lanApiKey : null;
                if (!wasRunning) lastServiceActivityUtc = DateTime.UtcNow;
                modelId = state.ModelId;
                bool completed = lastState != null && lastState.CompletedRequests != state.CompletedRequests;
                lastState = state;
                loaded = state.Status == "loaded" && !state.Asleep;
                requestBusy = state.LiveState == "reading" || state.LiveState == "generating" || state.Queued > 0;
                if (completed || requestBusy || state.Status == "loading" || state.LiveState == "loading")
                {
                    lastServiceActivityUtc = DateTime.UtcNow;
                }

                if (!busy && state.Context > 0)
                {
                    int detected = ContextIndexFor(state.Context);
                    if (detected != selectedContext)
                    {
                        selectedContext = detected;
                        UpdateContextSelection();
                    }
                }

                if (state.Status == "loading")
                {
                    SetStatus(UiLanguage.T("模型加载中…", "Loading model…"),
                        Color.FromArgb(240, 166, 58),
                        UiLanguage.T("首次加载通常需要 6–10 秒。",
                            "First load usually takes 6–10 s."),
                        state);
                }
                else if (!loaded)
                {
                    SetStatus(UiLanguage.T("模型已卸载", "Model unloaded"),
                        Color.FromArgb(240, 166, 58),
                        UiLanguage.T("下次请求会自动加载模型。",
                            "It will load automatically on the next request."), state);
                }
                else if (requestBusy)
                {
                    SetStatus(UiLanguage.T("运行中 · 正在生成", "Running · generating"),
                        Color.FromArgb(78, 211, 154), "", state);
                }
                else
                {
                    SetStatus(UiLanguage.T("运行中 · 空闲", "Running · idle"),
                        Color.FromArgb(78, 211, 154), "", state);
                }

                ApplyServiceButton(true, true, UiLanguage.T("停止服务", "Stop service"));
                UpdateLanShareButton();
                gpuButton.Enabled = true;
                openButton.Enabled = true;
                agentButton.Enabled = true;
                setupButton.Enabled = true;
                SetContextButtonsEnabled(!busy);
                UpdateContextSelection();
            }
            finally
            {
                refreshing = false;
            }
        }

        private async void UpdateLocalMetricsForFirstFrame()
        {
            try
            {
                await UpdateLocalMetricsAsync();
            }
            catch
            {
            }
        }

        private async Task UpdateLocalMetricsAsync()
        {
            ServerState sample = await Task.Run(delegate
            {
                var local = new ServerState();
                local.CpuPercent = ReadLocalCpuPercent();
                ReadLocalGpuMetrics(local);
                return local;
            });
            UpdateSparkMetric(cpuMetric, sample.CpuPercent, FormatPercent(sample.CpuPercent), 100);
            UpdateGpuMetrics(sample);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeFileTime
        {
            public uint Low;
            public uint High;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemTimes(
            out NativeFileTime idleTime,
            out NativeFileTime kernelTime,
            out NativeFileTime userTime);

        private static ulong lastCpuIdle;
        private static ulong lastCpuKernel;
        private static ulong lastCpuUser;
        private static bool cpuSampleReady;

        private static double ReadLocalCpuPercent()
        {
            NativeFileTime idle;
            NativeFileTime kernel;
            NativeFileTime user;
            if (!GetSystemTimes(out idle, out kernel, out user))
            {
                return -1;
            }

            ulong idleTicks = ToUInt64(idle);
            ulong kernelTicks = ToUInt64(kernel);
            ulong userTicks = ToUInt64(user);
            if (!cpuSampleReady)
            {
                lastCpuIdle = idleTicks;
                lastCpuKernel = kernelTicks;
                lastCpuUser = userTicks;
                cpuSampleReady = true;
                return -1;
            }

            ulong idleDelta = idleTicks >= lastCpuIdle ? idleTicks - lastCpuIdle : 0;
            ulong kernelDelta = kernelTicks >= lastCpuKernel ? kernelTicks - lastCpuKernel : 0;
            ulong userDelta = userTicks >= lastCpuUser ? userTicks - lastCpuUser : 0;
            lastCpuIdle = idleTicks;
            lastCpuKernel = kernelTicks;
            lastCpuUser = userTicks;

            ulong total = kernelDelta + userDelta;
            if (total == 0)
            {
                return -1;
            }
            ulong busy = total > idleDelta ? total - idleDelta : 0;
            return Math.Max(0, Math.Min(100, busy * 100.0 / total));
        }

        private static ulong ToUInt64(NativeFileTime value)
        {
            return ((ulong)value.High << 32) | value.Low;
        }

        private static void ReadLocalGpuMetrics(ServerState state)
        {
            List<GpuReading> gpus = GpuInfo.Read();
            state.Gpus = gpus;
            if (gpus.Count == 0)
            {
                return;
            }
            GpuReading gpu = gpus[0];
            state.GpuPercent = gpu.Utilization;
            state.GpuPower = gpu.Power;
            state.GpuTemp = gpu.Temperature;
            if (gpu.PowerLimit > 0)
            {
                state.GpuPowerLimit = gpu.PowerLimit;
            }
        }

        private void UpdateGpuMetrics(ServerState state)
        {
            List<GpuReading> gpus = state != null ? state.Gpus : null;
            bool dual = gpus != null && gpus.Count >= 2;
            SetDualGpuView(dual);

            if (dual)
            {
                gpuMonitor.UpdateReadings(gpus);
                return;
            }

            GpuReading gpu = gpus != null && gpus.Count > 0 ? gpus[0] : null;
            if (gpu == null)
            {
                gpuMetric.Value = "—";
                gpuMetric.Ratio = 0;
                gpuTempMetric.Value = "—";
                gpuTempMetric.Ratio = 0;
                gpuPowerMetric.Value = "—";
                gpuPowerMetric.Ratio = 0;
                vramMetric.Value = "—";
                vramMetric.Ratio = 0;
                return;
            }

            UpdateSparkMetric(gpuMetric, gpu.Utilization, FormatPercent(gpu.Utilization), 100);
            UpdateSparkMetric(gpuTempMetric, gpu.Temperature, FormatTemp(gpu.Temperature), 100);
            UpdateSparkMetric(gpuPowerMetric, gpu.Power, FormatPower(gpu.Power),
                gpu.PowerLimit > 0 ? gpu.PowerLimit : 300);
            vramMetric.Value = gpu.MemoryTotalMib > 0
                ? GpuInfo.FormatGiB(gpu.MemoryUsedMib) + " / " + GpuInfo.FormatGiB(gpu.MemoryTotalMib)
                : "—";
            vramMetric.Ratio = gpu.MemoryTotalMib > 0
                ? Math.Max(0, Math.Min(1, gpu.MemoryUsedMib / gpu.MemoryTotalMib))
                : 0;
        }

        private void SetDualGpuView(bool dual)
        {
            if (dualGpuView == dual)
            {
                return;
            }
            dualGpuView = dual;
            if (mainLayoutReady && IsHandleCreated)
            {
                ApplyResponsiveLayout();
            }
            Invalidate(true);
        }

        private void SetStatus(string text, Color color, string detail, ServerState state)
        {
            HideStartupProgress();
            statusDot.DotColor = color;
            Color activeGold = Color.FromArgb(246, 183, 89);
            Color idleValue = Color.FromArgb(226, 232, 240);
            Color dimValue = Color.FromArgb(125, 138, 153);
            double decodeTokS = state.DecodeLive ? state.TokS : state.LastDecodeTokS;
            Color decodeColor = !loaded
                ? dimValue
                : (state.DecodeLive
                    ? activeGold
                    : (state.LastDecodeTokS > 0 ? idleValue : dimValue));
            Color prefillColor = !loaded
                ? dimValue
                : (state.PrefillLive
                    ? activeGold
                    : (state.PrefillAvailable ? idleValue : dimValue));
            Color decodeLabel = !loaded
                ? dimValue
                : (state.DecodeLive ? activeGold : idleValue);
            Color prefillLabel = !loaded
                ? dimValue
                : (state.PrefillLive ? activeGold : idleValue);
            int promptCachePercent = state.LastPromptTokens > 0
                ? (int)Math.Round(100.0 * state.LastPromptReused / state.LastPromptTokens)
                : -1;
            phaseReadout.SetReadout(
                loaded ? FormatRate1(decodeTokS) : "—",
                loaded && state.PrefillAvailable ? FormatRate(state.PrefillTokS) : "—",
                decodeLabel, prefillLabel, decodeColor, prefillColor);
            prefillNoteLabel.Text = loaded && state.LastPromptTokens > 0
                ? "最后提示 " + state.LastPromptTokens.ToString("N0") + " token · "
                    + (state.LastPromptMs / 1000.0).ToString("F2") + " 秒"
                    + (promptCachePercent >= 0 ? " · " + promptCachePercent + "% 缓存" : "")
                : "";
            detailLabel.Text = text;
            detailLabel.ForeColor = Color.FromArgb(118, 131, 146);
            if (!string.IsNullOrEmpty(detail) &&
                (text.IndexOf("加载", StringComparison.Ordinal) >= 0 ||
                 text.IndexOf("卸载", StringComparison.Ordinal) >= 0 ||
                 text.IndexOf("Loading", StringComparison.Ordinal) >= 0 ||
                 text.IndexOf("unloaded", StringComparison.Ordinal) >= 0))
            {
                detailLabel.Text = text + " · " + detail;
            }
            if (text.IndexOf("运行中", StringComparison.Ordinal) >= 0 ||
                text.IndexOf("Running", StringComparison.Ordinal) >= 0)
            {
                detailLabel.Text += UiLanguage.T("  ·  端口 " + ServerEndpoint.Port,
                    "  ·  Port " + ServerEndpoint.Port);
            }

            ramMetric.Value = state.RamTotal > 0
                ? FormatGiB(state.RamUsed) + " / " + FormatGiB(state.RamTotal) + "G"
                : "—";
            ramMetric.Ratio = state.RamTotal > 0 ? state.RamUsed / state.RamTotal : 0;
            expertMetric.Value = loaded
                ? state.ExpertSlots.ToString("N0") + " / " + state.ExpertTotal.ToString("N0")
                : "—";
            expertMetric.Ratio = loaded && state.ExpertTotal > 0
                ? (double)state.ExpertSlots / state.ExpertTotal
                : 0;
            long contextMax = state.Context > 0 ? state.Context : Contexts[selectedContext].Tokens;
            long contextUsed = loaded ? Math.Max(0, state.ContextUsed) : 0;
            double contextRatio = contextMax > 0 ? (double)contextUsed / contextMax : 0;
            backgroundMetric.Value = loaded
                ? FormatCompact(contextUsed) + " / " + FormatContextSize(contextMax)
                    + " · " + Math.Round(contextRatio * 100) + "%"
                : "—";
            backgroundMetric.Ratio = loaded ? contextRatio : 0;
            UpdateSparkMetric(cpuMetric, state.CpuPercent, FormatPercent(state.CpuPercent), 100);
            UpdateGpuMetrics(state);
            UpdateMemoryGuardFooter(state);
        }

        // Guard figures for the footer hint. The tuning dialog can change
        // them while the service runs, so the cache is keyed on the config
        // file's last-write time and a flip in "free RAM under the guard"
        // rewrites the footer immediately.
        private string memoryGuardCachePath;
        private DateTime memoryGuardCacheTime;
        private int memoryGuardCacheReserve = MemoryGuardAdvisor.DefaultRamReserveMib;
        private int memoryGuardCacheMinFree = -1;
        private bool memoryGuardBelowLast;

        /// <summary>
        /// Shows the reserve state in the footer when free RAM dips under the
        /// guard. The guard is the larger of ram-reserve-mib and
        /// conversation-cache-min-free-mib, both read from the live config.
        /// /metrics RAM fields are bytes and may be null on Windows (the
        /// telemetry fallback reads /proc/meminfo), so RamTotal == 0 means
        /// "unknown" and the hint stays quiet instead of crying wolf.
        /// </summary>
        private void UpdateMemoryGuardFooter(ServerState state)
        {
            if (state == null || state.RamTotal <= 0)
            {
                // No RAM reading (Windows telemetry can return null): never
                // infer "0 free" — the guard hint stays silent.
                memoryGuardBelowLast = false;
                return;
            }
            long freeMib = (long)((state.RamTotal - state.RamUsed) / (1024d * 1024d));
            int reserve = ReadGuardReserve();
            int minFree = ReadGuardMinFree();
            int guard = MemoryGuardAdvisor.EffectiveGuard(reserve, minFree);
            bool below = guard > 0 && freeMib < guard;
            if (!below && memoryGuardBelowLast)
            {
                // RAM recovered; the hint must not linger.
                footerLabel.Text = "";
                footerLabel.ForeColor = Color.FromArgb(88, 101, 116);
                memoryGuardBelowLast = false;
                return;
            }
            if (!below)
            {
                // Still above the guard: leave whatever the last refresh
                // wrote (the clean-memory result, a wizard note, …) alone.
                return;
            }
            memoryGuardBelowLast = true;
            int critical = MemoryGuardAdvisor.CriticalFloor(guard);
            // The hint always points at the dedicated memory-optimisation
            // page (性能调优 › 高级 › 内存优化) alongside the one-click lever,
            // so a user who is squeezing RAM can find every guard-advice
            // control with a default in one place instead of hunting config
            // keys. The trim button frees RAM immediately; the page is where
            // the underlying levers (reserve, resident cap, disk tier) live.
            string where = UiLanguage.T("（内存优化页可一次调好）",
                " (the Memory page tunes them all)");
            string message = freeMib < critical
                ? UiLanguage.T("内存紧张：" + freeMib + " MiB 可用，低于硬底线 " + critical +
                    " MiB，请求可能被停。点「清理内存」先腾 RAM" + where + "。",
                    "RAM tight: " + freeMib + " MiB free, under the " + critical +
                    " MiB hard floor; requests may stop. Hit “Clean memory” first" +
                    where + ".")
                : UiLanguage.T("内存低于预留：" + freeMib + " MiB 可用 < 预留 " + guard +
                    " MiB。引擎会先移会话到磁盘；点「清理内存」可立即腾出" + where + "。",
                    "RAM under the reserve: " + freeMib + " MiB free < " + guard +
                    " MiB. The engine parks conversations to disk; hit “Clean memory”" +
                    " to free it now" + where + ".");
            footerLabel.ForeColor = Color.FromArgb(201, 161, 96);
            footerLabel.Text = message;
        }

        // Test seam: the guard hint is driven purely by the RAM figures, so
        // the suite can pin both branches without a live service. ServerState
        // is private, so the figures travel as bytes (total/used).
        internal void SetGuardStateForTests(long ramTotalBytes, long ramUsedBytes)
        {
            var state = new ServerState
            {
                RamTotal = ramTotalBytes,
                RamUsed = ramUsedBytes
            };
            UpdateMemoryGuardFooter(state);
        }

        internal string FooterTextForTests
        {
            get { return footerLabel.Text; }
        }

        /// <summary>
        /// ram-reserve-mib of the live config, cached per file mtime. Falls
        /// back to the engine default (2048) when no config can be read.
        /// </summary>
        private int ReadGuardReserve()
        {
            EngineTuning tuning = LoadTuningCached();
            return tuning != null ? tuning.RamReserveMib
                : MemoryGuardAdvisor.DefaultRamReserveMib;
        }

        private int ReadGuardMinFree()
        {
            EngineTuning tuning = LoadTuningCached();
            return tuning != null ? tuning.ConversationMinFreeMib : -1;
        }

        private EngineTuning LoadTuningCached()
        {
            string path = string.IsNullOrWhiteSpace(root)
                ? null : Path.Combine(root, "basalt_config.json");
            if (path == null || !File.Exists(path))
            {
                path = string.IsNullOrWhiteSpace(root) ? null : FindAnyPresetConfig(root);
            }
            if (path == null)
            {
                return null;
            }
            DateTime stamp;
            try
            {
                stamp = File.GetLastWriteTimeUtc(path);
            }
            catch
            {
                return null;
            }
            if (string.Equals(memoryGuardCachePath, path, StringComparison.OrdinalIgnoreCase) &&
                memoryGuardCacheTime == stamp)
            {
                var cached = new EngineTuning
                {
                    RamReserveMib = memoryGuardCacheReserve,
                    ConversationMinFreeMib = memoryGuardCacheMinFree
                };
                return cached;
            }
            EngineTuning tuning;
            try
            {
                tuning = EngineTuning.Load(root, selectedModelPath, selectedModelAlias);
            }
            catch
            {
                tuning = null;
            }
            if (tuning == null)
            {
                return null;
            }
            memoryGuardCachePath = path;
            memoryGuardCacheTime = stamp;
            memoryGuardCacheReserve = tuning.RamReserveMib;
            memoryGuardCacheMinFree = tuning.ConversationMinFreeMib;
            return tuning;
        }

        private static string FindAnyPresetConfig(string root)
        {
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

        private void SetInitializingState()
        {
            HideStartupProgress();
            statusDot.DotColor = Color.FromArgb(86, 98, 112);
            phaseReadout.SetReadout("—", "—",
                Color.FromArgb(142, 154, 168),
                Color.FromArgb(125, 138, 153),
                Color.FromArgb(125, 138, 153));
            detailLabel.Text = UiLanguage.T(
                "正在检查 Basalt 服务状态…",
                "Checking Basalt service…");
            detailLabel.ForeColor = Color.FromArgb(118, 131, 146);
            ClearMetrics();
            footerLabel.Text = "";
            ApplyServiceButton(false, true, UiLanguage.T("启动服务", "Start service"));
            gpuButton.Enabled = true;
            agentButton.Enabled = true;
            openButton.Enabled = false;
            setupButton.Enabled = true;
            SetContextButtonsEnabled(true);
            UpdateContextSelection();
        }

        private void SetStopped()
        {
            HideStartupProgress();
            statusDot.DotColor = Color.FromArgb(86, 98, 112);
            phaseReadout.SetReadout("—", "—",
                Color.FromArgb(142, 154, 168),
                Color.FromArgb(125, 138, 153),
                Color.FromArgb(125, 138, 153));
            detailLabel.Text = UiLanguage.T(
                "已停止 · " + ServerEndpoint.Port + " 未监听。",
                "Stopped · " + ServerEndpoint.Port + " is not listening.");
            detailLabel.ForeColor = Color.FromArgb(118, 131, 146);
            ClearMetrics();
            ApplyServiceButton(false, true, UiLanguage.T("启动服务", "Start service"));
            gpuButton.Enabled = true;
            agentButton.Enabled = true;
            setupButton.Enabled = true;
            openButton.Enabled = false;
            SetContextButtonsEnabled(true);
            UpdateContextSelection();
            UpdateLanShareButton();
            RefreshRestoreEngineButton();
        }

        private void SetError(string message)
        {
            HideStartupProgress();
            statusDot.DotColor = Color.FromArgb(240, 106, 106);
            phaseReadout.SetReadout("—", "—",
                Color.FromArgb(240, 106, 106),
                Color.FromArgb(125, 138, 153),
                Color.FromArgb(125, 138, 153));
            detailLabel.Text = message;
            ClearMetrics();
            detailLabel.ForeColor = Color.FromArgb(219, 132, 132);
            ApplyServiceButton(false, true, UiLanguage.T("启动服务", "Start service"));
            gpuButton.Enabled = true;
            agentButton.Enabled = true;
            setupButton.Enabled = true;
            openButton.Enabled = false;
            SetContextButtonsEnabled(true);
            UpdateLanShareButton();
            RefreshRestoreEngineButton();
            DiagnosticsLog.Warn(DiagnosticsArea.Ui, "主界面", "状态错误", message, "");
        }

        private void ShowActionError(string message)
        {
            SetError(message);
            try
            {
                MessageBox.Show(this, message, UiLanguage.T(
                    "Basalt 启动检查", "Basalt startup check"),
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            catch
            {
            }
        }

        private void SetBusy(string text)
        {
            HideStartupProgress();
            statusDot.DotColor = Color.FromArgb(240, 166, 58);
            phaseReadout.SetReadout("—", "—",
                Color.FromArgb(240, 166, 58),
                Color.FromArgb(125, 138, 153),
                Color.FromArgb(125, 138, 153));
            ClearMetrics();
            detailLabel.Text = text + " · 请稍候，正在与 " + ServerEndpoint.Port + " 通信。";
            detailLabel.ForeColor = Color.FromArgb(118, 131, 146);
            startButton.Enabled = false;
            gpuButton.Enabled = false;
            agentButton.Enabled = false;
            setupButton.Enabled = false;
            openButton.Enabled = false;
            SetContextButtonsEnabled(false);
        }

        private void ApplyServiceButton(bool serviceRunning, bool enabled, string text)
        {
            if (startButton == null)
            {
                return;
            }
            startButton.Enabled = enabled;
            startButton.Text = text;
            startButton.Icon = serviceRunning ? FlatIcon.Stop : FlatIcon.Play;
            if (serviceRunning)
            {
                startButton.NormalBack = Color.FromArgb(47, 33, 37);
                startButton.HoverBack = Color.FromArgb(62, 43, 48);
                startButton.PressedBack = Color.FromArgb(39, 27, 31);
                startButton.ForeColor = Color.FromArgb(240, 151, 151);
                startButton.BorderColor = Color.FromArgb(84, 53, 60);
            }
            else
            {
                startButton.NormalBack = Color.FromArgb(240, 166, 58);
                startButton.HoverBack = Color.FromArgb(247, 183, 89);
                startButton.PressedBack = Color.FromArgb(219, 148, 46);
                startButton.ForeColor = Color.FromArgb(27, 20, 9);
                startButton.BorderColor = Color.Transparent;
            }
            startButton.Invalidate();
        }

        private void ClearMetrics()
        {
            ramMetric.Value = "—";
            ramMetric.Ratio = 0;
            expertMetric.Value = "—";
            expertMetric.Ratio = 0;
            backgroundMetric.Value = "—";
            backgroundMetric.Ratio = 0;
            cpuMetric.Value = "—";
            cpuMetric.Ratio = 0;
            cpuMetric.ClearHistory();
            gpuMetric.Value = "—";
            gpuMetric.Ratio = 0;
            gpuMetric.ClearHistory();
            gpuTempMetric.Value = "—";
            gpuTempMetric.Ratio = 0;
            gpuTempMetric.ClearHistory();
            gpuPowerMetric.Value = "—";
            gpuPowerMetric.Ratio = 0;
            gpuPowerMetric.ClearHistory();
            vramMetric.Value = "—";
            vramMetric.Ratio = 0;
            gpuMonitor.Clear();
            phaseReadout.ClearValues();
            detailLabel.ForeColor = Color.FromArgb(118, 131, 146);
        }

        private void ShowStartupProgress(double percent, string text)
        {
            if (startupProgress == null)
            {
                return;
            }
            int rounded = (int)Math.Round(Math.Max(0, Math.Min(100, percent)));
            startupProgress.Value = rounded;
            startupProgress.Visible = true;
            detailLabel.Text = text + " · " + rounded + "%";
            detailLabel.ForeColor = Color.FromArgb(201, 161, 96);
        }

        private void HideStartupProgress()
        {
            if (startupProgress == null)
            {
                return;
            }
            startupProgress.Visible = false;
            startupProgress.Value = 0;
        }

        private void SetContextButtonsEnabled(bool enabled)
        {
            if (contextChip != null)
            {
                contextChip.Enabled = enabled;
            }
            if (modelButton != null)
            {
                modelButton.Enabled = enabled;
            }
        }

        private string GpuCardsPreferenceText()
        {
            if (gpuCardPreference == null || gpuCardPreference.Count == 0)
            {
                return "";
            }
            var parts = new List<string>();
            foreach (int card in gpuCardPreference)
            {
                if (card >= 0)
                {
                    parts.Add(card.ToString(CultureInfo.InvariantCulture));
                }
            }
            return string.Join(",", parts.ToArray());
        }

        private string GpuCardsUuidPreferenceText()
        {
            if (gpuCardPreference == null || gpuCardPreference.Count == 0)
            {
                return "";
            }
            if (gpuCardUuidPreference != null &&
                gpuCardUuidPreference.Count == gpuCardPreference.Count)
            {
                return JoinUuids(gpuCardUuidPreference);
            }
            var matched = new List<string>();
            List<GpuReading> available = GpuInfo.Read();
            foreach (int card in gpuCardPreference)
            {
                foreach (GpuReading gpu in available)
                {
                    if (gpu.Index == card && !string.IsNullOrWhiteSpace(gpu.Uuid) &&
                        !matched.Contains(gpu.Uuid))
                    {
                        matched.Add(gpu.Uuid);
                        break;
                    }
                }
            }
            return JoinUuids(matched);
        }

        private static string JoinUuids(IList<string> uuids)
        {
            if (uuids == null || uuids.Count == 0)
            {
                return "";
            }
            var parts = new List<string>();
            foreach (string uuid in uuids)
            {
                if (!string.IsNullOrWhiteSpace(uuid))
                {
                    parts.Add(uuid.Trim());
                }
            }
            return string.Join(",", parts.ToArray());
        }

        /// <summary>
        /// Resolve the saved identity list against the cards visible now. UUIDs
        /// survive a driver renumber or a slot swap; the legacy index list is
        /// only a fallback for preferences written by older builds.
        /// </summary>
        private List<int> ResolveGpuCards(BasaltModelInfo info, IList<GpuReading> known = null,
            GpuDeviceView deviceView = null)
        {
            gpuPreferenceWarning = "";
            List<GpuReading> all = known == null
                ? GpuInfo.Read()
                : new List<GpuReading>(known);
            GpuDeviceView view = deviceView ?? GpuDeviceView.FromEnvironment(all);
            List<GpuReading> available = view.Visible;
            if (available.Count == 0)
            {
                if (view.NoDevices)
                {
                    gpuPreferenceWarning = UiLanguage.T(
                        "当前 CUDA_VISIBLE_DEVICES 看不到任何显卡；请移除 -1 或修正环境变量。",
                        "CUDA_VISIBLE_DEVICES exposes no GPU; remove -1 or fix the environment.");
                }
                return new List<int>();
            }
            int limit = GpuInfo.SelectionLimit(info);
            if (limit <= 0)
            {
                return new List<int>();
            }

            bool hadUuidPreference = gpuCardUuidPreference != null &&
                gpuCardUuidPreference.Count > 0;
            bool hadIndexPreference = gpuCardPreference != null &&
                gpuCardPreference.Count > 0;
            if (!hadUuidPreference && !hadIndexPreference)
            {
                return GpuInfo.AutomaticCards(info, available);
            }

            var matched = new List<GpuReading>();
            int missing = 0;
            if (hadUuidPreference)
            {
                foreach (string uuid in gpuCardUuidPreference)
                {
                    bool found = false;
                    foreach (GpuReading gpu in available)
                    {
                        if (string.Equals(gpu.Uuid, uuid, StringComparison.OrdinalIgnoreCase))
                        {
                            if (!ContainsReading(matched, gpu.Index))
                            {
                                matched.Add(gpu);
                            }
                            found = true;
                            break;
                        }
                    }
                    if (!found)
                    {
                        missing++;
                    }
                }
            }
            else
            {
                foreach (int wanted in gpuCardPreference)
                {
                    foreach (GpuReading gpu in available)
                    {
                        if (gpu.Index == wanted)
                        {
                            if (!ContainsReading(matched, gpu.Index))
                            {
                                matched.Add(gpu);
                            }
                            break;
                        }
                    }
                }
            }

            if (matched.Count == 0)
            {
                List<int> auto = GpuInfo.AutomaticCards(info, available);
                String fallback = DescribeCards(auto, all);
                gpuPreferenceWarning = missing > 0
                    ? UiLanguage.T(
                        "已保存的显卡未检测到；将自动使用：" + fallback,
                        "The saved GPU is no longer present; using: " + fallback)
                    : UiLanguage.T(
                        "已保存的显卡配置不可用；将自动使用：" + fallback,
                        "The saved GPU selection is unusable; using: " + fallback);
                return auto;
            }

            List<int> resolved = ClampResolvedCards(info, matched, available, limit);
            if (missing > 0)
            {
                gpuPreferenceWarning = UiLanguage.T(
                    "有 " + missing + " 张已保存的显卡未检测到；将使用：" +
                    DescribeCards(resolved, all),
                    missing + " saved GPU(s) are no longer present; using: " +
                    DescribeCards(resolved, all));
            }
            else if (matched.Count > resolved.Count)
            {
                gpuPreferenceWarning = UiLanguage.T(
                    "当前模型最多使用 " + limit + " 张显卡；将使用：" +
                    DescribeCards(resolved, all),
                    "This model uses at most " + limit + " card(s); using: " +
                    DescribeCards(resolved, all));
            }
            return resolved;
        }

        private static bool ContainsReading(IList<GpuReading> rows, int index)
        {
            foreach (GpuReading gpu in rows)
            {
                if (gpu.Index == index) return true;
            }
            return false;
        }

        private static List<int> ClampResolvedCards(BasaltModelInfo info,
            IList<GpuReading> matched, IList<GpuReading> available, int limit)
        {
            var usable = new List<GpuReading>();
            foreach (GpuReading gpu in matched)
            {
                if (GpuInfo.CanBePeer(gpu, info))
                {
                    usable.Add(gpu);
                }
            }
            if (usable.Count == 0)
            {
                return GpuInfo.AutomaticCards(info, available);
            }

            GpuReading main = null;
            for (int i = 0; i < usable.Count; i++)
            {
                if (GpuInfo.CanBeMain(usable[i]))
                {
                    main = usable[i];
                    break;
                }
            }
            if (main == null)
            {
                // Every matched card is a peer-only Ada card. The engine
                // preflight has nothing to run on, so do not silently keep a
                // peer-only launch.
                return GpuInfo.AutomaticCards(info, available);
            }

            var ordered = new List<GpuReading>();
            ordered.Add(main);
            foreach (GpuReading gpu in usable)
            {
                if (gpu != main && ordered.Count < limit)
                {
                    ordered.Add(gpu);
                }
            }
            var result = new List<int>();
            foreach (GpuReading gpu in ordered)
            {
                if (result.Count < limit && !result.Contains(gpu.Index))
                {
                    result.Add(gpu.Index);
                }
            }
            return result;
        }

        private static string DescribeCards(IList<int> cards, IList<GpuReading> available)
        {
            if (cards == null || cards.Count == 0)
            {
                return UiLanguage.T("无可用显卡", "no usable GPU");
            }
            var parts = new List<string>();
            foreach (int index in cards)
            {
                string label = "GPU " + index.ToString(CultureInfo.InvariantCulture);
                foreach (GpuReading gpu in available)
                {
                    if (gpu.Index == index)
                    {
                        label = "GPU " + GpuInfo.DisplayNumber(gpu).ToString(
                            CultureInfo.InvariantCulture);
                        break;
                    }
                }
                parts.Add(label);
            }
            return string.Join(" + ", parts.ToArray());
        }

        private async Task ShowGpuConfigAsync()
        {
            if (busy)
            {
                return;
            }
            GpuInfo.Invalidate();
            List<GpuReading> gpus = GpuInfo.Read();
            GpuDeviceView view = GpuDeviceView.FromEnvironment(gpus);
#if BASALT_GPU_SIMULATION
            // The simulated card has no CUDA identity. Treat the test build as
            // an unrestricted environment so both cards stay selectable.
            view = GpuDeviceView.Create(gpus, "");
#endif
            BasaltModelInfo info = BasaltModelInspector.Inspect(selectedModelPath);
            List<int> current = ResolveGpuCards(info, gpus, view);
            if (current.Count == 0 && !string.IsNullOrWhiteSpace(gpuPreferenceWarning))
            {
                footerLabel.Text = gpuPreferenceWarning;
                footerLabel.ForeColor = Color.FromArgb(240, 166, 58);
                MessageBox.Show(this, gpuPreferenceWarning,
                    UiLanguage.T("显卡配置不可用", "GPU configuration unavailable"),
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            else if (!string.IsNullOrWhiteSpace(gpuPreferenceWarning))
            {
                footerLabel.Text = gpuPreferenceWarning;
                footerLabel.ForeColor = Color.FromArgb(240, 166, 58);
                MessageBox.Show(this, gpuPreferenceWarning,
                    UiLanguage.T("显卡配置已变化", "GPU configuration changed"),
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            }

            List<int> dialogSelection = current;
            bool dialogAuto = (gpuCardPreference == null || gpuCardPreference.Count == 0) &&
                (gpuCardUuidPreference == null || gpuCardUuidPreference.Count == 0);
#if BASALT_GPU_SIMULATION
            if (gpus.Count >= 2)
            {
                dialogSelection = new List<int> { gpus[0].Index, gpus[1].Index };
                dialogAuto = false;
            }
#endif
            while (true)
            {
                using (var dialog = new GpuConfigForm(gpus, dialogSelection, info, view, dialogAuto))
                {
                    if (dialog.ShowDialog(this) != DialogResult.OK)
                    {
                        return;
                    }
#if BASALT_GPU_SIMULATION
                    MessageBox.Show(this,
                        "GPU 模拟测试模式：角色按钮和布局可以手动操作，但不会写入配置，也不会启动或调用 Basalt 引擎。",
                        "GPU 模拟测试",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
#endif
                    List<int> proposed = dialog.SelectedCards;
                    List<string> proposedUuids = dialog.SelectedUuids;
                    var launchCards = new List<int>();
                    bool mapped = proposed.Count > 0;
                    foreach (int card in proposed)
                    {
                        int ordinal = view.OrdinalOf(card);
                        if (ordinal < 0)
                        {
                            mapped = false;
                            break;
                        }
                        launchCards.Add(ordinal);
                    }
                    if (!mapped)
                    {
                        string unavailable = UiLanguage.T(
                            "所选显卡在当前 CUDA 环境中不可见。请移除 CUDA_VISIBLE_DEVICES=-1，或重新选择可见的卡。",
                            "The selected GPU is not visible in this CUDA environment. Remove CUDA_VISIBLE_DEVICES=-1 or choose a visible card.");
                        MessageBox.Show(this, unavailable,
                            UiLanguage.T("显卡不可见", "GPU not visible"),
                            MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        dialogSelection = proposed;
                        dialogAuto = dialog.IsAutomaticMode;
                        continue;
                    }

                    footerLabel.Text = UiLanguage.T("正在用实际引擎验证显卡组合…",
                        "Validating the GPU combination with the engine…");
                    footerLabel.ForeColor = Color.FromArgb(201, 161, 96);
                    var check = await Task.Run(delegate
                    {
                        try
                        {
                            Dictionary<string, object> launchDoc = LauncherConfig.DocumentForLaunch(
                                root, Contexts[selectedContext].Config, selectedModelPath,
                                selectedModelAlias, ServerEndpoint.Port, lanShareEnabled, launchCards);
                            string message;
                            bool ready = CheckGpuReady(info, proposed, launchCards, launchDoc, out message);
                            return Tuple.Create(ready, message);
                        }
                        catch (Exception ex)
                        {
                            return Tuple.Create(false, ex.Message);
                        }
                    });
                    if (!check.Item1)
                    {
                        string reason = string.IsNullOrWhiteSpace(check.Item2)
                            ? UiLanguage.T("引擎拒绝了这组显卡配置。", "The engine rejected this GPU combination.")
                            : check.Item2;
                        footerLabel.Text = UiLanguage.T("显卡组合未通过验证。",
                            "The GPU combination did not pass validation.");
                        footerLabel.ForeColor = Color.FromArgb(240, 151, 151);
                        MessageBox.Show(this, reason,
                            UiLanguage.T("显卡配置验证失败", "GPU validation failed"),
                            MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        dialogSelection = proposed;
                        dialogAuto = dialog.IsAutomaticMode;
                        continue;
                    }

                    List<int> previous = gpuCardPreference;
                    List<string> previousUuids = gpuCardUuidPreference;
                    if (dialog.IsAutomaticMode)
                    {
                        gpuCardPreference = null;
                        gpuCardUuidPreference = null;
                    }
                    else
                    {
                        gpuCardPreference = proposed;
                        gpuCardUuidPreference = proposedUuids;
                    }
                    if (!SavePreferences())
                    {
                        gpuCardPreference = previous;
                        gpuCardUuidPreference = previousUuids;
                        footerLabel.Text = UiLanguage.T("多卡配置保存失败。",
                            "Could not save multi-GPU settings.");
                        footerLabel.ForeColor = Color.FromArgb(240, 151, 151);
                        return;
                    }
                    footerLabel.Text = dialog.IsAutomaticMode
                        ? UiLanguage.T(
                            "已恢复自动选择显卡并验证保存" + (running ? " · 重启服务后生效" : ""),
                            "Automatic GPU selection verified and saved" + (running ? " · restart to apply" : ""))
                        : UiLanguage.T(
                            "多卡配置已验证并保存" + (running ? " · 重启服务后生效" : ""),
                            "Multi-GPU settings validated and saved" + (running ? " · restart to apply" : ""));
                    footerLabel.ForeColor = Color.FromArgb(201, 161, 96);

                    if (running)
                    {
                        var answer = MessageBox.Show(this,
                            "多卡配置需要重启 Basalt 服务后生效。\n" +
                            "当前正在生成的请求会被中断。\n\n现在重启服务吗？",
                            "多卡配置", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                        if (answer == DialogResult.Yes)
                        {
                            await StopServiceAsync();
                            if (!running)
                            {
                                await StartServiceAsync();
                            }
                        }
                    }
                    return;
                }
            }
        }

        private async Task ToggleServiceAsync()
        {
            if (busy)
            {
                return;
            }
            if (running)
            {
                await StopServiceAsync();
            }
            else
            {
                await StartServiceAsync();
            }
        }

        private async Task StartServiceAsync()
        {
#if BASALT_GPU_SIMULATION
            if (GpuInfo.SimulationMode)
            {
                footerLabel.Text = "GPU 模拟测试：不会启动 Basalt 服务";
                footerLabel.ForeColor = Color.FromArgb(240, 166, 58);
                MessageBox.Show(this,
                    "当前是 GPU 模拟测试版本。第二张 RTX 5060 Ti 只用于界面验证，不会启动真实服务。",
                    "GPU 模拟测试", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
#endif
            if (busy || running)
            {
                return;
            }

            // The main window is usable immediately, but the first service
            // probe may still be in flight. Let that probe finish before
            // deciding whether Start should create a process.
            if (!initialRefreshComplete && initialRefreshTask != null)
            {
                try
                {
                    await initialRefreshTask;
                }
                catch
                {
                }
                if (running || busy)
                {
                    return;
                }
            }

            if (!File.Exists(Path.Combine(root, "bin", "basalt.exe")))
            {
                SetError("运行环境不完整。请点右下角“配置向导”，选择目录并生成配置。");
                return;
            }
            if (!Directory.Exists(Path.Combine(root, "serve")))
            {
                SetError("缺少 serve 服务目录，请重新解压官方 ZIP 或点“配置向导”修复。");
                return;
            }
            string python = RuntimeEnvironment.Python(root);
            if (string.IsNullOrWhiteSpace(python) || !File.Exists(python))
            {
                SetError("缺少 Python 环境。请打开“配置向导”，点“安装 Python 环境”。");
                return;
            }
            if (!string.IsNullOrWhiteSpace(selectedModelPath) &&
                !BasaltModelValidator.IsUsable(selectedModelPath))
            {
                // The user picked this model; do not silently start whatever
                // other file happens to be in models instead.
                SetError("所选模型不可用，文件可能已被移动或删除；请重新选择模型。");
                return;
            }
            if (string.IsNullOrWhiteSpace(selectedModelPath))
            {
                EnsureModelFallback();
            }
            if (string.IsNullOrWhiteSpace(selectedModelPath) ||
                !BasaltModelValidator.IsUsable(selectedModelPath))
            {
                SetError("没有可用模型。请把 .basalt 放进 models 文件夹，再打开配置向导。");
                return;
            }

            string configPath = Path.Combine(root, Contexts[selectedContext].Config);
            string configError;
            try
            {
                // Make the on-disk presets match the selected model and each
                // context slot before starting; valid user tuning is kept when
                // the model and expected context already match.
                SetupWizardForm.EnsureConfigs(root, selectedModelPath,
                    string.IsNullOrWhiteSpace(selectedModelAlias)
                        ? Path.GetFileNameWithoutExtension(selectedModelPath)
                        : selectedModelAlias);
            }
            catch (Exception ex)
            {
                SetError("配置文件修复失败：" + ex.Message);
                return;
            }
            if (!LauncherConfig.IsUsableConfig(configPath, out configError))
            {
                SetError("配置文件不可用：" + configError);
                return;
            }

            busy = true;
            try
            {
                SetBusy("正在启动 " + Contexts[selectedContext].Label);
                startButton.Text = UiLanguage.T("启动中…", "Starting…");
                bool ok = await StartServerInternalAsync();
                if (!ok)
                {
                    SetError("启动失败，请在“配置向导”里点“运行日志”查看原因。");
                }
                else if (openWebOnStart)
                {
                    Program.OpenBrowser();
                }
            }
            catch (Exception ex)
            {
                ShowActionError("启动失败：" + ex.Message);
            }
            finally
            {
                busy = false;
                SetContextButtonsEnabled(true);
            }
        }

        private bool CheckGpuReady(BasaltModelInfo info, IList<int> physicalCards,
            IList<int> launchCards, Dictionary<string, object> launchDoc, out string message)
        {
            message = null;
            string engine = Path.Combine(root, "bin", "basalt.exe");
            if (!File.Exists(engine))
            {
                message = "缺少 bin\\basalt.exe，请先通过配置向导安装或修复 Basalt 运行时。";
                return false;
            }
            if (physicalCards == null || physicalCards.Count == 0 ||
                launchCards == null || launchCards.Count == 0)
            {
                message = "没有可用的显卡。请确认 NVIDIA 驱动正常，或打开“多卡配置”重新选择。";
                return false;
            }
            if (physicalCards.Count != launchCards.Count)
            {
                message = "显卡映射不完整，请重新打开“多卡配置”。";
                return false;
            }
            if (physicalCards.Count > 2)
            {
                message = "控制台最多使用 2 张显卡，请重新打开“多卡配置”选择主卡和副卡。";
                return false;
            }
            int allowed = GpuInfo.SelectionLimit(info);
            if (allowed <= 0)
            {
                message = "当前模型无法确定可用的显卡数量，请重新载入模型后再启动。";
                return false;
            }
            if (physicalCards.Count > allowed)
            {
                message = "当前模型最多使用 " + allowed +
                    " 张显卡，请重新打开“多卡配置”调整选择。";
                return false;
            }
            if (string.IsNullOrWhiteSpace(selectedModelPath))
            {
                message = "没有可用的模型文件，无法进行 GPU 预检。";
                return false;
            }

            int maxOrdinal = -1;
            for (int i = 0; i < launchCards.Count; i++)
            {
                if (launchCards[i] < 0)
                {
                    message = "显卡编号无效，请重新打开“多卡配置”。";
                    return false;
                }
                maxOrdinal = Math.Max(maxOrdinal, launchCards[i]);
            }

            var argument = new StringBuilder();
            argument.Append("--gpu-plan --model ");
            argument.Append(RuntimeEnvironment.Quote(Path.GetFullPath(selectedModelPath)));
            AppendPlanFlags(argument, launchDoc);
            if (launchDoc == null)
            {
                argument.Append(" --max-context ");
                argument.Append(EffectiveTokens(selectedContext).ToString(
                    CultureInfo.InvariantCulture));
            }
            argument.Append(" --gpu ");
            for (int i = 0; i < launchCards.Count; i++)
            {
                if (i > 0) argument.Append(",");
                argument.Append(launchCards[i].ToString(CultureInfo.InvariantCulture));
            }
            if (launchCards.Count >= 2)
            {
                argument.Append(" --gpu-mode peer");
            }

            try
            {
                var psi = new ProcessStartInfo(engine, argument.ToString())
                {
                    WorkingDirectory = root,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                // Do not overwrite CUDA_VISIBLE_DEVICES here. The service's
                // plan_of runs model_plan in the environment the service
                // inherits; the console must rehearse that same environment.
                // The launch config uses ordinals into this visible view.
                RuntimeEnvironment.SetLibraryPath(psi, RuntimeEnvironment.Python(root));
                using (var process = EngineCapabilities.StartProbe(psi))
                {
                    if (process == null)
                    {
                        message = "无法启动引擎 GPU 预检，请检查 bin\\basalt.exe 是否完整。";
                        return false;
                    }
                    // Drain both pipes while the engine runs. An invalid flag
                    // makes basalt print its full help text; waiting before
                    // reading would fill the pipe and look like a timeout.
                    string output = "";
                    string error = "";
                    var outputThread = new Thread(delegate()
                    {
                        try { output = process.StandardOutput.ReadToEnd(); }
                        catch { }
                    });
                    var errorThread = new Thread(delegate()
                    {
                        try { error = process.StandardError.ReadToEnd(); }
                        catch { }
                    });
                    outputThread.IsBackground = true;
                    errorThread.IsBackground = true;
                    outputThread.Start();
                    errorThread.Start();
                    if (!process.WaitForExit(20000))
                    {
                        try { process.Kill(); } catch { }
                        try { outputThread.Join(1000); } catch { }
                        try { errorThread.Join(1000); } catch { }
                        message = "GPU 预检超时。请确认显卡驱动正常，且没有其他程序占满显卡。";
                        return false;
                    }
                    outputThread.Join(2000);
                    errorThread.Join(2000);

                    string detail = (output + " " + error).Trim();
                    if (detail.Length > 900) detail = detail.Substring(0, 900) + "…";
                    string loaderError = EngineCapabilities.LoaderError(process.ExitCode);
                    if (loaderError != null)
                    {
                        message = "引擎 GPU 预检无法启动：" + loaderError;
                        return false;
                    }
                    bool failed = process.ExitCode != 0;
                    string gpuError = "";
                    int visibleCount = -1;
                    IList cards = null;
                    if (!string.IsNullOrWhiteSpace(output))
                    {
                        try
                        {
                            int start = output.IndexOf('{');
                            int end = output.LastIndexOf('}');
                            if (start >= 0 && end > start)
                            {
                                var json = new JavaScriptSerializer();
                                var doc = json.Deserialize<Dictionary<string, object>>(
                                    output.Substring(start, end - start + 1));
                                gpuError = Convert.ToString(doc.ContainsKey("error")
                                    ? doc["error"] : "");
                                object count;
                                if (doc.TryGetValue("visible_count", out count))
                                    visibleCount = Convert.ToInt32(count);
                                object cardList;
                                if (doc.TryGetValue("cards", out cardList))
                                    cards = cardList as IList;
                            }
                            else
                            {
                                failed = true;
                            }
                        }
                        catch
                        {
                            failed = true;
                        }
                    }

                    string mappingError = "";
                    if (!failed && string.IsNullOrWhiteSpace(gpuError))
                    {
                        if (visibleCount >= 0 && visibleCount <= maxOrdinal)
                        {
                            failed = true;
                            mappingError = UiLanguage.T(
                                "引擎只看到 " + visibleCount + " 张卡，但需要设备序号 " + maxOrdinal + "。",
                                "The engine sees " + visibleCount + " card(s) but needs ordinal " + maxOrdinal + ".");
                        }
                        else if (cards == null || cards.Count < launchCards.Count)
                        {
                            failed = true;
                            mappingError = UiLanguage.T(
                                "引擎返回的显卡计划缺少所选设备。",
                                "The engine plan is missing the selected device.");
                        }
                        else
                        {
                            for (int i = 0; i < launchCards.Count; i++)
                            {
                                int smi = CardSmi(cards[i]);
                                if (smi >= 0 && smi != physicalCards[i])
                                {
                                    failed = true;
                                    mappingError = UiLanguage.T(
                                        "设备序号 " + launchCards[i] + " 对应 GPU " + smi +
                                        "，与所选 GPU " + physicalCards[i] + " 不一致。",
                                        "Ordinal " + launchCards[i] + " maps to GPU " + smi +
                                        ", not the selected GPU " + physicalCards[i] + ".");
                                    break;
                                }
                            }
                        }
                    }
                    if (!failed && string.IsNullOrWhiteSpace(gpuError))
                    {
                        return true;
                    }

                    string hint = "GPU 预检失败";
                    string all = (gpuError + " " + mappingError + " " + detail).ToLowerInvariant();
                    if (all.Contains("mxfp8"))
                    {
                        hint = "MXFP8 专家包仅支持单卡，不能使用 peer 副卡";
                    }
                    else if (all.Contains("would hold nothing") ||
                        all.Contains("no work") ||
                        all.Contains("does not fit"))
                    {
                        hint = "副卡没有可分担当的工作，或所选卡放不下该模型";
                    }
                    else if (all.Contains("out of memory") || all.Contains("vram") ||
                        all.Contains("memory"))
                    {
                        hint = "所选显卡的显存不足以承载该模型";
                    }
                    else if (all.Contains("sm_") || all.Contains("blackwell") ||
                        all.Contains("main card") || all.Contains("ada") ||
                        all.Contains("architecture"))
                    {
                        hint = "主卡架构与当前引擎构建不匹配：Basalt-Ada 需要 sm_89（Ada），上游构建需要 Blackwell (sm_120)；20 系 Turing (sm_75) 请使用 Strata 引擎或专用构建";
                    }
                    else if (all.Contains("visible") || all.Contains("cuda") ||
                        all.Contains("no gpu") || all.Contains("device") ||
                        all.Contains("ordinal"))
                    {
                        hint = "CUDA 可见显卡不足、设备序号不一致或驱动不可用";
                    }
                    else if (all.Contains("does not run") || all.Contains("gpu-mode") ||
                        all.Contains("gpu names") || all.Contains("refused") ||
                        all.Contains("peer"))
                    {
                        hint = "当前引擎构建或模型拒绝副卡/该显卡模式";
                    }
                    else if (all.Contains("cudart") || all.Contains("cublas") ||
                        all.Contains("dll"))
                    {
                        message = "CUDA 运行库缺失或无法加载，请通过配置向导修复运行环境。\n" + detail;
                        return false;
                    }
                    string selected = DescribeCards(physicalCards, GpuInfo.Read());
                    message = "GPU 预检失败：" + hint + "。\n\n" +
                        "将使用：" + selected + "\n" +
                        "请打开“多卡配置”重新选择主卡/副卡，或降低上下文与显存占用。\n\n" +
                        "引擎输出：" + (string.IsNullOrWhiteSpace(detail) ? "（无）" : detail);
                    return false;
                }
            }
            catch (Exception ex)
            {
                message = "GPU 预检失败：" + ex.Message +
                    "\n\n请确认已安装 NVIDIA 显卡驱动；Python 和 CUDA 运行库由配置向导安装。";
                return false;
            }
        }

        private static int CardSmi(object card)
        {
            var entry = card as Dictionary<string, object>;
            if (entry == null) return -1;
            object value;
            if (!entry.TryGetValue("smi", out value)) return -1;
            int smi;
            return int.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture),
                NumberStyles.Integer, CultureInfo.InvariantCulture, out smi)
                ? smi
                : -1;
        }

        private static void AppendPlanFlags(StringBuilder argument,
            Dictionary<string, object> launchDoc)
        {
            if (launchDoc == null) return;
            var models = launchDoc.ContainsKey("models") ? launchDoc["models"] as IList : null;
            if (models == null || models.Count == 0) return;
            var selected = models[0] as Dictionary<string, object>;
            if (selected != null)
            {
                AppendPlanFlags(argument, selected, null);
            }
            object engineValue;
            if (launchDoc.TryGetValue("engine", out engineValue))
            {
                var engine = engineValue as Dictionary<string, object>;
                if (engine != null)
                {
                    AppendPlanFlags(argument, engine, selected);
                }
            }
        }

        private static void AppendPlanFlags(StringBuilder argument,
            Dictionary<string, object> values, Dictionary<string, object> shadowed)
        {
            foreach (KeyValuePair<string, object> pair in values)
            {
                string name = pair.Key.Trim().ToLowerInvariant().Replace('_', '-');
                if (!IsPlanFlag(name)) continue;
                if (shadowed != null && shadowed.ContainsKey(pair.Key)) continue;
                object value = pair.Value;
                if (value is bool)
                {
                    if ((bool)value)
                    {
                        argument.Append(" --").Append(name);
                    }
                    continue;
                }
                var list = value as IList;
                if (list != null)
                {
                    foreach (object item in list)
                    {
                        AppendPlanValue(argument, name, item);
                    }
                    continue;
                }
                AppendPlanValue(argument, name, value);
            }
        }

        private static void AppendPlanValue(StringBuilder argument, string name, object value)
        {
            if (value == null) return;
            string text = Convert.ToString(value, CultureInfo.InvariantCulture);
            if (string.IsNullOrWhiteSpace(text)) return;
            argument.Append(" --").Append(name).Append(" ");
            argument.Append(RuntimeEnvironment.Quote(text));
        }

        private static bool IsPlanFlag(string name)
        {
            switch (name)
            {
                case "max-context":
                case "kv":
                case "mmap-experts":
                case "resident-experts":
                case "resident-cpu-experts":
                case "adapt-swaps":
                case "peer-adapt-swaps":
                case "resident-budget-gib":
                case "spec":
                case "suffix-draft":
                case "kv-resident":
                case "prefill":
                case "prefill-cpu-share":
                case "ple-io":
                case "conversation-cache-disk-mib":
                case "ram-reserve-mib":
                    return true;
                default:
                    return false;
            }
        }

        private async Task<bool> StartServerInternalAsync(bool savePreferencesOnReady = true)
        {
#if BASALT_GPU_SIMULATION
            if (GpuInfo.SimulationMode)
            {
                footerLabel.Text = "GPU 模拟测试：不会启动 Basalt 服务";
                footerLabel.ForeColor = Color.FromArgb(240, 166, 58);
                MessageBox.Show(this,
                    "当前是 GPU 模拟测试版本。第二张 RTX 5060 Ti 只用于界面验证，不会启动真实服务。",
                    "GPU 模拟测试", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return false;
            }
#endif
            int previousPort = ServerEndpoint.Port;
            try
            {
                ShowStartupProgress(6, "正在检查显卡与模型兼容性");
                var plan = await Task.Run(delegate
                {
                    BasaltModelInfo launchInfo = BasaltModelInspector.Inspect(selectedModelPath);
                    List<GpuReading> all = GpuInfo.Read();
                    GpuDeviceView view = GpuDeviceView.FromEnvironment(all);
                    List<int> cards = ResolveGpuCards(launchInfo, all, view);
                    var launchCards = new List<int>();
                    string message = null;
                    bool mapped = cards.Count > 0;
                    foreach (int card in cards)
                    {
                        int ordinal = view.OrdinalOf(card);
                        if (ordinal < 0)
                        {
                            mapped = false;
                            break;
                        }
                        launchCards.Add(ordinal);
                    }
                    bool ready = false;
                    if (!mapped)
                    {
                        message = view.NoDevices
                            ? "当前 CUDA_VISIBLE_DEVICES 看不到任何显卡；请移除 -1 或修正环境变量。"
                            : "所选显卡在当前 CUDA 环境中不可见，请打开“多卡配置”重新选择。";
                    }
                    else if (launchCards.Count == 0)
                    {
                        message = "没有可用的显卡。请打开“多卡配置”重新选择。";
                    }
                    else
                    {
                        try
                        {
                            Dictionary<string, object> launchDoc = LauncherConfig.DocumentForLaunch(
                                root, Contexts[selectedContext].Config, selectedModelPath,
                                selectedModelAlias, ServerEndpoint.Port, lanShareEnabled, launchCards);
                            ready = CheckGpuReady(launchInfo, cards, launchCards, launchDoc, out message);
                        }
                        catch (Exception ex)
                        {
                            message = "无法生成启动配置：" + ex.Message;
                        }
                    }
                    if (!ready && string.IsNullOrWhiteSpace(message))
                    {
                        message = "GPU 预检失败。";
                    }
                    return Tuple.Create(launchInfo, cards, launchCards, ready, message);
                });
                if (!plan.Item4)
                {
                    throw new InvalidOperationException(plan.Item5);
                }
                if (plan.Item2.Count == 0)
                {
                    throw new InvalidOperationException(
                        "没有可用的显卡。请打开“多卡配置”重新选择。");
                }
                if (!string.IsNullOrWhiteSpace(gpuPreferenceWarning))
                {
                    detailLabel.Text = gpuPreferenceWarning;
                    detailLabel.ForeColor = Color.FromArgb(240, 166, 58);
                }
                ShowStartupProgress(20, "显卡检查完成，正在启动引擎");
                lastServiceActivityUtc = DateTime.UtcNow;
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    int startPort = ServerEndpoint.FirstFree(ServerEndpoint.Port);
                    if (startPort == 0)
                    {
                        throw new InvalidOperationException(
                            ServerEndpoint.PoolLabel + "端口都被占用");
                    }
                    if (startPort != ServerEndpoint.Port)
                    {
                        ServerEndpoint.Use(startPort);
                        UpdateEndpointText();
                    }
                    try
                    {
                        StartServer(plan.Item1, plan.Item3, savePreferencesOnReady);
                        break;
                    }
                    catch (InvalidOperationException ex)
                    {
                        if (attempt >= 2 ||
                            ex.Message.IndexOf("已被占用", StringComparison.Ordinal) < 0)
                        {
                            throw;
                        }
                        // Another process took the port between the probe and the
                        // bind. Treat that port as busy and try the next one.
                    }
                }
                // The port is written to the launch config before the process starts.
                // Remember it only after the service responds, so closing the app
                // during a failed/slow load cannot strand Agent configs on a new port.
                ShowStartupProgress(30, "正在等待服务响应");
                var startupClock = Stopwatch.StartNew();
                ServerState state = null;
                long nextPollMs = 0;
                while (startupClock.Elapsed.TotalSeconds < 300)
                {
                    await Task.Delay(200);
                    if (serverProcess != null && serverProcess.HasExited)
                    {
                        DeleteLanKeyFile();
                        RestoreEndpointPort(previousPort, savePreferencesOnReady);
                        return false;
                    }

                    double elapsed = startupClock.Elapsed.TotalSeconds;
                    if (startupClock.ElapsedMilliseconds >= nextPollMs)
                    {
                        state = await Task.Run(() => FetchState());
                        nextPollMs += 1000;
                        if (state != null && (state.Status == "loaded" || state.Status == "unloaded" || state.Asleep))
                        {
                            DeleteLanKeyFile();
                            ShowStartupProgress(100, "服务已就绪");
                            await Task.Delay(200);
                            await RefreshAsync(false, true);
                            int readyPort = ServerEndpoint.Port;
                            if (readyPort != previousPort)
                            {
                                await Task.Run(() => AgentPresets.Retarget(previousPort, readyPort));
                            }
                            if (savePreferencesOnReady) SavePreferences();
                            if (!string.IsNullOrWhiteSpace(gpuPreferenceWarning))
                            {
                                footerLabel.Text = gpuPreferenceWarning;
                                footerLabel.ForeColor = Color.FromArgb(240, 166, 58);
                            }
                            return true;
                        }
                    }

                    double percent = 30 + 62 * (1 - Math.Exp(-elapsed / 15.0));
                    string stage = elapsed < 2.0
                        ? "正在等待服务响应"
                        : (state != null && state.Status == "loading" ? "模型加载中" : "正在加载模型");
                    ShowStartupProgress(Math.Min(92, percent), stage);
                }
                KillServerProcess();
                RestoreEndpointPort(previousPort, savePreferencesOnReady);
                return false;
            }
            catch
            {
                KillServerProcess();
                RestoreEndpointPort(previousPort, savePreferencesOnReady);
                throw;
            }
        }

        private void RestoreEndpointPort(int previousPort, bool savePreferences = true)
        {
            if (previousPort <= 0 || ServerEndpoint.Port == previousPort)
            {
                return;
            }
            try
            {
                ServerEndpoint.Use(previousPort);
                UpdateEndpointText();
                if (savePreferences) SavePreferences();
            }
            catch
            {
                // Never mask the original startup failure with a UI/prefs error.
            }
        }

        private void KillServerProcess()
        {
            try
            {
                if (serverProcess == null || serverProcess.HasExited) return;
                var psi = new ProcessStartInfo(
                    Path.Combine(Environment.SystemDirectory, "taskkill.exe"),
                    "/F /T /PID " + serverProcess.Id)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using (var stop = Process.Start(psi)) stop.WaitForExit(5000);
            }
            catch
            {
            }
            finally
            {
                DeleteLanKeyFile();
            }
        }

        private void DeleteLanKeyFile()
        {
            string path = lanKeyFilePath;
            lanKeyFilePath = null;
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch
            {
            }
        }

        /// <summary>
        /// POST /v1/trim: park conversations to disk and return the working
        /// set without reloading the model. 200 = {before_mib, after_mib};
        /// 409 = busy (the engine trims itself while a request runs);
        /// 503/0 = the engine is gone. The footer carries the outcome so the
        /// user sees it where the guard warnings appear.
        /// </summary>
        private async Task OnCleanMemoryClickAsync()
        {
            if (memoryCleanButton == null || busy)
            {
                return;
            }
            memoryCleanButton.Enabled = false;
            try
            {
                PostResult result = await Task.Run(() => PostJson("/v1/trim", "{}"));
                if (result.Status == 200)
                {
                    long before = 0;
                    long after = 0;
                    long.TryParse(ExtractTrimValue(result.Body, "before_mib"),
                        out before);
                    long.TryParse(ExtractTrimValue(result.Body, "after_mib"),
                        out after);
                    string message = after > 0
                        ? UiLanguage.T("内存已清理：" + before + " → " + after + " MiB",
                            "Memory cleaned: " + before + " -> " + after + " MiB")
                        : UiLanguage.T("内存已清理", "Memory cleaned");
                    footerLabel.ForeColor = Color.FromArgb(78, 211, 154);
                    footerLabel.Text = message;
                    DiagnosticsLog.Info(DiagnosticsArea.Service, "清理内存", "完成",
                        message);
                }
                else if (result.Status == 409)
                {
                    footerLabel.ForeColor = Color.FromArgb(201, 161, 96);
                    footerLabel.Text = UiLanguage.T(
                        "请求运行中：引擎会自行清理，稍后再点即可。",
                        "A request is running: the engine trims itself; try again shortly.");
                }
                else
                {
                    footerLabel.ForeColor = Color.FromArgb(219, 132, 132);
                    footerLabel.Text = result.Status == 503
                        ? UiLanguage.T("引擎未就绪，清理已跳过。",
                            "The engine is not ready; trim skipped.")
                        : UiLanguage.T("清理失败：服务不可达。",
                            "Clean failed: the service is unreachable.");
                }
            }
            finally
            {
                memoryCleanButton.Enabled = true;
            }
        }

        /// <summary>
        /// Reads one integer out of a small JSON object without pulling in a
        /// serializer: {"before_mib":123,"after_mib":456}.
        /// </summary>
        private static string ExtractTrimValue(string body, string key)
        {
            if (string.IsNullOrEmpty(body))
            {
                return null;
            }
            int at = body.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (at < 0)
            {
                return null;
            }
            int colon = body.IndexOf(':', at + key.Length + 2);
            if (colon < 0)
            {
                return null;
            }
            int start = colon + 1;
            while (start < body.Length && (body[start] == ' ' || body[start] == '\t'))
            {
                start++;
            }
            int end = start;
            while (end < body.Length && char.IsDigit(body[end]))
            {
                end++;
            }
            return end > start ? body.Substring(start, end - start) : null;
        }

        // Test seam: the trim response parser is static and side-effect free.
        internal static string TrimValueForTests(string body, string key)
        {
            return ExtractTrimValue(body, key);
        }

        private async Task CheckAutoStopAsync()
        {
            if (autoStopMinutes <= 0 || !running || busy || refreshing || requestBusy)
            {
                return;
            }
            if (lastServiceActivityUtc == default(DateTime))
            {
                lastServiceActivityUtc = DateTime.UtcNow;
                return;
            }
            if ((DateTime.UtcNow - lastServiceActivityUtc).TotalMinutes < autoStopMinutes)
            {
                return;
            }
            await StopServiceAsync();
            if (!running)
            {
                footerLabel.Text = UiLanguage.T("已按设置自动停止服务",
                    "Service stopped automatically");
                footerLabel.ForeColor = Color.FromArgb(201, 161, 96);
            }
        }

        private async Task StopServiceAsync()
        {
            if (busy || !running)
            {
                return;
            }

            if (requestBusy)
            {
                var answer = MessageBox.Show(this,
                    "当前有请求正在生成。停止服务会中断它，继续吗？",
                    "Basalt 控制台", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                if (answer != DialogResult.Yes)
                {
                    return;
                }
            }

            busy = true;
            try
            {
                SetBusy("正在停止服务");
                startButton.Text = UiLanguage.T("停止中…", "Stopping…");
                startButton.Icon = FlatIcon.Stop;
                bool stopped = await StopServerInternalAsync();
                if (!stopped)
                {
                    SetError("停止失败：" + ServerEndpoint.Port + " 仍在监听。");
                    DiagnosticsLog.Warn(DiagnosticsArea.Service, "停止服务", "失败",
                        "端口 " + ServerEndpoint.Port + " 仍在监听", "");
                    return;
                }
                running = false;
                loaded = false;
                requestBusy = false;
                SetStopped();
                DiagnosticsLog.Info(DiagnosticsArea.Service, "停止服务", "完成",
                    "端口 " + ServerEndpoint.Port);
            }
            finally
            {
                busy = false;
                SetContextButtonsEnabled(true);
            }
        }

        private void ClearActualLanState()
        {
            lanServiceStateKnown = false;
            lanServiceShareEnabled = false;
            lanServiceApiKey = null;
        }

        private async Task<bool> StopServerInternalAsync()
        {
            // The key is already in the running server's memory (it is read
            // before the listener binds), so the temporary file is no longer
            // needed on any stop path.
            DeleteLanKeyFile();
            if (!PortOpen())
            {
                DeleteLanKeyFile();
                ClearActualLanState();
                return true;
            }

            int pid = FindPidByPort();
            if (pid == 0)
            {
                return false;
            }

            try
            {
                using (var listener = Process.GetProcessById(pid))
                {
                    // Keep the process handle open while validating and stopping it.
                    IntPtr handle = listener.Handle;
                    if (!ServiceIdentity.Matches(listener, root)) return false;
                    var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "taskkill.exe"), "/F /T /PID " + pid);
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                    using (var stop = Process.Start(psi))
                    {
                        if (!await Task.Run(() => stop.WaitForExit(5000))) return false;
                        // taskkill can report a non-zero exit code when the
                        // process exits between the port lookup and the kill;
                        // trust the actual listening state in that case.
                        if (stop.ExitCode != 0)
                        {
                            bool closed = !PortOpen();
                            if (closed)
                            {
                                DeleteLanKeyFile();
                                ClearActualLanState();
                            }
                            return closed;
                        }
                    }
                }
            }
            catch
            {
                bool closed = !PortOpen();
                if (closed)
                {
                    DeleteLanKeyFile();
                    ClearActualLanState();
                }
                return closed;
            }

            for (int i = 0; i < 30; i++)
            {
                await Task.Delay(200);
                if (!PortOpen())
                {
                    DeleteLanKeyFile();
                    ClearActualLanState();
                    return true;
                }
            }
            return false;
        }

        private async Task OnContextClickedAsync(int index)
        {
            if (busy || index < 0 || index >= Contexts.Count)
            {
                return;
            }
            if (index == selectedContext)
            {
                UpdateContextSelection();
                return;
            }
            if (!EnsureContextConfig(index))
            {
                UpdateContextSelection();
                return;
            }

            if (!running)
            {
                int previousContext = selectedContext;
                selectedContext = index;
                if (!SavePreferences())
                {
                    selectedContext = previousContext;
                    UpdateContextSelection();
                    SetError("无法保存控制台配置，上下文没有切换。");
                    return;
                }
                SetStopped();
                return;
            }

            string from = Contexts[selectedContext].Label;
            string to = Contexts[index].Label;
            var answer = MessageBox.Show(this,
                "切换上下文需要停止并重启 Basalt 服务。\n" +
                "当前正在生成的请求会被中断。\n\n" +
                from + "  →  " + to + "，继续吗？",
                "切换上下文", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (answer != DialogResult.Yes)
            {
                UpdateContextSelection();
                return;
            }

            busy = true;
            try
            {
                SetBusy("正在切换到 " + to);
                bool stopped = await StopServerInternalAsync();
                if (!stopped)
                {
                    SetError("切换失败：旧服务没有完全停止。");
                    return;
                }

                int previousContext = selectedContext;
                selectedContext = index;
                if (!SavePreferences())
                {
                    selectedContext = previousContext;
                    UpdateContextSelection();
                    SetError("无法保存控制台配置，正在恢复原上下文。");
                    await StartServerInternalAsync();
                    return;
                }
                UpdateContextSelection();
                phaseReadout.SetReadout("—", "—",
                    Color.FromArgb(240, 166, 58),
                    Color.FromArgb(125, 138, 153),
                    Color.FromArgb(125, 138, 153));
                detailLabel.Text = "已停止旧服务，正在用新上下文配置加载模型。";

                bool started = await StartServerInternalAsync();
                if (!started)
                {
                    SetError("切换到 " + to + " 失败，请在“配置向导”里点“运行日志”查看原因。");
                }
            }
            catch (Exception ex)
            {
                ShowActionError("切换失败：" + ex.Message);
            }
            finally
            {
                busy = false;
                SetContextButtonsEnabled(true);
            }
        }

        private bool EnsureContextConfig(int index)
        {
            string path = Path.Combine(root, Contexts[index].Config);
            string error;
            if (LauncherConfig.IsUsableConfig(path, out error))
            {
                return true;
            }
            if (string.IsNullOrWhiteSpace(selectedModelPath) ||
                !BasaltModelValidator.IsUsable(selectedModelPath))
            {
                EnsureModelFallback();
            }
            if (string.IsNullOrWhiteSpace(selectedModelPath) ||
                !BasaltModelValidator.IsUsable(selectedModelPath))
            {
                SetError("没有可用模型，无法生成上下文配置。");
                return false;
            }
            try
            {
                SetupWizardForm.EnsureConfigs(root, selectedModelPath,
                    string.IsNullOrWhiteSpace(selectedModelAlias)
                        ? Path.GetFileNameWithoutExtension(selectedModelPath)
                        : selectedModelAlias);
            }
            catch (Exception ex)
            {
                SetError("上下文配置修复失败：" + ex.Message);
                return false;
            }
            if (!LauncherConfig.IsUsableConfig(path, out error))
            {
                SetError("上下文配置不可用：" + error);
                return false;
            }
            return true;
        }

        private string GetCurrentModelPath()
        {
            if (!string.IsNullOrWhiteSpace(selectedModelPath))
            {
                return selectedModelPath;
            }
            try
            {
                string configPath = Path.Combine(root, Contexts[selectedContext].Config);
                if (File.Exists(configPath))
                {
                    string text = File.ReadAllText(configPath);
                    Match match = Regex.Match(text, "\"model\"\\s*:\\s*\"([^\"]+)\"");
                    if (match.Success)
                    {
                        string path = match.Groups[1].Value.Replace('/', '\\');
                        return Path.GetFullPath(Path.Combine(root, path));
                    }
                }
            }
            catch
            {
            }
            try
            {
                string folder = Path.Combine(root, "models");
                if (Directory.Exists(folder))
                {
                    string[] files = Directory.GetFiles(folder, "*.basalt");
                    Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                    foreach (string file in files)
                    {
                        if (BasaltModelValidator.IsUsable(file)) return Path.GetFullPath(file);
                    }
                }
            }
            catch
            {
            }
            return null;
        }

        internal sealed class PresetSnapshot
        {
            internal string Path;
            internal bool Exists;
            internal byte[] Bytes;
        }

        private sealed class ModelRestoreOutcome
        {
            internal bool ConfigsRestored;
            internal bool PreferencesSaved;
            internal bool ServiceRestored;
            internal string Error = "";
            internal bool Complete
            {
                get { return ConfigsRestored && PreferencesSaved && ServiceRestored; }
            }
        }

        internal static List<PresetSnapshot> CapturePresetSnapshots(string root)
        {
            var snapshots = new List<PresetSnapshot>();
            foreach (string name in SetupWizardForm.ContextConfigs)
            {
                string path = Path.Combine(root, name);
                snapshots.Add(new PresetSnapshot
                {
                    Path = path,
                    Exists = File.Exists(path),
                    Bytes = File.Exists(path) ? File.ReadAllBytes(path) : null
                });
            }
            return snapshots;
        }

        internal static bool RestorePresetSnapshots(IList<PresetSnapshot> snapshots,
            out string error)
        {
            error = "";
            if (snapshots == null)
            {
                error = "没有可用的预设快照";
                return false;
            }
            bool ok = true;
            foreach (PresetSnapshot snapshot in snapshots)
            {
                try
                {
                    if (!snapshot.Exists)
                    {
                        if (File.Exists(snapshot.Path)) File.Delete(snapshot.Path);
                        continue;
                    }
                    string directory = Path.GetDirectoryName(snapshot.Path);
                    if (!string.IsNullOrWhiteSpace(directory))
                    {
                        Directory.CreateDirectory(directory);
                    }
                    string temp = snapshot.Path + ".restore-" + Guid.NewGuid().ToString("N");
                    File.WriteAllBytes(temp, snapshot.Bytes ?? new byte[0]);
                    if (File.Exists(snapshot.Path))
                    {
                        try
                        {
                            File.Replace(temp, snapshot.Path, null);
                        }
                        catch
                        {
                            File.Copy(temp, snapshot.Path, true);
                            File.Delete(temp);
                        }
                    }
                    else
                    {
                        File.Move(temp, snapshot.Path);
                    }
                }
                catch (Exception ex)
                {
                    ok = false;
                    if (error.Length > 0) error += "；";
                    error += snapshot.Path + "：" + ex.Message;
                }
            }
            return ok;
        }

        private async Task SwitchModelAsync(string path, string alias)
        {
            if (busy || string.IsNullOrWhiteSpace(path))
            {
                return;
            }
            try
            {
                path = Path.GetFullPath(path);
            }
            catch
            {
                SetError("模型路径无效，无法切换。");
                return;
            }
            if (!BasaltModelValidator.IsUsable(path))
            {
                SetError("模型文件不可用，无法切换。");
                return;
            }
            alias = string.IsNullOrWhiteSpace(alias)
                ? Path.GetFileNameWithoutExtension(path)
                : alias.Trim();

            BasaltModelInfo info;
            try
            {
                info = BasaltModelInspector.Inspect(path);
            }
            catch
            {
                info = null;
            }
            if (info == null || !info.Valid)
            {
                SetError("模型文件未通过 Basalt v2 校验，无法切换。");
                return;
            }

            bool sameSelection = !string.IsNullOrWhiteSpace(selectedModelPath) &&
                string.Equals(Path.GetFullPath(selectedModelPath), path,
                    StringComparison.OrdinalIgnoreCase) &&
                string.Equals(string.IsNullOrWhiteSpace(selectedModelAlias)
                        ? Path.GetFileNameWithoutExtension(selectedModelPath)
                        : selectedModelAlias,
                    alias, StringComparison.OrdinalIgnoreCase);
            if (sameSelection)
            {
                footerLabel.Text = UiLanguage.T("已经是当前模型",
                    "This model is already selected");
                footerLabel.ForeColor = Color.FromArgb(88, 101, 116);
                return;
            }

            // Ask before touching anything. Cancel must leave the presets,
            // preferences and the running service exactly as they were.
            if (running)
            {
                var answer = MessageBox.Show(this,
                    "切换模型会停止并重启 Basalt 服务。\n当前正在生成的请求会被中断。\n\n" +
                    modelId + "  →  " + alias + "，继续吗？",
                    "切换模型", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                if (answer != DialogResult.Yes)
                {
                    return;
                }
            }

            string previousPath = selectedModelPath;
            string previousAlias = selectedModelAlias;
            int previousContext = selectedContext;
            bool wasRunning = running;
            List<PresetSnapshot> presets;
            try
            {
                // The snapshot is taken before the first preset write. A later
                // failure, including a failed read in EnsureConfigs, restores
                // these exact bytes rather than regenerating defaults.
                presets = CapturePresetSnapshots(root);
            }
            catch (Exception ex)
            {
                SetError("切换模型失败：无法读取当前预设，未修改任何文件。" + ex.Message);
                return;
            }

            bool unexpectedShown = false;
            Exception unexpected = null;
            busy = true;
            try
            {
                SetBusy("正在切换到 " + alias);
                try
                {
                    if (running)
                    {
                        bool stopped = await StopServerInternalAsync();
                        if (!stopped)
                        {
                            // No preset or preference has been written yet: A
                            // is still selectable and restartable.
                            SetError("切换模型失败：旧服务没有完全停止。");
                            return;
                        }
                        running = false;
                    }

                    Exception configError = null;
                    try
                    {
                        // Transactional: all seven presets are rebuilt in memory
                        // first; a failure restores the previous bytes.
                        SetupWizardForm.EnsureConfigs(root, path, alias);
                    }
                    catch (Exception ex)
                    {
                        configError = ex;
                    }
                    if (configError != null)
                    {
                        ModelRestoreOutcome result = await RestorePreviousModelAsync(
                            previousPath, previousAlias, wasRunning, previousContext, presets);
                        SetError(result.Complete
                            ? "切换模型失败：无法生成新模型配置，已恢复原模型。" + configError.Message
                            : RestoreFailureText("无法生成新模型配置", result, configError.Message));
                        return;
                    }

                    ApplyModelSelection(path, alias);
                    if (!wasRunning)
                    {
                        if (!SavePreferences())
                        {
                            ModelRestoreOutcome result = await RestorePreviousModelAsync(
                                previousPath, previousAlias, false, previousContext, presets);
                            SetError(result.Complete
                                ? "切换模型失败：无法保存控制台配置，已恢复原模型。"
                                : RestoreFailureText("无法保存控制台配置", result, ""));
                            return;
                        }
                        running = false;
                        SetStopped();
                        footerLabel.Text = UiLanguage.T("已切换模型 · 点“启动服务”后生效",
                            "Model switched · start the service to apply");
                        footerLabel.ForeColor = Color.FromArgb(201, 161, 96);
                        return;
                    }

                    // The running case commits the selection only after the new
                    // service is ready. Saving is suppressed inside start so a
                    // failed start cannot leave B in control_prefs.ini.
                    running = false;
                    bool started = await StartServerInternalAsync(false);
                    if (!started)
                    {
                        ModelRestoreOutcome result = await RestorePreviousModelAsync(
                            previousPath, previousAlias, true, previousContext, presets);
                        SetError(result.Complete
                            ? "新模型启动失败，已恢复原模型。请在“配置向导”里点“运行日志”查看原因。"
                            : RestoreFailureText("新模型启动失败", result,
                                "请在“配置向导”里查看日志。"));
                        return;
                    }
                    if (!SavePreferences() || !PreferencesPointTo(path, alias))
                    {
                        bool stoppedNew = await StopServerInternalAsync();
                        if (!stoppedNew)
                        {
                            // Never label the old model as restored while the
                            // new process is still serving. Keep the actual
                            // new selection visible and report both failures.
                            running = PortOpen();
                            SetError("新模型正在运行，但偏好保存失败，且新服务未能完全停止；" +
                                "未恢复旧服务，请手动停止后重试。");
                            if (running)
                            {
                                ApplyServiceButton(true, true,
                                    UiLanguage.T("停止服务", "Stop service"));
                                detailLabel.Text = "新服务仍在运行；请手动停止后重试切换。";
                            }
                            return;
                        }
                        ModelRestoreOutcome result = await RestorePreviousModelAsync(
                            previousPath, previousAlias, true, previousContext, presets);
                        SetError(result.Complete
                            ? "新模型已启动，但控制台偏好保存失败；已停止新服务并恢复原模型。"
                            : RestoreFailureText("控制台偏好保存失败", result,
                                "新服务已停止。"));
                        return;
                    }
                }
                catch (Exception ex)
                {
                    unexpected = ex;
                }
                if (unexpected != null)
                {
                    ModelRestoreOutcome result = await RestorePreviousModelAsync(
                        previousPath, previousAlias, wasRunning, previousContext, presets);
                    ShowActionError(result.Complete
                        ? "切换模型失败，已恢复原模型：" + unexpected.Message
                        : RestoreFailureText("切换模型失败", result, unexpected.Message));
                    unexpectedShown = true;
                }
            }
            finally
            {
                // Keep the serial lock until any restoration has completed.
                busy = false;
                SetContextButtonsEnabled(true);
            }
            if (unexpected != null && !unexpectedShown)
            {
                ShowActionError("切换模型失败：" + unexpected.Message);
            }
        }

        private string RestoreFailureText(string prefix, ModelRestoreOutcome result,
            string detail)
        {
            var parts = new List<string>();
            if (!result.ConfigsRestored)
            {
                parts.Add("预设未完全恢复" +
                    (string.IsNullOrWhiteSpace(result.Error) ? "" : "（" + result.Error + "）"));
            }
            if (!result.PreferencesSaved) parts.Add("偏好未恢复");
            if (!result.ServiceRestored) parts.Add("原服务未恢复运行");
            string message = prefix + "；" + string.Join("、", parts.ToArray()) + "。";
            if (!string.IsNullOrWhiteSpace(detail)) message += detail;
            return message;
        }

        private async Task<ModelRestoreOutcome> RestorePreviousModelAsync(string path,
            string alias, bool restart, int previousContext, IList<PresetSnapshot> presets)
        {
            var outcome = new ModelRestoreOutcome();
            if (string.IsNullOrWhiteSpace(path) || !BasaltModelValidator.IsUsable(path))
            {
                ApplyModelSelection(null, null);
                outcome.PreferencesSaved = SavePreferences();
                outcome.ConfigsRestored = RestorePresetSnapshots(presets, out outcome.Error);
                outcome.ServiceRestored = !restart;
                running = false;
                SetStopped();
                return outcome;
            }
            ApplyModelSelection(path, alias);
            if (previousContext >= 0 && previousContext < Contexts.Count)
            {
                selectedContext = previousContext;
                UpdateContextSelection();
            }
            outcome.ConfigsRestored = RestorePresetSnapshots(presets, out outcome.Error);
            outcome.PreferencesSaved = SavePreferences();
            if (!restart)
            {
                running = false;
                SetStopped();
                outcome.ServiceRestored = true;
                return outcome;
            }
            if (!outcome.ConfigsRestored)
            {
                // Do not start a service against a half-restored preset set.
                running = false;
                SetStopped();
                return outcome;
            }
            // This starts from the restored presets and uses savePreferences:
            // false so a failed preference write is reported instead of being
            // silently overwritten while bringing the old model back.
            outcome.ServiceRestored = await StartServerInternalAsync(false);
            return outcome;
        }

        private async void ShowModelSwitchMenu(Control anchor)
        {
            if (busy || modelPickerOpening)
            {
                if (modelPicker != null && !modelPicker.IsDisposed)
                {
                    modelPicker.Activate();
                }
                return;
            }

            modelPickerOpening = true;
            try
            {
                await Task.Yield();
                if (modelPicker != null && !modelPicker.IsDisposed)
                {
                    modelPicker.Activate();
                    return;
                }

                using (var picker = new ModelPickerForm(GetCurrentModelPath(),
                    selectedModelAlias ?? modelId, root))
                {
                    modelPicker = picker;
                    try
                    {
                        if (picker.ShowDialog(this) != DialogResult.OK ||
                            string.IsNullOrWhiteSpace(picker.SelectedModelPath))
                        {
                            return;
                        }

                        string path = picker.SelectedModelPath;
                        string alias = string.IsNullOrWhiteSpace(picker.SelectedModelAlias)
                            ? Path.GetFileNameWithoutExtension(path)
                            : picker.SelectedModelAlias;
                        await SwitchModelAsync(path, alias);
                    }
                    finally
                    {
                        modelPicker = null;
                    }
                }
            }
            finally
            {
                modelPickerOpening = false;
            }
        }

        private async Task OnUpdateButtonClickAsync()
        {
            if (updateCheckRunning || updateInProgress || busy || setupOpen ||
                launcherUpdateCheckRunning || launcherUpdateInProgress)
            {
                return;
            }
            if (BasaltUpdateChecker.UpdateActionable(latestReleaseTag,
                    localBasaltVersion, basaltUpdateAvailable))
            {
                await StartOfferedUpdateAsync();
                return;
            }
            await CheckForUpdatesAsync(true);
            // One-click flow: when the check just above found something
            // installable (including the "install Ada build" offer for a
            // locally unpacked engine), go straight into the download and
            // install instead of making the user click a second time.
            if (basaltUpdateAvailable && !string.IsNullOrWhiteSpace(latestReleaseTag))
            {
                await StartOfferedUpdateAsync();
            }
        }

        /// <summary>
        /// Starts the offered engine update. When the local engine was
        /// unpacked by hand it carries no .basalt-build marker, so ask first:
        /// download the latest build, or just remember the latest tag as the
        /// installed one without downloading anything.
        /// </summary>
        private async Task StartOfferedUpdateAsync()
        {
            string tag = latestReleaseTag;
            if (string.IsNullOrWhiteSpace(tag))
            {
                return;
            }
            if (BasaltUpdateChecker.MissingBuildMarkerOffer(tag, localBasaltVersion))
            {
                DialogResult answer = MessageBox.Show(this,
                    "检测到当前引擎没有构建标记（.basalt-build），可能是手动解压安装的。\n" +
                    "引擎版本号不含构建号，控制台无法确认磁盘上是哪个 -ada.N 构建。\n\n" +
                    "最新 Ada 版本：" + tag + "\n\n" +
                    "· 点“是”：下载并安装 " + tag + "（自动校验并重启服务）\n" +
                    "· 点“否”：我已手动安装了 " + tag + "，只写入标记，不下载\n" +
                    "· 点“取消”：暂不处理\n\n继续吗？",
                    "Basalt 控制台 · 引擎构建标记",
                    MessageBoxButtons.YesNoCancel,
                    MessageBoxIcon.Question);
                if (answer == DialogResult.Cancel)
                {
                    return;
                }
                if (answer == DialogResult.No)
                {
                    BasaltUpdateChecker.WriteBuildMarker(root, tag);
                    localBasaltVersion = tag;
                    basaltUpdateAvailable = false;
                    SavePreferences();
                    ApplyBasaltVersionLabel();
                    RefreshUpdateNotice();
                    if (footerLabel != null)
                    {
                        footerLabel.ForeColor = Color.FromArgb(78, 211, 154);
                        footerLabel.Text = "已将当前引擎标记为 " + tag +
                            "，不会再提示更新。";
                    }
                    return;
                }
            }
            await RunOnlineUpdateAsync(tag);
        }

        private async Task OnLauncherUpdateButtonClickAsync()
        {
            if (launcherUpdateCheckRunning || launcherUpdateInProgress ||
                updateInProgress || busy || setupOpen)
            {
                return;
            }
            if (pendingLauncherUpdate != null)
            {
                await PromptAndStartLauncherUpdateAsync();
                return;
            }

            launcherStatusRevision++;
            launcherUpdateCheckFailed = false;
            launcherUpdateButton.Enabled = false;
            launcherUpdateButton.Text = UiLanguage.T("正在检查更新…", "Checking for updates…");
            launcherUpdateButton.Invalidate();
            bool found = false;
            try
            {
                found = await CheckLauncherUpdateAsync(true);
                if (found)
                {
                    await PromptAndStartLauncherUpdateAsync();
                }
            }
            finally
            {
                if (!IsDisposed)
                {
                    launcherUpdateButton.Enabled = true;
                    if (!launcherUpdateButtonActive && !launcherUpdateInProgress)
                    {
                        launcherUpdateButton.Text = LauncherUpdateLabel();
                        launcherUpdateButton.ForeColor = Color.FromArgb(146, 158, 172);
                        launcherUpdateButton.BorderColor = Color.Transparent;
                        launcherUpdateButton.Invalidate();
                    }
                }
            }

            if (!found && !launcherUpdateCheckFailed && !IsDisposed)
            {
                ShowLauncherLatestStatus();
            }
        }

        /// <summary>
        /// Checks the launcher's own public release feed. A newer launcher is
        /// offered as a browser download; it is never installed silently.
        /// Returns true when a newer release was found.
        /// </summary>
        private async Task<bool> CheckLauncherUpdateAsync(bool manual)
        {
            if (launcherUpdateCheckRunning)
            {
                return false;
            }
            if (!LauncherUpdateChecker.Enabled)
            {
                // Never offer the upstream panel: it would overwrite this
                // Ada-specific build on the next restart.
                if (manual && !IsDisposed && footerLabel != null)
                {
                    footerLabel.ForeColor = Color.FromArgb(88, 101, 116);
                    footerLabel.Text = UiLanguage.T(
                        "当前为 Basalt-Ada 定制版，控制台更新已关闭。引擎更新请使用 Basalt 更新。",
                        "Ada-specific build: console self-update is off. Use Basalt update for the engine.");
                }
                return false;
            }

            launcherUpdateCheckRunning = true;
            launcherUpdateCheckFailed = false;
            try
            {
                LauncherReleaseInfo release = await AwaitUpdateCheck<LauncherReleaseInfo>(
                    LauncherUpdateChecker.FetchLatestRelease,
                    LauncherUpdateCheckTimeoutMs,
                    "控制台版本检查超时");
                int comparison = BasaltUpdateChecker.CompareVersions(
                    release.Tag, LauncherUpdateChecker.CurrentVersion);
                if (comparison > 0)
                {
                    ShowLauncherUpdateAvailable(release);
                    if (manual)
                    {
                        footerLabel.ForeColor = Color.FromArgb(201, 161, 96);
                        footerLabel.Text = UiLanguage.T(
                            "发现控制台新版本 " + release.Tag,
                            "Control panel update " + release.Tag + " available");
                    }
                    return true;
                }

                ClearLauncherUpdateAvailable();
                if (manual)
                {
                    footerLabel.ForeColor = Color.FromArgb(88, 101, 116);
                    footerLabel.Text = UiLanguage.T(
                        "控制台已是最新版本 " + LauncherUpdateChecker.CurrentVersion,
                        "Control panel is up to date (" + LauncherUpdateChecker.CurrentVersion + ")");
                }
                return false;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("launcher update check failed: " + ex.Message);
                launcherUpdateCheckFailed = true;
                if (manual)
                {
                    bool timedOut = ex is TimeoutException;
                    footerLabel.ForeColor = Color.FromArgb(214, 150, 120);
                    footerLabel.Text = UiLanguage.T(
                        timedOut
                            ? "控制台版本检查超时，请检查网络或加速器"
                            : "控制台更新检查失败，请稍后再试",
                        timedOut
                            ? "Control panel version check timed out; check your network or accelerator"
                            : "Control panel update check failed; try again later");
                }
                return false;
            }
            finally
            {
                launcherUpdateCheckRunning = false;
            }
        }

        private void OpenReleasePage(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                return;
            }
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Debug.WriteLine("open release page failed: " + ex.Message);
                MessageBox.Show(this, "无法打开下载页面，请手动访问：\n" + url,
                    "Basalt 控制台 · 检查更新", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        private async void CheckCatalogOnTimer()
        {
            checkingModels = true;
            nextModelCheckUtc = DateTime.UtcNow.AddMinutes(15);
            try
            {
                if (string.IsNullOrWhiteSpace(root)) return;
                string folder = SetupWizardForm.FindModelsFolder(root, false);
                await ModelCatalog.CheckAsync(folder, false);
                if (IsDisposed || folder != SetupWizardForm.FindModelsFolder(root, false)) return;
                modelNoticeFolder = folder;
                bool retry = false;
                foreach (var entry in ModelCatalog.Entries)
                    retry |= entry.CheckFailed;
                nextModelCheckUtc = DateTime.UtcNow.AddMinutes(retry ? 15 : 60);
                RefreshUpdateNotice();
                await EvaluateAutoUpdateModelAsync(folder);
            }
            catch (Exception ex) { Debug.WriteLine(ex); }
            finally { checkingModels = false; }
        }

        /// <summary>
        /// Decides whether an installed model should be refreshed without any
        /// click, then downloads it. The decision is the pure
        /// AutoUpdateDecision.ForModel; this method turns "yes" into a
        /// ModelDownload.Fetch on a worker thread and logs the outcome. The
        /// download itself runs off the UI thread (a GB-sized weight file must
        /// not freeze the console), while the decision and the post-download
        /// UI updates stay on the UI thread. A model swap never runs while the
        /// service has a request in flight, and only inside the quiet window.
        /// </summary>
        private async Task EvaluateAutoUpdateModelAsync(string folder)
        {
            if (autoUpdatePolicy == null || !autoUpdatePolicy.Enabled ||
                autoUpdateModelRunning || autoUpdateEngineRunning ||
                updateInProgress || busy || setupOpen)
            {
                return;
            }
            if (string.IsNullOrWhiteSpace(folder))
            {
                return;
            }
            if (autoUpdatePolicy.ModelScope == AutoUpdateModelScope.Off)
            {
                return;
            }

            string selectedPath = GetModelPreferenceValue();
            string selectedFile = string.IsNullOrWhiteSpace(selectedPath)
                ? null : Path.GetFileName(selectedPath);
            bool selectedHasUpdate = false;
            int updateCount = 0;
            ModelCatalogEntry candidate = null;
            foreach (var entry in ModelCatalog.Entries)
            {
                if (!entry.HasUpdate(folder))
                {
                    continue;
                }
                updateCount++;
                if (!string.IsNullOrWhiteSpace(selectedFile) &&
                    string.Equals(entry.FileName, selectedFile,
                        StringComparison.OrdinalIgnoreCase))
                {
                    selectedHasUpdate = true;
                }
                // Prefer the model the service actually serves; otherwise take
                // the first installed one that has a newer file.
                if (candidate == null ||
                    (!string.IsNullOrWhiteSpace(selectedFile) &&
                     string.Equals(entry.FileName, selectedFile,
                         StringComparison.OrdinalIgnoreCase)))
                {
                    candidate = entry;
                }
            }
            if (candidate == null || updateCount == 0)
            {
                return;
            }

            bool serviceIdle = !running || (!requestBusy && !busy);
            bool inWindow = autoUpdatePolicy.InDownloadWindow(DateTime.Now);
            if (AutoUpdateDecision.ForModel(autoUpdatePolicy, true,
                    selectedHasUpdate, updateCount, inWindow, serviceIdle) !=
                AutoUpdateAction.DownloadModel)
            {
                DiagnosticsLog.Info(DiagnosticsArea.Model, "无人值守模型检查",
                    "跳过",
                    string.Format("发现 {0} 个可更新模型；范围={1}，空闲={2}，窗口={3}，当前模型有更新={4}",
                        updateCount, autoUpdatePolicy.ModelScope, serviceIdle,
                        inWindow, selectedHasUpdate));
                return;
            }

            string already = LauncherStorage.ReadValue(LauncherStorage.PrefsReadPath,
                AutoUpdatePolicy.LastModelFileKey);
            if (!string.IsNullOrWhiteSpace(already) &&
                string.Equals(already, candidate.FileName,
                    StringComparison.OrdinalIgnoreCase) &&
                string.Equals(LauncherStorage.ReadValue(LauncherStorage.PrefsReadPath,
                    AutoUpdatePolicy.LastModelCheckKey),
                    candidate.UpdatedAt, StringComparison.OrdinalIgnoreCase))
            {
                // Already offered this exact file; wait for the next check so
                // a failed download does not spin in a tight loop.
                return;
            }

            autoUpdateModelRunning = true;
            DiagnosticsLog.Info(DiagnosticsArea.Model, "无人值守模型更新",
                "开始", "准备下载 " + candidate.FileName +
                "（" + candidate.SizeText + "）");
            try
            {
                var progress = new Progress<ModelDownloadProgress>(delegate(ModelDownloadProgress info)
                {
                    if (IsDisposed || info == null)
                    {
                        return;
                    }
                    detailLabel.Text = string.Format("无人值守下载模型 {0}% · {1} / {2}",
                        info.Percent,
                        ModelCatalog.FormatSize(info.Received),
                        ModelCatalog.FormatSize(info.Total));
                });
                // The download runs on a worker thread: a GB-sized weight file
                // must not freeze the console. Progress<T> posts back to the
                // UI thread automatically, so the readout stays live.
                string saved = await Task.Run(delegate
                {
                    return ModelDownload.Fetch(candidate, folder,
                        CancellationToken.None, progress, true);
                });
                candidate.UpdateAvailable = false;
                candidate.CheckedFolder = folder;
                LauncherStorage.UpdateValues(LauncherStorage.PrefsWritePath, new[]
                {
                    new KeyValuePair<string, string>(AutoUpdatePolicy.LastModelFileKey,
                        candidate.FileName),
                    new KeyValuePair<string, string>(AutoUpdatePolicy.LastModelCheckKey,
                        candidate.UpdatedAt ?? "")
                });
                footerLabel.ForeColor = Color.FromArgb(78, 211, 154);
                footerLabel.Text = "已无人值守更新模型 " + candidate.FileName;
                DiagnosticsLog.Info(DiagnosticsArea.Model, "无人值守模型更新",
                    "完成", "已保存到 " + saved);
                RefreshUpdateNotice();
            }
            catch (Exception ex)
            {
                Debug.WriteLine("unattended model update failed: " + ex.Message);
                DiagnosticsLog.Error(DiagnosticsArea.Model, "无人值守模型更新",
                    "失败", "下载 " + candidate.FileName + " 失败", ex);
                footerLabel.ForeColor = Color.FromArgb(214, 150, 120);
                footerLabel.Text = "无人值守模型更新失败：" + candidate.FileName;
            }
            finally
            {
                autoUpdateModelRunning = false;
            }
        }

        private void OnUpdateNoticeLinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            string url = e.Link == null ? null : e.Link.LinkData as string;
            if (url == "models" && modelNoticeFolder != null)
            {
                using (var library = new ModelLibraryForm(modelNoticeFolder)) library.ShowDialog(this);
                RefreshUpdateNotice();
                return;
            }
            if (!string.IsNullOrWhiteSpace(url))
            {
                OpenReleasePage(url);
            }
        }

        /// <summary>
        /// Renders the single-line update reminder. Each version is a link to
        /// its release page, so the changelog stays on the release page and is
        /// never duplicated (or truncated) inside the window.
        /// </summary>
        private void RefreshUpdateNotice()
        {
            if (launcherUpdateNotice == null)
            {
                return;
            }

            string consolePart = null;
            string consoleUrl = null;
            if (pendingLauncherUpdate != null &&
                !string.IsNullOrWhiteSpace(pendingLauncherUpdate.Tag))
            {
                consolePart = UiLanguage.T("控制台 ", "Console ") + pendingLauncherUpdate.Tag +
                    UpdateDateSuffix(pendingLauncherUpdate.PublishedAt);
                consoleUrl = pendingLauncherUpdate.NotesUrl;
            }

            string basaltPart = null;
            string basaltUrl = null;
            if (basaltUpdateAvailable && !string.IsNullOrWhiteSpace(latestReleaseTag))
            {
                basaltPart = "Basalt " + latestReleaseTag +
                    UpdateDateSuffix(latestBasaltPublishedAt);
                basaltUrl = BasaltUpdateChecker.RepositoryUrl + "/releases/tag/" +
                    Uri.EscapeDataString(latestReleaseTag);
            }

            int count = 0, uncertain = 0;
            ModelCatalogEntry newest = null;
            if (modelNoticeFolder != null)
            {
                foreach (var entry in ModelCatalog.Entries)
                {
                    if (entry.CheckedFolder != modelNoticeFolder) continue;
                    // Only an installed model can tell the user whether an
                    // update is waiting. Catalog rows that merely failed to
                    // load must never inflate this into "N models unverified".
                    if (entry.CheckFailed && entry.IsInstalled(modelNoticeFolder)) uncertain++;
                    if (!entry.HasUpdate(modelNoticeFolder)) continue;
                    count++;
                    if (newest == null || string.CompareOrdinal(entry.UpdatedAt, newest.UpdatedAt) > 0)
                        newest = entry;
                }
            }
            var parts = new List<string>();
            var urls = new List<string>();
            // Catalog checks that fail or only reach the mirror say nothing
            // about the selected model. Do not turn them into a header warning
            // when no actual update was found.
            bool compact = count > 0;
            if (consolePart != null)
            {
                parts.Add(consolePart);
                urls.Add(consoleUrl);
            }
            if (basaltPart != null)
            {
                parts.Add(basaltPart);
                urls.Add(basaltUrl);
            }
            if (count > 0)
            {
                string models = UiLanguage.T("模型更新 ", "Models ") + count +
                    " · " + newest.UpdatedAt + " UTC";
                if (uncertain > 0)
                    models += " · " + UiLanguage.T("待核实 ", "unverified ") + uncertain;
                parts.Add(models);
                urls.Add(count == 1 && uncertain == 0 ? newest.NotesUrl : "models");
            }
            launcherUpdateNotice.Links.Clear();
            if (parts.Count == 0)
            {
                launcherUpdateNotice.Text = "";
                launcherUpdateNotice.Visible = false;
                return;
            }
            string separator = " ｜ ";
            string prefix = compact ? "" : UiLanguage.T("发现新版本：", "Updates: ");
            if (TextRenderer.MeasureText(prefix + string.Join(separator, parts), launcherUpdateNotice.Font).Width >
                launcherUpdateNotice.Width - 10)
            {
                prefix = "";
                separator = "  |  ";
                for (int i = 0; i < parts.Count; i++)
                    parts[i] = parts[i].Replace("（更新于 ", " ").Replace("）", "")
                        .Replace(" (updated ", " ").Replace(")", "");
            }
            if (compact && TextRenderer.MeasureText(string.Join(separator, parts), launcherUpdateNotice.Font).Width >
                launcherUpdateNotice.Width - 10)
            {
                parts[parts.Count - 1] = UiLanguage.T("模型 ", "Models ") + count +
                    (uncertain > 0 ? UiLanguage.T(" 待核实 ", " pending ") + uncertain : "");
            }
            launcherUpdateNotice.Text = prefix + string.Join(separator, parts);
            int offset = prefix.Length;
            for (int i = 0; i < parts.Count; i++)
            {
                launcherUpdateNotice.Links.Add(offset, parts[i].Length, urls[i]);
                offset += parts[i].Length + separator.Length;
            }
            launcherUpdateNotice.Visible = true;
        }

        private static string UpdateDateSuffix(DateTime? publishedAtUtc)
        {
            if (!publishedAtUtc.HasValue)
            {
                return "";
            }
            string date = publishedAtUtc.Value.ToLocalTime()
                .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            return UiLanguage.T("（更新于 " + date + "）", " (updated " + date + ")");
        }

        private static string ReleaseDateLine(DateTime? publishedAtUtc)
        {
            if (!publishedAtUtc.HasValue)
            {
                return "";
            }
            return "发布时间：" + publishedAtUtc.Value.ToLocalTime()
                .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "。\n";
        }

        private void ShowLauncherUpdateAvailable(LauncherReleaseInfo release)
        {
            if (release == null || string.IsNullOrWhiteSpace(release.Tag))
            {
                return;
            }
            pendingLauncherUpdate = release;
            launcherUpdateButtonActive = true;
            launcherStatusRevision++;
            RefreshUpdateNotice();
            if (launcherUpdateButton != null)
            {
                launcherUpdateButton.Text = UiLanguage.T(
                    "控制台 v" + LauncherUpdateChecker.CurrentVersion + " → " + release.Tag,
                    "Console v" + LauncherUpdateChecker.CurrentVersion + " → " + release.Tag);
                launcherUpdateButton.ForeColor = Color.FromArgb(246, 183, 89);
                launcherUpdateButton.BorderColor = Color.FromArgb(92, 68, 35);
                launcherUpdateButton.Invalidate();
            }
        }

        private void ClearLauncherUpdateAvailable()
        {
            pendingLauncherUpdate = null;
            launcherStatusRevision++;
            RefreshUpdateNotice();
            if (launcherUpdateButton != null && launcherUpdateButtonActive && !launcherUpdateInProgress)
            {
                launcherUpdateButtonActive = false;
                launcherUpdateButton.Text = LauncherUpdateLabel();
                launcherUpdateButton.ForeColor = Color.FromArgb(146, 158, 172);
                launcherUpdateButton.BorderColor = Color.Transparent;
                launcherUpdateButton.Invalidate();
            }
        }

        private async Task PromptAndStartLauncherUpdateAsync()
        {
            LauncherReleaseInfo release = pendingLauncherUpdate;
            if (release == null || launcherUpdateInProgress || busy || setupOpen || updateCheckRunning)
            {
                return;
            }

            DialogResult answer = MessageBox.Show(this,
                "发现 Basalt 控制台新版本 " + release.Tag + "。\n" +
                "当前版本 " + LauncherUpdateChecker.CurrentVersion + "。\n" +
                ReleaseDateLine(release.PublishedAt) +
                "\n" +
                "更新说明可在主界面顶部点版本号查看。\n\n" +
                "是否现在下载并更新？更新会关闭当前控制台。",
                "Basalt 控制台 · 软件更新",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);
            if (answer != DialogResult.Yes)
            {
                return;
            }
            await RunLauncherUpdateAsync(release);
        }

        private async Task RunLauncherUpdateAsync(LauncherReleaseInfo release)
        {
            if (release == null || launcherUpdateInProgress || updateInProgress || busy || setupOpen)
            {
                return;
            }

            launcherUpdateInProgress = true;
            bool previousBusy = busy;
            busy = true;
            LauncherPreparedUpdate prepared = null;
            bool exitAfterStart = false;
            try
            {
                bool installedCopy = IsInstalledLauncherCopy();
                SetUpdateBusy(
                    UiLanguage.T("正在更新控制台", "Updating control panel"),
                    UiLanguage.T("正在下载 " + release.Tag + " 更新包…",
                        "Downloading " + release.Tag + "…"));

                var launcherSpeed = new DownloadSpeedMonitor();
                launcherSpeed.Reset(0);
                Action<int, long, long> progress = delegate(int percent, long received, long total)
                {
                    if (IsDisposed)
                    {
                        return;
                    }
                    try
                    {
                        BeginInvoke(new Action(delegate
                        {
                            if (!launcherUpdateInProgress)
                            {
                                return;
                            }
                            launcherSpeed.Report(received);
                            DownloadSlowState slow = launcherSpeed.Evaluate(percent >= 0, received >= 0);
                            launcherUpdateButton.Text = percent >= 0
                                ? UiLanguage.T("下载 " + percent + "%", "Download " + percent + "%")
                                : UiLanguage.T("下载中…", "Downloading…");
                            if (slow == DownloadSlowState.Slow)
                            {
                                footerLabel.Text = UiLanguage.T(
                                    "下载较慢。可换网络或开启加速后重试。",
                                    "Slow download. Try another network or an accelerator.");
                                footerLabel.ForeColor = Color.FromArgb(224, 158, 126);
                            }
                            else
                            {
                                footerLabel.Text = UiLanguage.T(
                                    "下载控制台 " + release.Tag + "…",
                                    "Downloading console " + release.Tag + "…") +
                                    (launcherSpeed.BytesPerSecond > 0
                                        ? "  " + SetupFormat.Speed(launcherSpeed.BytesPerSecond)
                                        : "");
                                footerLabel.ForeColor = Color.FromArgb(201, 161, 96);
                            }
                        }));
                    }
                    catch
                    {
                    }
                };

                Action<string> status = delegate(string message)
                {
                    if (IsDisposed || string.IsNullOrWhiteSpace(message))
                    {
                        return;
                    }
                    try
                    {
                        BeginInvoke(new Action(delegate
                        {
                            if (launcherUpdateInProgress)
                            {
                                detailLabel.Text = message;
                            }
                        }));
                    }
                    catch
                    {
                    }
                };

                prepared = await Task.Run(
                    () => LauncherUpdater.Prepare(release, installedCopy, progress, status));

                if (prepared.IsInstaller)
                {
                    SetUpdateBusy(
                        UiLanguage.T("正在安装控制台", "Installing control panel"),
                        UiLanguage.T("即将关闭控制台并运行安装程序…",
                            "Closing and starting the installer…"));
                    launcherUpdateButton.Text = UiLanguage.T("安装 " + release.Tag + "…",
                        "Installing " + release.Tag + "…");
                    LauncherUpdater.StartInstaller(prepared);
                }
                else
                {
                    SetUpdateBusy(
                        UiLanguage.T("正在替换控制台", "Replacing control panel"),
                        UiLanguage.T("下载完成，正在重启…", "Downloaded; restarting…"));
                    launcherUpdateButton.Text = UiLanguage.T("重启中…", "Restarting…");
                    LauncherUpdater.StartPortableSwap(prepared, Application.ExecutablePath);
                }
                exitAfterStart = true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("launcher update failed: " + ex.Message);
                if (prepared != null)
                {
                    prepared.Cleanup();
                }
                string reason = BasaltUpdateChecker.DescribeUpdateError(ex);
                if (string.IsNullOrWhiteSpace(reason) || reason == "无法读取 GitHub 更新信息")
                {
                    reason = ex.Message;
                }
                launcherUpdateButton.Text = UiLanguage.T("更新失败 · 重试", "Update failed · Retry");
                launcherUpdateButton.ForeColor = Color.FromArgb(224, 158, 126);
                launcherUpdateButton.BorderColor = Color.FromArgb(92, 58, 46);
                footerLabel.ForeColor = Color.FromArgb(214, 150, 120);
                footerLabel.Text = UiLanguage.English
                    ? "Control panel update failed: " + reason
                    : "控制台更新失败：" + reason;
            }
            finally
            {
                launcherUpdateInProgress = false;
                busy = previousBusy;
                if (!exitAfterStart && !IsDisposed)
                {
                    launcherUpdateButton.Enabled = true;
                    launcherUpdateButton.Invalidate();
                    updateButton.Enabled = true;
                    updateButton.Invalidate();
                }
            }

            if (exitAfterStart)
            {
                Application.Exit();
            }
            else if (!IsDisposed)
            {
                try
                {
                    await RefreshAsync(false);
                }
                catch
                {
                }
            }
        }

        private static bool IsInstalledLauncherCopy()
        {
            try
            {
                string exe = Path.GetFullPath(Application.ExecutablePath);
                string installedRoot = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Programs",
                    "BasaltControlPanel");
                installedRoot = installedRoot.TrimEnd(Path.DirectorySeparatorChar) +
                    Path.DirectorySeparatorChar;
                return exe.StartsWith(installedRoot, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private string BasaltVersionLabel()
        {
            if (string.IsNullOrWhiteSpace(localBasaltVersion))
            {
                return "Basalt";
            }
            string version = localBasaltVersion.Trim();
            if (!version.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            {
                version = "v" + version;
            }
            return "Basalt " + version;
        }

        private string BasaltLatestVersionLabel()
        {
            return BasaltVersionLabel() + UiLanguage.T(" · 最新", " · latest");
        }

        private async void ResetBasaltStatusLater(int revision)
        {
            try
            {
                await Task.Delay(2600);
            }
            catch
            {
                return;
            }
            if (IsDisposed || revision != basaltStatusRevision ||
                basaltUpdateAvailable || updateInProgress || updateCheckRunning)
            {
                return;
            }
            updateButton.Text = BasaltVersionLabel();
            updateButton.ForeColor = Color.FromArgb(146, 158, 172);
            updateButton.BorderColor = Color.Transparent;
            updateButton.Invalidate();
        }

        private void ApplyBasaltVersionLabel()
        {
            if (updateButton == null || basaltUpdateAvailable || updateInProgress)
            {
                return;
            }
            updateButton.Text = BasaltVersionLabel();
            updateButton.ForeColor = Color.FromArgb(146, 158, 172);
            updateButton.BorderColor = Color.Transparent;
            updateButton.Invalidate();
        }

        private async Task RefreshLocalBasaltVersionAsync()
        {
            if (!string.IsNullOrWhiteSpace(localBasaltVersion))
            {
                ApplyBasaltVersionLabel();
                return;
            }
            try
            {
                string version = await Task.Run(
                    () => BasaltUpdateChecker.ReadLocalVersion(root));
                if (!string.IsNullOrWhiteSpace(version))
                {
                    localBasaltVersion = version;
                    ApplyBasaltVersionLabel();
                    SavePreferences();
                }
            }
            catch
            {
            }
        }

        internal static async Task<T> AwaitUpdateCheck<T>(
            Func<CancellationToken, T> check, int timeoutMs, string timeoutMessage)
        {
            using (var deadline = new CancellationTokenSource(timeoutMs))
            {
                try
                {
                    T result = await Task.Run(() => check(deadline.Token));
                    deadline.Token.ThrowIfCancellationRequested();
                    return result;
                }
                catch (OperationCanceledException ex)
                {
                    if (!deadline.IsCancellationRequested) throw;
                    throw new TimeoutException(timeoutMessage, ex);
                }
            }
        }

        /// <summary>
        /// The unattended engine pass. Runs at most once every 6 hours, never
        /// while the console is busy, and only when the policy is enabled. It
        /// reuses the same CheckForUpdatesAsync check (which also refreshes the
        /// visible button) and then hands the decision to the pure
        /// AutoUpdateDecision.ForEngine; a "yes" starts the dialog-free install
        /// pipeline. The whole pass is logged to DiagnosticsLog so a long
        /// running machine keeps an audit trail of every check.
        /// </summary>
        private async void CheckEngineUpdateOnTimer()
        {
            if (autoUpdatePolicy == null || !autoUpdatePolicy.Enabled ||
                autoUpdateEngineRunning)
            {
                nextEngineUpdateCheckUtc = DateTime.UtcNow.AddMinutes(15);
                return;
            }
            autoUpdateEngineRunning = true;
            string operationId = DiagnosticsLog.BeginOperation(DiagnosticsArea.Update,
                "无人值守引擎检查", "策略：" + AutoUpdatePolicy.Describe(autoUpdatePolicy));
            try
            {
                // unattended=true bypasses the 24-hour background-check gate:
                // this pass is the gate owner, so the decision below always
                // sees a fresh check result instead of a stale one.
                await CheckForUpdatesAsync(false, true);
                bool checkSucceeded = !updateCheckFailed;
                AutoUpdateAction action = checkSucceeded
                    ? AutoUpdateDecision.ForEngine(autoUpdatePolicy, true,
                        basaltUpdateAvailable, latestReleaseTag, localBasaltVersion)
                    : AutoUpdateAction.None;
                if (action == AutoUpdateAction.InstallEngine &&
                    !string.IsNullOrWhiteSpace(latestReleaseTag))
                {
                    DiagnosticsLog.Info(DiagnosticsArea.Update, "无人值守引擎检查",
                        "发现更新", "准备安装 " + latestReleaseTag);
                    await RunOnlineUpdateAsync(latestReleaseTag, true,
                        delegate(bool ok, string summary)
                        {
                            DiagnosticsLog.EndOperation(operationId, ok, summary);
                            // Leave a gap so a failed install does not retry
                            // on the very next timer tick.
                            nextEngineUpdateCheckUtc = DateTime.UtcNow.AddHours(6);
                        });
                    return;
                }
                DiagnosticsLog.Info(DiagnosticsArea.Update, "无人值守引擎检查",
                    checkSucceeded ? "无需更新" : "检查失败",
                    checkSucceeded
                        ? "本地 " + (string.IsNullOrWhiteSpace(localBasaltVersion)
                            ? "未知" : localBasaltVersion) + "，最新 " +
                          (string.IsNullOrWhiteSpace(latestReleaseTag)
                              ? "未知" : latestReleaseTag)
                        : "网络或 GitHub 不可达，稍后重试");
                nextEngineUpdateCheckUtc = DateTime.UtcNow.AddHours(6);
                DiagnosticsLog.EndOperation(operationId, checkSucceeded,
                    checkSucceeded ? "无可用更新" : "检查失败");
            }
            catch (Exception ex)
            {
                Debug.WriteLine("unattended engine check failed: " + ex.Message);
                DiagnosticsLog.Error(DiagnosticsArea.Update, "无人值守引擎检查",
                    "异常", "无人值守引擎检查异常", ex);
                nextEngineUpdateCheckUtc = DateTime.UtcNow.AddMinutes(30);
                DiagnosticsLog.EndOperation(operationId, false, "检查异常");
            }
            finally
            {
                autoUpdateEngineRunning = false;
            }
        }

        private async Task CheckForUpdatesAsync(bool manual = false,
            bool unattended = false)
        {
            if (updateCheckRunning || updateInProgress || busy || setupOpen)
            {
                return;
            }

            // Do not hit the Basalt release feed on every launch. The console
            // still checks once a day in the background; the visible update
            // button remains a manual, always-on-demand entry point. The
            // unattended pass is exempt: its own 6-hour cadence is the
            // throttle, and silently returning here would leave the
            // unattended decision working on a stale check result.
            if (!manual && !unattended &&
                DateTime.UtcNow - lastBasaltUpdateCheckUtc < BasaltUpdateCheckInterval)
            {
                return;
            }

            updateCheckRunning = true;
            updateCheckFailed = false;
            int revision = ++basaltStatusRevision;
            if (manual)
            {
                updateButton.Enabled = false;
                updateButton.Text = UiLanguage.T("正在检查更新…", "Checking for updates…");
                updateButton.Invalidate();
            }
            try
            {
                string local = localBasaltVersion;
                if (string.IsNullOrWhiteSpace(local))
                {
                    local = await Task.Run(() => BasaltUpdateChecker.ReadLocalVersion(root));
                    localBasaltVersion = local;
                }
                if (!manual)
                {
                    ApplyBasaltVersionLabel();
                }

                BasaltReleaseInfo release = await AwaitUpdateCheck<BasaltReleaseInfo>(
                    BasaltUpdateChecker.FetchLatestRelease,
                    BasaltUpdateCheckTimeoutMs,
                    "Basalt 版本检查超时");
                latestReleaseTag = release.Tag;
                latestBasaltPublishedAt = release.PublishedAt;
                lastBasaltUpdateCheckUtc = DateTime.UtcNow;
                SavePreferences();

                bool updateAvailable = string.IsNullOrWhiteSpace(local) ||
                    BasaltUpdateChecker.CompareVersions(release.Tag, local) > 0;
                // The Ada engine prints only "v0.7.2", so an unknown build
                // number compares equal to any -ada.N of the same base. Offer
                // the Ada build explicitly instead of hiding it: it is also
                // the way back if an upstream Blackwell package ever replaced
                // the sm_89 binaries.
                bool adaBuildOffered = !updateAvailable &&
                    BasaltUpdateChecker.IsAdaTag(release.Tag) &&
                    BasaltUpdateChecker.AdaBuildNumberOf(local) < 0;
                basaltUpdateAvailable = updateAvailable || adaBuildOffered;
                RefreshUpdateNotice();
                if (updateAvailable)
                {
                    updateButton.Text = string.IsNullOrWhiteSpace(local)
                        ? "Basalt " + release.Tag + UiLanguage.T(" · 在线安装", " · Install")
                        : BasaltVersionLabel() + " → " + release.Tag;
                    updateButton.ForeColor = Color.FromArgb(246, 183, 89);
                    updateButton.BorderColor = Color.FromArgb(92, 68, 35);
                }
                else if (adaBuildOffered)
                {
                    updateButton.Text = BasaltVersionLabel() +
                        UiLanguage.T(" · 安装 Ada 构建", " · Install Ada build");
                    updateButton.ForeColor = Color.FromArgb(146, 178, 214);
                    updateButton.BorderColor = Color.FromArgb(52, 74, 98);
                }
                else if (manual)
                {
                    int comparison = BasaltUpdateChecker.CompareVersions(release.Tag, local);
                    if (comparison < 0)
                    {
                        updateButton.Text = BasaltVersionLabel() + (UiLanguage.English
                            ? " · Local is newer"
                            : " · 本地较新");
                    }
                    else
                    {
                        updateButton.Text = BasaltLatestVersionLabel();
                        ResetBasaltStatusLater(revision);
                    }
                    updateButton.ForeColor = Color.FromArgb(146, 158, 172);
                    updateButton.BorderColor = Color.Transparent;
                }
                else
                {
                    ApplyBasaltVersionLabel();
                }

                if (manual)
                {
                    footerLabel.ForeColor = Color.FromArgb(88, 101, 116);
                    footerLabel.Text = "";
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("update check failed: " + ex.Message);
                updateCheckFailed = true;
                string reason = BasaltUpdateChecker.DescribeUpdateError(ex);
                // The check failure must leave an audit trail, not just a
                // button label: on a long-running machine the user cannot see
                // a popup after the fact, and the unattended pass needs the
                // same record. This is the "检测日志处理" requirement for the
                // update path.
                DiagnosticsLog.Error(DiagnosticsArea.Update,
                    manual ? "Basalt 更新检查" : "后台 Basalt 更新检查",
                    "失败", reason, ex);
                if (manual)
                {
                    updateButton.Text = UiLanguage.T("Basalt 更新失败 · 重试",
                        "Basalt update failed · Retry");
                    updateButton.ForeColor = Color.FromArgb(224, 158, 126);
                    updateButton.BorderColor = Color.FromArgb(92, 58, 46);
                    footerLabel.ForeColor = Color.FromArgb(214, 150, 120);
                    footerLabel.Text = UiLanguage.English
                        ? "Update check failed: " + reason + ". Click Check updates to retry."
                        : "更新检查失败：" + reason + "，点“Basalt 更新”重试";
                }
            }
            finally
            {
                updateButton.Enabled = true;
                updateCheckRunning = false;
                if (!manual && !basaltUpdateAvailable)
                {
                    ApplyBasaltVersionLabel();
                }
                updateButton.Invalidate();
            }
        }

        private async Task RunOnlineUpdateAsync(string tag)
        {
            await RunOnlineUpdateAsync(tag, false, null);
        }

        /// <summary>
        /// The engine update pipeline. unattended=true skips both confirmation
        /// dialogs and drives the run from the background checker; the optional
        /// onResult callback reports the outcome so the unattended runner can
        /// decide whether to retry or give up. Models, control_prefs.ini and
        /// the Ada config presets are never touched here: BasaltUpdater.Install
        /// only swaps bin/serve/data/docs/tools.
        /// </summary>
        private async Task RunOnlineUpdateAsync(string tag, bool unattended,
            Action<bool, string> onResult)
        {
            if (updateInProgress || string.IsNullOrWhiteSpace(tag))
            {
                return;
            }

            string operationId = DiagnosticsLog.BeginOperation(DiagnosticsArea.Update,
                unattended ? "无人值守引擎更新" : "在线更新引擎",
                "目标 " + tag + " · 当前 " + (string.IsNullOrWhiteSpace(localBasaltVersion)
                    ? "未知" : localBasaltVersion));

            if (!unattended)
            {
                DialogResult confirm = MessageBox.Show(this,
                    "将从 Basalt-Ada Release 下载并安装 " + tag + "。\n" +
                    ReleaseDateLine(latestBasaltPublishedAt) + "\n" +
                    "只替换 bin、serve 等运行时文件，不会改动 models、模型文件或已有配置；" +
                    "更新包会校验 SHA-256。\n" +
                    "该通道只接受 -ada 构建（sm_89），上游 Blackwell 包会被拒绝。\n\n继续吗？",
                    "Basalt 控制台 · 在线更新",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (confirm != DialogResult.Yes)
                {
                    return;
                }
            }

            updateInProgress = true;
            busy = true;
            bool wasRunning = running;
            if (!wasRunning && PortOpen())
            {
                int pid = FindPidByPort();
                if (pid != 0)
                {
                    try
                    {
                        using (var listener = Process.GetProcessById(pid))
                        {
                            wasRunning = ServiceIdentity.Matches(listener, root);
                        }
                    }
                    catch
                    {
                    }
                }
            }
            BasaltPreparedUpdate prepared = null;
            string finalFooter = null;
            Color finalFooterColor = Color.Empty;
            try
            {
                SetUpdateBusy("正在在线更新", "正在获取官方 " + tag + " 更新包…");
                updateButton.Text = "Basalt 准备更新…";

                var engineSpeed = new DownloadSpeedMonitor();
                engineSpeed.Reset(0);
                engineSpeed.SourceName = "GitHub";
                Action<int, long, long> progress = delegate(int percent, long received, long total)
                {
                    if (IsDisposed)
                    {
                        return;
                    }
                    try
                    {
                        BeginInvoke(new Action(delegate
                        {
                            engineSpeed.Report(received);
                            DownloadSlowState slow = engineSpeed.Evaluate(percent >= 0, received >= 0);
                            UpdateDownloadProgress(tag, percent, received, total,
                                slow == DownloadSlowState.Slow,
                                engineSpeed.BytesPerSecond);
                        }));
                    }
                    catch
                    {
                    }
                };

                Action<SetupProgressUpdate> dependencies = delegate(SetupProgressUpdate update)
                {
                    if (IsDisposed || update == null)
                    {
                        return;
                    }
                    try
                    {
                        BeginInvoke(new Action(delegate
                        {
                            string text = "第 " + update.Step + " / " + SetupSteps.Count +
                                " 步 · " + (string.IsNullOrWhiteSpace(update.Action)
                                    ? SetupSteps.Action(update.Step) : update.Action);
                            if (!string.IsNullOrWhiteSpace(update.Component))
                            {
                                text += " · " + update.Component;
                            }
                            if (update.Slow)
                            {
                                footerLabel.Text = "下载较慢（单线程直连 GitHub）。可开启加速器/代理，或换网络后重试。";
                                footerLabel.ForeColor = Color.FromArgb(224, 158, 126);
                            }
                            else
                            {
                                footerLabel.Text = "正在配置 Python 与 CUDA 环境…";
                                footerLabel.ForeColor = Color.FromArgb(201, 161, 96);
                            }
                            detailLabel.Text = text;
                        }));
                    }
                    catch
                    {
                    }
                };

                prepared = await Task.Run(
                    () => BasaltUpdater.Prepare(tag, progress, root, dependencies));

                if (wasRunning)
                {
                    if (!unattended)
                    {
                        DialogResult answer = MessageBox.Show(
                            this,
                            "在线更新需要停止当前 Basalt 服务，更新完成后会自动重启。继续吗？",
                            "Basalt 控制台 · 在线更新",
                            MessageBoxButtons.YesNo,
                            MessageBoxIcon.Question);
                        if (answer != DialogResult.Yes)
                        {
                            updateButton.Text = "Basalt " + tag + " 可更新";
                            updateButton.ForeColor = Color.FromArgb(246, 183, 89);
                            updateButton.BorderColor = Color.FromArgb(92, 68, 35);
                            SetUpdateBusy("已取消更新", "更新包已校验通过，服务没有改动。");
                            DiagnosticsLog.EndOperation(operationId, true,
                                "用户取消，服务未改动");
                            if (onResult != null) onResult(false, "cancelled");
                            return;
                        }
                    }

                    DiagnosticsLog.Info(DiagnosticsArea.Update,
                        unattended ? "无人值守引擎更新" : "在线更新引擎",
                        "停止服务", "正在停止 " + ServerEndpoint.Port + " 上的旧服务");
                    SetUpdateBusy("正在停止旧服务", "更新完成后会自动重启 " +
                        Contexts[selectedContext].Label + "。");
                    bool stopped = await StopServerInternalAsync();
                    if (!stopped)
                    {
                        throw new InvalidOperationException(
                            "无法停止 " + ServerEndpoint.Port + " 上的旧服务，更新已取消");
                    }
                    running = false;
                    loaded = false;
                    requestBusy = false;
                    SetStopped();
                }

                SetUpdateBusy("正在安装更新", "正在替换 " + tag + " 引擎文件…");
                updateButton.Text = "Basalt 安装 " + tag + "…";
                await Task.Run(() => BasaltUpdater.Install(
                    prepared,
                    root,
                    delegate(string message)
                    {
                        if (IsDisposed)
                        {
                            return;
                        }
                        try
                        {
                            BeginInvoke(new Action(delegate
                            {
                                if (updateInProgress)
                                {
                                    detailLabel.Text = message;
                                }
                            }));
                        }
                        catch
                        {
                        }
                    }));

                localBasaltVersion = BasaltUpdateChecker.ReadLocalVersion(root) ?? tag;
                latestReleaseTag = tag;
                updateButton.Text = "Basalt " + tag + " · 已更新";
                updateButton.ForeColor = Color.FromArgb(78, 211, 154);
                updateButton.BorderColor = Color.FromArgb(42, 92, 74);

                bool shouldRestart = wasRunning &&
                    (!unattended || (autoUpdatePolicy == null ||
                        autoUpdatePolicy.RestartAfterUpdate));
                if (shouldRestart)
                {
                    DiagnosticsLog.Info(DiagnosticsArea.Update,
                        unattended ? "无人值守引擎更新" : "在线更新引擎",
                        "重启服务", "更新完成，正在重新加载 " +
                        Contexts[selectedContext].Label);
                    SetUpdateBusy("正在重启服务", "更新完成，正在重新加载 " +
                        Contexts[selectedContext].Label + "…");
                    bool restarted = await StartServerInternalAsync();
                    if (restarted)
                    {
                        finalFooter = unattended
                            ? "已无人值守更新到 " + tag + "，服务已自动重启"
                            : "已在线更新到 " + tag + "，服务已自动重启";
                        finalFooterColor = Color.FromArgb(78, 211, 154);
                        DiagnosticsLog.EndOperation(operationId, true,
                            "已更新到 " + tag + " 并重启服务");
                        if (onResult != null) onResult(true, finalFooter);
                    }
                    else
                    {
                        finalFooter = unattended
                            ? "已更新到 " + tag + "，但服务启动失败，请点“启动服务”"
                            : "已更新到 " + tag + "，但服务启动失败，请点“启动服务”";
                        finalFooterColor = Color.FromArgb(240, 166, 58);
                        DiagnosticsLog.EndOperation(operationId, false,
                            "已更新到 " + tag + "，服务启动失败");
                        if (onResult != null) onResult(false, finalFooter);
                    }
                }
                else
                {
                    finalFooter = unattended
                        ? "已无人值守更新到 " + tag + "；按设置未自动重启服务"
                        : "已在线更新到 " + tag + "；当前服务未启动";
                    finalFooterColor = Color.FromArgb(78, 211, 154);
                    DiagnosticsLog.EndOperation(operationId, true, finalFooter);
                    if (onResult != null) onResult(true, finalFooter);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("online update failed: " + ex.Message);
                string reason = BasaltUpdateChecker.DescribeUpdateError(ex);
                if (string.IsNullOrWhiteSpace(reason) ||
                    reason == "无法读取 GitHub 更新信息")
                {
                    reason = ex.Message;
                }
                updateButton.Text = "Basalt 更新失败 · 重试";
                updateButton.ForeColor = Color.FromArgb(224, 158, 126);
                updateButton.BorderColor = Color.FromArgb(92, 58, 46);
                finalFooter = (unattended ? "无人值守更新失败：" : "在线更新失败：") + reason;
                finalFooterColor = Color.FromArgb(214, 150, 120);
                DiagnosticsLog.Error(DiagnosticsArea.Update,
                    unattended ? "无人值守引擎更新" : "在线更新引擎",
                    "失败", finalFooter, ex);
                DiagnosticsLog.EndOperation(operationId, false, finalFooter);
                if (onResult != null) onResult(false, finalFooter);
            }
            finally
            {
                if (prepared != null)
                {
                    prepared.Cleanup();
                }
                updateInProgress = false;
                busy = false;
                updateButton.Enabled = true;
                launcherUpdateButton.Enabled = true;
            }

            try
            {
                await RefreshAsync(false, true, true);
            }
            catch
            {
            }
            if (!string.IsNullOrWhiteSpace(finalFooter))
            {
                footerLabel.ForeColor = finalFooterColor;
                footerLabel.Text = finalFooter;
            }
            updateButton.Enabled = true;
            launcherUpdateButton.Enabled = true;
            basaltUpdateAvailable = false;
            RefreshUpdateNotice();
            ApplyBasaltVersionLabel();
            RefreshRestoreEngineButton();
            updateButton.Invalidate();
        }

        private void SetUpdateBusy(string status, string detail)
        {
            statusDot.DotColor = Color.FromArgb(240, 166, 58);
            phaseReadout.SetReadout("—", "—",
                Color.FromArgb(240, 166, 58),
                Color.FromArgb(125, 138, 153),
                Color.FromArgb(125, 138, 153));
            detailLabel.Text = status + " · " + detail;
            detailLabel.ForeColor = Color.FromArgb(118, 131, 146);
            startButton.Enabled = false;
            gpuButton.Enabled = false;
            agentButton.Enabled = false;
            setupButton.Enabled = false;
            openButton.Enabled = false;
            updateButton.Enabled = false;
            launcherUpdateButton.Enabled = false;
            SetContextButtonsEnabled(false);
        }

        private void UpdateDownloadProgress(string tag, int percent, long received, long total,
            bool slow, double bytesPerSecond = -1)
        {
            if (!updateInProgress)
            {
                return;
            }
            // The engine package is a single-connection download from one
            // GitHub endpoint (no mirror, no parallel segments), so the only
            // honest acceleration levers are a working proxy/accelerator and
            // resuming after a drop. Show the measured speed so the user can
            // tell a slow link from a stalled one.
            string speedText = bytesPerSecond > 0
                ? " · " + (bytesPerSecond / 1048576.0).ToString("0.0") + " MB/s"
                : "";
            if (percent >= 0)
            {
                updateButton.Text = "Basalt 下载 " + percent + "%";
                detailLabel.Text = "更新包 " +
                    (received / 1048576.0).ToString("0.0") + " / " +
                    (total <= 0 ? "?" : (total / 1048576.0).ToString("0.0")) + " MB" + speedText;
            }
            else
            {
                updateButton.Text = "Basalt 下载中…";
                detailLabel.Text = "已下载 " + (received / 1048576.0).ToString("0.0") + " MB" + speedText;
            }
            if (slow)
            {
                footerLabel.Text = "下载较慢（单线程直连 GitHub）。可开启加速器/代理，或换网络后重试。";
                footerLabel.ForeColor = Color.FromArgb(224, 158, 126);
            }
            else
            {
                footerLabel.Text = "正在下载 " + tag + " 更新包…";
                footerLabel.ForeColor = Color.FromArgb(201, 161, 96);
            }
        }

        private static void OpenExternalUrl(string url)
        {
            try
            {
                var psi = new ProcessStartInfo(url);
                psi.UseShellExecute = true;
                Process.Start(psi);
            }
            catch
            {
            }
        }

        private async Task ShowAgentConfigAsync()
        {
            if (busy || agentDialogOpening)
            {
                return;
            }
            if (agentDialog != null && !agentDialog.IsDisposed)
            {
                agentDialog.Activate();
                return;
            }

            agentDialogOpening = true;
            try
            {
                await Task.Yield();
                ServerState live = null;
                if (running)
                {
                    live = await Task.Run(() => FetchState());
                    if (live != null)
                    {
                        lastState = live;
                        selectedContext = ContextIndexFor(live.Context);
                        UpdateContextSelection();
                    }
                }

                bool lanActive = running && lanServiceStateKnown
                    ? lanServiceShareEnabled
                    : lanShareEnabled;
                string apiKey = lanActive
                    ? ((running && lanServiceStateKnown && lanServiceShareEnabled)
                        ? (string.IsNullOrWhiteSpace(lanServiceApiKey)
                            ? (string.IsNullOrWhiteSpace(lanApiKey) ? "local" : lanApiKey)
                            : lanServiceApiKey)
                        : EnsureLanApiKey())
                    : "local";

                using (var dialog = new AgentConfigForm(
                    ServerEndpoint.ApiBaseUrl,
                    apiKey,
                    string.IsNullOrWhiteSpace(modelId) ? "Qwen4-35B-A3B" : modelId))
                {
                    agentDialog = dialog;
                    try
                    {
                        dialog.ShowDialog(this);
                    }
                    finally
                    {
                        agentDialog = null;
                    }
                }
            }
            finally
            {
                agentDialogOpening = false;
            }
        }

        private async Task ShowLanShareDialogAsync()
        {
            if (busy || lanDialogOpening)
            {
                return;
            }

            lanDialogOpening = true;
            try
            {
                if (!string.IsNullOrWhiteSpace(lanCredentialWarning))
                {
                    MessageBox.Show(this, lanCredentialWarning, "API Key 保护",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                bool actualKnown = running && lanServiceStateKnown;
                bool initialShare = actualKnown ? lanServiceShareEnabled : lanShareEnabled;
                string key = actualKnown && lanServiceShareEnabled
                    ? (lanServiceApiKey ?? "")
                    : (lanShareEnabled ? (lanApiKey ?? "") : (lanApiKey ?? ""));
                if (initialShare && string.IsNullOrWhiteSpace(key))
                {
                    key = EnsureLanApiKey();
                }
                string initialKey = key;
                using (var dialog = new LanShareForm(initialShare, key, running, modelId,
                           ServerEndpoint.Port, actualKnown && lanServiceShareEnabled,
                           actualKnown))
                {
                    if (dialog.ShowDialog(this) != DialogResult.OK)
                    {
                        return;
                    }

                    string pendingKey = (dialog.ApiKey ?? "").Trim();
                    if (dialog.ShareEnabled && string.IsNullOrWhiteSpace(pendingKey))
                    {
                        pendingKey = LanShareNetwork.NewKey();
                    }
                    bool shareChanged = dialog.ShareEnabled != initialShare;
                    bool keyChanged = !string.Equals(pendingKey, initialKey,
                        StringComparison.Ordinal);
                    bool shouldPrompt = LanShareNetwork.ShouldPromptCredential(
                        pendingKey, initialKey, dialog.ShareEnabled, shareChanged);
                    bool changed = shareChanged || keyChanged;
                    if (!changed)
                    {
                        return;
                    }

                    bool wasRunning = running;
                    if (wasRunning && (shareChanged || dialog.ShareEnabled))
                    {
                        string action = dialog.ShareEnabled ? "开启" : "关闭";
                        var answer = MessageBox.Show(this,
                            "应用局域网共享设置需要重启 Basalt 服务。\n" +
                            "当前正在生成的请求会被中断。\n\n" +
                            "现在" + action + "局域网共享并重启吗？",
                            "局域网共享", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                        if (answer != DialogResult.Yes)
                        {
                            return;
                        }
                    }

                    bool previousEnabled = lanShareEnabled;
                    string previousKey = lanApiKey;
                    bool previousServiceKnown = lanServiceStateKnown;
                    bool previousServiceEnabled = lanServiceShareEnabled;
                    string previousServiceKey = lanServiceApiKey;
                    if (wasRunning && !shareChanged && !dialog.ShareEnabled)
                    {
                        // A custom key can be prepared while sharing stays off.
                        // The local-only service does not use it, so no restart.
                        lanShareEnabled = false;
                        lanApiKey = pendingKey;
                        if (!SavePreferences())
                        {
                            lanShareEnabled = previousEnabled;
                            lanApiKey = previousKey;
                            UpdateLanShareButton();
                            SetError("无法保存 API Key，请检查控制台目录写入权限。");
                            return;
                        }
                        lanServiceShareEnabled = false;
                        lanServiceApiKey = null;
                        UpdateLanShareButton();
                        footerLabel.Text = UiLanguage.T("API Key 已保存 · 开启共享后使用",
                            "API key saved · used when sharing is enabled");
                        footerLabel.ForeColor = Color.FromArgb(88, 101, 116);
                        return;
                    }

                    if (!wasRunning)
                    {
                        // No service to restart: commit the saved startup choice,
                        // but never claim it is already reachable.
                        lanShareEnabled = dialog.ShareEnabled;
                        lanApiKey = pendingKey;
                        if (!SavePreferences())
                        {
                            lanShareEnabled = previousEnabled;
                            lanApiKey = previousKey;
                            UpdateLanShareButton();
                            SetError("无法保存局域网共享设置，请检查控制台目录写入权限。");
                            return;
                        }
                        lanServiceStateKnown = false;
                        lanServiceShareEnabled = false;
                        lanServiceApiKey = null;
                        UpdateLanShareButton();
                        footerLabel.Text = lanShareEnabled
                            ? UiLanguage.T("局域网共享已保存 · 启动服务后生效",
                                "LAN sharing saved · start the service to apply")
                            : UiLanguage.T("局域网共享已关闭", "LAN sharing is off");
                        footerLabel.ForeColor = lanShareEnabled
                            ? Color.FromArgb(201, 161, 96)
                            : Color.FromArgb(88, 101, 116);
                        if (shouldPrompt)
                        {
                            await PromptAgentCredentialUpdateAsync(keyChanged,
                                dialog.ShareEnabled);
                        }
                        return;
                    }

                    busy = true;
                    try
                    {
                        SetBusy("正在应用局域网共享设置");
                        bool stopped = await StopServerInternalAsync();
                        if (!stopped)
                        {
                            // The old service is still listening. Do not persist
                            // the pending switch/key; keep the old service's
                            // actual identity for polling and UI status.
                            running = PortOpen();
                            loaded = false;
                            requestBusy = false;
                            lanServiceStateKnown = previousServiceKnown && running;
                            lanServiceShareEnabled = previousServiceEnabled;
                            lanServiceApiKey = previousServiceKey;
                            UpdateLanShareButton();
                            SetError("停止服务失败，局域网共享设置未应用。旧服务仍在运行，当前共享状态" +
                                (lanServiceStateKnown
                                    ? (lanServiceShareEnabled ? "为已开启。" : "为关闭。")
                                    : "未知。"));
                            if (running)
                            {
                                ApplyServiceButton(true, true,
                                    UiLanguage.T("停止服务", "Stop service"));
                                gpuButton.Enabled = true;
                                openButton.Enabled = true;
                                detailLabel.Text =
                                    "停止服务失败，旧服务仍在运行；设置未保存，请重试停止。";
                            }
                            return;
                        }
                        running = false;
                        loaded = false;
                        requestBusy = false;
                        lanServiceStateKnown = false;
                        lanServiceShareEnabled = false;
                        lanServiceApiKey = null;

                        // Apply the pending values in memory only. They are not
                        // written to control_prefs.ini until a correctly bound
                        // and authenticated service has started.
                        lanShareEnabled = dialog.ShareEnabled;
                        lanApiKey = pendingKey;
                        bool started = await StartServerInternalAsync(false);
                        bool verified = started &&
                            VerifyLanShareState(dialog.ShareEnabled, pendingKey,
                                ServerEndpoint.Port);
                        if (!verified)
                        {
                            if (PortOpen())
                            {
                                await StopServerInternalAsync();
                            }
                            running = false;
                            loaded = false;
                            lanShareEnabled = previousEnabled;
                            lanApiKey = previousKey;
                            lanServiceStateKnown = false;
                            lanServiceShareEnabled = false;
                            lanServiceApiKey = null;
                            bool restored = await RestoreLanServiceAfterFailureAsync(
                                previousEnabled, previousKey, true);
                            UpdateLanShareButton();
                            SetError("局域网共享服务未能按请求启动或未通过监听/鉴权检查，设置未保存。" +
                                (restored
                                    ? "已按旧设置恢复服务。"
                                    : "旧服务也未能恢复，请检查日志后手动启动。"));
                            return;
                        }

                        if (!SavePreferences())
                        {
                            bool stoppedNew = await StopServerInternalAsync();
                            running = false;
                            loaded = false;
                            lanShareEnabled = previousEnabled;
                            lanApiKey = previousKey;
                            lanServiceStateKnown = false;
                            lanServiceShareEnabled = false;
                            lanServiceApiKey = null;
                            bool restored = stoppedNew &&
                                await RestoreLanServiceAfterFailureAsync(
                                    previousEnabled, previousKey, true);
                            UpdateLanShareButton();
                            SetError("新共享服务已启动，但控制台偏好保存失败。" +
                                (stoppedNew
                                    ? (restored ? "已停止新服务并恢复旧服务。"
                                        : "已停止新服务，但旧服务未能恢复。")
                                    : "新服务未能完全停止，未尝试覆盖旧服务；请手动停止。"));
                            return;
                        }

                        lanServiceStateKnown = true;
                        lanServiceShareEnabled = dialog.ShareEnabled;
                        lanServiceApiKey = dialog.ShareEnabled ? pendingKey : null;
                        UpdateLanShareButton();
                        footerLabel.Text = dialog.ShareEnabled
                            ? UiLanguage.T("局域网共享已开启 · 已通过监听与鉴权检查",
                                "LAN sharing is on · listener and auth verified")
                            : UiLanguage.T("局域网共享已关闭 · 服务仅本机可访问",
                                "LAN sharing is off · service is local-only");
                        footerLabel.ForeColor = dialog.ShareEnabled
                            ? Color.FromArgb(78, 211, 154)
                            : Color.FromArgb(88, 101, 116);
                    }
                    finally
                    {
                        busy = false;
                        SetContextButtonsEnabled(true);
                    }
                    if (shouldPrompt)
                    {
                        await PromptAgentCredentialUpdateAsync(keyChanged,
                            dialog.ShareEnabled);
                    }
                }
            }
            catch (Exception ex)
            {
                ShowActionError("局域网共享设置失败：" + ex.Message);
            }
            finally
            {
                lanDialogOpening = false;
                UpdateLanShareButton();
            }
        }

        private async Task<bool> RestoreLanServiceAfterFailureAsync(bool enabled, string key,
            bool restart)
        {
            lanShareEnabled = enabled;
            lanApiKey = key;
            lanServiceStateKnown = false;
            lanServiceShareEnabled = false;
            lanServiceApiKey = null;
            if (!restart) return true;
            bool started = await StartServerInternalAsync(false);
            if (!started) return false;
            return VerifyLanShareState(enabled, key, ServerEndpoint.Port);
        }

        private async Task PromptAgentCredentialUpdateAsync(bool keyChanged,
            bool shareEnabled)
        {
            string message;
            if (!shareEnabled)
            {
                message = "局域网共享已关闭。\n\n" +
                    "本机 Agent 已回到 local；其他设备将无法继续通过共享地址连接。\n\n" +
                    "现在打开“Agent 配置”查看最新凭据吗？";
            }
            else if (keyChanged)
            {
                message = "API Key 已变更。\n\n" +
                    "已经接入本服务的 Agent 客户端（例如 DSH、WorkBuddy）仍在使用旧凭据，" +
                    "需要更新为当前 API Key 后才能继续连接。\n\n" +
                    "现在打开“Agent 配置”查看并复制最新凭据吗？";
            }
            else
            {
                message = "局域网共享已开启，且使用了非 local 的 API Key。\n\n" +
                    "已经接入本服务的 Agent 客户端（例如 DSH、WorkBuddy）需要在“Agent 配置”中" +
                    "填写同一个 API Key 才能继续连接。\n\n" +
                    "现在打开“Agent 配置”查看最新凭据吗？";
            }
            if (MessageBox.Show(this, message, "更新 Agent 凭据",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
            {
                await ShowAgentConfigAsync();
            }
        }

        private string EnsureLanApiKey(bool persist = true)
        {
            if (string.IsNullOrWhiteSpace(lanApiKey))
            {
                string generated = LanShareNetwork.NewKey();
                lanApiKey = generated;
                // Keep the generated key across restarts even if the user
                // starts the service without reopening the sharing dialog.
                if (persist && !SavePreferences())
                {
                    lanApiKey = null;
                    throw new InvalidOperationException(
                        "无法保存局域网 API Key，请检查控制台目录写入权限。");
                }
            }
            return lanApiKey;
        }

        private static void RotateLog(string path)
        {
            try
            {
                var file = new FileInfo(path);
                if (!file.Exists || file.Length < 10L * 1024L * 1024L) return;
                string old = path + ".1";
                if (File.Exists(old)) File.Delete(old);
                File.Move(path, old);
            }
            catch
            {
            }
        }

        private void StartServer(BasaltModelInfo launchInfo, IList<int> launchCards,
            bool persistLanKey = true)
        {
            if (PortOpen(ServerEndpoint.Port))
                throw new InvalidOperationException(ServerEndpoint.Port + " 已被占用，请先关闭正在监听的服务。");
            string python = RuntimeEnvironment.Python(root);
            if (!File.Exists(python)) throw new InvalidOperationException("缺少 Python 环境，请在配置向导中选择在线修复。");
            if (launchInfo == null || !launchInfo.Valid)
                throw new InvalidOperationException("模型文件不可用，无法启动。");
            // launchCards are ordinals in the CUDA view the service inherits,
            // not physical nvidia-smi indexes. The service runs model_plan in
            // that same inherited environment before it narrows the child.
            string config = LauncherConfig.ForLaunch(root, Contexts[selectedContext].Config,
                selectedModelPath, selectedModelAlias, ServerEndpoint.Port, lanShareEnabled, launchCards);
            RotateLog(Path.Combine(root, "launcher_run.log"));
            DeleteLanKeyFile();
            string arguments = "/d /v:off /s /c \"\"%BASALT_CONSOLE_PYTHON%\" -B -m serve.server --engine-bin \"%BASALT_CONSOLE_ENGINE%\" --config \"%BASALT_CONSOLE_CONFIG%\"";
            if (lanShareEnabled)
            {
                lanKeyFilePath = Path.Combine(Path.GetTempPath(),
                    "basalt-console-key-" + Guid.NewGuid().ToString("N") + ".txt");
                File.WriteAllText(lanKeyFilePath, EnsureLanApiKey(persistLanKey) + Environment.NewLine,
                    new UTF8Encoding(false));
                if (!LanCredentials.RestrictFileToCurrentUser(lanKeyFilePath))
                {
                    DeleteLanKeyFile();
                    throw new InvalidOperationException(
                        "无法限制局域网 API Key 临时文件的访问权限，已拒绝启动共享。");
                }
                arguments += " --api-key-file \"%BASALT_CONSOLE_API_KEY_FILE%\"";
            }
            arguments += " >>\"launcher_run.log\" 2>&1\"";
            // Redirect through cmd so the server can keep its log open after the GUI exits.
            // Only validated paths are passed through environment variables, never model text or shell fragments.
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), arguments);
            psi.EnvironmentVariables["BASALT_CONSOLE_PYTHON"] = python;
            psi.EnvironmentVariables["BASALT_CONSOLE_ENGINE"] = Path.Combine(root, "bin", "basalt.exe");
            psi.EnvironmentVariables["BASALT_CONSOLE_CONFIG"] = config;
            if (!string.IsNullOrWhiteSpace(lanKeyFilePath))
            {
                psi.EnvironmentVariables["BASALT_CONSOLE_API_KEY_FILE"] = lanKeyFilePath;
            }
            RuntimeEnvironment.SetLibraryPath(psi, python);
            // The engine and serve/ both write scratch files while loading a
            // pack. Hand them a writable TEMP even when the system one points
            // at a read-only RAM disk.
            string scratch = RuntimeEnvironment.ScratchForRoot(root);
            if (!string.IsNullOrWhiteSpace(scratch))
            {
                psi.EnvironmentVariables["TEMP"] = scratch;
                psi.EnvironmentVariables["TMP"] = scratch;
            }
            psi.WorkingDirectory = root;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            if (serverProcess != null) serverProcess.Dispose();
            serverProcess = EngineCapabilities.StartProbe(psi);
            DiagnosticsLog.Info(DiagnosticsArea.Service, "启动服务", "进程",
                "端口 " + ServerEndpoint.Port +
                (string.IsNullOrWhiteSpace(selectedModelAlias)
                    ? "" : " · 模型 " + selectedModelAlias));
        }

        private static bool PortOpen()
        {
            return PortOpen(ServerEndpoint.Port, 700);
        }

        private static bool PortOpen(int port)
        {
            return PortOpen(port, 700);
        }

        private static bool PortOpen(int port, int timeoutMs)
        {
            try
            {
                using (var client = new TcpClient())
                {
                    var ar = client.BeginConnect("127.0.0.1", port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(timeoutMs))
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

        private static bool ListeningOnAnyAddress(int port)
        {
            try
            {
                var psi = new ProcessStartInfo("netstat.exe", "-ano")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true
                };
                using (Process process = Process.Start(psi))
                {
                    if (process == null) return false;
                    string output = process.StandardOutput.ReadToEnd();
                    process.WaitForExit(2500);
                    string marker = ":" + port;
                    foreach (string raw in output.Split(new[] { '\r', '\n' },
                                 StringSplitOptions.RemoveEmptyEntries))
                    {
                        string line = raw.Trim();
                        if (line.IndexOf("LISTEN", StringComparison.OrdinalIgnoreCase) < 0)
                        {
                            continue;
                        }
                        string[] columns = line.Split(new[] { ' ', '\t' },
                            StringSplitOptions.RemoveEmptyEntries);
                        if (columns.Length < 2) continue;
                        string local = columns[1];
                        if (!local.EndsWith(marker, StringComparison.Ordinal)) continue;
                        string address = local.Substring(0, local.Length - marker.Length);
                        if (address == "0.0.0.0" || address == "[::]" || address == "::" ||
                            address == "*")
                        {
                            return true;
                        }
                    }
                }
            }
            catch
            {
            }
            return false;
        }

        private static int HttpStatus(string url, string key, int timeoutMs)
        {
            try
            {
                var request = (HttpWebRequest)WebRequest.Create(url);
                request.Method = "GET";
                request.Timeout = timeoutMs;
                request.ReadWriteTimeout = timeoutMs;
                if (!string.IsNullOrWhiteSpace(key))
                {
                    request.Headers["Authorization"] = "Bearer " + key;
                }
                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    return (int)response.StatusCode;
                }
            }
            catch (WebException ex)
            {
                var response = ex.Response as HttpWebResponse;
                return response == null ? 0 : (int)response.StatusCode;
            }
            catch
            {
                return 0;
            }
        }

        private static bool VerifyLanShareState(bool enabled, string key, int port)
        {
            if (!PortOpen(port)) return false;
            bool listensOnAny = ListeningOnAnyAddress(port);
            string baseUrl = ServerEndpoint.BaseUrlFor(port);
            if (!enabled)
            {
                // localhost-only plus no API key is the expected private mode.
                return !listensOnAny &&
                    HttpStatus(baseUrl + "/v1/models", null, 1500) == 200;
            }
            if (!listensOnAny) return false;
            // Verify both sides of the boundary: without the key the engine
            // must reject the request, with the key the console must be able to
            // read the same model list it will poll.
            return HttpStatus(baseUrl + "/v1/models", null, 1500) == 401 &&
                HttpStatus(baseUrl + "/v1/models", key, 1500) == 200 &&
                FetchStateForVerification(port, key) != null;
        }

        private static ServerState FetchStateForVerification(int port, string key)
        {
            try
            {
                string baseUrl = ServerEndpoint.BaseUrlFor(port);
                var models = ReadJson(baseUrl + "/v1/models", key, 1800);
                var data = models == null ? null : AsList(Get(models, "data"));
                if (data == null || data.Count == 0) return null;
                var first = data[0] as Dictionary<string, object>;
                if (first == null) return null;
                return new ServerState { ModelId = Str(first, "id") };
            }
            catch
            {
                return null;
            }
        }

        private static int FindPidByPort()
        {
            return FindPidByPort(ServerEndpoint.Port);
        }

        private static int FindPidByPort(int port)
        {
            try
            {
                var psi = new ProcessStartInfo("netstat.exe", "-ano");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                using (var process = Process.Start(psi))
                {
                    string text = process.StandardOutput.ReadToEnd();
                    process.WaitForExit(3000);
                    string suffix = ":" + port;
                    foreach (string raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (raw.IndexOf("LISTENING", StringComparison.OrdinalIgnoreCase) < 0)
                        {
                            continue;
                        }
                        string[] parts = raw.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length < 5 || !parts[1].EndsWith(suffix, StringComparison.Ordinal))
                        {
                            continue;
                        }
                        int pid;
                        if (int.TryParse(parts[parts.Length - 1], out pid))
                        {
                            return pid;
                        }
                    }
                }
            }
            catch
            {
            }
            return 0;
        }

        private int DiscoverServicePort()
        {
            int preferred = ServerEndpoint.Port;
            if (!PortOpen(preferred, 200))
            {
                // The remembered port can be free while an older Basalt instance
                // is still alive on another pool port (for example if a prefs write
                // failed). Attach to it instead of starting a second model.
                for (int candidate = ServerEndpoint.DefaultPort; candidate <= ServerEndpoint.LastPort; candidate++)
                {
                    if (candidate == preferred)
                    {
                        continue;
                    }
                    if (!PortOpen(candidate, 120))
                    {
                        continue;
                    }
                    if (FetchState(candidate, 1200) != null)
                    {
                        return candidate;
                    }
                }
                return preferred;
            }
            if (FetchState(preferred, 1200) != null)
            {
                return preferred;
            }
            for (int candidate = ServerEndpoint.DefaultPort; candidate <= ServerEndpoint.LastPort; candidate++)
            {
                if (candidate == preferred)
                {
                    continue;
                }
                if (!PortOpen(candidate, 120))
                {
                    continue;
                }
                if (FetchState(candidate, 1200) != null)
                {
                    return candidate;
                }
            }
            return 0;
        }

        private string PollingApiKey()
        {
            if (running && lanServiceStateKnown)
            {
                return lanServiceShareEnabled ? lanServiceApiKey : null;
            }
            if (!string.IsNullOrWhiteSpace(lanApiKey))
            {
                return lanShareEnabled || running ? lanApiKey : null;
            }
            return null;
        }

        private ServerState FetchState()
        {
            return FetchState(ServerEndpoint.Port, 2500);
        }

        private ServerState FetchState(int port, int timeoutMs)
        {
            try
            {
                string baseUrl = ServerEndpoint.BaseUrlFor(port);
                var models = ReadJson(baseUrl + "/v1/models",
                    PollingApiKey(), timeoutMs);
                if (models == null)
                {
                    LogDebug("models null");
                    return null;
                }
                var data = AsList(Get(models, "data"));
                if (data == null || data.Count == 0)
                {
                    LogDebug("data null");
                    return null;
                }
                var first = data[0] as Dictionary<string, object>;
                if (first == null)
                {
                    LogDebug("first null");
                    return null;
                }

                var metrics = ReadJson(baseUrl + "/metrics",
                    PollingApiKey(), timeoutMs);
                if (metrics == null)
                {
                    LogDebug("metrics null");
                    return null;
                }

                var state = new ServerState();
                state.ModelId = Str(first, "id");
                state.Status = Str(Get(first, "status"), "value");
                state.Asleep = Bool(first, "asleep");
                state.Context = Long(Get(first, "meta"), "n_ctx");
                state.CompletedRequests = Long(Get(metrics, "totals"), "requests");
                state.Queued = Long(Get(metrics, "live"), "queued");
                state.LiveState = Str(Get(metrics, "live"), "state");
                state.TokS = Double(Get(metrics, "live"), "tok_s");
                // The web UI keeps the newest finished request's decode rate when
                // the engine is idle; live tok_s is only meaningful while generating.
                state.LastDecodeTokS = LastDecodeRate(metrics);
                state.DecodeLive = string.Equals(state.LiveState, "generating",
                    StringComparison.OrdinalIgnoreCase) && state.TokS > 0;
                IList recent = AsList(Get(metrics, "requests"));
                if (recent != null && recent.Count > 0)
                {
                    object newest = recent[0];
                    state.LastPromptTokens = Long(newest, "prompt_tokens");
                    state.LastPromptReused = Long(newest, "reused");
                    state.LastPromptMs = Double(newest, "prompt_ms");
                }
                // The engine keeps its last prefill mean after decode starts, so a
                // live value is valid only while reading. Otherwise mirror the web
                // UI: newest request's newly read tokens / prompt time.
                double livePrefill = Double(Get(metrics, "live"), "prefill_tok_s_mean");
                state.PrefillLive = string.Equals(state.LiveState, "reading",
                    StringComparison.OrdinalIgnoreCase) && livePrefill > 0;
                state.PrefillTokS = state.PrefillLive ? livePrefill : LastPrefillRate(metrics);
                state.PrefillAvailable = state.PrefillTokS > 0;
                state.ExpertSlots = Long(Get(metrics, "engine"), "expert_slots");
                state.ExpertTotal = Long(Get(metrics, "engine"), "expert_total");

                IList slots = ReadJsonList(baseUrl + "/slots",
                    PollingApiKey(), timeoutMs);
                if (slots != null)
                {
                    foreach (object item in slots)
                    {
                        long used = Long(item, "ctx_used");
                        if (used > state.ContextUsed)
                        {
                            state.ContextUsed = used;
                        }
                    }
                }

                object hardware = Get(metrics, "hardware");
                state.CpuPercent = Get(hardware, "cpu") != null
                    ? Double(hardware, "cpu")
                    : -1;
                var gpus = AsList(Get(hardware, "gpus"));
                if (gpus != null)
                {
                    bool firstGpu = true;
                    foreach (object item in gpus)
                    {
                        var reading = new GpuReading
                        {
                            Index = (int)Math.Max(0, Long(item, "index")),
                            Name = Str(item, "name"),
                            Utilization = Get(item, "util") != null ? Double(item, "util") : -1,
                            Temperature = Get(item, "temp") != null ? Double(item, "temp") : -1,
                            Power = Get(item, "power") != null ? Double(item, "power") : -1,
                            PowerLimit = Get(item, "power_limit") != null
                                ? Double(item, "power_limit") : -1
                        };
                        if (Get(item, "mem_used") != null)
                        {
                            reading.MemoryUsedMib = Double(item, "mem_used") / (1024.0 * 1024.0);
                        }
                        if (Get(item, "mem_total") != null)
                        {
                            reading.MemoryTotalMib = Double(item, "mem_total") / (1024.0 * 1024.0);
                        }
                        state.Gpus.Add(reading);
                        state.VramUsed += Double(item, "mem_used");
                        state.VramTotal += Double(item, "mem_total");
                        if (firstGpu)
                        {
                            if (Get(item, "util") != null) state.GpuPercent = Double(item, "util");
                            if (Get(item, "temp") != null) state.GpuTemp = Double(item, "temp");
                            if (Get(item, "power") != null) state.GpuPower = Double(item, "power");
                            if (Get(item, "power_limit") != null)
                            {
                                state.GpuPowerLimit = Double(item, "power_limit");
                            }
                            firstGpu = false;
                        }
                    }
                }
                if (state.Gpus.Count == 0)
                {
                    state.Gpus = GpuInfo.Read();
                }
                state.RamUsed = Double(hardware, "ram_used");
                state.RamTotal = Double(hardware, "ram_total");
                return state;
            }
            catch (Exception ex)
            {
                LogDebug("fetch " + ex);
                return null;
            }
        }

        private static double LastDecodeRate(object metrics)
        {
            IList requests = AsList(Get(metrics, "requests"));
            if (requests == null)
            {
                return 0;
            }
            foreach (object item in requests)
            {
                double rate = Double(item, "decode_tok_s");
                if (rate > 0)
                {
                    return rate;
                }
            }
            return 0;
        }

        private static double LastPrefillRate(object metrics)
        {
            IList requests = AsList(Get(metrics, "requests"));
            if (requests == null)
            {
                return 0;
            }
            foreach (object item in requests)
            {
                long prompt = Long(item, "prompt_tokens");
                long reused = Long(item, "reused");
                long read = prompt - reused;
                double promptMs = Double(item, "prompt_ms");
                if (read >= 512 && promptMs > 0)
                {
                    return read / (promptMs / 1000.0);
                }
            }
            return 0;
        }

        private static Dictionary<string, object> ReadJson(string url, string apiKey = null, int timeoutMs = 2500)
        {
            try
            {
                var request = (HttpWebRequest)WebRequest.Create(url);
                request.Timeout = timeoutMs;
                request.ReadWriteTimeout = timeoutMs;
                request.Proxy = null;
                request.KeepAlive = false;
                if (!string.IsNullOrWhiteSpace(apiKey))
                {
                    request.Headers["Authorization"] = "Bearer " + apiKey.Trim();
                }
                using (var response = request.GetResponse())
                using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                {
                    var json = new JavaScriptSerializer();
                    return json.Deserialize<Dictionary<string, object>>(reader.ReadToEnd());
                }
            }
            catch (Exception ex)
            {
                LogDebug("read " + url + " " + ex.Message);
                return null;
            }
        }

        private static IList ReadJsonList(string url, string apiKey = null, int timeoutMs = 2500)
        {
            try
            {
                var request = (HttpWebRequest)WebRequest.Create(url);
                request.Timeout = timeoutMs;
                request.ReadWriteTimeout = timeoutMs;
                request.Proxy = null;
                request.KeepAlive = false;
                if (!string.IsNullOrWhiteSpace(apiKey))
                {
                    request.Headers["Authorization"] = "Bearer " + apiKey.Trim();
                }
                using (var response = request.GetResponse())
                using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                {
                    var json = new JavaScriptSerializer();
                    return json.Deserialize<object>(reader.ReadToEnd()) as IList;
                }
            }
            catch (Exception ex)
            {
                LogDebug("read " + url + " " + ex.Message);
                return null;
            }
        }

        private static void LogDebug(string message)
        {
            try
            {
                File.AppendAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "control_error.log"),
                    DateTime.Now.ToString("s") + " " + message + Environment.NewLine);
            }
            catch
            {
            }
        }

        private static PostResult PostJson(string path, string body)
        {
            var result = new PostResult();
            try
            {
                var request = (HttpWebRequest)WebRequest.Create(ServerEndpoint.BaseUrl + path);
                request.Method = "POST";
                request.ContentType = "application/json";
                request.Timeout = 10000;
                request.ReadWriteTimeout = 10000;
                request.Proxy = null;
                request.KeepAlive = false;
                byte[] bytes = Encoding.UTF8.GetBytes(body);
                request.ContentLength = bytes.Length;
                using (var stream = request.GetRequestStream())
                {
                    stream.Write(bytes, 0, bytes.Length);
                }
                using (var response = (HttpWebResponse)request.GetResponse())
                using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                {
                    result.Status = (int)response.StatusCode;
                    result.Body = reader.ReadToEnd();
                }
            }
            catch (WebException ex)
            {
                var response = ex.Response as HttpWebResponse;
                if (response != null)
                {
                    result.Status = (int)response.StatusCode;
                    using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                    {
                        result.Body = reader.ReadToEnd();
                    }
                }
                else
                {
                    result.Status = 0;
                    result.Body = ex.Message;
                }
            }
            catch (Exception ex)
            {
                result.Status = 0;
                result.Body = ex.Message;
            }
            return result;
        }

        private static object Get(object root, params string[] path)
        {
            object current = root;
            foreach (string key in path)
            {
                var dict = current as Dictionary<string, object>;
                if (dict == null || !dict.ContainsKey(key))
                {
                    return null;
                }
                current = dict[key];
            }
            return current;
        }

        private static IList AsList(object value)
        {
            return value as IList;
        }

        private static string Str(object root, string key)
        {
            object value = Get(root, key);
            return value == null ? "" : Convert.ToString(value);
        }

        private static bool Bool(object root, string key)
        {
            object value = Get(root, key);
            if (value == null)
            {
                return false;
            }
            bool parsed;
            return bool.TryParse(Convert.ToString(value), out parsed) && parsed;
        }

        private static long Long(object root, string key)
        {
            object value = Get(root, key);
            if (value == null)
            {
                return 0;
            }
            long parsed;
            return long.TryParse(Convert.ToString(value), out parsed) ? parsed : 0;
        }

        private static double Double(object root, string key)
        {
            object value = Get(root, key);
            if (value == null)
            {
                return 0;
            }
            double parsed;
            return double.TryParse(Convert.ToString(value), out parsed) ? parsed : 0;
        }

        private static string FormatInt(long value)
        {
            return value <= 0 ? "—" : value.ToString("N0");
        }

        private static string FormatGiB(double bytes)
        {
            return bytes <= 0 ? "—" : (bytes / 1024d / 1024d / 1024d).ToString("F1");
        }

        private static string FormatRate(double value)
        {
            return value > 0 ? value.ToString("F0") + " tok/s" : "0 tok/s";
        }

        private static string FormatRate1(double value)
        {
            return value > 0 ? value.ToString("F1") + " tok/s" : "0.0 tok/s";
        }

        private static string FormatPercent(double value)
        {
            return value >= 0 ? Math.Round(value).ToString("F0") + "%" : "—";
        }

        private static string FormatPower(double value)
        {
            return value >= 0 ? value.ToString("F0") + " W" : "—";
        }

        private static string FormatTemp(double value)
        {
            return value >= 0 ? Math.Round(value).ToString("F0") + "°C" : "—";
        }

        private static void UpdateSparkMetric(MetricTile tile, double value, string text, double max)
        {
            tile.SparkMax = max > 0 ? max : 100;
            if (value < 0 || double.IsNaN(value) || double.IsInfinity(value))
            {
                tile.Value = "—";
                tile.Ratio = 0;
                return;
            }
            tile.Value = text;
            tile.Ratio = value / tile.SparkMax;
            tile.PushHistory(value);
        }

        private static string FormatCompact(long value)
        {
            if (value <= 0)
            {
                return "0";
            }
            if (value >= 1000000)
            {
                return (value / 1000000d).ToString("0.#") + "M";
            }
            if (value >= 1000)
            {
                return (value / 1000d).ToString("0.#") + "K";
            }
            return value.ToString("N0");
        }

        private static string FormatContextSize(long value)
        {
            // The web UI's context figures: a whole number of K once past 100K
            // (524288 reads 524K, not 524.3K), one decimal below that.
            if (value <= 0)
            {
                return "0";
            }
            if (value >= 1000000)
            {
                return (value / 1000000d).ToString("0.#") + "M";
            }
            if (value >= 100000)
            {
                return Math.Round(value / 1000d).ToString("0") + "K";
            }
            if (value >= 1000)
            {
                return (value / 1000d).ToString("0.#") + "K";
            }
            return value.ToString("N0");
        }

        private static string EscapeJson(string value)
        {
            return (value ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"");
        }

        private static bool IsBasaltRoot(string path)
        {
            try
            {
                return !string.IsNullOrWhiteSpace(path) &&
                    File.Exists(Path.Combine(Path.GetFullPath(path), "bin", "basalt.exe"));
            }
            catch
            {
                return false;
            }
        }

        private static string ReadLauncherRoot(string path)
        {
            try
            {
                if (!File.Exists(path))
                {
                    return null;
                }
                foreach (string raw in File.ReadAllLines(path))
                {
                    string line = (raw ?? "").Trim();
                    if (line.StartsWith("basalt_root=", StringComparison.OrdinalIgnoreCase))
                    {
                        return line.Substring("basalt_root=".Length).Trim();
                    }
                }
            }
            catch
            {
            }
            return null;
        }

        private static void SaveLauncherRoot(string path, string root)
        {
            try
            {
                LauncherConfig.Write(path, "basalt_root=" + root + Environment.NewLine);
            }
            catch (Exception ex) { throw new IOException("无法保存运行目录：" + path, ex); }
        }

        private string ResolveBasaltRoot()
        {
            // 1. 启动器就在 Basalt 根目录里：优先当前目录。
            if (IsBasaltRoot(launcherDir))
            {
                return launcherDir;
            }

            // 2. 读取上次手动选择的 Basalt 目录。
            string configured = ReadLauncherRoot(LauncherStorage.PathsReadPath);
            try
            {
                if (!string.IsNullOrWhiteSpace(configured) && !Path.IsPathRooted(configured))
                {
                    configured = Path.Combine(launcherDir, configured);
                }
            }
            catch
            {
            }
            if (IsBasaltRoot(configured))
            {
                return Path.GetFullPath(configured);
            }

            // 3. 启动器与 Basalt 目录并排时，自动识别。
            try
            {
                string parent = Directory.GetParent(launcherDir) == null
                    ? null
                    : Directory.GetParent(launcherDir).FullName;
                if (!string.IsNullOrWhiteSpace(parent))
                {
                    foreach (string name in new[] { "Basalt", "basalt" })
                    {
                        string sibling = Path.Combine(parent, name);
                        if (IsBasaltRoot(sibling))
                        {
                            try { SaveLauncherRoot(pathsPath, sibling); } catch { }
                            return Path.GetFullPath(sibling);
                        }
                    }
                }
            }
            catch
            {
            }

            // 4. 没有手动设置时使用默认目录；交给配置向导。
            return DefaultBasaltRoot();
        }

        private static string DefaultBasaltRoot()
        {
            try
            {
                var drive = new DriveInfo("D");
                if (drive.IsReady && drive.DriveType == DriveType.Fixed)
                {
                    return @"D:\Basalt";
                }
            }
            catch
            {
            }

            // 没有可写的 D 盘时退回到用户本地应用数据目录，避免默认路径不可用。
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Basalt");
        }

        private void LoadPreferences()
        {
            openWebOnStart = false;
            lanShareEnabled = false;
            lanApiKey = null;
            lanCredentialWarning = "";
            lanServiceShareEnabled = false;
            lanServiceApiKey = null;
            lanServiceStateKnown = false;
            gpuCardPreference = null;
            gpuCardUuidPreference = null;
            gpuPreferenceWarning = "";
            UiLanguage.English = false;
            ServerEndpoint.Use(ServerEndpoint.DefaultPort);
            string savedModel = null;
            string savedModelAlias = null;
            try
            {
                string path = LauncherStorage.PrefsReadPath;
                if (!File.Exists(path))
                {
                    EnsureModelFallback();
                    return;
                }
                foreach (string raw in File.ReadAllLines(path))
                {
                    string line = (raw ?? "").Trim();
                    if (line.StartsWith("open_web_on_start=", StringComparison.OrdinalIgnoreCase))
                    {
                        string value = line.Substring("open_web_on_start=".Length).Trim();
                        openWebOnStart = value == "1" ||
                            value.Equals("true", StringComparison.OrdinalIgnoreCase);
                    }
                    else if (line.StartsWith("lan_share=", StringComparison.OrdinalIgnoreCase))
                    {
                        string value = line.Substring("lan_share=".Length).Trim();
                        lanShareEnabled = value == "1" ||
                            value.Equals("true", StringComparison.OrdinalIgnoreCase);
                    }
                    else if (line.StartsWith("lan_api_key=", StringComparison.OrdinalIgnoreCase))
                    {
                        lanApiKey = line.Substring("lan_api_key=".Length).Trim();
                    }
                    else if (line.StartsWith("gpu_cards=", StringComparison.OrdinalIgnoreCase))
                    {
                        var cards = new List<int>();
                        foreach (string part in line.Substring("gpu_cards=".Length)
                                     .Split(new[] { ',', ' ', ';' },
                                         StringSplitOptions.RemoveEmptyEntries))
                        {
                            int card;
                            if (int.TryParse(part.Trim(), out card) && card >= 0 &&
                                !cards.Contains(card))
                            {
                                cards.Add(card);
                            }
                        }
                        if (cards.Count > 0)
                        {
                            gpuCardPreference = cards;
                        }
                    }
                    else if (line.StartsWith("gpu_cards_uuid=", StringComparison.OrdinalIgnoreCase))
                    {
                        var uuids = new List<string>();
                        foreach (string part in line.Substring("gpu_cards_uuid=".Length)
                                     .Split(new[] { ',', ' ', ';' },
                                         StringSplitOptions.RemoveEmptyEntries))
                        {
                            string uuid = part.Trim();
                            if (uuid.Length >= 8 && !uuids.Contains(uuid))
                            {
                                uuids.Add(uuid);
                            }
                        }
                        if (uuids.Count > 0)
                        {
                            gpuCardUuidPreference = uuids;
                        }
                    }
                    else if (line.StartsWith("language=", StringComparison.OrdinalIgnoreCase))
                    {
                        string value = line.Substring("language=".Length).Trim();
                        UiLanguage.English = value.Equals("en", StringComparison.OrdinalIgnoreCase);
                    }
                    else if (line.StartsWith("long_context=", StringComparison.OrdinalIgnoreCase))
                    {
                        // Long-context mode writes the full preset token count
                        // and pages the KV tail to pinned RAM instead of
                        // clamping to the card's VRAM. Default stays off.
                        string value = line.Substring("long_context=".Length).Trim();
                        GpuInfo.LongContextMode = value == "1" ||
                            value.Equals("true", StringComparison.OrdinalIgnoreCase);
                    }
                    else if (line.StartsWith("server_port=", StringComparison.OrdinalIgnoreCase))
                    {
                        int savedPort;
                        if (int.TryParse(line.Substring("server_port=".Length).Trim(), out savedPort) &&
                            ServerEndpoint.InPool(savedPort))
                        {
                            ServerEndpoint.Use(savedPort);
                        }
                    }
                    else if (line.StartsWith("selected_context=", StringComparison.OrdinalIgnoreCase))
                    {
                        string value = line.Substring("selected_context=".Length).Trim();
                        int context;
                        if (int.TryParse(value, out context) &&
                            context >= 0 && context < Contexts.Count)
                        {
                            selectedContext = context;
                        }
                    }
                    else if (line.StartsWith("selected_model=", StringComparison.OrdinalIgnoreCase))
                    {
                        savedModel = line.Substring("selected_model=".Length).Trim();
                    }
                    else if (line.StartsWith("selected_model_alias=", StringComparison.OrdinalIgnoreCase))
                    {
                        savedModelAlias = line.Substring("selected_model_alias=".Length).Trim();
                    }
                    else if (line.StartsWith("last_basalt_update_check=", StringComparison.OrdinalIgnoreCase))
                    {
                        string value = line.Substring("last_basalt_update_check=".Length).Trim();
                        DateTime parsed;
                        if (DateTime.TryParse(value, CultureInfo.InvariantCulture,
                                DateTimeStyles.RoundtripKind, out parsed))
                        {
                            lastBasaltUpdateCheckUtc = parsed.ToUniversalTime();
                        }
                    }
                    else if (line.StartsWith("local_basalt_version=", StringComparison.OrdinalIgnoreCase))
                    {
                        localBasaltVersion = line.Substring("local_basalt_version=".Length).Trim();
                    }
                }

                string credentialWarning;
                lanApiKey = LanCredentials.LoadFromPreferences(
                    LauncherStorage.PrefsReadPath, LauncherStorage.PrefsWritePath,
                    out credentialWarning);
                if (!string.IsNullOrWhiteSpace(credentialWarning))
                {
                    lanCredentialWarning = credentialWarning;
                }

                if (!string.IsNullOrWhiteSpace(savedModel))
                {
                    string candidate = savedModel;
                    if (!Path.IsPathRooted(candidate))
                    {
                        candidate = candidate.IndexOf('\\') >= 0 || candidate.IndexOf('/') >= 0
                            ? Path.Combine(root, candidate)
                            : Path.Combine(root, "models", candidate);
                    }
                    if (BasaltModelValidator.IsUsable(candidate))
                    {
                        selectedModelPath = Path.GetFullPath(candidate);
                        string savedAlias = savedModelAlias == null
                            ? ""
                            : savedModelAlias.Trim();
                        if (string.IsNullOrWhiteSpace(savedAlias) ||
                            !SetupWizardForm.HasAliasForModel(root,
                                selectedModelPath, savedAlias))
                        {
                            // The remembered alias is gone (or was never
                            // written): use the alias the presets actually
                            // carry instead of inventing a second identity.
                            savedAlias = SetupWizardForm.FindAliasForModel(root,
                                selectedModelPath);
                        }
                        selectedModelAlias = string.IsNullOrWhiteSpace(savedAlias)
                            ? Path.GetFileNameWithoutExtension(selectedModelPath)
                            : savedAlias;
                        modelDisplayName = Path.GetFileNameWithoutExtension(selectedModelPath);
                        modelId = selectedModelAlias;
                    }
                }
            }
            catch (Exception ex)
            {
                DiagnosticsLog.Error(DiagnosticsArea.Config, "读取配置", "LoadPreferences",
                    "读取 control_prefs.ini 失败，已使用默认配置：" + ex.Message, ex);
            }
            EnsureModelFallback();
        }

        private void EnsureModelFallback()
        {
            if (!string.IsNullOrWhiteSpace(selectedModelPath) &&
                BasaltModelValidator.IsUsable(selectedModelPath))
            {
                return;
            }

            selectedModelPath = null;
            selectedModelAlias = null;
            try
            {
                List<SetupModelEntry> models = SetupWizardForm.ScanModels(root);
                if (models.Count == 0)
                {
                    return;
                }
                SetupModelEntry first = models[0];
                // Prefer the alias the presets already use for this file so a
                // fallback does not create a second cache identity.
                string alias = SetupWizardForm.FindAliasForModel(root, first.Path);
                if (string.IsNullOrWhiteSpace(alias)) alias = first.Alias;
                selectedModelPath = Path.GetFullPath(first.Path);
                modelDisplayName = Path.GetFileNameWithoutExtension(selectedModelPath);
                selectedModelAlias = alias;
                modelId = alias;
            }
            catch
            {
            }
        }

        private void ApplyModelSelection(string path, string alias)
        {
            selectedModelPath = path;
            selectedModelAlias = string.IsNullOrWhiteSpace(alias)
                ? (string.IsNullOrWhiteSpace(path) ? null : Path.GetFileNameWithoutExtension(path))
                : alias.Trim();
            modelDisplayName = string.IsNullOrWhiteSpace(path)
                ? ""
                : Path.GetFileNameWithoutExtension(path);
            modelId = string.IsNullOrWhiteSpace(selectedModelAlias)
                ? modelDisplayName
                : selectedModelAlias;
            if (modelSubtitle != null)
            {
                modelSubtitle.Text = ModelSubtitleText();
            }
        }

        private string ModelSubtitleText()
        {
            if (string.IsNullOrWhiteSpace(selectedModelPath))
            {
                return UiLanguage.T("未选择模型 · 把 .basalt 放进 models 文件夹",
                    "No model · put a .basalt file in models");
            }
            string text = modelDisplayName;
            if (!string.IsNullOrWhiteSpace(selectedModelAlias) &&
                !string.Equals(selectedModelAlias, modelDisplayName,
                    StringComparison.OrdinalIgnoreCase))
            {
                text += "   ·   " + selectedModelAlias;
            }
            return text + "   ·   " + UiLanguage.T("本地推理", "Local inference");
        }

        private string GetModelPreferenceValue()
        {
            if (string.IsNullOrWhiteSpace(selectedModelPath))
            {
                return "";
            }
            try
            {
                string full = Path.GetFullPath(selectedModelPath);
                string modelsRoot = Path.GetFullPath(Path.Combine(root, "models"));
                if (full.StartsWith(modelsRoot + Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return Path.Combine("models", full.Substring(modelsRoot.Length + 1));
                }
                return full;
            }
            catch
            {
                return selectedModelPath;
            }
        }

        private void LoadAutoStopPreference()
        {
            autoStopMinutes = EngineTuning.LoadAutoStopMinutes();
            UpdateAutoStopButton();
        }

        private void UpdateAutoStopButton()
        {
            if (autoStopButton == null)
            {
                return;
            }
            autoStopButton.Text = autoStopMinutes <= 0
                ? UiLanguage.T("自动停止服务 关", "Auto-stop off")
                : UiLanguage.T("自动停止服务 " + autoStopMinutes + "分",
                    "Auto-stop " + autoStopMinutes + "m");
        }

        // Unattended update wiring. The policy is loaded once at startup and
        // re-read after the dialog saves, so the background runner always sees
        // the current scope and quiet-hours window.
        private void LoadAutoUpdatePolicy()
        {
            autoUpdatePolicy = AutoUpdatePolicy.Load();
            UpdateAutoUpdateButton();
        }

        /// <summary>
        /// True when the latest updates\backup-* directory is complete enough
        /// to restore from: an old\ directory, an install.txt manifest and at
        /// least one restorable engine entry (bin or serve). Pure probe, no
        /// side effects, so it is safe to call from the timer thread.
        /// </summary>
        internal static bool HasRestorableBackup(string root)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(root)) return false;
                string updates = Path.Combine(root, "updates");
                if (!Directory.Exists(updates)) return false;
                DirectoryInfo latest = null;
                foreach (DirectoryInfo candidate in
                    new DirectoryInfo(updates).GetDirectories("backup-*"))
                {
                    if (latest == null ||
                        string.CompareOrdinal(candidate.Name, latest.Name) > 0)
                    {
                        latest = candidate;
                    }
                }
                if (latest == null) return false;
                if (!Directory.Exists(Path.Combine(latest.FullName, "old"))) return false;
                string manifest = Path.Combine(latest.FullName, "install.txt");
                if (!File.Exists(manifest)) return false;
                foreach (string line in File.ReadAllLines(manifest))
                {
                    string name = line.Trim();
                    if (name.Length == 0) continue;
                    if (!string.Equals(name, "bin", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(name, "serve", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    string backupPath = Path.Combine(latest.FullName, "old", name);
                    // An entry counts only when the backup actually carries
                    // bytes for it: an empty old\bin (a directory that exists
                    // but holds nothing) must not enable the restore button.
                    if (File.Exists(backupPath) ||
                        (Directory.Exists(backupPath) &&
                         Directory.GetFiles(backupPath, "*",
                             SearchOption.AllDirectories).Length > 0))
                    {
                        return true;
                    }
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        private void RefreshRestoreEngineButton()
        {
            if (restoreEngineButton == null)
            {
                return;
            }
            restoreBackupAvailable = HasRestorableBackup(root);
            restoreEngineButton.Enabled = restoreBackupAvailable &&
                !restoreEngineRunning && !busy && !updateInProgress &&
                !setupOpen && !launcherUpdateInProgress &&
                !launcherUpdateCheckRunning;
            restoreEngineButton.Text = restoreBackupAvailable
                ? UiLanguage.T("恢复更新前引擎", "Restore previous engine")
                : UiLanguage.T("恢复更新前引擎（无备份）", "Restore previous engine (no backup)");
            restoreEngineButton.Invalidate();
        }

        /// <summary>
        /// The one-click rollback the user asked for: bring the engine back to
        /// the state saved before the last update, whatever happened since.
        /// Stops the service if it runs, moves every replaced path back from
        /// updates\backup-*\old, removes files the update introduced, then
        /// restarts the service when it had been running. Models,
        /// control_prefs.ini and the Ada config presets are never touched.
        /// </summary>
        private async Task RestoreEngineAsync()
        {
            if (restoreEngineRunning || busy || updateInProgress ||
                setupOpen || launcherUpdateInProgress ||
                launcherUpdateCheckRunning)
            {
                return;
            }
            if (!HasRestorableBackup(root))
            {
                footerLabel.ForeColor = Color.FromArgb(214, 150, 120);
                footerLabel.Text = UiLanguage.T("没有可用的更新备份", "No update backup available");
                return;
            }

            bool wasRunning = running;
            if (!wasRunning && PortOpen())
            {
                int pid = FindPidByPort();
                if (pid != 0)
                {
                    try
                    {
                        using (var listener = Process.GetProcessById(pid))
                        {
                            wasRunning = ServiceIdentity.Matches(listener, root);
                        }
                    }
                    catch
                    {
                    }
                }
            }

            DialogResult confirm = MessageBox.Show(this,
                wasRunning
                    ? "将把引擎文件恢复到上一次更新前的状态。\n当前服务会先停止，恢复完成后自动重启。\n" +
                      "模型文件、control_prefs.ini 和 Ada 配置预设不受影响。\n\n继续吗？"
                    : "将把引擎文件恢复到上一次更新前的状态。\n模型文件、control_prefs.ini 和 Ada 配置预设不受影响。\n\n继续吗？",
                "Basalt 控制台 · 恢复更新前引擎",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (confirm != DialogResult.Yes)
            {
                return;
            }

            restoreEngineRunning = true;
            busy = true;
            restoreEngineButton.Enabled = false;
            string operationId = DiagnosticsLog.BeginOperation(DiagnosticsArea.Update,
                "恢复更新前引擎", "备份目录 " + root);
            bool ok = false;
            string summary = "";
            try
            {
                SetUpdateBusy("正在停止旧服务", "恢复更新前引擎文件…");
                if (wasRunning)
                {
                    bool stopped = await StopServerInternalAsync();
                    if (!stopped)
                    {
                        throw new InvalidOperationException(
                            "无法停止 " + ServerEndpoint.Port + " 上的服务，恢复已取消");
                    }
                    running = false;
                    loaded = false;
                    requestBusy = false;
                    SetStopped();
                }

                SetUpdateBusy("正在恢复引擎", "正在移动更新前的引擎文件…");
                string lastMessage = "";
                BasaltUpdater.RestorePrevious(root, delegate(string message)
                {
                    lastMessage = message;
                    if (!IsDisposed)
                    {
                        try
                        {
                            BeginInvoke(new Action(delegate
                            {
                                detailLabel.Text = message;
                            }));
                        }
                        catch
                        {
                        }
                    }
                });

                localBasaltVersion = BasaltUpdateChecker.ReadLocalVersion(root) ?? localBasaltVersion;
                RefreshRestoreEngineButton();
                if (wasRunning)
                {
                    SetUpdateBusy("正在重启服务", "恢复完成，正在重新加载引擎…");
                    bool restarted = await StartServerInternalAsync();
                    if (restarted)
                    {
                        ok = true;
                        summary = "已恢复更新前的引擎，服务已自动重启";
                        footerLabel.ForeColor = Color.FromArgb(78, 211, 154);
                    }
                    else
                    {
                        ok = true;
                        summary = "已恢复更新前的引擎，但服务启动失败，请点“启动服务”";
                        footerLabel.ForeColor = Color.FromArgb(240, 166, 58);
                    }
                    footerLabel.Text = summary;
                }
                else
                {
                    ok = true;
                    summary = "已恢复更新前的引擎；服务原本未运行";
                    footerLabel.ForeColor = Color.FromArgb(78, 211, 154);
                    footerLabel.Text = summary;
                    SetStopped();
                }
                DiagnosticsLog.Info(DiagnosticsArea.Update, "恢复更新前引擎",
                    "完成", summary + (string.IsNullOrWhiteSpace(lastMessage)
                        ? "" : " · " + lastMessage));
            }
            catch (Exception ex)
            {
                Debug.WriteLine("restore previous engine failed: " + ex.Message);
                footerLabel.ForeColor = Color.FromArgb(214, 150, 120);
                footerLabel.Text = "恢复失败：" + ex.Message;
                summary = "恢复失败：" + ex.Message;
                DiagnosticsLog.Error(DiagnosticsArea.Update, "恢复更新前引擎",
                    "失败", summary, ex);
                SetError("恢复更新前引擎失败：" + ex.Message);
            }
            finally
            {
                DiagnosticsLog.EndOperation(operationId, ok, summary);
                restoreEngineRunning = false;
                busy = false;
                updateInProgress = false;
            }

            try { await RefreshAsync(false, true, true); }
            catch { }
            RefreshRestoreEngineButton();
            ApplyBasaltVersionLabel();
            updateButton.Enabled = true;
            launcherUpdateButton.Enabled = true;
            updateButton.Invalidate();
        }

        private void UpdateAutoUpdateButton()
        {
            if (autoUpdateButton == null)
            {
                return;
            }
            autoUpdateButton.Text = AutoUpdatePolicy.Describe(autoUpdatePolicy);
            autoUpdateButton.ForeColor = autoUpdatePolicy != null && autoUpdatePolicy.Enabled
                ? Color.FromArgb(146, 178, 214)
                : Color.FromArgb(146, 158, 172);
            autoUpdateButton.Invalidate();
        }

        private void ShowAutoUpdateDialog()
        {
            if (autoUpdatePolicy == null)
            {
                autoUpdatePolicy = AutoUpdatePolicy.Load();
            }
            using (var dialog = new AutoUpdateForm(autoUpdatePolicy))
            {
                if (dialog.ShowDialog(this) != DialogResult.OK)
                {
                    return;
                }
            }
            LoadAutoUpdatePolicy();
            DiagnosticsLog.Info(DiagnosticsArea.Update, "无人值守", "设置",
                AutoUpdatePolicy.Describe(autoUpdatePolicy));
            footerLabel.ForeColor = Color.FromArgb(88, 101, 116);
            footerLabel.Text = autoUpdatePolicy != null && autoUpdatePolicy.Enabled
                ? UiLanguage.T("已开启无人值守更新", "Unattended updates enabled")
                : UiLanguage.T("已关闭无人值守更新", "Unattended updates disabled");
        }

        private static string LauncherUpdateLabel()
        {
            return UiLanguage.T(
                "控制台 v" + LauncherUpdateChecker.CurrentVersion,
                "Console v" + LauncherUpdateChecker.CurrentVersion);
        }

        private static string LauncherLatestVersionLabel()
        {
            return UiLanguage.T(
                "控制台 v" + LauncherUpdateChecker.CurrentVersion + " 已是最新版本",
                "Console v" + LauncherUpdateChecker.CurrentVersion + " is up to date");
        }

        private void ShowLauncherLatestStatus()
        {
            if (launcherUpdateButton == null || IsDisposed ||
                launcherUpdateButtonActive || launcherUpdateInProgress ||
                launcherUpdateCheckRunning || pendingLauncherUpdate != null)
            {
                return;
            }
            int revision = ++launcherStatusRevision;
            launcherUpdateButton.Text = LauncherLatestVersionLabel();
            launcherUpdateButton.ForeColor = Color.FromArgb(146, 158, 172);
            launcherUpdateButton.BorderColor = Color.Transparent;
            launcherUpdateButton.Invalidate();
            ResetLauncherStatusLater(revision);
        }

        private async void ResetLauncherStatusLater(int revision)
        {
            try
            {
                await Task.Delay(2600);
            }
            catch
            {
                return;
            }
            if (IsDisposed || revision != launcherStatusRevision ||
                launcherUpdateButtonActive || launcherUpdateInProgress ||
                launcherUpdateCheckRunning || pendingLauncherUpdate != null)
            {
                return;
            }
            launcherUpdateButton.Text = LauncherUpdateLabel();
            launcherUpdateButton.ForeColor = Color.FromArgb(146, 158, 172);
            launcherUpdateButton.BorderColor = Color.Transparent;
            launcherUpdateButton.Invalidate();
        }

        private void ShowAutoStopDialog()
        {
            using (var dialog = new AutoStopForm(autoStopMinutes))
            {
                if (dialog.ShowDialog(this) != DialogResult.OK)
                {
                    return;
                }
            }
            LoadAutoStopPreference();
            lastServiceActivityUtc = DateTime.UtcNow;
            footerLabel.ForeColor = Color.FromArgb(88, 101, 116);
            footerLabel.Text = autoStopMinutes <= 0
                ? UiLanguage.T("已关闭自动停止服务", "Auto-stop service disabled")
                : UiLanguage.T("已设置空闲 " + autoStopMinutes + " 分钟后停止服务",
                    "Stop after " + autoStopMinutes + " idle minutes");
        }

        private bool PreferencesPointTo(string path, string alias)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            try
            {
                string saved = LauncherStorage.ReadValue(prefsPath,
                    "selected_model").Trim();
                if (string.IsNullOrWhiteSpace(saved)) return false;
                string savedPath = Path.IsPathRooted(saved)
                    ? Path.GetFullPath(saved)
                    : Path.GetFullPath(Path.Combine(root, saved));
                if (!string.Equals(savedPath, Path.GetFullPath(path),
                        StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                string expected = string.IsNullOrWhiteSpace(alias)
                    ? Path.GetFileNameWithoutExtension(path)
                    : alias.Trim();
                string savedAlias = LauncherStorage.ReadValue(prefsPath,
                    "selected_model_alias").Trim();
                if (string.IsNullOrWhiteSpace(savedAlias))
                {
                    savedAlias = Path.GetFileNameWithoutExtension(savedPath);
                }
                return string.Equals(savedAlias, expected,
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private bool SavePreferences()
        {
            try
            {
                string protectedKey;
                string protectError;
                if (!LanCredentials.TryProtect(lanApiKey ?? "", out protectedKey,
                        out protectError))
                {
                    lanCredentialWarning = protectError;
                    return false;
                }
                var values = new List<KeyValuePair<string, string>>();
                values.Add(new KeyValuePair<string, string>("open_web_on_start",
                    openWebOnStart ? "1" : "0"));
                values.Add(new KeyValuePair<string, string>("lan_share",
                    lanShareEnabled ? "1" : "0"));
                // Never write the long-lived key in plaintext. lan_api_key is
                // explicitly blanked so a file migrated from an older build
                // cannot keep both a protected and a readable copy.
                values.Add(new KeyValuePair<string, string>("lan_api_key", ""));
                values.Add(new KeyValuePair<string, string>(LanCredentials.ProtectedKey,
                    protectedKey));
                values.Add(new KeyValuePair<string, string>("language",
                    UiLanguage.English ? "en" : "zh"));
                values.Add(new KeyValuePair<string, string>("long_context",
                    GpuInfo.LongContextMode ? "1" : "0"));
                values.Add(new KeyValuePair<string, string>("server_port",
                    ServerEndpoint.Port.ToString(CultureInfo.InvariantCulture)));
                values.Add(new KeyValuePair<string, string>("gpu_cards",
                    GpuCardsPreferenceText()));
                values.Add(new KeyValuePair<string, string>("gpu_cards_uuid",
                    GpuCardsUuidPreferenceText()));
                values.Add(new KeyValuePair<string, string>("selected_context",
                    selectedContext.ToString(CultureInfo.InvariantCulture)));
                values.Add(new KeyValuePair<string, string>("selected_model",
                    GetModelPreferenceValue()));
                values.Add(new KeyValuePair<string, string>("selected_model_alias",
                    selectedModelAlias ?? ""));
                values.Add(new KeyValuePair<string, string>("auto_stop_minutes",
                    autoStopMinutes.ToString(CultureInfo.InvariantCulture)));
                values.Add(new KeyValuePair<string, string>("local_basalt_version",
                    localBasaltVersion ?? ""));
                values.Add(new KeyValuePair<string, string>("last_basalt_update_check",
                    lastBasaltUpdateCheckUtc == DateTime.MinValue
                        ? ""
                        : lastBasaltUpdateCheckUtc.ToString("o", CultureInfo.InvariantCulture)));
                // Keep the legacy global KV mode, and leave every scoped
                // kv_resident_* key in the file untouched.
                string kvResidentMode = LauncherStorage.ReadValue(
                    LauncherStorage.PrefsReadPath, "kv_resident_mode");
                if (!string.IsNullOrWhiteSpace(kvResidentMode))
                {
                    values.Add(new KeyValuePair<string, string>("kv_resident_mode",
                        kvResidentMode));
                }
                return LauncherStorage.UpdateValues(prefsPath, values);
            }
            catch
            {
                return false;
            }
        }

        private void UpdateEndpointText()
        {
            if (addressLabel == null)
            {
                return;
            }
            addressLabel.Text = UiLanguage.T(
                ServerEndpoint.ApiBaseUrl + "    ·    关闭窗口不会释放模型",
                ServerEndpoint.ApiBaseUrl + "    ·    Closing the window keeps the model loaded");
        }

        private void ApplyLanguage()
        {
            UiLanguage.Apply(this);
            UpdateEndpointText();
            UpdateAutoStopButton();
            UpdateAutoUpdateButton();
            UpdateLanShareButton();
            RefreshRestoreEngineButton();
            if (gpuButton != null)
            {
                gpuButton.Text = UiLanguage.T("多卡配置", "Multi-GPU");
            }
            if (startButton != null && !busy)
            {
                ApplyServiceButton(running, true, running
                    ? UiLanguage.T("停止服务", "Stop service")
                    : UiLanguage.T("启动服务", "Start service"));
            }
            if (launcherUpdateButton != null && !launcherUpdateButtonActive &&
                !launcherUpdateInProgress && !launcherUpdateCheckRunning)
            {
                launcherUpdateButton.Text = LauncherUpdateLabel();
            }
            ApplyBasaltVersionLabel();
            if (phaseReadout != null)
            {
                phaseReadout.Invalidate();
            }
            if (contextChip != null)
            {
                contextChip.Invalidate();
            }
            Invalidate(true);
        }

        private void OpenLog()
        {
            try
            {
                if (File.Exists(DiagnosticsLog.FilePath))
                {
                    Process.Start(new ProcessStartInfo(DiagnosticsLog.FilePath)
                    {
                        UseShellExecute = true
                    });
                    return;
                }
                DiagnosticsLog.OpenLogFolder();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Basalt 控制台",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private sealed class ContextOption
        {
            public readonly string Label;
            public readonly string Config;
            public readonly long Tokens;

            public ContextOption(string label, string config, long tokens)
            {
                Label = label;
                Config = config;
                Tokens = tokens;
            }
        }

        private sealed class ServerState
        {
            public string ModelId = "Qwen4-35B-A3B";
            public string Status = "";
            public long CompletedRequests, Queued;
            public string LiveState = "";
            public bool Asleep;
            public long Context;
            public long ExpertSlots;
            public long ExpertTotal;
            public long ContextUsed;
            public double VramUsed;
            public double VramTotal;
            public double RamUsed;
            public double RamTotal;
            public double TokS;
            public double LastDecodeTokS;
            public bool DecodeLive;
            public long LastPromptTokens;
            public long LastPromptReused;
            public double LastPromptMs;
            public double PrefillTokS;
            public bool PrefillLive;
            public bool PrefillAvailable;
            public double CpuPercent = -1;
            public List<GpuReading> Gpus = new List<GpuReading>();
            public double GpuPercent = -1;
            public double GpuTemp = -1;
            public double GpuPower = -1;
            public double GpuPowerLimit = 300;
        }

        private sealed class PostResult
        {
            public int Status;
            public string Body = "";
        }
    }

    internal sealed class DarkMenuColorTable : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground
        {
            get { return Color.FromArgb(21, 27, 35); }
        }
        public override Color ImageMarginGradientBegin
        {
            get { return Color.FromArgb(21, 27, 35); }
        }
        public override Color ImageMarginGradientMiddle
        {
            get { return Color.FromArgb(21, 27, 35); }
        }
        public override Color ImageMarginGradientEnd
        {
            get { return Color.FromArgb(21, 27, 35); }
        }
        public override Color MenuBorder
        {
            get { return Color.FromArgb(45, 56, 69); }
        }
        public override Color MenuItemBorder
        {
            get { return Color.FromArgb(45, 56, 69); }
        }
        public override Color MenuItemSelected
        {
            get { return Color.FromArgb(39, 47, 58); }
        }
        public override Color MenuItemSelectedGradientBegin
        {
            get { return Color.FromArgb(39, 47, 58); }
        }
        public override Color MenuItemSelectedGradientEnd
        {
            get { return Color.FromArgb(39, 47, 58); }
        }
        public override Color SeparatorDark
        {
            get { return Color.FromArgb(45, 56, 69); }
        }
        public override Color SeparatorLight
        {
            get { return Color.FromArgb(45, 56, 69); }
        }
    }

    internal sealed class ContextSelectorItem
    {
        public readonly int Index;
        public readonly string Label;
        public readonly long Tokens;

        public ContextSelectorItem(int index, string label, long tokens)
        {
            Index = index;
            Label = label;
            Tokens = tokens;
        }
    }

    internal sealed class ContextSelectorPopup : Form
    {
        public event Action<int> ContextChosen;

        private readonly List<ContextSelectorItem> items;
        private readonly string currentLabel;
        private readonly long currentTokens;
        private readonly Control anchorControl;
        private readonly float scale;
        private readonly Font titleFont;
        private readonly Font subFont;
        private readonly Font itemFont;
        private readonly Font tokenFont;
        private readonly Font footFont;
        private int hoverIndex = -1;
        private bool readyToClose;

        private const int BaseWidth = 144;
        private const int BaseHeader = 6;
        private const int BaseRow = 46;
        private const int BaseFooter = 6;

        public ContextSelectorPopup(IList<ContextSelectorItem> options, string current, long tokens, float dpiScale, Control anchor)
        {
            items = new List<ContextSelectorItem>(options);
            currentLabel = current;
            currentTokens = tokens;
            anchorControl = anchor;
            scale = dpiScale;

            Text = "上下文长度";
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

            titleFont = UiScale.CreateFont("Microsoft YaHei UI", 8.6F, FontStyle.Bold, scale);
            subFont = UiScale.CreateFont("Microsoft YaHei UI", 6.9F, FontStyle.Regular, scale);
            itemFont = UiScale.CreateFont("Microsoft YaHei UI", 9.6F, FontStyle.Bold, scale);
            tokenFont = UiScale.CreateFont("Microsoft YaHei UI", 6.8F, FontStyle.Regular, scale);
            footFont = UiScale.CreateFont("Microsoft YaHei UI", 6.6F, FontStyle.Regular, scale);

            ClientSize = new Size(
                S(BaseWidth),
                S(BaseHeader + BaseRow * Math.Max(1, items.Count) + BaseFooter));
            UpdateRegion();

            Shown += delegate
            {
                readyToClose = true;
                Activate();
            };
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

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int next = HitTest(e.Location);
            if (next != hoverIndex)
            {
                hoverIndex = next;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hoverIndex != -1)
            {
                hoverIndex = -1;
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
            int index = HitTest(e.Location);
            if (index < 0)
            {
                return;
            }

            int contextIndex = items[index].Index;
            Close();
            Action<int> handler = ContextChosen;
            if (handler != null)
            {
                handler(contextIndex);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            e.Graphics.Clear(BackColor);

            Rectangle bounds = new Rectangle(0, 0, Width - 1, Height - 1);
            using (GraphicsPath path = CardPanel.RoundRect(bounds, S(14)))
            using (var fill = new LinearGradientBrush(bounds,
                       Color.FromArgb(27, 34, 43), Color.FromArgb(13, 18, 25), 90f))
            using (var border = new Pen(Color.FromArgb(58, 71, 86), Math.Max(1f, scale * 0.8f)))
            {
                e.Graphics.FillPath(fill, path);
                e.Graphics.DrawPath(border, path);
            }

            using (var topLight = new Pen(Color.FromArgb(42, 53, 66), Math.Max(1f, scale * 0.7f)))
            {
                e.Graphics.DrawLine(topLight, S(18), S(1), Width - S(18), S(1));
            }

            int rowTop = S(BaseHeader);
            for (int i = 0; i < items.Count; i++)
            {
                Rectangle row = new Rectangle(
                    S(5), rowTop + S(BaseRow * i), Width - S(10), S(BaseRow));
                bool hover = i == hoverIndex;

                if (hover)
                {
                    using (GraphicsPath rowPath = CardPanel.RoundRect(row, S(9)))
                    using (var rowFill = new LinearGradientBrush(row,
                               Color.FromArgb(48, 39, 25), Color.FromArgb(35, 30, 22), 0f))
                    {
                        e.Graphics.FillPath(rowFill, rowPath);
                    }
                    using (var accent = new SolidBrush(Color.FromArgb(240, 166, 58)))
                    {
                        e.Graphics.FillRectangle(accent, row.X + S(1), row.Y + S(11),
                            S(2), row.Height - S(22));
                    }
                }

                int dotX = row.X + S(11);
                int dotY = row.Top + row.Height / 2;
                using (var dot = new SolidBrush(hover
                           ? Color.FromArgb(240, 166, 58)
                           : Color.FromArgb(78, 92, 108)))
                {
                    e.Graphics.FillEllipse(dot, dotX, dotY - S(2), S(4), S(4));
                }

                TextRenderer.DrawText(e.Graphics, items[i].Label, itemFont,
                    new Rectangle(row.X + S(21), row.Y, row.Width - S(48), row.Height),
                    hover ? Color.FromArgb(255, 242, 218) : Color.FromArgb(226, 233, 241),
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                    TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

                if (hover)
                {
                    int cx = row.Right - S(15);
                    int cy = row.Top + row.Height / 2;
                    using (var arrow = new Pen(Color.FromArgb(240, 166, 58), Math.Max(1f, scale)))
                    {
                        e.Graphics.DrawLine(arrow, cx - S(3), cy - S(3), cx, cy);
                        e.Graphics.DrawLine(arrow, cx, cy, cx - S(3), cy + S(3));
                    }
                }

                if (i < items.Count - 1)
                {
                    using (var sep = new Pen(Color.FromArgb(31, 40, 51), Math.Max(1f, scale * 0.7f)))
                    {
                        e.Graphics.DrawLine(sep, row.X + S(14), row.Bottom - S(1),
                            row.Right - S(14), row.Bottom - S(1));
                    }
                }
            }
        }

        private int HitTest(Point point)
        {
            int top = S(BaseHeader);
            for (int i = 0; i < items.Count; i++)
            {
                Rectangle row = new Rectangle(S(5), top + S(BaseRow * i), Width - S(10), S(BaseRow));
                if (row.Contains(point))
                {
                    return i;
                }
            }
            return -1;
        }

        private void UpdateRegion()
        {
            if (Width <= 0 || Height <= 0)
            {
                return;
            }
            using (GraphicsPath path = CardPanel.RoundRect(new Rectangle(0, 0, Width, Height), S(12)))
            {
                Region old = Region;
                Region = new Region(path);
                if (old != null)
                {
                    old.Dispose();
                }
            }
        }

        private int S(int value)
        {
            return (int)Math.Round(value * scale);
        }

        private static string FormatTokens(long value)
        {
            return value.ToString("N0");
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                titleFont.Dispose();
                subFont.Dispose();
                itemFont.Dispose();
                tokenFont.Dispose();
                footFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class AgentConfigForm : ScaledForm
    {
        private readonly Label copyStatus;
        private readonly string currentModel;
        private readonly string apiKey;
        private readonly Dictionary<AgentPresetKind, Label> presetStates =
            new Dictionary<AgentPresetKind, Label>();

        public AgentConfigForm(string baseUrl, string apiKey, string model)
        {
            currentModel = model;
            this.apiKey = string.IsNullOrWhiteSpace(apiKey) ? "local" : apiKey.Trim();
            Text = "Agent 配置";
            ClientSize = new Size(480, 470);
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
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

            var title = new Label();
            title.AutoSize = false;
            title.Location = new Point(20, 10);
            title.Size = new Size(330, 32);
            title.Font = new Font("Microsoft YaHei UI", 15.5F, FontStyle.Bold, GraphicsUnit.Point);
            title.ForeColor = Color.FromArgb(246, 248, 251);
            title.BackColor = Color.Transparent;
            title.Text = "Agent 配置";
            Controls.Add(title);

            var subtitle = new Label();
            subtitle.AutoSize = false;
            subtitle.Location = new Point(22, 40);
            subtitle.Size = new Size(430, 18);
            subtitle.Font = new Font("Microsoft YaHei UI", 7.8F, FontStyle.Regular, GraphicsUnit.Point);
            subtitle.ForeColor = Color.FromArgb(136, 148, 162);
            subtitle.BackColor = Color.Transparent;
            subtitle.Text = "OpenAI Compatible   ·   本机 Basalt 服务";
            Controls.Add(subtitle);

            var card = new CardPanel();
            card.Location = new Point(20, 60);
            card.Size = new Size(440, 116);
            card.BackColor = Color.FromArgb(19, 25, 33);
            card.BorderColor = Color.FromArgb(40, 51, 63);
            card.Radius = 14;
            Controls.Add(card);

            AddField(card, "接口地址", baseUrl, 6, true);
            AddField(card, "API Key", apiKey, 42, true);
            AddField(card, "当前模型", model, 78, true);

            var presetTitle = new Label();
            presetTitle.AutoSize = false;
            presetTitle.Location = new Point(20, 180);
            presetTitle.Size = new Size(220, 18);
            presetTitle.Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Bold, GraphicsUnit.Point);
            presetTitle.ForeColor = Color.FromArgb(230, 235, 241);
            presetTitle.BackColor = Color.Transparent;
            presetTitle.Text = "一键接入";
            Controls.Add(presetTitle);

            // Four cards: the second row holds the clients whose config
            // the console can write directly (WorkBuddy writes
            // ~/.workbuddy-ai/models.json; Cherry Studio edits its SQLite
            // database in place).
            AddPresetCard(AgentPresetKind.DeepSeekHarness, "DeepSeek Harness", 20, 212, 202);
            AddPresetCard(AgentPresetKind.WorkBuddy, "WorkBuddy", 248, 212, 202);
            AddPresetCard(AgentPresetKind.Qoder, "Qoder", 20, 298, 212);
            AddPresetCard(AgentPresetKind.CherryStudio, "Cherry Studio", 248, 298, 202);

            var note = new Label();
            note.AutoSize = false;
            note.Location = new Point(20, 406);
            note.Size = new Size(440, 16);
            note.Font = new Font("Microsoft YaHei UI", 7.2F, FontStyle.Regular, GraphicsUnit.Point);
            note.ForeColor = Color.FromArgb(106, 118, 132);
            note.BackColor = Color.Transparent;
            note.Text = "API Key 填 local 即可；一键配置会先备份，取消接入会移除 Basalt 配置。";
            Controls.Add(note);

            var close = new Button();
            close.Text = "关闭";
            close.Location = new Point(384, 428);
            close.Size = new Size(76, 28);
            close.Font = new Font("Microsoft YaHei UI", 8F, FontStyle.Regular, GraphicsUnit.Point);
            close.FlatStyle = FlatStyle.Flat;
            close.FlatAppearance.BorderSize = 1;
            close.FlatAppearance.BorderColor = Color.FromArgb(44, 55, 68);
            close.FlatAppearance.MouseOverBackColor = Color.FromArgb(40, 49, 61);
            close.FlatAppearance.MouseDownBackColor = Color.FromArgb(22, 28, 36);
            close.BackColor = Color.FromArgb(27, 34, 43);
            close.ForeColor = Color.FromArgb(170, 181, 193);
            close.UseVisualStyleBackColor = false;
            close.TabStop = false;
            close.Cursor = Cursors.Hand;
            close.DialogResult = DialogResult.Cancel;
            close.SizeChanged += delegate
            {
                int radius = Math.Max(4, (int)Math.Round(8 * UiScale.For(close)));
                close.Region = new Region(CardPanel.RoundRect(
                    new Rectangle(0, 0, close.Width, close.Height), radius));
            };
            close.MouseEnter += delegate
            {
                if (!ContainsFocus)
                {
                    Activate();
                    close.Focus();
                }
            };
            Controls.Add(close);
            CancelButton = close;
            KeyPreview = true;

            copyStatus = new Label();
            copyStatus.AutoSize = false;
            copyStatus.Location = new Point(20, 448);
            copyStatus.Size = new Size(440, 16);
            copyStatus.Font = new Font("Microsoft YaHei UI", 7.2F, FontStyle.Regular, GraphicsUnit.Point);
            copyStatus.ForeColor = Color.FromArgb(78, 211, 154);
            copyStatus.BackColor = Color.Transparent;
            copyStatus.TextAlign = ContentAlignment.MiddleLeft;
            Controls.Add(copyStatus);

            Shown += delegate
            {
                RefreshPresetStates();
                Activate();
                BringToFront();
                BeginInvoke(new Action(delegate
                {
                    Activate();
                    BringToFront();
                }));
            };

            SyncButtonBackgrounds(this);
        }

        private void AddPresetCard(AgentPresetKind kind, string titleText, int x, int y, int width)
        {
            var card = new CardPanel();
            card.Location = new Point(x, y);
            card.Size = new Size(width, 88);
            card.BackColor = Color.FromArgb(18, 24, 32);
            card.BorderColor = Color.FromArgb(40, 51, 63);
            card.Radius = 12;
            Controls.Add(card);

            var title = new Label();
            title.AutoSize = false;
            title.Location = new Point(12, 9);
            title.Size = new Size(width - 24, 16);
            title.Font = new Font("Microsoft YaHei UI", 8.1F, FontStyle.Bold, GraphicsUnit.Point);
            title.ForeColor = Color.FromArgb(232, 237, 243);
            title.BackColor = Color.Transparent;
            title.Text = titleText;
            title.AutoEllipsis = true;
            card.Controls.Add(title);

            var state = new Label();
            state.AutoSize = false;
            state.Location = new Point(12, 27);
            state.Size = new Size(width - 24, 14);
            state.Font = new Font("Microsoft YaHei UI", 6.9F, FontStyle.Regular, GraphicsUnit.Point);
            state.ForeColor = Color.FromArgb(126, 139, 153);
            state.BackColor = Color.Transparent;
            state.Text = "检测中";
            state.AutoEllipsis = true;
            card.Controls.Add(state);
            presetStates[kind] = state;

            var configure = new FlatButton();
            configure.Text = "一键配置";
            configure.Location = new Point(10, 55);
            configure.Size = new Size((width - 28) / 2, 25);
            configure.Font = new Font("Microsoft YaHei UI", 7.2F, FontStyle.Regular, GraphicsUnit.Point);
            configure.NormalBack = Color.FromArgb(43, 35, 22);
            configure.HoverBack = Color.FromArgb(57, 45, 27);
            configure.PressedBack = Color.FromArgb(33, 27, 17);
            configure.BorderColor = Color.FromArgb(86, 66, 36);
            configure.ForeColor = Color.FromArgb(240, 166, 58);
            configure.BackColor = Color.Transparent;
            configure.Cursor = Cursors.Hand;
            configure.Click += delegate
            {
                RunPreset(kind, state);
            };
            card.Controls.Add(configure);

            var undo = new FlatButton();
            undo.Text = "取消接入";
            undo.Location = new Point(configure.Right + 8, 55);
            undo.Size = new Size((width - 28) / 2, 25);
            undo.Font = new Font("Microsoft YaHei UI", 7.2F, FontStyle.Regular, GraphicsUnit.Point);
            undo.NormalBack = Color.FromArgb(30, 39, 50);
            undo.HoverBack = Color.FromArgb(44, 56, 69);
            undo.PressedBack = Color.FromArgb(23, 30, 38);
            undo.BorderColor = Color.FromArgb(44, 55, 68);
            undo.ForeColor = Color.FromArgb(190, 201, 212);
            undo.BackColor = Color.Transparent;
            undo.Cursor = Cursors.Hand;
            undo.Click += delegate
            {
                UndoPreset(kind, state);
            };
            card.Controls.Add(undo);
        }

        private void RefreshPresetStates()
        {
            foreach (var pair in presetStates)
            {
                var info = AgentPresets.Inspect(pair.Key);
                pair.Value.Text = info.State;
                pair.Value.ForeColor = info.Ready
                    ? Color.FromArgb(78, 211, 154)
                    : Color.FromArgb(240, 166, 58);
            }
        }

        private void RunPreset(AgentPresetKind kind, Label state)
        {
            string name = AgentPresets.DisplayName(kind);
            var info = AgentPresets.Inspect(kind);
            if (!info.Installed)
            {
                copyStatus.ForeColor = Color.FromArgb(240, 166, 58);
                copyStatus.Text = "未检测到 " + name + "，请先安装软件后再试。";
                return;
            }

            copyStatus.ForeColor = Color.FromArgb(136, 148, 162);
            copyStatus.Text = "正在配置 " + name + "…";
            Application.DoEvents();

            var outcome = AgentPresets.Configure(kind,
                ServerEndpoint.ApiBaseUrl, apiKey,
                GetPresetModelName());

            if (outcome.Applied && !AgentPresets.IsBasaltServiceReachable())
            {
                copyStatus.ForeColor = Color.FromArgb(240, 166, 58);
                copyStatus.Text = name + " 配置已写入；Basalt 服务未启动，请先启动服务再测试连接。";
            }
            else
            {
                copyStatus.ForeColor = outcome.Applied
                    ? Color.FromArgb(78, 211, 154)
                    : Color.FromArgb(240, 166, 58);
                copyStatus.Text = outcome.Message;
            }

            if (outcome.Applied)
            {
                state.Text = "已配置";
                state.ForeColor = Color.FromArgb(78, 211, 154);
            }
        }

        private void UndoPreset(AgentPresetKind kind, Label state)
        {
            string name = AgentPresets.DisplayName(kind);
            var info = AgentPresets.Inspect(kind);
            if (!info.HasBasalt)
            {
                copyStatus.ForeColor = Color.FromArgb(240, 166, 58);
                copyStatus.Text = "当前没有可取消的 " + name + " Basalt 配置。";
                return;
            }

            copyStatus.ForeColor = Color.FromArgb(136, 148, 162);
            copyStatus.Text = "正在取消 " + name + " 接入…";
            Application.DoEvents();

            var outcome = AgentPresets.Undo(kind);
            copyStatus.ForeColor = outcome.Applied
                ? Color.FromArgb(78, 211, 154)
                : Color.FromArgb(240, 166, 58);
            copyStatus.Text = outcome.Message;
            RefreshPresetStates();
            if (outcome.Applied)
            {
                state.Text = "未配置";
                state.ForeColor = Color.FromArgb(240, 166, 58);
            }
        }

        private string GetPresetModelName()
        {
            return currentModel;
        }

        private void AddField(Control card, string label, string value, int y, bool canCopy)
        {
            var key = new Label();
            key.AutoSize = false;
            key.Location = new Point(14, y);
            key.Size = new Size(70, 26);
            key.Font = new Font("Microsoft YaHei UI", 7.8F, FontStyle.Bold, GraphicsUnit.Point);
            key.ForeColor = Color.FromArgb(136, 148, 162);
            key.BackColor = Color.Transparent;
            key.Text = label;
            key.TextAlign = ContentAlignment.MiddleLeft;
            card.Controls.Add(key);

            var val = new Label();
            val.AutoSize = false;
            val.Location = new Point(84, y);
            val.Size = new Size(canCopy ? 270 : 330, 26);
            val.Font = new Font("Microsoft YaHei UI", 8.6F, FontStyle.Regular, GraphicsUnit.Point);
            val.ForeColor = Color.FromArgb(232, 237, 243);
            val.BackColor = Color.Transparent;
            val.Text = value;
            val.TextAlign = ContentAlignment.MiddleLeft;
            val.AutoEllipsis = true;
            card.Controls.Add(val);

            if (!canCopy)
            {
                return;
            }

            var copy = new FlatButton();
            copy.Text = "复制";
            copy.Location = new Point(370, y - 1);
            copy.Size = new Size(54, 26);
            copy.Font = new Font("Microsoft YaHei UI", 7.2F, FontStyle.Regular, GraphicsUnit.Point);
            copy.NormalBack = Color.FromArgb(29, 37, 46);
            copy.HoverBack = Color.FromArgb(42, 53, 65);
            copy.PressedBack = Color.FromArgb(23, 30, 38);
            copy.BorderColor = Color.FromArgb(44, 55, 68);
            copy.ForeColor = Color.FromArgb(170, 181, 193);
            copy.BackColor = Color.Transparent;
            copy.Cursor = Cursors.Hand;
            copy.Click += delegate
            {
                try
                {
                    Clipboard.SetText(value ?? "");
                    copyStatus.Text = "已复制：" + label;
                }
                catch
                {
                    copyStatus.Text = "复制失败";
                }
            };
            card.Controls.Add(copy);

            if (y < 160)
            {
                var line = new Panel();
                line.Location = new Point(14, y + 26);
                line.Size = new Size(412, 1);
                line.BackColor = Color.FromArgb(33, 42, 53);
                card.Controls.Add(line);
            }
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

    }

    internal enum FlatIcon
    {
        None,
        Play,
        Stop,
        Sliders,
        Globe,
        Document,
        Folder,
        Check,
        Copy,
        Close
    }

    internal sealed class StatusDot : Control
    {
        private Color dotColor = Color.FromArgb(142, 154, 168);
        private Color shownColor = Color.FromArgb(142, 154, 168);
        private bool colorInitialized;

        public Color DotColor
        {
            get { return dotColor; }
            set
            {
                if (dotColor == value)
                {
                    return;
                }
                dotColor = value;
                if (!colorInitialized)
                {
                    colorInitialized = true;
                    shownColor = value;
                    Invalidate();
                    return;
                }
                Color from = shownColor;
                Color to = value;
                UiMotion.Stop(this, "status-dot");
                UiMotion.Animate(this, "status-dot", 0f, 1f, 320, delegate(float progress)
                {
                    shownColor = UiMotion.Blend(from, to, progress);
                    Invalidate();
                });
            }
        }

        public StatusDot()
        {
            SetStyle(ControlStyles.UserPaint |
                     ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.SupportsTransparentBackColor |
                     ControlStyles.ResizeRedraw, true);
            BackColor = Color.Transparent;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            float cx = Width / 2f;
            float cy = Height / 2f;
            float unit = Math.Min(Width, Height);

            using (var halo = new SolidBrush(Color.FromArgb(Enabled ? 34 : 14, shownColor)))
            {
                e.Graphics.FillEllipse(halo, cx - unit * 0.48f, cy - unit * 0.48f, unit * 0.96f, unit * 0.96f);
            }
            using (var ring = new SolidBrush(Color.FromArgb(Enabled ? 78 : 24, shownColor)))
            {
                e.Graphics.FillEllipse(ring, cx - unit * 0.30f, cy - unit * 0.30f, unit * 0.60f, unit * 0.60f);
            }
            using (var core = new SolidBrush(Enabled ? shownColor : Color.FromArgb(84, 95, 108)))
            {
                e.Graphics.FillEllipse(core, cx - unit * 0.16f, cy - unit * 0.16f, unit * 0.32f, unit * 0.32f);
            }
        }
    }

    internal sealed class StartupProgressBar : Control
    {
        private int value;
        private float displayValue;

        public StartupProgressBar()
        {
            SetStyle(ControlStyles.UserPaint |
                     ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.SupportsTransparentBackColor |
                     ControlStyles.ResizeRedraw, true);
            BackColor = Color.Transparent;
        }

        public int Value
        {
            get { return value; }
            set
            {
                int next = Math.Max(0, Math.Min(100, value));
                if (next == this.value)
                {
                    return;
                }
                this.value = next;
                UiMotion.Animate(this, "startup-progress", displayValue, next, 220,
                    delegate(float progress)
                    {
                        displayValue = progress;
                        Invalidate();
                    });
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            int width = Math.Max(0, Width);
            int height = Math.Max(1, Height);
            using (var track = new SolidBrush(Color.FromArgb(38, 49, 61)))
            {
                e.Graphics.FillRectangle(track, 0, 0, width, height);
            }
            int filled = (int)Math.Round(width * (displayValue / 100.0));
            if (filled <= 0)
            {
                return;
            }
            using (var fill = new LinearGradientBrush(
                new Rectangle(0, 0, Math.Max(1, filled), height),
                Color.FromArgb(240, 166, 58),
                Color.FromArgb(247, 183, 89),
                LinearGradientMode.Horizontal))
            {
                e.Graphics.FillRectangle(fill, 0, 0, filled, height);
            }
        }
    }

    internal sealed class PhaseReadout : Control
    {
        private readonly Font labelFont = new Font("Microsoft YaHei UI", 18.5F,
            FontStyle.Bold, GraphicsUnit.Point);
        private readonly Font valueFont = new Font("Microsoft YaHei UI", 23.5F,
            FontStyle.Bold, GraphicsUnit.Point);
        private string decodeValue = "—";
        private string prefillValue = "—";
        private Color decodeLabelColor = Color.FromArgb(142, 154, 168);
        private Color prefillLabelColor = Color.FromArgb(142, 154, 168);
        private Color decodeValueColor = Color.FromArgb(235, 240, 246);
        private Color prefillValueColor = Color.FromArgb(235, 240, 246);

        public PhaseReadout()
        {
            SetStyle(ControlStyles.UserPaint |
                     ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.SupportsTransparentBackColor |
                     ControlStyles.ResizeRedraw, true);
            BackColor = Color.Transparent;
        }

        public void SetReadout(string decode, string prefill, Color decodeLabel, Color prefillLabel,
            Color decodeColor, Color prefillColor)
        {
            decodeValue = string.IsNullOrEmpty(decode) ? "—" : decode;
            prefillValue = string.IsNullOrEmpty(prefill) ? "—" : prefill;
            decodeLabelColor = decodeLabel;
            prefillLabelColor = prefillLabel;
            decodeValueColor = decodeColor;
            prefillValueColor = prefillColor;
            Invalidate();
        }

        public void SetReadout(string decode, string prefill, Color labelColor,
            Color decodeColor, Color prefillColor)
        {
            SetReadout(decode, prefill, labelColor, labelColor, decodeColor, prefillColor);
        }

        public void ClearValues()
        {
            decodeValue = "—";
            prefillValue = "—";
            decodeValueColor = Color.FromArgb(125, 138, 153);
            prefillValueColor = Color.FromArgb(125, 138, 153);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            int dividerX = (int)Math.Round(Width * 280f / 590f);
            using (var divider = new Pen(Color.FromArgb(35, 45, 56), Math.Max(1f, S(1))))
            {
                e.Graphics.DrawLine(divider, dividerX, S(1), dividerX, Height - S(1));
            }

            DrawGroup(e.Graphics, 0, UiLanguage.T("解码", "DECODE"), decodeValue,
                decodeLabelColor, decodeValueColor);
            DrawGroup(e.Graphics, dividerX + S(16), UiLanguage.T("预填充", "PREFILL"), prefillValue,
                prefillLabelColor, prefillValueColor);
        }

        private void DrawGroup(Graphics graphics, int x, string label, string value,
            Color labelColor, Color valueColor)
        {
            const TextFormatFlags measureFlags = TextFormatFlags.NoPadding |
                TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
            const TextFormatFlags drawFlags = TextFormatFlags.VerticalCenter |
                TextFormatFlags.Left | TextFormatFlags.NoPrefix |
                TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis;

            Size labelSize = TextRenderer.MeasureText(graphics, label, UiScale.FontFor(this, labelFont),
                new Size(10000, Math.Max(1, Height)), measureFlags);
            int labelWidth = Math.Max(1, labelSize.Width + S(2));
            TextRenderer.DrawText(graphics, label, UiScale.FontFor(this, labelFont),
                new Rectangle(x, 0, labelWidth, Height), labelColor, drawFlags);

            int valueX = x + labelWidth + S(10);
            if (valueX >= Width)
            {
                return;
            }
            int available = Width - valueX;
            Font valueFace = UiScale.FontFor(this, valueFont);
            Size needed = TextRenderer.MeasureText(graphics, value, valueFace,
                new Size(10000, Math.Max(1, Height)), measureFlags);
            if (needed.Width > available)
            {
                float fit = Math.Max(0.78f, available / (float)needed.Width);
                using (var compact = new Font(valueFace.FontFamily,
                    valueFace.Size * fit, valueFace.Style, valueFace.Unit))
                {
                    TextRenderer.DrawText(graphics, value, compact,
                        new Rectangle(valueX, 0, available, Height), valueColor, drawFlags);
                }
            }
            else
            {
                TextRenderer.DrawText(graphics, value, valueFace,
                    new Rectangle(valueX, 0, available, Height), valueColor, drawFlags);
            }
        }

        private int S(float value)
        {
            return (int)Math.Round(value * UiScale.For(this));
        }
    }

    internal sealed class MiniToggle : Control
    {
        private bool isChecked;
        private float toggleT;
        private float hoverT;

        public event EventHandler CheckedChanged;

        public bool Checked
        {
            get { return isChecked; }
            set
            {
                if (isChecked == value)
                {
                    return;
                }
                isChecked = value;
                UiMotion.Animate(this, "toggle", toggleT, value ? 1f : 0f, 170,
                    delegate(float progress)
                    {
                        toggleT = progress;
                        Invalidate();
                    });
                if (CheckedChanged != null)
                {
                    CheckedChanged(this, EventArgs.Empty);
                }
            }
        }

        public MiniToggle(string text)
        {
            SetStyle(ControlStyles.UserPaint |
                     ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.SupportsTransparentBackColor |
                     ControlStyles.Selectable |
                     ControlStyles.ResizeRedraw, true);
            BackColor = Color.Transparent;
            Text = text;
            Size = new Size(226, 24);
            TabStop = true;
            Cursor = Cursors.Hand;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                if (CanFocus) Focus();
                Checked = !Checked;
            }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter)
            {
                Checked = !Checked;
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            UiMotion.Animate(this, "toggle-hover", hoverT, 1f, 130, delegate(float value)
            {
                hoverT = value;
                Invalidate();
            });
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            UiMotion.Animate(this, "toggle-hover", hoverT, 0f, 180, delegate(float value)
            {
                hoverT = value;
                Invalidate();
            });
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            int trackW = S(23);
            int trackH = S(13);
            int x = S(1);
            int y = (Height - trackH) / 2;
            Rectangle track = new Rectangle(x, y, trackW, trackH);
            Color trackColor = UiMotion.Blend(Color.FromArgb(24, 32, 41),
                Color.FromArgb(240, 166, 58), toggleT);
            Color idleBorder = UiMotion.Blend(Color.FromArgb(52, 65, 80),
                Color.FromArgb(76, 92, 110), hoverT);
            Color borderColor = UiMotion.Blend(idleBorder,
                Color.FromArgb(246, 181, 84), toggleT);
            using (GraphicsPath path = CardPanel.RoundRect(track, trackH / 2))
            using (var fill = new SolidBrush(trackColor))
            using (var border = new Pen(borderColor, Math.Max(1f, S(1))))
            {
                e.Graphics.FillPath(fill, path);
                e.Graphics.DrawPath(border, path);
            }

            int thumb = trackH - S(4);
            int thumbLeft = track.Left + S(2);
            int thumbRight = track.Right - thumb - S(2);
            int thumbX = (int)Math.Round(thumbLeft + (thumbRight - thumbLeft) * toggleT);
            Color idleKnob = UiMotion.Blend(Color.FromArgb(151, 165, 180),
                Color.FromArgb(191, 203, 216), hoverT);
            Color knobColor = UiMotion.Blend(idleKnob, Color.FromArgb(27, 20, 9), toggleT);
            using (var knob = new SolidBrush(knobColor))
            {
                e.Graphics.FillEllipse(knob, thumbX, y + S(2), thumb, thumb);
            }

            Color idleText = UiMotion.Blend(Color.FromArgb(126, 139, 154),
                Color.FromArgb(151, 164, 179), hoverT);
            Color textColor = UiMotion.Blend(idleText, Color.FromArgb(216, 190, 151), toggleT);
            using (var font = UiScale.CreateFont("Microsoft YaHei UI", 7.5F, FontStyle.Regular, UiScale.For(this)))
            {
                TextRenderer.DrawText(e.Graphics, Text, font,
                    new Rectangle(track.Right + S(9), 0, Width - track.Right - S(9), Height),
                    textColor,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                    TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }
        }

        private int S(float value)
        {
            return (int)Math.Round(value * UiScale.For(this));
        }
    }

    internal sealed class MetricTile : Control
    {
        private readonly string caption;
        private readonly Font captionFont;
        private readonly Font valueFont;
        private readonly List<double> history = new List<double>();
        private string value = "—";
        private double ratio;
        private float shownRatio;
        private bool ratioInitialized;
        private const int MaxHistory = 40;

        public bool ShowRatio = true;
        public bool ShowSparkline;
        public double SparkMax = 100;

        public void PushHistory(double sample)
        {
            if (double.IsNaN(sample) || double.IsInfinity(sample))
            {
                return;
            }
            history.Add(Math.Max(0, sample));
            if (history.Count > MaxHistory)
            {
                history.RemoveAt(0);
            }
            Invalidate();
        }

        public void ClearHistory()
        {
            if (history.Count == 0)
            {
                return;
            }
            history.Clear();
            Invalidate();
        }

        public string Value
        {
            get { return value; }
            set
            {
                string next = value ?? "—";
                if (this.value != next)
                {
                    this.value = next;
                    Invalidate();
                }
            }
        }

        public double Ratio
        {
            get { return ratio; }
            set
            {
                double next = value;
                if (next < 0) next = 0;
                if (next > 1) next = 1;
                if (Math.Abs(ratio - next) > 0.0005)
                {
                    ratio = next;
                    // The first real sample fills the bar in one frame. The
                    // initial "—" state must not make every card animate from
                    // zero on every launch.
                    if (!ratioInitialized && next > 0.0001)
                    {
                        ratioInitialized = true;
                        shownRatio = (float)next;
                        Invalidate();
                        return;
                    }
                    if (!ratioInitialized)
                    {
                        shownRatio = 0f;
                        Invalidate();
                        return;
                    }
                    UiMotion.Animate(this, "metric-ratio", shownRatio, (float)next, 260,
                        delegate(float progress)
                        {
                            shownRatio = progress;
                            Invalidate();
                        });
                }
            }
        }

        public MetricTile(string label, string caption)
        {
            this.caption = caption;
            SetStyle(ControlStyles.UserPaint |
                     ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.SupportsTransparentBackColor |
                     ControlStyles.ResizeRedraw, true);
            BackColor = Color.Transparent;
            Size = new Size(196, 52);
            captionFont = new Font("Microsoft YaHei UI", 7.1F, FontStyle.Regular, GraphicsUnit.Point);
            valueFont = new Font("Microsoft YaHei UI", 9.8F, FontStyle.Bold, GraphicsUnit.Point);
            Text = label;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            Rectangle rect = new Rectangle(0, 0, Width - 1, Height - 1);
            int radius = S(10);
            using (GraphicsPath path = CardPanel.RoundRect(rect, radius))
            using (var fill = new LinearGradientBrush(rect,
                       Color.FromArgb(27, 35, 45), Color.FromArgb(20, 27, 35), 90f))
            using (var border = new Pen(Color.FromArgb(39, 51, 64), Math.Max(1f, UiScale.For(this) * 0.7f)))
            {
                e.Graphics.FillPath(fill, path);
                e.Graphics.DrawPath(border, path);
            }

            using (var accent = new SolidBrush(Color.FromArgb(31, 240, 166, 58)))
            {
                e.Graphics.FillRectangle(accent, 0, S(10), Math.Max(1, S(2)), Height - S(20));
            }

            int pad = S(11);
            TextRenderer.DrawText(e.Graphics, Text, UiScale.FontFor(this, captionFont),
                new Rectangle(pad, S(6), Width - pad * 2, S(14)),
                Color.FromArgb(132, 145, 159),
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            Font face = UiScale.FontFor(this, valueFont);
            Rectangle valueRect = new Rectangle(pad, S(21), Width - pad * 2, S(22));
            const TextFormatFlags valueFlags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                                               TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
            Size needed = TextRenderer.MeasureText(value, face, new Size(10000, Math.Max(1, valueRect.Height)),
                TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            if (needed.Width > valueRect.Width)
            {
                // A longer figure (used / total · percent) shrinks a little instead of losing its tail.
                float fit = Math.Max(0.75f, valueRect.Width / (float)needed.Width);
                using (var compact = new Font(face.FontFamily, face.Size * fit, face.Style, face.Unit))
                {
                    TextRenderer.DrawText(e.Graphics, value, compact, valueRect,
                        Color.FromArgb(235, 240, 246), valueFlags);
                }
            }
            else
            {
                TextRenderer.DrawText(e.Graphics, value, face, valueRect,
                    Color.FromArgb(235, 240, 246), valueFlags);
            }

            if (ShowSparkline)
            {
                DrawSparkline(e.Graphics, pad);
            }
            else if (ShowRatio)
            {
                int barX = pad;
                int barY = Height - S(7);
                int barW = Width - pad * 2;
                int barH = Math.Max(1, S(2));
                using (var track = new SolidBrush(Color.FromArgb(31, 40, 50)))
                {
                    e.Graphics.FillRectangle(track, barX, barY, barW, barH);
                }
                if (shownRatio > 0.005)
                {
                    using (var fill = new SolidBrush(Color.FromArgb(210, 240, 166, 58)))
                    {
                        e.Graphics.FillRectangle(fill, barX, barY,
                            Math.Max(1, (int)Math.Round(barW * shownRatio)), barH);
                    }
                }
            }
        }

        private void DrawSparkline(Graphics g, int pad)
        {
            int left = pad;
            int right = Math.Max(left + 1, Width - pad);
            int bottom = Height - S(8);
            int top = bottom - S(17);
            if (right <= left || bottom <= top)
            {
                return;
            }

            using (var grid = new Pen(Color.FromArgb(26, 255, 255, 255), 1f))
            {
                g.DrawLine(grid, left, top + (bottom - top) / 2f, right, top + (bottom - top) / 2f);
            }
            if (history.Count < 2)
            {
                return;
            }

            float step = history.Count > 1
                ? (right - left) / (float)(history.Count - 1)
                : 0;
            var points = new PointF[history.Count];
            double max = SparkMax > 0 ? SparkMax : 100;
            for (int i = 0; i < history.Count; i++)
            {
                double normalized = Math.Max(0, Math.Min(1, history[i] / max));
                points[i] = new PointF(
                    left + i * step,
                    bottom - (float)(normalized * (bottom - top)));
            }

            using (var line = new GraphicsPath())
            {
                line.AddLines(points);
                using (var area = (GraphicsPath)line.Clone())
                {
                    area.AddLine(right, bottom, left, bottom);
                    area.CloseFigure();
                    using (var fill = new LinearGradientBrush(
                        new Rectangle(left, top, right - left, bottom - top),
                        Color.FromArgb(74, 240, 166, 58),
                        Color.FromArgb(2, 240, 166, 58),
                        90f))
                    {
                        g.FillPath(fill, area);
                    }
                }
                using (var pen = new Pen(Color.FromArgb(226, 246, 183, 89),
                           Math.Max(1f, UiScale.For(this) * 0.85f)))
                {
                    g.DrawPath(pen, line);
                }
                float dotRadius = Math.Max(1.5f, UiScale.For(this) * 1.2f);
                using (var dot = new SolidBrush(Color.FromArgb(246, 183, 89)))
                {
                    PointF last = points[points.Length - 1];
                    g.FillEllipse(dot, last.X - dotRadius, last.Y - dotRadius,
                        dotRadius * 2, dotRadius * 2);
                }
            }
        }

        private int S(int value)
        {
            return (int)Math.Round(value * UiScale.For(this));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                captionFont.Dispose();
                valueFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class ContextChip : Control
    {
        private bool pressed;
        private float hoverT;
        private float pressT;
        private readonly Font captionFont;
        private readonly Font valueFont;

        public ContextChip()
        {
            SetStyle(ControlStyles.UserPaint |
                     ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.SupportsTransparentBackColor |
                     ControlStyles.ResizeRedraw, true);
            BackColor = Color.Transparent;
            captionFont = new Font("Microsoft YaHei UI", 7.1F, FontStyle.Regular, GraphicsUnit.Point);
            valueFont = new Font("Microsoft YaHei UI", 11.2F, FontStyle.Bold, GraphicsUnit.Point);
            Cursor = Cursors.Hand;
        }

        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            UiMotion.Animate(this, "context-hover", hoverT, 1f, 150, delegate(float value)
            {
                hoverT = value;
                Invalidate();
            });
            base.OnMouseEnter(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            pressed = false;
            UiMotion.Animate(this, "context-hover", hoverT, 0f, 190, delegate(float value)
            {
                hoverT = value;
                Invalidate();
            });
            UiMotion.Animate(this, "context-press", pressT, 0f, 110, delegate(float value)
            {
                pressT = value;
                Invalidate();
            });
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                pressed = true;
                UiMotion.Animate(this, "context-press", pressT, 1f, 80, delegate(float value)
                {
                    pressT = value;
                    Invalidate();
                });
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                pressed = false;
                UiMotion.Animate(this, "context-press", pressT, 0f, 130, delegate(float value)
                {
                    pressT = value;
                    Invalidate();
                });
            }
            base.OnMouseUp(e);
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            if (!Capture && (pressed || pressT > 0.01f))
            {
                pressed = false;
                UiMotion.Animate(this, "context-press", pressT, 0f, 130, delegate(float value)
                {
                    pressT = value;
                    Invalidate();
                });
            }
            base.OnMouseCaptureChanged(e);
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            if (!Enabled)
            {
                UiMotion.Stop(this, "context-hover");
                UiMotion.Stop(this, "context-press");
                hoverT = 0f;
                pressT = 0f;
                pressed = false;
            }
            Invalidate();
            base.OnEnabledChanged(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            Rectangle rect = new Rectangle(0, 0, Width - 1, Height - 1);
            int radius = S(12);
            Color borderColor;
            if (!Enabled)
            {
                borderColor = Color.FromArgb(48, 57, 68);
            }
            else
            {
                borderColor = UiMotion.Blend(Color.FromArgb(82, 63, 38),
                    Color.FromArgb(126, 91, 45), hoverT);
                if (pressT > 0f)
                {
                    borderColor = UiMotion.Blend(borderColor,
                        Color.FromArgb(121, 86, 42), pressT);
                }
            }
            Color fillTop = UiMotion.Blend(Color.FromArgb(27, 35, 45),
                Color.FromArgb(32, 41, 52), hoverT);
            Color fillBottom = UiMotion.Blend(Color.FromArgb(15, 21, 28),
                Color.FromArgb(13, 19, 26), hoverT);
            if (pressT > 0f)
            {
                fillTop = UiMotion.Blend(fillTop, Color.FromArgb(19, 26, 34), pressT);
                fillBottom = UiMotion.Blend(fillBottom, Color.FromArgb(12, 17, 23), pressT);
            }
            using (GraphicsPath path = CardPanel.RoundRect(rect, radius))
            using (var fill = new LinearGradientBrush(rect, fillTop, fillBottom, 90f))
            using (var border = new Pen(borderColor, Math.Max(1f, S(1))))
            {
                e.Graphics.FillPath(fill, path);
                e.Graphics.DrawPath(border, path);
            }

            using (var edge = new SolidBrush(Color.FromArgb(
                       Enabled ? (int)Math.Round(190 + 34 * hoverT) : 60,
                       240, 166, 58)))
            {
                e.Graphics.FillRectangle(edge, 0, S(12), Math.Max(1, S(2)), Height - S(24));
            }

            int pad = S(15);
            TextRenderer.DrawText(e.Graphics, UiLanguage.T("上下文", "CONTEXT"), UiScale.FontFor(this, captionFont),
                new Rectangle(pad, S(6), Width - pad * 2, S(14)),
                Color.FromArgb(139, 151, 164),
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            TextRenderer.DrawText(e.Graphics, Text, UiScale.FontFor(this, valueFont),
                new Rectangle(pad, S(21), Width - S(48), S(20)),
                Enabled ? Color.FromArgb(242, 176, 78) : Color.FromArgb(105, 113, 124),
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);

            int cx = Width - S(22);
            int cy = Height / 2 + S(3);
            Color arrowColor = !Enabled
                ? Color.FromArgb(88, 98, 111)
                : UiMotion.Blend(Color.FromArgb(174, 137, 84),
                    Color.FromArgb(246, 184, 92), hoverT);
            using (var arrow = new Pen(arrowColor, Math.Max(1f, S(1.4f))))
            {
                e.Graphics.DrawLine(arrow, cx - S(4), cy - S(3), cx, cy + S(1));
                e.Graphics.DrawLine(arrow, cx, cy + S(1), cx + S(4), cy - S(3));
            }
        }

        private int S(float value)
        {
            return (int)Math.Round(value * UiScale.For(this));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                captionFont.Dispose();
                valueFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class BasaltReleaseInfo
    {
        public string Tag;
        public string Url;
        public string Name;
        public DateTime? PublishedAt;

        /// <summary>The upstream release page doubles as the changelog.</summary>
        public string NotesUrl
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(Url))
                {
                    return Url;
                }
                if (string.IsNullOrWhiteSpace(Tag))
                {
                    return BasaltUpdateChecker.RepositoryUrl + "/releases";
                }
                return BasaltUpdateChecker.RepositoryUrl + "/releases/tag/" +
                    Uri.EscapeDataString(Tag);
            }
        }
    }

    internal sealed class BasaltReleaseAsset
    {
        public string FileName;
        public string Url;
        public string Sha256;
    }

    internal static class BasaltUpdateChecker
    {
        /// <summary>
        /// This console is pinned to the Ada (sm_89) fork. Pointing the update
        /// and online-install paths at the upstream Blackwell repository would
        /// replace the sm_89 kernels and leave an Ada card unable to load the
        /// engine at all, so every download goes through Basalt-Ada instead.
        /// </summary>
        public const string RepositoryUrl = "https://github.com/KurrynDev13/Basalt-Ada";
        public const string UpstreamRepositoryUrl = "https://github.com/jesdga95/basalt";
        private const string RepositoryApi = "https://api.github.com/repos/KurrynDev13/Basalt-Ada";
        private const string LatestReleaseApi = RepositoryApi + "/releases/latest";
        private static bool tlsReady;

        /// <summary>
        /// True for a release tag that belongs to the Ada fork
        /// (v0.7.2-ada.6). An upstream tag has no -ada suffix and would ship
        /// Blackwell kernels.
        /// </summary>
        public static bool IsAdaTag(string tag)
        {
            return !string.IsNullOrWhiteSpace(tag) &&
                tag.IndexOf("-ada", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static string ReadLocalVersion(string root)
        {
            // The Ada build prints only "v0.7.2" from --version, so the build
            // number of the last install is remembered beside the runtime.
            try
            {
                string marker = Path.Combine(root ?? "", ".basalt-build");
                if (File.Exists(marker))
                {
                    string text = File.ReadAllText(marker).Trim();
                    int end = text.IndexOfAny(new[] { '\r', '\n' });
                    if (end >= 0) text = text.Substring(0, end);
                    if (!string.IsNullOrWhiteSpace(text)) return NormalizeTag(text.Trim());
                }
            }
            catch
            {
            }
            string exe = Path.Combine(root, "bin", "basalt.exe");
            return File.Exists(exe) ? ReadVersionFromExe(exe, root, RuntimeEnvironment.Python(root)) : null;
        }

        internal static void WriteBuildMarker(string root, string tag)
        {
            if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(tag)) return;
            try
            {
                File.WriteAllText(Path.Combine(root, ".basalt-build"), tag + Environment.NewLine,
                    new UTF8Encoding(false));
            }
            catch
            {
            }
        }

        public static string ReadVersionFromExe(string exe, string workingDirectory, string python, bool verifyPackage = false)
        {
            try
            {
                if (!File.Exists(exe))
                {
                    return null;
                }

                var psi = new ProcessStartInfo(exe, "--version");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.WorkingDirectory = workingDirectory;
                RuntimeEnvironment.SetLibraryPath(psi, python);

                using (Process process = EngineCapabilities.StartProbe(psi))
                {
                    if (process == null)
                    {
                        return null;
                    }
                    var output = process.StandardOutput.ReadToEndAsync();
                    var error = process.StandardError.ReadToEndAsync();
                    if (!process.WaitForExit(15000))
                    {
                        try
                        {
                            process.Kill();
                        }
                        catch
                        {
                        }
                        return null;
                    }

                    if (process.ExitCode != 0)
                    {
                        if (verifyPackage)
                        {
                            string loader = EngineCapabilities.LoaderError(process.ExitCode);
                            if (loader != null) throw new EngineLoadException(loader);
                            throw new InvalidOperationException("引擎启动失败，退出码 " + process.ExitCode);
                        }
                        return null;
                    }
                    Match match = Regex.Match(output.Result + "\n" + error.Result, @"v?\d+\.\d+(?:\.\d+)?");
                    return match.Success ? NormalizeTag(match.Value) : null;
                }
            }
            catch
            {
                if (verifyPackage) throw;
                return null;
            }
        }

        public static BasaltReleaseInfo FetchLatestRelease(CancellationToken cancel = default(CancellationToken))
        {
            ConfigureTls();
            Exception firstError = null;
            try
            {
                // 优先走公开的 Release Atom，避免 api.github.com 的匿名限流。
                return FetchFromReleasesAtom(cancel);
            }
            catch (Exception ex)
            {
                cancel.ThrowIfCancellationRequested();
                firstError = ex;
            }

            try
            {
                return FetchFromApi(cancel);
            }
            catch (Exception ex)
            {
                cancel.ThrowIfCancellationRequested();
                firstError = firstError ?? ex;
            }

            try
            {
                return FetchFromRedirect(cancel);
            }
            catch (Exception ex)
            {
                cancel.ThrowIfCancellationRequested();
                throw new InvalidOperationException("无法读取 GitHub 版本信息", firstError ?? ex);
            }
        }

        public static int CompareVersions(string left, string right)
        {
            Version a;
            Version b;
            if (TryParseVersion(left, out a) && TryParseVersion(right, out b))
            {
                int baseCompare = a.CompareTo(b);
                if (baseCompare != 0)
                {
                    return baseCompare;
                }
                // Same upstream base. The Ada fork adds its own build
                // counter (-ada.6); a side without one is the plain engine
                // version, which cannot be ordered against it, so both count
                // as the same build instead of flagging a phantom update.
                int leftBuild = AdaBuildNumber(left);
                int rightBuild = AdaBuildNumber(right);
                if (leftBuild < 0 || rightBuild < 0)
                {
                    return 0;
                }
                return leftBuild.CompareTo(rightBuild);
            }
            return string.Compare(left ?? "", right ?? "", StringComparison.OrdinalIgnoreCase);
        }

        private static int AdaBuildNumber(string tag)
        {
            return AdaBuildNumberOf(tag);
        }

        /// <summary>
        /// True when clicking the version button should start downloading the
        /// offered release. A locally unpacked engine without a .basalt-build
        /// marker prints only "v0.7.2", which compares equal to any
        /// v0.7.2-ada.N; the "install Ada build" offer state therefore has to
        /// trigger the update as well, otherwise the button re-checks forever
        /// and never downloads.
        /// </summary>
        public static bool UpdateActionable(string latestTag, string localVersion,
            bool offerAvailable)
        {
            if (string.IsNullOrWhiteSpace(latestTag))
            {
                return false;
            }
            if (string.IsNullOrWhiteSpace(localVersion))
            {
                return true;
            }
            if (CompareVersions(latestTag, localVersion) > 0)
            {
                return true;
            }
            return offerAvailable && IsAdaTag(latestTag) &&
                AdaBuildNumberOf(localVersion) < 0;
        }

        /// <summary>
        /// True when the newest release is an Ada build but the local engine
        /// carries no -ada.N build number and is not behind it. That is the
        /// signature of a hand-unpacked install: the engine prints only
        /// "v0.7.2", so the console cannot know which -ada.N is on disk and
        /// should offer to remember it instead of silently reinstalling.
        /// </summary>
        public static bool MissingBuildMarkerOffer(string latestTag, string localVersion)
        {
            return !string.IsNullOrWhiteSpace(latestTag) &&
                !string.IsNullOrWhiteSpace(localVersion) &&
                IsAdaTag(latestTag) &&
                AdaBuildNumberOf(localVersion) < 0 &&
                CompareVersions(latestTag, localVersion) <= 0;
        }

        /// <summary>
        /// The -ada.N build counter of a tag, or -1 when the tag carries none
        /// (an upstream tag, or a local engine that prints only "v0.7.2").
        /// </summary>
        public static int AdaBuildNumberOf(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag))
            {
                return -1;
            }
            Match match = Regex.Match(tag, @"-ada\.?(\d+)", RegexOptions.IgnoreCase);
            int value;
            return match.Success &&
                int.TryParse(match.Groups[1].Value, NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out value)
                ? value
                : -1;
        }

        public static BasaltReleaseAsset FetchWindowsAsset(string tag)
        {
            ConfigureTls();
            string normalizedTag = NormalizeTag(tag);
            string page = FetchText(RepositoryUrl + "/releases/expanded_assets/" +
                Uri.EscapeDataString(normalizedTag));
            string fileName = "basalt-" + normalizedTag + "-windows-x64.zip";
            int nameIndex = page.IndexOf(fileName, StringComparison.OrdinalIgnoreCase);
            if (nameIndex < 0)
            {
                throw new InvalidOperationException("官方 Release 中没有 Windows x64 更新包");
            }

            int end = page.IndexOf("</li>", nameIndex, StringComparison.OrdinalIgnoreCase);
            if (end < 0) throw new InvalidDataException("无法识别官方附件信息。");
            string tail = page.Substring(nameIndex, end - nameIndex);
            Match hash = Regex.Match(tail, "sha256\\s*:\\s*([0-9a-fA-F]{64})");
            if (!hash.Success)
            {
                throw new InvalidOperationException("官方 Release 没有提供更新包校验值");
            }

            return new BasaltReleaseAsset
            {
                FileName = fileName,
                Url = RepositoryUrl + "/releases/download/" +
                    Uri.EscapeDataString(normalizedTag) + "/" +
                    Uri.EscapeDataString(fileName),
                Sha256 = hash.Groups[1].Value.ToLowerInvariant()
            };
        }

        public static DateTime? FetchRepositoryPushedAt()
        {
            ConfigureTls();
            Exception firstError = null;
            try
            {
                // 公开 commits Atom 不占 GitHub API 匿名额度。
                return FetchRepositoryPushedAtFromAtom();
            }
            catch (Exception ex)
            {
                firstError = ex;
            }

            try
            {
                return FetchRepositoryPushedAtFromApi();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("无法读取 GitHub main 最近提交时间", firstError ?? ex);
            }
        }

        private static DateTime? FetchRepositoryPushedAtFromApi()
        {
            var request = (HttpWebRequest)WebRequest.Create(RepositoryApi);
            request.UserAgent = "Basalt-Control-Panel/3.0";
            request.Accept = "application/vnd.github+json";
            request.Timeout = 20000;
            request.ReadWriteTimeout = 30000;

            using (var response = (HttpWebResponse)request.GetResponse())
            using (var stream = response.GetResponseStream())
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            {
                string json = reader.ReadToEnd();
                var data = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
                if (data == null || !data.ContainsKey("pushed_at"))
                {
                    throw new InvalidOperationException("GitHub 未返回仓库更新时间");
                }
                DateTimeOffset pushed;
                if (!DateTimeOffset.TryParse(Convert.ToString(data["pushed_at"]), out pushed))
                {
                    throw new InvalidOperationException("GitHub 仓库更新时间格式异常");
                }
                return pushed.UtcDateTime;
            }
        }

        private static BasaltReleaseInfo FetchFromReleasesAtom(CancellationToken cancel)
        {
            string xml = FetchText(RepositoryUrl + "/releases.atom", cancel);
            string entry = FirstAtomEntry(xml);
            Match link = Regex.Match(entry, "<link[^>]*href=\"([^\"]+)\"", RegexOptions.IgnoreCase);
            if (!link.Success)
            {
                throw new InvalidOperationException("GitHub Release Atom 未返回链接");
            }

            string url = link.Groups[1].Value.Replace("&amp;", "&");
            Match tagMatch = Regex.Match(url, @"/releases/tag/([^/?#]+)");
            if (!tagMatch.Success)
            {
                throw new InvalidOperationException("GitHub Release Atom 未返回标签");
            }

            string tag = NormalizeTag(Uri.UnescapeDataString(tagMatch.Groups[1].Value));
            DateTime? publishedAt = ParseAtomUpdated(entry);
            return new BasaltReleaseInfo
            {
                Tag = tag,
                Url = url,
                Name = tag,
                PublishedAt = publishedAt
            };
        }

        private static DateTime? FetchRepositoryPushedAtFromAtom()
        {
            string xml = FetchText(RepositoryUrl + "/commits/main.atom");
            string entry = FirstAtomEntry(xml);
            DateTime? updated = ParseAtomUpdated(entry);
            if (!updated.HasValue)
            {
                throw new InvalidOperationException("GitHub commits Atom 未返回提交时间");
            }
            return updated.Value;
        }

        private static string FirstAtomEntry(string xml)
        {
            if (string.IsNullOrWhiteSpace(xml))
            {
                throw new InvalidOperationException("GitHub 返回为空");
            }

            int start = xml.IndexOf("<entry>", StringComparison.OrdinalIgnoreCase);
            int end = start < 0
                ? -1
                : xml.IndexOf("</entry>", start, StringComparison.OrdinalIgnoreCase);
            if (start < 0 || end <= start)
            {
                throw new InvalidOperationException("GitHub Atom 中没有发布记录");
            }
            return xml.Substring(start, end - start + "</entry>".Length);
        }

        private static DateTime? ParseAtomUpdated(string entry)
        {
            Match updated = Regex.Match(entry, "<updated>([^<]+)</updated>", RegexOptions.IgnoreCase);
            DateTimeOffset value;
            if (!updated.Success ||
                !DateTimeOffset.TryParse(updated.Groups[1].Value, out value))
            {
                return null;
            }
            return value.UtcDateTime;
        }

        private static string FetchText(string url, CancellationToken cancel = default(CancellationToken))
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.UserAgent = "Basalt-Control-Panel/3.0";
            request.Accept = "application/atom+xml,text/html,*/*";
            request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            request.Timeout = 20000;
            request.ReadWriteTimeout = 30000;

            cancel.ThrowIfCancellationRequested();
            using (cancel.Register(request.Abort))
            using (var response = (HttpWebResponse)request.GetResponse())
            using (var stream = response.GetResponseStream())
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            {
                return reader.ReadToEnd();
            }
        }

        private static BasaltReleaseInfo FetchFromApi(CancellationToken cancel)
        {
            var request = (HttpWebRequest)WebRequest.Create(LatestReleaseApi);
            request.UserAgent = "Basalt-Control-Panel/3.0";
            request.Accept = "application/vnd.github+json";
            request.Timeout = 20000;
            request.ReadWriteTimeout = 30000;

            cancel.ThrowIfCancellationRequested();
            using (cancel.Register(request.Abort))
            using (var response = (HttpWebResponse)request.GetResponse())
            using (var stream = response.GetResponseStream())
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            {
                string json = reader.ReadToEnd();
                var serializer = new JavaScriptSerializer();
                var data = serializer.Deserialize<Dictionary<string, object>>(json);
                if (data == null)
                {
                    throw new InvalidOperationException("GitHub 返回为空");
                }

                string tag = Convert.ToString(data.ContainsKey("tag_name") ? data["tag_name"] : null);
                string url = Convert.ToString(data.ContainsKey("html_url") ? data["html_url"] : null);
                string name = Convert.ToString(data.ContainsKey("name") ? data["name"] : null);
                string published = Convert.ToString(data.ContainsKey("published_at") ? data["published_at"] : null);
                DateTimeOffset publishedAt;
                DateTime? publishedValue = DateTimeOffset.TryParse(published, out publishedAt)
                    ? publishedAt.UtcDateTime
                    : (DateTime?)null;
                if (string.IsNullOrWhiteSpace(tag))
                {
                    throw new InvalidOperationException("GitHub 未返回版本号");
                }
                tag = NormalizeTag(tag);
                if (string.IsNullOrWhiteSpace(url))
                {
                    url = RepositoryUrl + "/releases/tag/" + Uri.EscapeDataString(tag);
                }
                return new BasaltReleaseInfo
                {
                    Tag = tag,
                    Url = url,
                    Name = name,
                    PublishedAt = publishedValue
                };
            }
        }

        private static BasaltReleaseInfo FetchFromRedirect(CancellationToken cancel)
        {
            var request = (HttpWebRequest)WebRequest.Create(RepositoryUrl + "/releases/latest");
            request.UserAgent = "Basalt-Control-Panel/3.0";
            request.AllowAutoRedirect = true;
            request.Timeout = 20000;
            request.ReadWriteTimeout = 30000;

            cancel.ThrowIfCancellationRequested();
            using (cancel.Register(request.Abort))
            using (var response = (HttpWebResponse)request.GetResponse())
            {
                string finalUrl = response.ResponseUri == null ? "" : response.ResponseUri.AbsoluteUri;
                Match match = Regex.Match(finalUrl, @"/releases/tag/([^/?#]+)");
                if (!match.Success)
                {
                    throw new InvalidOperationException("GitHub 未返回发布标签");
                }
                string tag = NormalizeTag(Uri.UnescapeDataString(match.Groups[1].Value));
                return new BasaltReleaseInfo
                {
                    Tag = tag,
                    Url = RepositoryUrl + "/releases/tag/" + Uri.EscapeDataString(tag),
                    Name = tag
                };
            }
        }

        private static void ConfigureTls()
        {
            if (tlsReady)
            {
                return;
            }
            try
            {
                ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
            }
            catch
            {
            }
            tlsReady = true;
        }

        private static string NormalizeTag(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag))
            {
                return tag;
            }
            tag = tag.Trim();
            if (tag.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            {
                return tag;
            }
            return "v" + tag;
        }

        private static bool TryParseVersion(string text, out Version version)
        {
            version = null;
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }
            Match match = Regex.Match(text, @"\d+(?:\.\d+){0,3}");
            if (!match.Success)
            {
                return false;
            }

            string numeric = match.Value;
            int dots = 0;
            foreach (char c in numeric)
            {
                if (c == '.')
                {
                    dots++;
                }
            }
            while (dots < 2)
            {
                numeric += ".0";
                dots++;
            }
            return Version.TryParse(numeric, out version);
        }

        /// <summary>
        /// Maps an update-check / online-install exception to the one Chinese
        /// sentence the footer shows. Lives here (not in ControlForm) so the
        /// runtime checks can assert every branch without a form instance.
        /// </summary>
        internal static string DescribeUpdateError(Exception exception)
        {
            Exception current = exception;
            // The deepest non-null exception in the chain. After the loop the
            // walker has advanced past the last exception (current is null),
            // so the firewall classification below reads this remembered
            // value instead of the null loop variable.
            Exception last = null;
            while (current != null)
            {
                last = current;
                if (current is TimeoutException)
                {
                    return "连接 GitHub 超时，请检查网络或加速器";
                }
                var web = current as WebException;
                if (web != null)
                {
                    var response = web.Response as HttpWebResponse;
                    if (response != null && response.StatusCode == HttpStatusCode.Forbidden)
                    {
                        return "GitHub API 请求受限（403，匿名限流）";
                    }
                    if (web.Status == WebExceptionStatus.Timeout)
                    {
                        return "连接 GitHub 超时";
                    }
                    if (web.Status == WebExceptionStatus.NameResolutionFailure ||
                        web.Status == WebExceptionStatus.ConnectFailure ||
                        web.Status == WebExceptionStatus.ProxyNameResolutionFailure)
                    {
                        return "网络不可达";
                    }
                    return "无法连接 GitHub";
                }
                current = current.InnerException;
            }
            // A firewall drop (HOTSPOT default Deny, or a NetLimiter rule that
            // matched the wrong executable) surfaces as a generic socket
            // failure, not a WebException. Keep the generic wording for
            // anything we cannot classify, but make the firewall the first
            // thing named: the user-facing "临时放行" flow silently resolved
            // the wrong exe (basalt -> a Temp test dir, basalt*.exe -> the
            // workspace copy), so the grant never covered the process that
            // actually reaches GitHub.
            if (last is SocketException ||
                last is System.ComponentModel.Win32Exception ||
                last is ObjectDisposedException ||
                last is InvalidOperationException)
            {
                return "网络不可达（防火墙可能拦截了本程序，请放行 Basalt控制台.exe）";
            }
            return "无法读取 GitHub 更新信息";
        }
    }

    internal sealed class BasaltPreparedUpdate
    {
        public string Tag;
        public string RuntimeSelection;
        private string runtimeRoot;
        private string ownedRuntime;

        // Only register a newly allocated, unique directory. Never infer ownership
        // from the active selector, the downloaded package or an existing venv.
        internal void TrackRuntime(string root, string directory)
        {
            runtimeRoot = Path.GetFullPath(root);
            string full = Path.GetFullPath(directory);
            if (!string.Equals(Path.GetDirectoryName(full), RuntimeEnvironment.RuntimeRoot(runtimeRoot),
                    StringComparison.OrdinalIgnoreCase) ||
                !Regex.IsMatch(Path.GetFileName(full), @"^v1-[0-9a-f]{16}-[0-9a-f]{32}$") ||
                Directory.Exists(full))
                throw new IOException("更新环境必须使用新的独立目录。");
            ownedRuntime = full;
        }

        internal void CommitRuntime()
        {
            ownedRuntime = null;
        }

        internal void ReleaseRuntime()
        {
            if (ownedRuntime == null) return;
            try
            {
                string selector = Path.Combine(runtimeRoot, RuntimeEnvironment.Selector);
                if (File.Exists(selector) && string.Equals(File.ReadAllText(selector).Trim(),
                    Path.GetFileName(ownedRuntime), StringComparison.OrdinalIgnoreCase)) return;
                RemoveTemporaryDirectory(ownedRuntime);
                ownedRuntime = null;
            }
            catch (Exception ex)
            {
                DiagnosticsLog.Warn(DiagnosticsArea.Environment, "清理更新环境", "保留未使用的目录",
                    ownedRuntime, ex.Message);
            }
        }
        public string StagingDirectory;
        public string PackageDirectory;
        public string ZipPath;
        public string Sha256;

        private static void RemoveTemporaryDirectory(string path)
        {
            // Windows can briefly retain a file handle after the version check exits.
            for (int attempt = 0; Directory.Exists(path); attempt++)
            {
                try { Directory.Delete(path, true); return; }
                catch (IOException) { if (attempt >= 5) throw; }
                catch (UnauthorizedAccessException) { if (attempt >= 5) throw; }
                Thread.Sleep(100 << attempt);
            }
        }

        public void Cleanup()
        {
            ReleaseRuntime();
            if (string.IsNullOrWhiteSpace(StagingDirectory)) return;
            try { RemoveTemporaryDirectory(StagingDirectory); }
            catch (Exception ex)
            {
                DiagnosticsLog.Warn(DiagnosticsArea.Environment, "清理更新环境", "未能删除临时更新包",
                    StagingDirectory, ex.Message);
            }
        }
    }

    internal static class BasaltUpdater
    {
        private static readonly string[] PackageDirectories =
        {
            "bin", "serve", "data", "docs", "tools"
        };

        // v0.10.0 replaced requirements.txt with pyproject.toml + uv.lock, so
        // both layouts are copied when present; Install skips whatever the
        // package does not carry.
        private static readonly string[] PackageFiles =
        {
            "README.md", "requirements.txt", "pyproject.toml", "uv.lock",
            "LICENSE", "THIRD_PARTY_LICENSES"
        };

        public static BasaltPreparedUpdate Prepare(
            string tag,
            Action<int, long, long> progress, string target,
            Action<SetupProgressUpdate> dependencyProgress)
        {
            return Prepare(tag, progress, target, dependencyProgress,
                CancellationToken.None, null);
        }

        public static BasaltPreparedUpdate Prepare(
            string tag,
            Action<int, long, long> progress, string target,
            Action<SetupProgressUpdate> dependencyProgress,
            CancellationToken cancel)
        {
            return Prepare(tag, progress, target, dependencyProgress, cancel, null);
        }

        public static BasaltPreparedUpdate Prepare(
            string tag,
            Action<int, long, long> progress, string target,
            Action<SetupProgressUpdate> dependencyProgress,
            CancellationToken cancel,
            Func<CancellationToken, BasaltReleaseAsset> assetProvider)
        {
            cancel.ThrowIfCancellationRequested();
            if (!BasaltUpdateChecker.IsAdaTag(tag))
            {
                // An upstream release ships Blackwell-only kernels. Installing
                // it would replace the sm_89 binaries and leave this machine
                // unable to load the engine, so it is refused here instead of
                // after the files have already been swapped.
                throw new InvalidOperationException(
                    "拒绝安装上游 " + tag + "：该包只含 Blackwell (sm_120) 内核，" +
                    "装上去会覆盖当前的 Ada (sm_89) 引擎。请使用 Basalt-Ada 的 -ada 版本。");
            }
            BasaltReleaseAsset asset = assetProvider != null
                ? assetProvider(cancel)
                : BasaltUpdateChecker.FetchWindowsAsset(tag);
            string staging = StagingDirectory(target);
            var prepared = new BasaltPreparedUpdate();
            Directory.CreateDirectory(staging);

            try
            {
                // 下载成功后更新包保留在 updates\packages 下，后续手动更新
                // 直接复用，不再重新下载（需求：不要清理下载的包）。
                string retained = RetainedPackagePath(target, asset);
                string zipPath = Path.Combine(staging, asset.FileName);
                bool downloaded = false;
                if (File.Exists(retained) &&
                    string.Equals(ComputeSha256(retained), asset.Sha256,
                        StringComparison.OrdinalIgnoreCase))
                {
                    File.Copy(retained, zipPath, true);
                    DiagnosticsLog.Info(DiagnosticsArea.Update, "下载更新包",
                        "复用已保留的更新包",
                        asset.FileName + " · 校验一致，跳过下载 " +
                        SetupFormat.Bytes(new FileInfo(retained).Length));
                    if (progress != null) progress(100, new FileInfo(retained).Length,
                        new FileInfo(retained).Length);
                }
                else
                {
                    long assetLength = EnsureDownloadSpace(asset.Url, target, cancel);
                    DownloadUpdatePackage(asset, zipPath, progress, cancel);
                    downloaded = true;
                }

                cancel.ThrowIfCancellationRequested();
                string actualHash = ComputeSha256(zipPath);
                cancel.ThrowIfCancellationRequested();
                if (!string.Equals(actualHash, asset.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        "更新包校验失败（SHA-256 不匹配），已取消升级");
                }
                // 校验通过后立即把完整更新包挪进保留区（updates\packages），
                // 暂存目录只留解压产物。这样 Temp 里不再残留 80+MB 的 zip，
                // 下次同版本更新直接命中保留区、跳过下载。
                RetainUpdatePackage(target, asset, zipPath);
                prepared.Tag = tag;
                prepared.ZipPath = zipPath;
                prepared.Sha256 = actualHash;

                string extractRoot = Path.Combine(staging, "extract");
                Directory.CreateDirectory(extractRoot);
                ExtractZipSafely(zipPath, extractRoot);

                string engineExe = FindEngineExe(extractRoot);
                if (string.IsNullOrWhiteSpace(engineExe))
                {
                    throw new InvalidOperationException("更新包里没有找到 bin\\basalt.exe");
                }

                string packageRoot = ResolvePackageRoot(extractRoot, engineExe);
                if (!Directory.Exists(Path.Combine(packageRoot, "serve")))
                {
                    throw new InvalidOperationException("更新包结构不完整，缺少 serve 目录");
                }

                string python = RuntimeEnvironment.PrepareForUpdate(target, packageRoot, dependencyProgress, cancel, prepared);
                string packageVersion = BasaltUpdateChecker.ReadVersionFromExe(
                    engineExe, packageRoot, python, true);
                if (string.IsNullOrWhiteSpace(packageVersion))
                    throw new InvalidOperationException("无法读取更新包引擎版本，请检查运行环境和更新包完整性。");
                if (BasaltUpdateChecker.CompareVersions(packageVersion, tag) != 0)
                {
                    throw new InvalidOperationException(
                        "更新包版本不匹配：期望 " + tag +
                        "，实际 " + (packageVersion ?? "无法读取"));
                }

                cancel.ThrowIfCancellationRequested();
                prepared.Tag = tag;
                prepared.RuntimeSelection = RuntimeEnvironment.Selection(python);
                prepared.StagingDirectory = staging;
                prepared.PackageDirectory = packageRoot;
                prepared.ZipPath = zipPath;
                prepared.Sha256 = actualHash;
                return prepared;
            }
            catch
            {
                prepared.ReleaseRuntime();
                cancel.ThrowIfCancellationRequested();
                try
                {
                    if (Directory.Exists(staging))
                    {
                        // 下载已经完成时保留暂存目录：里面是完整的 zip 与
                        // .part.meta，下一次点更新从这里续传或整包复用，
                        // 不重新下载。校验/解压/环境阶段失败同样保留，
                        // 只清理空壳（连 zip 都没有）的暂存。
                        if (FileExistsInDirectory(staging, "*.zip"))
                        {
                            DiagnosticsLog.Info(DiagnosticsArea.Update, "保留更新包",
                                "失败后保留下载", staging);
                        }
                        else
                        {
                            Directory.Delete(staging, true);
                        }
                    }
                }
                catch
                {
                }
                throw;
            }
        }

        private static bool FileExistsInDirectory(string directory, string pattern)
        {
            try
            {
                return Directory.GetFiles(directory, pattern).Length > 0;
            }
            catch
            {
                return false;
            }
        }

        private static string StagingDirectory(string target)
        {
            string key = (target ?? "").Trim().ToLowerInvariant();
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(key));
                var text = new StringBuilder();
                for (int i = 0; i < 8 && i < hash.Length; i++)
                {
                    text.Append(hash[i].ToString("x2"));
                }
                return Path.Combine(Path.GetTempPath(), "basalt-update-" + text);
            }
        }

        // 下载成功后保留的更新包放在引擎根目录（不是 Temp），用户可以直接
        // 看到并手动复用。单个包约 86 MB，保留上限按最近 2 个约 180 MB：
        // 当前版本 + 上一版本，足够覆盖“更新失败后回退重试”的场景。
        private const long RetainedPackageBudgetBytes = 180L * 1024 * 1024;
        private const int RetainedPackageLimit = 2;

        internal static string RetainedPackagesDirectory(string target)
        {
            return Path.Combine(Path.GetFullPath(target ?? ""), "updates", "packages");
        }

        private static string RetainedPackagePath(string target, BasaltReleaseAsset asset)
        {
            return Path.Combine(RetainedPackagesDirectory(target), asset.FileName);
        }

        /// <summary>
        /// 下载成功后把更新包挪进保留区。保留区的文件是下载完成后的权威
        /// 副本：下一次同一版本的更新先在这里校验 SHA-256，一致就直接复用，
        /// 不再走网络。失败、取消或校验不通过都不会写入这里。
        /// 复制成功后删除暂存里的 zip，避免 Temp 残留 80+MB 占用空间。
        /// </summary>
        private static void RetainUpdatePackage(string target, BasaltReleaseAsset asset,
            string zipPath)
        {
            try
            {
                string directory = RetainedPackagesDirectory(target);
                Directory.CreateDirectory(directory);
                string retained = RetainedPackagePath(target, asset);
                if (string.Equals(Path.GetFullPath(retained),
                    Path.GetFullPath(zipPath), StringComparison.OrdinalIgnoreCase))
                {
                    PruneRetainedPackages(target, null);
                    return;
                }
                File.Copy(zipPath, retained, true);
                DiagnosticsLog.Info(DiagnosticsArea.Update, "保留更新包",
                    "已保留", asset.FileName + " · " +
                    SetupFormat.Bytes(new FileInfo(retained).Length) +
                    " · 下次同版本更新直接复用，不再下载");
                // 保留区已有权威副本，暂存里的 zip 不再需要：删除它，
                // 解压与安装继续用 zipPath 读取（保留区是独立副本）。
                try { File.Delete(zipPath); }
                catch { /* 删除失败不影响更新 */ }
                PruneRetainedPackages(target, retained);
            }
            catch (Exception ex)
            {
                // 保留是优化，不是前置条件：保留失败时更新照常继续。
                DiagnosticsLog.Warn(DiagnosticsArea.Update, "保留更新包",
                    "保留失败", asset.FileName, ex.Message);
            }
        }

        /// <summary>
        /// 保留区按 LRU 收敛：总大小超过预算或数量超过上限时，先删最旧的。
        /// 永远不删刚刚保留（或刚刚复用）的那一个。
        /// </summary>
        private static void PruneRetainedPackages(string target, string keep)
        {
            try
            {
                string directory = RetainedPackagesDirectory(target);
                if (!Directory.Exists(directory)) return;
                var files = new DirectoryInfo(directory).GetFiles("*.zip");
                if (files.Length == 0) return;
                long total = 0;
                foreach (FileInfo file in files) total += file.Length;
                if (files.Length <= RetainedPackageLimit &&
                    total <= RetainedPackageBudgetBytes)
                {
                    return;
                }
                Array.Sort(files, delegate(FileInfo a, FileInfo b)
                {
                    return a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc);
                });
                foreach (FileInfo file in files)
                {
                    if (total <= RetainedPackageBudgetBytes &&
                        files.Length <= RetainedPackageLimit)
                    {
                        break;
                    }
                    if (keep != null &&
                        string.Equals(Path.GetFullPath(file.FullName),
                            Path.GetFullPath(keep), StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    try
                    {
                        long size = file.Length;
                        file.Delete();
                        total -= size;
                        DiagnosticsLog.Info(DiagnosticsArea.Update, "保留更新包",
                            "清理旧包", file.Name + " · " + SetupFormat.Bytes(size));
                    }
                    catch (Exception ex)
                    {
                        DiagnosticsLog.Warn(DiagnosticsArea.Update, "保留更新包",
                            "清理旧包失败", file.Name, ex.Message);
                    }
                }
            }
            catch
            {
                // 收敛失败不影响更新本身。
            }
        }

        /// <summary>
        /// 列出保留区里当前可用的更新包（按修改时间从新到旧），供界面展示
        /// “已保留的更新包”。纯读取，不改变任何状态。
        /// </summary>
        internal static List<KeyValuePair<string, long>> RetainedUpdatePackages(string target)
        {
            var result = new List<KeyValuePair<string, long>>();
            try
            {
                string directory = RetainedPackagesDirectory(target);
                if (!Directory.Exists(directory)) return result;
                foreach (FileInfo file in new DirectoryInfo(directory).GetFiles("*.zip"))
                {
                    result.Add(new KeyValuePair<string, long>(file.Name, file.Length));
                }
                result.Sort(delegate(KeyValuePair<string, long> a,
                    KeyValuePair<string, long> b)
                {
                    try
                    {
                        DateTime left = File.GetLastWriteTimeUtc(
                            Path.Combine(directory, a.Key));
                        DateTime right = File.GetLastWriteTimeUtc(
                            Path.Combine(directory, b.Key));
                        return right.CompareTo(left);
                    }
                    catch
                    {
                        return string.CompareOrdinal(a.Key, b.Key);
                    }
                });
            }
            catch
            {
            }
            return result;
        }

        /// <summary>
        /// 官方 ZIP 解出来带一层包装目录（如
        /// basalt-v0.7.2-ada.8-windows-x64\）。引擎 exe 在
        /// 包装目录\bin\basalt.exe，直接取 exe 上两级会拿到包装目录本身，
        /// 于是依赖清单落在它的上一级，更新在“创建 Python 环境”一步失败。
        /// 这里从引擎 exe 往上找：找到带 serve\ 与依赖清单
        /// （requirements.txt 或 pyproject.toml）的最低层目录才是包根；
        /// 一路向上都不满足时退回 exe 上两级，让后续结构检查给出更明确报错。
        /// </summary>
        internal static string ResolvePackageRoot(string extractRoot, string engineExe)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(engineExe) &&
                    !string.IsNullOrWhiteSpace(extractRoot))
                {
                    string rootFull = Path.GetFullPath(extractRoot)
                        .TrimEnd(Path.DirectorySeparatorChar) +
                        Path.DirectorySeparatorChar;
                    DirectoryInfo current = new DirectoryInfo(
                        Path.GetDirectoryName(engineExe));
                    while (current != null)
                    {
                        string full = current.FullName;
                        if (!full.StartsWith(rootFull,
                            StringComparison.OrdinalIgnoreCase))
                        {
                            break;
                        }
                        if (Directory.Exists(Path.Combine(full, "serve")) &&
                            RuntimeEnvironment.HasDependencyManifest(full))
                        {
                            return full;
                        }
                        current = current.Parent;
                    }
                }
            }
            catch
            {
                // 解析异常时退回默认的两级，交给后续结构检查报错。
            }
            return Directory.GetParent(Directory.GetParent(engineExe).FullName).FullName;
        }

        public static void DiscardStaging(string target)
        {
            try
            {
                string staging = StagingDirectory(target);
                if (!Directory.Exists(staging)) return;
                // 下载完成的包保留给用户手动复用；只清理没有完整 zip 的
                // 空壳暂存（例如用户中途取消且下载尚未完成）。
                if (FileExistsInDirectory(staging, "*.zip")) return;
                Directory.Delete(staging, true);
            }
            catch
            {
            }
        }

        public static void Install(
            BasaltPreparedUpdate prepared,
            string root,
            Action<string> progress)
        {
            string updates = Path.Combine(root, "updates");
            Directory.CreateDirectory(updates);
            EnsureFreeSpace(prepared, root);
            string pending = Path.Combine(updates, "pending-install");
            using (var gate = new FileStream(Path.Combine(updates, "install.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
            {
                if (Directory.Exists(pending)) RollBack(root, pending);
                string incoming = Path.Combine(pending, "new");
                string previous = Path.Combine(pending, "old");
                Directory.CreateDirectory(incoming);
                Directory.CreateDirectory(previous);
                var names = new List<string>();
                try
                {
                    foreach (string name in PackageDirectories)
                    {
                        string source = Path.Combine(prepared.PackageDirectory, name);
                        if (!Directory.Exists(source)) continue;
                        CopyDirectory(source, Path.Combine(incoming, name));
                        names.Add(name);
                    }
                    foreach (string name in PackageFiles)
                    {
                        string source = Path.Combine(prepared.PackageDirectory, name);
                        if (!File.Exists(source)) continue;
                        File.Copy(source, Path.Combine(incoming, name));
                        names.Add(name);
                    }
                    if (!names.Contains("bin") || !names.Contains("serve"))
                        throw new InvalidDataException("更新包缺少 bin 或 serve。");
                    // Commit the runtime selection in the same rollback journal as the engine.
                    if (!string.IsNullOrEmpty(prepared.RuntimeSelection))
                    {
                        LauncherConfig.Write(Path.Combine(incoming, RuntimeEnvironment.Selector), prepared.RuntimeSelection);
                        names.Add(RuntimeEnvironment.Selector);
                    }
                    LauncherConfig.Write(Path.Combine(pending, "install.txt"), string.Join(Environment.NewLine, names));
                    foreach (string name in names)
                    {
                        if (progress != null) progress("正在安装 " + name);
                        string target = Path.Combine(root, name);
                        if (File.Exists(target) || Directory.Exists(target))
                            MoveEntry(target, Path.Combine(previous, name));
                        MoveEntry(Path.Combine(incoming, name), target);
                        if (name == "data" && Directory.Exists(Path.Combine(previous, "data")) &&
                            Directory.Exists(target))
                        {
                            MergeMissing(Path.Combine(previous, "data"), target);
                        }
                    }
                    File.WriteAllText(Path.Combine(pending, "release.txt"), prepared.Tag + Environment.NewLine + prepared.Sha256);
                    string backup = Path.Combine(updates, "backup-" + Guid.NewGuid().ToString("N"));
                    Directory.Move(pending, backup);
                    prepared.CommitRuntime();
                    CleanupBackups(updates, backup, 1);
                }
                catch (Exception ex)
                {
                    try { RollBack(root, pending); }
                    catch (Exception restore)
                    {
                        throw new IOException("更新失败，回滚未完成。备份位于 " + previous + "：" + restore.Message, ex);
                    }
                    throw new IOException("更新未完成，已恢复安装前的文件：" + ex.Message, ex);
                }
            }
            try
            {
                RuntimeEnvironment.EnsureModelsFolder(root);
            }
            catch
            {
            }
            BasaltUpdateChecker.WriteBuildMarker(root, prepared.Tag);
            if (progress != null) progress("引擎文件替换完成 · 备份已保留");
        }

        /// <summary>
        /// Restores the engine to the state saved before the last update. The
        /// install pipeline keeps the pre-update copy of every replaced file in
        /// updates\backup-&lt;id&gt;\old, so a failed (or unwelcome) update can be
        /// rolled back with one action: every replaced path is moved back and
        /// the files that came with the update are removed. Models,
        /// control_prefs.ini and the Ada config presets are never touched.
        /// </summary>
        public static bool RestorePrevious(string root, Action<string> progress)
        {
            string updates = Path.Combine(root, "updates");
            if (!Directory.Exists(updates))
            {
                throw new DirectoryNotFoundException(
                    "找不到更新备份目录 " + updates);
            }
            var backups = new DirectoryInfo(updates).GetDirectories("backup-*");
            DirectoryInfo latest = null;
            foreach (DirectoryInfo candidate in backups)
            {
                if (latest == null ||
                    string.CompareOrdinal(candidate.Name, latest.Name) > 0)
                {
                    latest = candidate;
                }
            }
            if (latest == null)
            {
                throw new DirectoryNotFoundException(
                    "更新备份目录中没有可用的备份");
            }
            string old = Path.Combine(latest.FullName, "old");
            string manifest = Path.Combine(latest.FullName, "install.txt");
            if (!Directory.Exists(old) || !File.Exists(manifest))
            {
                throw new InvalidDataException(
                    "备份 " + latest.Name + " 不完整，无法恢复");
            }

            using (var gate = new FileStream(Path.Combine(updates, "install.lock"),
                    FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
            {
                string incoming = Path.Combine(latest.FullName, "new");
                string restoring = Path.Combine(latest.FullName, "restoring");
                if (Directory.Exists(restoring))
                {
                    Directory.Delete(restoring, true);
                }
                Directory.CreateDirectory(restoring);
                var restored = new List<string>();
                try
                {
                    foreach (string line in File.ReadAllLines(manifest))
                    {
                        string name = line.Trim();
                        if (name.Length == 0) continue;
                        if (progress != null) progress("正在恢复 " + name);
                        string backupPath = Path.Combine(old, name);
                        if (!Directory.Exists(backupPath) && !File.Exists(backupPath))
                        {
                            // This path did not exist before the update: the
                            // update introduced it, so remove the new copy and
                            // leave nothing behind.
                            string current = Path.Combine(root, name);
                            if (Directory.Exists(current)) Directory.Delete(current, true);
                            else if (File.Exists(current)) File.Delete(current);
                            continue;
                        }
                        string currentPath = Path.Combine(root, name);
                        if (Directory.Exists(currentPath) || File.Exists(currentPath))
                        {
                            MoveEntry(currentPath, Path.Combine(restoring, name));
                        }
                        MoveEntry(backupPath, currentPath);
                        restored.Add(name);
                    }
                    if (!restored.Contains("bin") && !restored.Contains("serve"))
                    {
                        throw new InvalidDataException("备份中没有 bin 或 serve，无法恢复引擎。");
                    }
                    string release = Path.Combine(latest.FullName, "release.txt");
                    if (File.Exists(release))
                    {
                        string[] lines = File.ReadAllLines(release);
                        if (lines.Length > 0)
                        {
                            BasaltUpdateChecker.WriteBuildMarker(root, lines[0].Trim());
                        }
                    }
                    Directory.Delete(restoring, true);
                    if (progress != null) progress("已恢复更新前的引擎文件");
                    return true;
                }
                catch (Exception ex)
                {
                    try { RollBack(root, Path.Combine(latest.FullName, "restoring")); }
                    catch { }
                    throw new IOException("恢复失败，已尽量还原：" + ex.Message, ex);
                }
            }
        }

        private static void MoveEntry(string from, string to)
        {
            if (Directory.Exists(from)) Directory.Move(from, to);
            else if (File.Exists(from)) File.Move(from, to);
        }

        private static void RollBack(string root, string pending)
        {
            string journal = Path.Combine(pending, "install.txt");
            if (File.Exists(journal))
            {
                var allowed = new HashSet<string>(PackageDirectories);
                allowed.UnionWith(PackageFiles);
                allowed.Add(RuntimeEnvironment.Selector);
                foreach (string name in File.ReadAllLines(journal))
                {
                    if (!allowed.Contains(name)) throw new InvalidDataException("更新记录无效。");
                    string target = Path.Combine(root, name);
                    string incoming = Path.Combine(pending, "new", name);
                    string previous = Path.Combine(pending, "old", name);
                    if (!File.Exists(incoming) && !Directory.Exists(incoming) &&
                        (File.Exists(target) || Directory.Exists(target))) MoveEntry(target, incoming);
                    if (File.Exists(previous) || Directory.Exists(previous)) MoveEntry(previous, target);
                }
            }
            Directory.Delete(pending, true);
        }

        private static string FindEngineExe(string extractRoot)
        {
            foreach (string file in Directory.GetFiles(
                extractRoot, "basalt.exe", SearchOption.AllDirectories))
            {
                if (string.Equals(
                    Path.GetFileName(Path.GetDirectoryName(file)),
                    "bin",
                    StringComparison.OrdinalIgnoreCase))
                {
                    return file;
                }
            }
            return null;
        }

        internal static void ExtractZipSafely(string zipPath, string destination)
        {
            string root = Path.GetFullPath(destination).TrimEnd(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                Path.DirectorySeparatorChar;
            using (ZipArchive archive = ZipFile.OpenRead(zipPath))
            {
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    if (string.IsNullOrWhiteSpace(entry.FullName)) continue;
                    string relative = entry.FullName.Replace(
                        '/', Path.DirectorySeparatorChar);
                    string full = Path.GetFullPath(Path.Combine(root, relative));
                    if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException(
                            "更新包包含非法路径：" + entry.FullName);
                    }
                    if (string.IsNullOrEmpty(entry.Name))
                    {
                        Directory.CreateDirectory(full);
                        continue;
                    }
                    string parent = Path.GetDirectoryName(full);
                    if (!string.IsNullOrWhiteSpace(parent)) Directory.CreateDirectory(parent);
                    entry.ExtractToFile(full, true);
                }
            }
        }

        private static string ComputeSha256(string path)
        {
            using (var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(stream);
                var text = new StringBuilder(hash.Length * 2);
                foreach (byte value in hash)
                {
                    text.Append(value.ToString("x2"));
                }
                return text.ToString();
            }
        }

        /// <summary>
        /// Resolves the package size with a HEAD request and checks that the
        /// target drive can hold download + extract + headroom. Returns the
        /// asset size when known (-1 otherwise); the value feeds the update
        /// progress bar so the percentage reflects real bytes.
        /// </summary>
        private static long EnsureDownloadSpace(string url, string target,
            CancellationToken cancel)
        {
            try
            {
                var request = (HttpWebRequest)WebRequest.Create(url);
                request.Method = "HEAD";
                request.UserAgent = "Basalt-Control-Panel/3.0";
                request.AllowAutoRedirect = true;
                request.Timeout = 20000;
                request.ReadWriteTimeout = 30000;
                cancel.ThrowIfCancellationRequested();
                using (cancel.Register(request.Abort))
                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    long length = response.ContentLength;
                    if (length <= 0) return -1;
                    string volume = Path.GetPathRoot(Path.GetFullPath(target));
                    if (string.IsNullOrWhiteSpace(volume)) return length;
                    var drive = new DriveInfo(volume);
                    if (!drive.IsReady) return length;
                    long required = length * 2 + 256L * 1024L * 1024L;
                    if (drive.AvailableFreeSpace < required)
                    {
                        throw new IOException(
                            "磁盘空间不足：下载和解压需要约 " +
                            (required / 1024.0 / 1024.0).ToString("0") + " MB，" +
                            "当前可用 " +
                            (drive.AvailableFreeSpace / 1024.0 / 1024.0).ToString("0") + " MB。");
                    }
                    return length;
                }
            }
            catch (IOException)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // HEAD may be blocked; the install step checks again with the
                // real extracted package.
                return -1;
            }
        }

        /// <summary>
        /// Streams one update package from its single GitHub endpoint into
        /// <paramref name="destination"/>, resuming from any partial file via
        /// Range. The progress callback receives the package size resolved by
        /// <see cref="EnsureDownloadSpace"/> so the UI percentage is real.
        /// A dropped connection retries with resume instead of failing: a GB
        /// sized asset must not be lost to one flaky transfer.
        /// </summary>
        internal static void DownloadUpdatePackage(BasaltReleaseAsset asset,
            string destination, Action<int, long, long> progress,
            CancellationToken cancel, long total = -1,
            int connectTimeoutMs = 60000, int readWriteTimeoutMs = 180000)
        {
            if (asset == null) throw new ArgumentNullException("asset");
            const int MaxAttempts = 3;
            Exception lastError = null;
            for (int attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                cancel.ThrowIfCancellationRequested();
                try
                {
                    long received = DownloadUpdatePackageOnce(asset.Url, destination,
                        progress, cancel, total, connectTimeoutMs, readWriteTimeoutMs);
                    if (progress != null)
                    {
                        progress(100, received, total > 0 ? total : received);
                    }
                    return;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    if (attempt >= MaxAttempts) break;
                    DiagnosticsLog.Warn(DiagnosticsArea.Update, "下载更新包",
                        "第 " + attempt + " 次尝试中断",
                        "将从断点续传重试",
                        asset.FileName + " · " + ex.Message);
                    Thread.Sleep(800);
                }
            }
            throw new IOException("更新包下载失败（已重试 " + MaxAttempts + " 次）：" +
                (lastError != null ? lastError.Message : "未知错误"), lastError);
        }

        private static long DownloadUpdatePackageOnce(string url, string destination,
            Action<int, long, long> progress, CancellationToken cancel, long total,
            int connectTimeoutMs, int readWriteTimeoutMs)
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.UserAgent = "Basalt-Control-Panel/3.0";
            request.AllowAutoRedirect = true;
            request.Timeout = connectTimeoutMs;
            request.ReadWriteTimeout = readWriteTimeoutMs;

            cancel.ThrowIfCancellationRequested();
            long existing = 0;
            try
            {
                if (File.Exists(destination))
                {
                    existing = new FileInfo(destination).Length;
                }
            }
            catch
            {
                existing = 0;
            }
            if (existing > 0)
            {
                request.AddRange(existing);
            }

            using (cancel.Register(request.Abort))
            using (var response = (HttpWebResponse)request.GetResponse())
            {
                bool resuming = existing > 0 &&
                    response.StatusCode == HttpStatusCode.PartialContent;
                if (!resuming) existing = 0;
                using (var input = response.GetResponseStream())
                using (var output = new FileStream(destination,
                           resuming ? FileMode.Append : FileMode.Create,
                           FileAccess.Write, FileShare.None))
                {
                    long streamTotal = response.ContentLength >= 0
                        ? response.ContentLength + existing
                        : -1;
                    if (total > 0) streamTotal = total;
                    long received = existing;
                    int lastPercent = -1;
                    long lastReport = Environment.TickCount;
                    byte[] buffer = new byte[256 * 1024];
                    int count;
                    while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        cancel.ThrowIfCancellationRequested();
                        output.Write(buffer, 0, count);
                        received += count;
                        if (progress != null)
                        {
                            int percent = streamTotal > 0
                                ? (int)Math.Min(100, received * 100 / streamTotal)
                                : -1;
                            // Report on percent changes and at least every 400 ms so
                            // the UI can measure speed and flag slow downloads.
                            int now = Environment.TickCount;
                            if (percent != lastPercent || now - lastReport >= 400)
                            {
                                lastPercent = percent;
                                lastReport = now;
                                progress(percent, received, streamTotal);
                            }
                        }
                    }
                    return received;
                }
            }
        }

        private static void EnsureFreeSpace(BasaltPreparedUpdate prepared, string root)
        {
            try
            {
                long packageSize = DirectorySize(prepared.PackageDirectory);
                string volume = Path.GetPathRoot(Path.GetFullPath(root));
                if (string.IsNullOrWhiteSpace(volume)) return;
                var drive = new DriveInfo(volume);
                if (!drive.IsReady) return;
                long required = packageSize * 2 + 256L * 1024L * 1024L;
                if (drive.AvailableFreeSpace < required)
                {
                    throw new IOException(
                        "磁盘空间不足：更新需要约 " +
                        (required / 1024.0 / 1024.0).ToString("0") + " MB，" +
                        "当前可用 " +
                        (drive.AvailableFreeSpace / 1024.0 / 1024.0).ToString("0") + " MB。");
                }
            }
            catch (IOException)
            {
                throw;
            }
            catch
            {
            }
        }

        private static long DirectorySize(string path)
        {
            long total = 0;
            try
            {
                foreach (string file in Directory.GetFiles(path, "*", SearchOption.AllDirectories))
                {
                    try { total += new FileInfo(file).Length; } catch { }
                }
            }
            catch
            {
            }
            return total;
        }

        private static void CleanupBackups(string updates, string current, int keep)
        {
            try
            {
                var backups = new List<DirectoryInfo>(
                    new DirectoryInfo(updates).GetDirectories("backup-*"));
                backups.Sort(delegate(DirectoryInfo left, DirectoryInfo right)
                {
                    return right.CreationTimeUtc.CompareTo(left.CreationTimeUtc);
                });
                int kept = 0;
                foreach (DirectoryInfo backup in backups)
                {
                    kept++;
                    if (string.Equals(backup.FullName, current, StringComparison.OrdinalIgnoreCase)) continue;
                    if (kept <= keep + 1) continue;
                    try { backup.Delete(true); } catch { }
                }
            }
            catch
            {
            }
        }

        private static void MergeMissing(string source, string destination)
        {
            try
            {
                Directory.CreateDirectory(destination);
                foreach (string file in Directory.GetFiles(source))
                {
                    string target = Path.Combine(destination, Path.GetFileName(file));
                    if (!File.Exists(target))
                    {
                        try { File.Copy(file, target); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                    }
                }
                foreach (string directory in Directory.GetDirectories(source))
                {
                    MergeMissing(directory, Path.Combine(destination, Path.GetFileName(directory)));
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        private static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (string file in Directory.GetFiles(source))
            {
                CopyFileWithRetry(file, Path.Combine(destination, Path.GetFileName(file)));
            }
            foreach (string directory in Directory.GetDirectories(source))
            {
                CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
            }
        }

        private static void CopyFileWithRetry(string source, string destination)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Copy(source, destination, true);
                    return;
                }
                catch (IOException)
                {
                    if (attempt >= 30)
                    {
                        throw;
                    }
                    Thread.Sleep(200);
                }
                catch (UnauthorizedAccessException)
                {
                    if (attempt >= 30)
                    {
                        throw;
                    }
                    Thread.Sleep(200);
                }
            }
        }

    }

    internal static class BasaltModelValidator
    {
        public static bool IsUsable(string path)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path) ||
                    !string.Equals(Path.GetExtension(path), ".basalt", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                var info = new FileInfo(path);
                if (!info.Exists || info.Length < 1024 * 1024)
                {
                    return false;
                }

                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    long length = stream.Length;
                    if (length < 2L * 1024 * 1024)
                    {
                        return false;
                    }

                    byte[] header = new byte[64 * 1024];
                    int read = 0;
                    while (read < header.Length)
                    {
                        int count = stream.Read(header, read, header.Length - read);
                        if (count <= 0)
                        {
                            break;
                        }
                        read += count;
                    }
                    if (read < header.Length)
                    {
                        return false;
                    }
                    if (Encoding.ASCII.GetString(header, 0, 8) != "BASALTMF")
                    {
                        return false;
                    }
                    int version = BitConverter.ToInt32(header, 8);
                    int sections = BitConverter.ToInt32(header, 12);
                    if (version != 2 || sections < 3 || sections > 511)
                    {
                        return false;
                    }

                    var names = new HashSet<string>(StringComparer.Ordinal);
                    bool hasMeta = false;
                    bool hasGguf = false;
                    bool hasTokenizer = false;
                    for (int i = 0; i < sections; i++)
                    {
                        int baseOffset = 64 + i * 128;
                        if (baseOffset + 112 > header.Length)
                        {
                            return false;
                        }

                        string name = Encoding.ASCII.GetString(header, baseOffset, 64).TrimEnd('\0');
                        if (string.IsNullOrWhiteSpace(name) || !names.Add(name))
                        {
                            return false;
                        }

                        ulong offset = BitConverter.ToUInt64(header, baseOffset + 64);
                        ulong size = BitConverter.ToUInt64(header, baseOffset + 72);
                        if (offset < 64 * 1024 || size == 0 || offset > (ulong)length ||
                            size > (ulong)length - offset)
                        {
                            return false;
                        }

                        if (string.Equals(name, "meta", StringComparison.Ordinal))
                        {
                            hasMeta = size > 1024;
                        }
                        else if (string.Equals(name, "gguf", StringComparison.Ordinal))
                        {
                            hasGguf = size > 1024 * 1024;
                        }
                        else if (name.StartsWith("tokenizer/", StringComparison.Ordinal))
                        {
                            hasTokenizer = true;
                        }
                    }
                    return hasMeta && hasGguf && hasTokenizer;
                }
            }
            catch
            {
                return false;
            }
        }
    }

    internal sealed class ModelRow : Control
    {
        public readonly string ModelPath;
        public readonly string ModelName;
        public readonly string Alias;
        public readonly string SizeText;
        public readonly bool IsCurrent;
        public event EventHandler Activated;

        private readonly Font nameFont;
        private readonly Font detailFont;
        private bool selected;
        private float hoverT;

        public bool Selected
        {
            get { return selected; }
            set
            {
                if (selected != value)
                {
                    selected = value;
                    Invalidate();
                }
            }
        }

        public ModelRow(string path, string name, string alias, string sizeText,
            bool isCurrent)
        {
            ModelPath = path;
            ModelName = name;
            Alias = alias;
            SizeText = sizeText;
            IsCurrent = isCurrent;
            SetStyle(ControlStyles.UserPaint |
                     ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.SupportsTransparentBackColor |
                     ControlStyles.ResizeRedraw, true);
            BackColor = Color.Transparent;
            Height = 52;
            Cursor = Cursors.Hand;
            nameFont = new Font("Microsoft YaHei UI", 8.9F, FontStyle.Bold, GraphicsUnit.Point);
            detailFont = new Font("Microsoft YaHei UI", 7.0F, FontStyle.Regular, GraphicsUnit.Point);
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            UiMotion.Animate(this, "model-row-hover", hoverT, 1f, 140, delegate(float value)
            {
                hoverT = value;
                Invalidate();
            });
            base.OnMouseEnter(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            UiMotion.Animate(this, "model-row-hover", hoverT, 0f, 180, delegate(float value)
            {
                hoverT = value;
                Invalidate();
            });
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            if (e.Button == MouseButtons.Left && Activated != null)
            {
                Activated(this, EventArgs.Empty);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            float scale = UiScale.For(this);
            int pad = (int)Math.Round(13 * scale);
            Rectangle rect = new Rectangle(0, 0, Width - 1, Height - 1);
            using (GraphicsPath path = CardPanel.RoundRect(rect, (int)Math.Round(9 * scale)))
            using (var fill = new SolidBrush(selected
                       ? Color.FromArgb(42, 34, 22)
                       : UiMotion.Blend(Color.FromArgb(20, 27, 35),
                           Color.FromArgb(31, 41, 53), hoverT)))
            using (var border = new Pen(selected
                       ? Color.FromArgb(116, 84, 40)
                       : UiMotion.Blend(Color.FromArgb(34, 44, 55),
                           Color.FromArgb(53, 66, 81), hoverT),
                       Math.Max(1f, scale * 0.75f)))
            {
                e.Graphics.FillPath(fill, path);
                e.Graphics.DrawPath(border, path);
            }

            if (selected)
            {
                using (var accent = new SolidBrush(Color.FromArgb(240, 166, 58)))
                {
                    e.Graphics.FillRectangle(accent, 1, (int)Math.Round(11 * scale),
                        Math.Max(1, (int)Math.Round(2 * scale)), Height - (int)Math.Round(22 * scale));
                }
            }

            string title = ModelName;
            if (!string.IsNullOrWhiteSpace(Alias) &&
                !string.Equals(Alias, ModelName, StringComparison.OrdinalIgnoreCase))
            {
                title += "   ·   " + Alias;
            }
            if (IsCurrent) title += "   ·   " + UiLanguage.T("当前", "current");
            TextRenderer.DrawText(e.Graphics, title, UiScale.FontFor(this, nameFont),
                new Rectangle(pad, (int)Math.Round(6 * scale), Width - pad * 2 - (int)Math.Round(52 * scale), (int)Math.Round(21 * scale)),
                Color.FromArgb(236, 241, 247),
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            TextRenderer.DrawText(e.Graphics, SizeText + "   ·   BASALTMF v2", UiScale.FontFor(this, detailFont),
                new Rectangle(pad, (int)Math.Round(27 * scale), Width - pad * 2 - (int)Math.Round(52 * scale), (int)Math.Round(15 * scale)),
                Color.FromArgb(121, 135, 150),
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

            int cx = Width - (int)Math.Round(28 * scale);
            int cy = Height / 2;
            int radius = (int)Math.Round(9 * scale);
            using (var circle = new SolidBrush(selected
                       ? Color.FromArgb(240, 166, 58)
                       : Color.FromArgb(39, 50, 62)))
            using (var ring = new Pen(selected
                       ? Color.FromArgb(240, 166, 58)
                       : Color.FromArgb(74, 88, 103), Math.Max(1f, scale * 0.9f)))
            {
                e.Graphics.FillEllipse(circle, cx - radius, cy - radius, radius * 2, radius * 2);
                e.Graphics.DrawEllipse(ring, cx - radius, cy - radius, radius * 2, radius * 2);
            }
            if (selected)
            {
                using (var check = new Pen(Color.FromArgb(36, 27, 12), Math.Max(1.5f, scale * 1.35f)))
                {
                    check.StartCap = LineCap.Round;
                    check.EndCap = LineCap.Round;
                    e.Graphics.DrawLines(check, new[]
                    {
                        new PointF(cx - radius * 0.44f, cy),
                        new PointF(cx - radius * 0.08f, cy + radius * 0.34f),
                        new PointF(cx + radius * 0.48f, cy - radius * 0.38f)
                    });
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                nameFont.Dispose();
                detailFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class ModelPickerForm : ScaledForm
    {
        public string SelectedModelPath { get; private set; }
        public string SelectedModelAlias { get; private set; }

        private readonly string currentModelPath;
        private readonly string currentModelAlias;
        private readonly string root;
        private readonly string modelsFolder;
        private readonly Label folderLabel;
        private readonly Label statusLabel;
        private readonly Label emptyLabel;
        private readonly FlowLayoutPanel listPanel;
        private readonly FlatButton loadButton;
        private ModelRow selectedRow;

        public ModelPickerForm(string currentPath, string currentAlias, string root)
        {
            currentModelPath = currentPath;
            currentModelAlias = currentAlias;
            this.root = root;
            modelsFolder = SetupWizardForm.FindModelsFolder(root, false);
            Text = "切换模型";
            ClientSize = new Size(520, 392);
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            BackColor = Color.FromArgb(12, 16, 22);
            ForeColor = Color.FromArgb(235, 239, 244);
            Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
            AutoScaleMode = AutoScaleMode.None;
            DoubleBuffered = true;
            KeyPreview = true;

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

            var title = new Label();
            title.AutoSize = false;
            title.Location = new Point(20, 10);
            title.Size = new Size(330, 32);
            title.Font = new Font("Microsoft YaHei UI", 15.5F, FontStyle.Bold, GraphicsUnit.Point);
            title.ForeColor = Color.FromArgb(246, 248, 251);
            title.BackColor = Color.Transparent;
            title.Text = "切换模型";
            Controls.Add(title);

            var subtitle = new Label();
            subtitle.AutoSize = false;
            subtitle.Location = new Point(22, 40);
            subtitle.Size = new Size(480, 18);
            subtitle.Font = new Font("Microsoft YaHei UI", 7.8F, FontStyle.Regular, GraphicsUnit.Point);
            subtitle.ForeColor = Color.FromArgb(136, 148, 162);
            subtitle.BackColor = Color.Transparent;
            subtitle.Text = "只扫描运行目录下 models 第一层；只显示通过文件头校验的模型";
            Controls.Add(subtitle);

            var folderCard = new CardPanel();
            folderCard.Location = new Point(20, 64);
            folderCard.Size = new Size(480, 58);
            folderCard.BackColor = Color.FromArgb(19, 25, 33);
            folderCard.BorderColor = Color.FromArgb(40, 51, 63);
            folderCard.Radius = 12;
            Controls.Add(folderCard);

            var folderCaption = new Label();
            folderCaption.AutoSize = false;
            folderCaption.Location = new Point(14, 7);
            folderCaption.Size = new Size(200, 15);
            folderCaption.Font = new Font("Microsoft YaHei UI", 7.0F, FontStyle.Bold, GraphicsUnit.Point);
            folderCaption.ForeColor = Color.FromArgb(126, 139, 153);
            folderCaption.BackColor = Color.Transparent;
            folderCaption.Text = "模型目录（固定 · 仅第一层）";
            folderCard.Controls.Add(folderCaption);

            folderLabel = new Label();
            folderLabel.AutoSize = false;
            folderLabel.Location = new Point(14, 25);
            folderLabel.Size = new Size(450, 22);
            folderLabel.Font = new Font("Microsoft YaHei UI", 8.2F, FontStyle.Regular, GraphicsUnit.Point);
            folderLabel.ForeColor = Color.FromArgb(208, 216, 225);
            folderLabel.BackColor = Color.Transparent;
            folderLabel.AutoEllipsis = true;
            folderLabel.Text = "";
            folderCard.Controls.Add(folderLabel);

            var listCard = new CardPanel();
            listCard.Location = new Point(20, 132);
            listCard.Size = new Size(480, 200);
            listCard.BackColor = Color.FromArgb(19, 25, 33);
            listCard.BorderColor = Color.FromArgb(40, 51, 63);
            listCard.Radius = 12;
            Controls.Add(listCard);

            var listCaption = new Label();
            listCaption.AutoSize = false;
            listCaption.Location = new Point(14, 8);
            listCaption.Size = new Size(120, 15);
            listCaption.Font = new Font("Microsoft YaHei UI", 7.0F, FontStyle.Bold, GraphicsUnit.Point);
            listCaption.ForeColor = Color.FromArgb(126, 139, 153);
            listCaption.BackColor = Color.Transparent;
            listCaption.Text = "通过文件校验";
            listCard.Controls.Add(listCaption);

            statusLabel = new Label();
            statusLabel.AutoSize = false;
            statusLabel.Location = new Point(268, 8);
            statusLabel.Size = new Size(194, 15);
            statusLabel.Font = new Font("Microsoft YaHei UI", 7.0F, FontStyle.Regular, GraphicsUnit.Point);
            statusLabel.ForeColor = Color.FromArgb(112, 125, 140);
            statusLabel.TextAlign = ContentAlignment.MiddleRight;
            statusLabel.BackColor = Color.Transparent;
            listCard.Controls.Add(statusLabel);

            listPanel = new FlowLayoutPanel();
            listPanel.Location = new Point(10, 28);
            listPanel.Size = new Size(460, 162);
            listPanel.FlowDirection = FlowDirection.TopDown;
            listPanel.WrapContents = false;
            listPanel.AutoScroll = true;
            listPanel.BackColor = Color.FromArgb(17, 23, 30);
            listPanel.Padding = new Padding(0);
            listPanel.Margin = new Padding(0);
            listCard.Controls.Add(listPanel);

            emptyLabel = new Label();
            emptyLabel.AutoSize = false;
            emptyLabel.Location = new Point(20, 44);
            emptyLabel.Size = new Size(440, 112);
            emptyLabel.Font = new Font("Microsoft YaHei UI", 8.2F, FontStyle.Regular, GraphicsUnit.Point);
            emptyLabel.ForeColor = Color.FromArgb(100, 114, 129);
            emptyLabel.BackColor = Color.Transparent;
            emptyLabel.TextAlign = ContentAlignment.MiddleCenter;
            emptyLabel.Text = "没有找到可用的 .basalt 模型\n请把模型放到 models 文件夹";
            emptyLabel.Visible = false;
            listCard.Controls.Add(emptyLabel);
            emptyLabel.BringToFront();

            var note = new Label();
            note.AutoSize = false;
            note.Location = new Point(20, 342);
            note.Size = new Size(292, 34);
            note.Font = new Font("Microsoft YaHei UI", 7.0F, FontStyle.Regular, GraphicsUnit.Point);
            note.ForeColor = Color.FromArgb(100, 113, 127);
            note.BackColor = Color.Transparent;
            note.Text = "同一文件可按多个别名出现；别名决定缓存与调优。\n通过文件头校验不代表引擎能加载，以实际启动为准。";
            Controls.Add(note);

            var cancel = new FlatButton();
            cancel.Text = "取消";
            cancel.Location = new Point(324, 346);
            cancel.Size = new Size(76, 30);
            cancel.Font = new Font("Microsoft YaHei UI", 8.0F, FontStyle.Regular, GraphicsUnit.Point);
            cancel.NormalBack = Color.FromArgb(27, 34, 43);
            cancel.HoverBack = Color.FromArgb(40, 49, 61);
            cancel.PressedBack = Color.FromArgb(22, 28, 36);
            cancel.BorderColor = Color.FromArgb(44, 55, 68);
            cancel.ForeColor = Color.FromArgb(170, 181, 193);
            cancel.BackColor = Color.Transparent;
            cancel.Cursor = Cursors.Hand;
            cancel.Click += delegate
            {
                DialogResult = DialogResult.Cancel;
                Close();
            };
            Controls.Add(cancel);

            loadButton = new FlatButton();
            loadButton.Text = "加载模型";
            loadButton.Location = new Point(408, 346);
            loadButton.Size = new Size(92, 30);
            loadButton.Font = new Font("Microsoft YaHei UI", 8.0F, FontStyle.Bold, GraphicsUnit.Point);
            loadButton.NormalBack = Color.FromArgb(240, 166, 58);
            loadButton.HoverBack = Color.FromArgb(247, 183, 89);
            loadButton.PressedBack = Color.FromArgb(219, 148, 46);
            loadButton.BorderColor = Color.Transparent;
            loadButton.ForeColor = Color.FromArgb(27, 20, 9);
            loadButton.BackColor = Color.Transparent;
            loadButton.Cursor = Cursors.Hand;
            loadButton.Enabled = false;
            loadButton.Icon = FlatIcon.Play;
            loadButton.Click += delegate { AcceptSelection(); };
            Controls.Add(loadButton);

            KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Escape)
                {
                    DialogResult = DialogResult.Cancel;
                    Close();
                }
            };

            Shown += delegate
            {
                Activate();
                BringToFront();
            };

            string startFolder = modelsFolder;
            LoadModels(startFolder);
            SyncButtonBackgrounds(this);
        }

        private void LoadModels(string folder)
        {
            folderLabel.Text = folder ?? "";
            selectedRow = null;
            loadButton.Enabled = false;
            loadButton.Text = "加载模型";
            statusLabel.Text = "";

            while (listPanel.Controls.Count > 0)
            {
                Control child = listPanel.Controls[0];
                listPanel.Controls.RemoveAt(0);
                child.Dispose();
            }

            emptyLabel.Visible = false;
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            {
                emptyLabel.Text = "模型目录不存在\n请创建并放入 .basalt 模型：\n" + (folder ?? "");
                emptyLabel.Visible = true;
                emptyLabel.BringToFront();
                return;
            }

            var rows = new List<ModelRow>();
            bool hadBasaltFile = false;
            try
            {
                foreach (string path in Directory.GetFiles(folder, "*.basalt",
                    SearchOption.TopDirectoryOnly))
                {
                    hadBasaltFile = true;
                    break;
                }
                // ScanModels reads first-level files, validates the header,
                // and expands each file into every alias the presets already
                // use for it. Selecting a different alias of the same file is
                // a real switch because it carries another cache and tuning.
                foreach (SetupModelEntry entry in SetupWizardForm.ScanModels(root))
                {
                    bool isCurrent = IsCurrentSelection(entry.Path, entry.Alias);
                    var row = new ModelRow(
                        entry.Path,
                        Path.GetFileNameWithoutExtension(entry.Path),
                        entry.Alias,
                        FormatSize(entry.Size),
                        isCurrent);
                    row.Width = Math.Max(100, listPanel.ClientSize.Width - 8);
                    row.Margin = new Padding(0, 0, 0, 6);
                    row.Click += delegate(object sender, EventArgs e)
                    {
                        SelectRow((ModelRow)sender);
                    };
                    row.Activated += delegate(object sender, EventArgs e)
                    {
                        SelectRow((ModelRow)sender);
                        AcceptSelection();
                    };
                    listPanel.Controls.Add(row);
                    rows.Add(row);
                }
            }
            catch
            {
            }

            statusLabel.Text = rows.Count == 0 ? "0 个通过" : rows.Count + " 个通过";
            if (rows.Count == 0)
            {
                emptyLabel.Text = hadBasaltFile
                    ? "模型目录里有 .basalt 文件，但没有通过校验\n请确认模型是 Basalt v2 格式：\n" + folder
                    : "没有找到可用的 .basalt 模型\n请把模型放到：\n" + folder;
                emptyLabel.Visible = true;
                emptyLabel.BringToFront();
                FitModelRows(rows);
                return;
            }

            FitModelRows(rows);
            // Select the current identity when it exists, but do not select an
            // arbitrary first row: a stray double click must not switch away
            // from the model the user is running.
            foreach (ModelRow row in rows)
            {
                if (row.IsCurrent)
                {
                    SelectRow(row);
                    break;
                }
            }
        }

        private bool IsCurrentSelection(string path, string alias)
        {
            if (string.IsNullOrWhiteSpace(currentModelPath) ||
                string.IsNullOrWhiteSpace(path))
            {
                return false;
            }
            if (!string.Equals(Path.GetFullPath(path),
                    Path.GetFullPath(currentModelPath), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            string wanted = string.IsNullOrWhiteSpace(currentModelAlias)
                ? Path.GetFileNameWithoutExtension(currentModelPath)
                : currentModelAlias.Trim();
            return string.Equals(alias, wanted, StringComparison.OrdinalIgnoreCase);
        }

        private void FitModelRows(List<ModelRow> rows)
        {
            if (rows == null || rows.Count == 0)
            {
                listPanel.AutoScroll = false;
                return;
            }

            int rowHeight = Math.Max(1, rows[0].Height + rows[0].Margin.Bottom);
            bool needScroll = rows.Count * rowHeight > listPanel.ClientSize.Height;
            if (listPanel.AutoScroll != needScroll)
            {
                listPanel.AutoScroll = needScroll;
                listPanel.PerformLayout();
            }

            int width = Math.Max(100, listPanel.ClientSize.Width - 8);
            foreach (ModelRow row in rows)
            {
                row.Width = width;
            }
        }

        private void SelectRow(ModelRow row)
        {
            if (selectedRow != null)
            {
                selectedRow.Selected = false;
            }
            selectedRow = row;
            if (selectedRow != null)
            {
                selectedRow.Selected = true;
                bool isCurrent = IsCurrentSelection(selectedRow.ModelPath,
                    selectedRow.Alias);
                loadButton.Enabled = !isCurrent;
                loadButton.Text = isCurrent ? "当前模型" : "加载模型";
            }
            else
            {
                loadButton.Enabled = false;
                loadButton.Text = "加载模型";
            }
        }

        private void AcceptSelection()
        {
            if (selectedRow == null)
            {
                return;
            }
            if (IsCurrentSelection(selectedRow.ModelPath, selectedRow.Alias))
            {
                DialogResult = DialogResult.Cancel;
                Close();
                return;
            }
            SelectedModelPath = selectedRow.ModelPath;
            SelectedModelAlias = selectedRow.Alias;
            DialogResult = DialogResult.OK;
            Close();
        }

        private static string FormatSize(long bytes)
        {
            double gib = bytes / 1024d / 1024d / 1024d;
            if (gib >= 1)
            {
                return gib.ToString("F1") + " GB";
            }
            return (bytes / 1024d / 1024d).ToString("F0") + " MB";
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

    }

    internal class CardPanel : Panel
    {
        public Color BorderColor = Color.FromArgb(42, 52, 64);
        public Color FillColor = Color.Empty;
        private int radius = 18;

        public int Radius
        {
            get { return radius; }
            set
            {
                radius = Math.Max(4, value);
                ApplyRegion();
                Invalidate();
            }
        }

        public CardPanel()
        {
            SetStyle(ControlStyles.UserPaint |
                     ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw, true);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            ApplyRegion();
        }

        private void ApplyRegion()
        {
            if (Width <= 0 || Height <= 0)
            {
                return;
            }
            using (GraphicsPath path = RoundRect(new Rectangle(0, 0, Width, Height), radius))
            {
                Region old = Region;
                Region = new Region(path);
                if (old != null)
                {
                    old.Dispose();
                }
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle rect = new Rectangle(0, 0, Width - 1, Height - 1);
            using (GraphicsPath path = RoundRect(rect, Radius))
            using (Brush brush = FillColor.IsEmpty
                       ? (Brush)new LinearGradientBrush(rect,
                           Color.FromArgb(24, 31, 40), Color.FromArgb(17, 23, 30), 90f)
                       : new SolidBrush(FillColor))
            using (var pen = new Pen(BorderColor, 1))
            {
                e.Graphics.FillPath(brush, path);
                using (var highlight = new Pen(Color.FromArgb(24, 231, 238, 245), 1f))
                {
                    e.Graphics.DrawLine(highlight, Radius + 8, 1, Width - Radius - 8, 1);
                }
                e.Graphics.DrawPath(pen, path);
            }
        }

        internal static GraphicsPath RoundRect(Rectangle rect, int radius)
        {
            int d = radius * 2;
            var path = new GraphicsPath();
            path.AddArc(rect.X, rect.Y, d, d, 180, 90);
            path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
            path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    internal sealed class FlatButton : Control
    {
        public Color NormalBack = Color.FromArgb(39, 47, 58);
        public Color HoverBack = Color.FromArgb(54, 64, 77);
        public Color PressedBack = Color.FromArgb(34, 42, 52);
        public Color BorderColor = Color.Transparent;
        public Color SelectedBack = Color.Transparent;
        public Color SelectedFore = Color.Empty;
        public FlatIcon Icon = FlatIcon.None;
        public bool ShowFocusCue = false;
        private bool pressed;
        private bool selected;
        private float hoverT;
        private float pressT;

        internal bool Selected
        {
            get { return selected; }
            set
            {
                if (selected == value) return;
                selected = value;
                Invalidate();
            }
        }

        public FlatButton()
        {
            SetStyle(ControlStyles.UserPaint |
                     ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw |
                     ControlStyles.SupportsTransparentBackColor |
                     ControlStyles.Selectable, true);
            TabStop = false;
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            UpdateRegion();
        }

        private void UpdateRegion()
        {
            if (Width <= 0 || Height <= 0)
            {
                return;
            }
            int radius = Math.Min(S(12), Math.Max(S(7), Height / 3));
            using (GraphicsPath path = CardPanel.RoundRect(
                       new Rectangle(0, 0, Width, Height), radius))
            {
                Region old = Region;
                Region = new Region(path);
                if (old != null)
                {
                    old.Dispose();
                }
            }
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            UiMotion.Animate(this, "hover", hoverT, 1f, 140, delegate(float value)
            {
                hoverT = value;
                Invalidate();
            });
            base.OnMouseEnter(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            UiMotion.Animate(this, "hover", hoverT, 0f, 180, delegate(float value)
            {
                hoverT = value;
                Invalidate();
            });
            SetPressed(false);
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs mevent)
        {
            if (mevent.Button == MouseButtons.Left)
            {
                if (CanFocus) Focus();
                SetPressed(true);
            }
            base.OnMouseDown(mevent);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter)
            {
                PerformClick();
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
        }

        protected override void OnGotFocus(EventArgs e)
        {
            Invalidate();
            base.OnGotFocus(e);
        }

        protected override void OnLostFocus(EventArgs e)
        {
            Invalidate();
            base.OnLostFocus(e);
        }

        internal void PerformClick()
        {
            if (Enabled) OnClick(EventArgs.Empty);
        }

        protected override void OnMouseUp(MouseEventArgs mevent)
        {
            if (mevent.Button == MouseButtons.Left)
            {
                SetPressed(false);
            }
            base.OnMouseUp(mevent);
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            if (!Capture)
            {
                SetPressed(false);
            }
            base.OnMouseCaptureChanged(e);
        }

        private void SetPressed(bool next)
        {
            if (pressed == next) return;
            pressed = next;
            UiMotion.Animate(this, "press", pressT, next ? 1f : 0f, next ? 90 : 130,
                delegate(float value)
                {
                    pressT = value;
                    Invalidate();
                });
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            bool over = Enabled && ClientRectangle.Contains(PointToClient(Cursor.Position));
            UiMotion.Animate(this, "hover", hoverT, over ? 1f : 0f, 140,
                delegate(float value)
                {
                    hoverT = value;
                    Invalidate();
                });
            if (!Enabled)
            {
                pressed = false;
                UiMotion.Stop(this, "press");
                pressT = 0;
            }
            Invalidate();
            base.OnEnabledChanged(e);
        }

        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs pevent)
        {
            Graphics g = pevent.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            float scale = UiScale.For(this);
            Color back;
            Color fore;
            if (selected && SelectedBack.A > 0)
            {
                back = SelectedBack;
                fore = SelectedFore.IsEmpty ? ForeColor : SelectedFore;
            }
            else if (Enabled)
            {
                back = UiMotion.Blend(NormalBack, HoverBack, hoverT);
                if (pressT > 0f)
                {
                    back = UiMotion.Blend(back, PressedBack, pressT);
                }
                fore = ForeColor;
            }
            else
            {
                back = Color.FromArgb(29, 36, 44);
                fore = Color.FromArgb(91, 102, 115);
            }
            Rectangle rect = new Rectangle(0, 0, Width - 1, Height - 1);

            int radius = Math.Min(S(12), Math.Max(S(7), Height / 3));
            using (GraphicsPath path = CardPanel.RoundRect(rect, radius))
            using (var brush = new SolidBrush(back))
            {
                g.FillPath(brush, path);
                using (var shine = new Pen(Color.FromArgb(Enabled ? 24 : 10, 255, 255, 255), 1f))
                {
                    g.DrawLine(shine, radius + S(6), 1, Width - radius - S(6), 1);
                }
                if (BorderColor.A > 0)
                {
                    Color effectiveBorder = Enabled
                        ? BorderColor
                        : Color.FromArgb(44, 53, 64);
                    using (var pen = new Pen(effectiveBorder, Math.Max(1f, scale * 0.8f)))
                    {
                        g.DrawPath(pen, path);
                    }
                }
            }

            int iconSize = Icon == FlatIcon.None ? 0 : S(14);
            int gap = Icon == FlatIcon.None ? 0 : S(8);
            if (Icon == FlatIcon.None)
            {
                Rectangle plainTextRect = new Rectangle(
                    S(4), 0, Math.Max(1, Width - S(8)), Height);
                TextRenderer.DrawText(g, Text, Font, plainTextRect, fore,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                    TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                return;
            }
            Size textSize = TextRenderer.MeasureText(Text, Font,
                new Size(10000, Height),
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            int total = iconSize + gap + textSize.Width;
            int startX = Math.Max(S(8), (Width - total) / 2);
            if (Icon != FlatIcon.None)
            {
                RectangleF box = new RectangleF(startX,
                    (Height - iconSize) / 2f, iconSize, iconSize);
                DrawIcon(g, Icon, box, fore, scale);
            }

            Rectangle textRect = new Rectangle(
                startX + iconSize + gap,
                0,
                Math.Max(1, Width - (startX + iconSize + gap) - S(8)),
                Height);
            TextRenderer.DrawText(g, Text, Font, textRect, fore,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        private static void DrawIcon(Graphics g, FlatIcon icon, RectangleF box, Color color, float scale)
        {
            float x = box.X;
            float y = box.Y;
            float w = box.Width;
            float h = box.Height;
            float stroke = Math.Max(1.4f, scale * 1.45f);
            using (var pen = new Pen(color, stroke))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;
                switch (icon)
                {
                    case FlatIcon.Play:
                        using (var path = new GraphicsPath())
                        using (var fill = new SolidBrush(color))
                        {
                            path.AddPolygon(new[]
                            {
                                new PointF(x + w * 0.22f, y + h * 0.12f),
                                new PointF(x + w * 0.22f, y + h * 0.88f),
                                new PointF(x + w * 0.86f, y + h * 0.50f)
                            });
                            g.FillPath(fill, path);
                        }
                        break;
                    case FlatIcon.Stop:
                        using (var fill = new SolidBrush(color))
                        {
                            g.FillRectangle(fill, x + w * 0.24f, y + h * 0.24f, w * 0.52f, h * 0.52f);
                        }
                        break;
                    case FlatIcon.Sliders:
                        g.DrawLine(pen, x + w * 0.12f, y + h * 0.24f, x + w * 0.88f, y + h * 0.24f);
                        g.DrawLine(pen, x + w * 0.12f, y + h * 0.50f, x + w * 0.88f, y + h * 0.50f);
                        g.DrawLine(pen, x + w * 0.12f, y + h * 0.76f, x + w * 0.88f, y + h * 0.76f);
                        using (var fill = new SolidBrush(color))
                        {
                            g.FillEllipse(fill, x + w * 0.32f, y + h * 0.13f, w * 0.22f, w * 0.22f);
                            g.FillEllipse(fill, x + w * 0.58f, y + h * 0.39f, w * 0.22f, w * 0.22f);
                            g.FillEllipse(fill, x + w * 0.42f, y + h * 0.65f, w * 0.22f, w * 0.22f);
                        }
                        break;
                    case FlatIcon.Globe:
                        g.DrawEllipse(pen, x + w * 0.12f, y + h * 0.12f, w * 0.76f, h * 0.76f);
                        g.DrawEllipse(pen, x + w * 0.36f, y + h * 0.12f, w * 0.28f, h * 0.76f);
                        g.DrawLine(pen, x + w * 0.12f, y + h * 0.50f, x + w * 0.88f, y + h * 0.50f);
                        break;
                    case FlatIcon.Document:
                        g.DrawRectangle(pen, x + w * 0.22f, y + h * 0.12f, w * 0.56f, h * 0.76f);
                        g.DrawLine(pen, x + w * 0.34f, y + h * 0.38f, x + w * 0.66f, y + h * 0.38f);
                        g.DrawLine(pen, x + w * 0.34f, y + h * 0.56f, x + w * 0.66f, y + h * 0.56f);
                        break;
                    case FlatIcon.Folder:
                        using (var folderPath = new GraphicsPath())
                        {
                            folderPath.AddLine(x + w * 0.12f, y + h * 0.34f, x + w * 0.42f, y + h * 0.34f);
                            folderPath.AddLine(x + w * 0.42f, y + h * 0.34f, x + w * 0.50f, y + h * 0.24f);
                            folderPath.AddLine(x + w * 0.50f, y + h * 0.24f, x + w * 0.88f, y + h * 0.24f);
                            folderPath.AddLine(x + w * 0.88f, y + h * 0.24f, x + w * 0.88f, y + h * 0.76f);
                            folderPath.AddLine(x + w * 0.88f, y + h * 0.76f, x + w * 0.12f, y + h * 0.76f);
                            folderPath.CloseFigure();
                            g.DrawPath(pen, folderPath);
                        }
                        break;
                    case FlatIcon.Check:
                        g.DrawLines(pen, new[]
                        {
                            new PointF(x + w * 0.14f, y + h * 0.52f),
                            new PointF(x + w * 0.40f, y + h * 0.78f),
                            new PointF(x + w * 0.88f, y + h * 0.22f)
                        });
                        break;
                    case FlatIcon.Copy:
                        g.DrawRectangle(pen, x + w * 0.16f, y + h * 0.28f, w * 0.50f, h * 0.56f);
                        g.DrawRectangle(pen, x + w * 0.34f, y + h * 0.12f, w * 0.50f, h * 0.56f);
                        break;
                    case FlatIcon.Close:
                        g.DrawLine(pen, x + w * 0.22f, y + h * 0.22f, x + w * 0.78f, y + h * 0.78f);
                        g.DrawLine(pen, x + w * 0.78f, y + h * 0.22f, x + w * 0.22f, y + h * 0.78f);
                        break;
                }
            }
        }

        private int S(float value)
        {
            return (int)Math.Round(value * UiScale.For(this));
        }
    }
}













