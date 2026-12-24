using System;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;

namespace BasaltLauncher
{
    /// <summary>
    /// The unattended-update settings dialog. It edits one AutoUpdatePolicy in
    /// place and saves it to control_prefs.ini on Save. The whole feature is
    /// deliberately small: one master switch, one model scope, one quiet-hours
    /// window and one restart toggle, so the background runner stays predictable
    /// on a machine that runs for weeks at a time.
    /// </summary>
    internal sealed class AutoUpdateForm : ScaledForm
    {
        private readonly AutoUpdatePolicy policy;
        private readonly Label statusLabel;
        private readonly Label dashLabel;
        private readonly SetupInput fromInput;
        private readonly SetupInput toInput;
        private readonly CardPanel scopeCard;
        private readonly CardPanel windowCard;
        private readonly CardPanel restartCard;
        private readonly FlatButton offButton;
        private readonly FlatButton engineButton;
        private readonly FlatButton selectedButton;
        private readonly FlatButton installedButton;
        private readonly FlatButton restartOnButton;
        private readonly FlatButton restartOffButton;

        public AutoUpdateForm(AutoUpdatePolicy current)
        {
            policy = current ?? new AutoUpdatePolicy();

            Text = UiLanguage.T("无人值守更新", "Unattended updates");
            ClientSize = new Size(380, 320);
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
            accent.BackColor = Color.FromArgb(146, 178, 214);
            Controls.Add(accent);

            var title = new Label();
            title.AutoSize = false;
            title.Location = new Point(20, 10);
            title.Size = new Size(320, 30);
            title.Font = new Font("Microsoft YaHei UI", 15.5F, FontStyle.Bold, GraphicsUnit.Point);
            title.ForeColor = Color.FromArgb(246, 248, 251);
            title.BackColor = Color.Transparent;
            title.Text = UiLanguage.T("无人值守更新", "Unattended updates");
            Controls.Add(title);

            var subtitle = new Label();
            subtitle.AutoSize = false;
            subtitle.Location = new Point(22, 40);
            subtitle.Size = new Size(336, 18);
            subtitle.Font = new Font("Microsoft YaHei UI", 7.4F, FontStyle.Regular, GraphicsUnit.Point);
            subtitle.ForeColor = Color.FromArgb(136, 148, 162);
            subtitle.BackColor = Color.Transparent;
            subtitle.Text = UiLanguage.T(
                "后台自动检查并安装引擎与模型更新，不影响配置和模型文件",
                "Check and install engine/model updates in the background");
            Controls.Add(subtitle);

            // Master switch.
            var switchCard = new CardPanel();
            switchCard.Location = new Point(18, 64);
            switchCard.Size = new Size(344, 44);
            switchCard.BackColor = Color.FromArgb(19, 25, 33);
            switchCard.BorderColor = Color.FromArgb(40, 51, 63);
            switchCard.Radius = 12;
            Controls.Add(switchCard);

            var switchLabel = new Label();
            switchLabel.AutoSize = false;
            switchLabel.Location = new Point(16, 10);
            switchLabel.Size = new Size(140, 24);
            switchLabel.Font = new Font("Microsoft YaHei UI", 8.2F, FontStyle.Bold, GraphicsUnit.Point);
            switchLabel.ForeColor = Color.FromArgb(226, 233, 241);
            switchLabel.BackColor = Color.Transparent;
            switchLabel.Text = UiLanguage.T("总开关", "Master switch");
            switchCard.Controls.Add(switchLabel);

            offButton = MakeModeButton(UiLanguage.T("关闭", "Off"), 200, 8, 64);
            offButton.Click += delegate { SetEnabled(false); };
            switchCard.Controls.Add(offButton);

            engineButton = MakeModeButton(UiLanguage.T("开启", "On"), 272, 8, 64);
            engineButton.Click += delegate { SetEnabled(true); };
            switchCard.Controls.Add(engineButton);

            // Model scope.
            scopeCard = new CardPanel();
            scopeCard.Location = new Point(18, 116);
            scopeCard.Size = new Size(344, 96);
            scopeCard.BackColor = Color.FromArgb(19, 25, 33);
            scopeCard.BorderColor = Color.FromArgb(40, 51, 63);
            scopeCard.Radius = 12;
            Controls.Add(scopeCard);

            var scopeLabel = new Label();
            scopeLabel.AutoSize = false;
            scopeLabel.Location = new Point(16, 12);
            scopeLabel.Size = new Size(200, 24);
            scopeLabel.Font = new Font("Microsoft YaHei UI", 8.2F, FontStyle.Bold, GraphicsUnit.Point);
            scopeLabel.ForeColor = Color.FromArgb(226, 233, 241);
            scopeLabel.BackColor = Color.Transparent;
            scopeLabel.Text = UiLanguage.T("模型更新范围", "Model update scope");
            scopeCard.Controls.Add(scopeLabel);

            selectedButton = MakeModeButton(UiLanguage.T("仅当前模型", "Current model only"), 16, 42, 148);
            selectedButton.Click += delegate { SetScope(AutoUpdateModelScope.Selected); };
            scopeCard.Controls.Add(selectedButton);

            installedButton = MakeModeButton(UiLanguage.T("全部已安装", "All installed"), 172, 42, 148);
            installedButton.Click += delegate { SetScope(AutoUpdateModelScope.Installed); };
            scopeCard.Controls.Add(installedButton);

            var scopeNote = new Label();
            scopeNote.AutoSize = false;
            scopeNote.Location = new Point(16, 74);
            scopeNote.Size = new Size(312, 18);
            scopeNote.Font = new Font("Microsoft YaHei UI", 7.0F, FontStyle.Regular, GraphicsUnit.Point);
            scopeNote.ForeColor = Color.FromArgb(106, 119, 133);
            scopeNote.BackColor = Color.Transparent;
            scopeNote.Text = UiLanguage.T(
                "引擎更新始终自动；关闭总开关则全部手动。",
                "Engine updates always run; Off makes everything manual.");
            scopeCard.Controls.Add(scopeNote);

            // Quiet-hours window.
            windowCard = new CardPanel();
            windowCard.Location = new Point(18, 220);
            windowCard.Size = new Size(344, 44);
            windowCard.BackColor = Color.FromArgb(19, 25, 33);
            windowCard.BorderColor = Color.FromArgb(40, 51, 63);
            windowCard.Radius = 12;
            Controls.Add(windowCard);

            var windowLabel = new Label();
            windowLabel.AutoSize = false;
            windowLabel.Location = new Point(16, 10);
            windowLabel.Size = new Size(120, 24);
            windowLabel.Font = new Font("Microsoft YaHei UI", 8.2F, FontStyle.Bold, GraphicsUnit.Point);
            windowLabel.ForeColor = Color.FromArgb(226, 233, 241);
            windowLabel.BackColor = Color.Transparent;
            windowLabel.Text = UiLanguage.T("下载窗口", "Download window");
            windowCard.Controls.Add(windowLabel);

            fromInput = new SetupInput();
            fromInput.Location = new Point(140, 8);
            fromInput.Size = new Size(44, 28);
            fromInput.Font = new Font("Microsoft YaHei UI", 8.6F, FontStyle.Regular, GraphicsUnit.Point);
            fromInput.Text = policy.DownloadFromHour.ToString(CultureInfo.InvariantCulture);
            windowCard.Controls.Add(fromInput);

            dashLabel = new Label();
            dashLabel.AutoSize = false;
            dashLabel.Location = new Point(186, 10);
            dashLabel.Size = new Size(16, 24);
            dashLabel.Font = new Font("Microsoft YaHei UI", 8.6F, FontStyle.Bold, GraphicsUnit.Point);
            dashLabel.ForeColor = Color.FromArgb(136, 148, 162);
            dashLabel.BackColor = Color.Transparent;
            dashLabel.Text = "–";
            dashLabel.TextAlign = ContentAlignment.MiddleCenter;
            windowCard.Controls.Add(dashLabel);

            toInput = new SetupInput();
            toInput.Location = new Point(204, 8);
            toInput.Size = new Size(44, 28);
            toInput.Font = new Font("Microsoft YaHei UI", 8.6F, FontStyle.Regular, GraphicsUnit.Point);
            toInput.Text = policy.DownloadToHour.ToString(CultureInfo.InvariantCulture);
            windowCard.Controls.Add(toInput);

            var hourLabel = new Label();
            hourLabel.AutoSize = false;
            hourLabel.Location = new Point(252, 10);
            hourLabel.Size = new Size(40, 24);
            hourLabel.Font = new Font("Microsoft YaHei UI", 7.8F, FontStyle.Regular, GraphicsUnit.Point);
            hourLabel.ForeColor = Color.FromArgb(126, 139, 153);
            hourLabel.BackColor = Color.Transparent;
            hourLabel.Text = UiLanguage.T("时", "h");
            windowCard.Controls.Add(hourLabel);

            // Restart toggle.
            restartCard = new CardPanel();
            restartCard.Location = new Point(18, 272);
            restartCard.Size = new Size(344, 44);
            restartCard.BackColor = Color.FromArgb(19, 25, 33);
            restartCard.BorderColor = Color.FromArgb(40, 51, 63);
            restartCard.Radius = 12;
            Controls.Add(restartCard);

            var restartLabel = new Label();
            restartLabel.AutoSize = false;
            restartLabel.Location = new Point(16, 10);
            restartLabel.Size = new Size(160, 24);
            restartLabel.Font = new Font("Microsoft YaHei UI", 8.2F, FontStyle.Bold, GraphicsUnit.Point);
            restartLabel.ForeColor = Color.FromArgb(226, 233, 241);
            restartLabel.BackColor = Color.Transparent;
            restartLabel.Text = UiLanguage.T("更新后重启服务", "Restart after update");
            restartCard.Controls.Add(restartLabel);

            restartOffButton = MakeModeButton(UiLanguage.T("否", "No"), 200, 8, 64);
            restartOffButton.Click += delegate { SetRestart(false); };
            restartCard.Controls.Add(restartOffButton);

            restartOnButton = MakeModeButton(UiLanguage.T("是", "Yes"), 272, 8, 64);
            restartOnButton.Click += delegate { SetRestart(true); };
            restartCard.Controls.Add(restartOnButton);

            statusLabel = new Label();
            statusLabel.AutoSize = false;
            statusLabel.Location = new Point(20, 322);
            statusLabel.Size = new Size(340, 18);
            statusLabel.Font = new Font("Microsoft YaHei UI", 7.2F, FontStyle.Regular, GraphicsUnit.Point);
            statusLabel.ForeColor = Color.FromArgb(219, 132, 132);
            statusLabel.BackColor = Color.Transparent;
            statusLabel.TextAlign = ContentAlignment.MiddleLeft;
            Controls.Add(statusLabel);

            var cancel = MakeButton(UiLanguage.T("取消", "Cancel"), 206, 344, 74, 28, false);
            cancel.Click += delegate
            {
                DialogResult = DialogResult.Cancel;
                Close();
            };
            Controls.Add(cancel);

            var save = MakeButton(UiLanguage.T("保存", "Save"), 288, 344, 74, 28, true);
            save.Click += delegate { SaveAndClose(); };
            Controls.Add(save);

            // ClientSize is 320 but the footer sits at 344; extend it so the
            // buttons are not clipped.
            ClientSize = new Size(380, 384);

            SetEnabled(policy.Enabled);
            SetScope(policy.ModelScope);
            SetRestart(policy.RestartAfterUpdate);

            Shown += delegate
            {
                if (policy.Enabled)
                {
                    fromInput.Focus();
                    fromInput.SelectionStart = 0;
                    fromInput.SelectionLength = fromInput.Text.Length;
                }
                else
                {
                    offButton.Focus();
                }
            };
        }

        private void SetEnabled(bool enabled)
        {
            statusLabel.Text = "";
            StyleModeButton(offButton, !enabled);
            StyleModeButton(engineButton, enabled);
            scopeCardVisible(enabled);
            windowCardVisible(enabled);
            restartCardVisible(enabled);
            fromInput.Enabled = enabled;
            toInput.Enabled = enabled;
            if (enabled)
            {
                fromInput.Focus();
                fromInput.SelectionStart = 0;
                fromInput.SelectionLength = fromInput.Text.Length;
            }
        }

        private void SetScope(AutoUpdateModelScope scope)
        {
            policy.ModelScope = scope;
            StyleModeButton(selectedButton, scope == AutoUpdateModelScope.Selected);
            StyleModeButton(installedButton, scope == AutoUpdateModelScope.Installed);
            if (selectedButton != null) selectedButton.Invalidate();
            if (installedButton != null) installedButton.Invalidate();
        }

        private void SetRestart(bool restart)
        {
            policy.RestartAfterUpdate = restart;
            StyleModeButton(restartOffButton, !restart);
            StyleModeButton(restartOnButton, restart);
        }

        private void scopeCardVisible(bool enabled)
        {
            scopeCard.Enabled = enabled;
        }

        private void windowCardVisible(bool enabled)
        {
            windowCard.Enabled = enabled;
        }

        private void restartCardVisible(bool enabled)
        {
            restartCard.Enabled = enabled;
        }

        private static void StyleModeButton(FlatButton button, bool selected)
        {
            button.NormalBack = selected
                ? Color.FromArgb(146, 178, 214) : Color.FromArgb(29, 37, 46);
            button.HoverBack = selected
                ? Color.FromArgb(168, 196, 226) : Color.FromArgb(42, 53, 65);
            button.PressedBack = selected
                ? Color.FromArgb(124, 158, 196) : Color.FromArgb(23, 30, 38);
            button.BorderColor = selected
                ? Color.Transparent : Color.FromArgb(44, 55, 68);
            button.ForeColor = selected
                ? Color.FromArgb(16, 22, 30) : Color.FromArgb(190, 200, 211);
            button.Invalidate();
        }

        private void SaveAndClose()
        {
            int from;
            int to;
            if (!int.TryParse(fromInput.Text.Trim(), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out from) ||
                from < 0 || from > 23)
            {
                statusLabel.Text = UiLanguage.T("下载窗口起始应为 0–23。",
                    "Window start must be 0-23.");
                return;
            }
            if (!int.TryParse(toInput.Text.Trim(), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out to) ||
                to < 0 || to > 23)
            {
                statusLabel.Text = UiLanguage.T("下载窗口结束应为 0–23。",
                    "Window end must be 0-23.");
                return;
            }

            policy.DownloadFromHour = from;
            policy.DownloadToHour = to;
            try
            {
                policy.Save();
            }
            catch (Exception ex)
            {
                statusLabel.Text = ex.Message;
                return;
            }

            DialogResult = DialogResult.OK;
            Close();
        }

        private FlatButton MakeModeButton(string text, int x, int y, int w)
        {
            var button = new FlatButton();
            button.Text = text;
            button.Location = new Point(x, y);
            button.Size = new Size(w, 28);
            button.Font = new Font("Microsoft YaHei UI", 8.1F, FontStyle.Bold, GraphicsUnit.Point);
            button.BackColor = Color.Transparent;
            button.Cursor = Cursors.Hand;
            return button;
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
                button.NormalBack = Color.FromArgb(146, 178, 214);
                button.HoverBack = Color.FromArgb(168, 196, 226);
                button.PressedBack = Color.FromArgb(124, 158, 196);
                button.BorderColor = Color.Transparent;
                button.ForeColor = Color.FromArgb(16, 22, 30);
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
    }
}