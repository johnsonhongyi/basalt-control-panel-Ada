using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace BasaltLauncher
{
    /// <summary>
    /// Floating progress card drawn on top of the environment card. The amber
    /// ring makes it read as a floating surface rather than as part of the
    /// card underneath; the close button only hides it, installation keeps
    /// running and the compact status line can bring it back.
    /// </summary>
    internal sealed class SetupProgressPanel : CardPanel
    {
        private readonly Label titleLabel;
        private readonly Label percentLabel;
        private readonly Label statusDot;
        private readonly Label headerLabel;
        private readonly Label detailLabel;
        private readonly Label hintLabel;
        private readonly Label previousLabel;
        private readonly Label footerLabel;
        private readonly Label failureHint;
        private readonly FlatButton closeButton;
        private readonly SetupProgressBar bar;
        private readonly FlatButton retryButton;
        private readonly FlatButton dismissButton;
        private readonly FlatButton pauseButton;
        private readonly FlatButton cancelButton;
        private readonly ToolTip tip;
        private bool failed;
        private bool paused;
        private bool pausable;

        internal event EventHandler RetryRequested;
        internal event EventHandler DismissRequested;
        internal event EventHandler CloseRequested;
        internal event EventHandler PauseRequested;
        internal event EventHandler ResumeRequested;
        internal event EventHandler CancelRequested;

        internal SetupProgressPanel()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.UserPaint, true);
            BackColor = Color.FromArgb(25, 32, 42);
            FillColor = Color.FromArgb(25, 32, 42);
            BorderColor = Color.FromArgb(58, 71, 87);
            Radius = 14;
            Size = new Size(520, 200);
            Visible = false;

            statusDot = MakeLabel(this, "●", 10, 7, 12, 18, 7.2F, false,
                Color.FromArgb(216, 162, 82));
            statusDot.TextAlign = ContentAlignment.MiddleCenter;

            titleLabel = MakeLabel(this, "配置进度", 24, 7, 120, 18, 7.0F, false,
                Color.FromArgb(138, 152, 166));

            percentLabel = MakeLabel(this, "", 330, 7, 146, 18, 7.4F, true,
                Color.FromArgb(226, 176, 96));
            percentLabel.TextAlign = ContentAlignment.MiddleRight;

            closeButton = new FlatButton();
            closeButton.Location = new Point(478, 4);
            closeButton.Size = new Size(30, 30);
            closeButton.Text = "✕";
            closeButton.Font = new Font("Microsoft YaHei UI", 9.0F, FontStyle.Regular,
                GraphicsUnit.Point);
            closeButton.NormalBack = Color.FromArgb(38, 48, 60);
            closeButton.HoverBack = Color.FromArgb(54, 66, 80);
            closeButton.PressedBack = Color.FromArgb(30, 39, 49);
            closeButton.BorderColor = Color.FromArgb(55, 67, 81);
            closeButton.ForeColor = Color.FromArgb(196, 207, 219);
            closeButton.ShowFocusCue = false;
            closeButton.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            closeButton.Click += delegate
            {
                EventHandler handler = CloseRequested;
                if (handler != null) handler(this, EventArgs.Empty);
            };
            Controls.Add(closeButton);
            tip = new ToolTip();
            tip.SetToolTip(closeButton, "关闭进度窗口，安装会继续在后台进行");

            // The header owns y=28..58. The status row above ends at y=25,
            // so a header starting at 24 overlapped it by 2px and the
            // wrapped header text landed on the title. 30px is two lines at
            // 8.8F with a 2px breathing gap; the bar below starts at 60.
            headerLabel = MakeLabel(this, "", 12, 28, 460, 30, 8.8F, true,
                Color.FromArgb(242, 246, 250));
            headerLabel.AutoEllipsis = false;
            headerLabel.TextAlign = ContentAlignment.MiddleLeft;

            bar = new SetupProgressBar();
            bar.Location = new Point(12, 62);
            bar.Size = new Size(496, 6);
            Controls.Add(bar);

            // Each body label is 30px: at 30/24/18 the wrapped text of one
            // label reached into the next label's box (detail 72..102 vs
            // hint 104, hint 104..128 vs previous 132 left no clearance at
            // all once a line wrapped). 30px with 2px gaps keeps every band
            // disjoint and still fits between y=72 and the action row at 164
            // (72..102..134..164).
            detailLabel = MakeLabel(this, "", 12, 72, 496, 30, 7.2F, false,
                Color.FromArgb(190, 201, 213));
            detailLabel.AutoEllipsis = false;

            hintLabel = MakeLabel(this, "", 12, 104, 496, 30, 7.2F, false,
                Color.FromArgb(224, 180, 114));
            hintLabel.AutoEllipsis = false;

            previousLabel = MakeLabel(this, "", 12, 136, 496, 28, 7.0F, false,
                Color.FromArgb(122, 137, 153));
            previousLabel.AutoEllipsis = false;

            footerLabel = MakeLabel(this, "关闭窗口后任务继续在后台运行", 12, 164, 296, 16,
                6.8F, false, Color.FromArgb(104, 118, 132));

            failureHint = MakeLabel(this, "详细记录已写入运行日志", 12, 164, 168, 16,
                6.8F, false, Color.FromArgb(104, 118, 132));
            failureHint.Visible = false;

            retryButton = MakeButton("重试", 188, 164, 74);
            retryButton.Font = new Font("Microsoft YaHei UI", 8.2F, FontStyle.Bold,
                GraphicsUnit.Point);
            retryButton.NormalBack = Color.FromArgb(240, 166, 58);
            retryButton.HoverBack = Color.FromArgb(247, 183, 89);
            retryButton.PressedBack = Color.FromArgb(219, 148, 46);
            retryButton.BorderColor = Color.Transparent;
            retryButton.ForeColor = Color.FromArgb(27, 20, 9);
            retryButton.Click += delegate
            {
                EventHandler handler = RetryRequested;
                if (handler != null) handler(this, EventArgs.Empty);
            };

            dismissButton = MakeButton("返回", 272, 164, 60);
            dismissButton.Click += delegate
            {
                EventHandler handler = DismissRequested;
                if (handler != null) handler(this, EventArgs.Empty);
            };

            pauseButton = MakeButton("暂停", 318, 164, 86);
            pauseButton.NormalBack = Color.FromArgb(33, 43, 55);
            pauseButton.HoverBack = Color.FromArgb(48, 61, 76);
            pauseButton.PressedBack = Color.FromArgb(27, 35, 45);
            pauseButton.BorderColor = Color.FromArgb(58, 73, 90);
            pauseButton.ForeColor = Color.FromArgb(206, 216, 228);
            pauseButton.Click += delegate
            {
                if (paused)
                {
                    EventHandler resume = ResumeRequested;
                    if (resume != null) resume(this, EventArgs.Empty);
                }
                else
                {
                    EventHandler pause = PauseRequested;
                    if (pause != null) pause(this, EventArgs.Empty);
                }
            };

            cancelButton = MakeButton("取消", 412, 164, 84);
            cancelButton.NormalBack = Color.FromArgb(38, 31, 33);
            cancelButton.HoverBack = Color.FromArgb(58, 42, 44);
            cancelButton.PressedBack = Color.FromArgb(30, 24, 26);
            cancelButton.BorderColor = Color.FromArgb(74, 52, 55);
            cancelButton.ForeColor = Color.FromArgb(210, 158, 158);
            cancelButton.Click += delegate
            {
                EventHandler handler = CancelRequested;
                if (handler != null) handler(this, EventArgs.Empty);
            };
            closeButton.BringToFront();
        }

        internal void ShowSnapshot(SetupProgressSnapshot snapshot)
        {
            if (snapshot == null) return;
            ShowContent(snapshot.Header, snapshot.Detail, snapshot.Hint,
                snapshot.Previous, snapshot.BarPercent, snapshot.Failed, snapshot.Completed,
                snapshot.Failed);
        }

        internal void ShowWait(string header, string detail)
        {
            ShowContent(header, detail, null, null, null, false, false, false);
        }

        internal void ShowContent(string header, string detail, string hint, string previous,
            int? percent, bool failed, bool completed, bool showFailureActions)
        {
            this.failed = failed;
            if (!failed && !completed)
            {
                // A fresh progress update means the operation is running again.
                paused = false;
            }
            titleLabel.Text = failed ? "配置失败"
                : (completed ? "配置完成" : (paused ? "已暂停" : "配置进度"));
            titleLabel.ForeColor = failed
                ? Color.FromArgb(214, 132, 132)
                : (completed ? Color.FromArgb(120, 200, 160)
                    : (paused ? Color.FromArgb(226, 180, 108) : Color.FromArgb(138, 152, 166)));
            statusDot.ForeColor = failed
                ? Color.FromArgb(232, 110, 110)
                : (completed ? Color.FromArgb(78, 211, 154)
                    : (paused ? Color.FromArgb(226, 180, 108) : Color.FromArgb(216, 162, 82)));
            percentLabel.Text = percent.HasValue
                ? (failed ? "失败 · " : "") + percent.Value + "%"
                : "";
            percentLabel.ForeColor = failed
                ? Color.FromArgb(232, 138, 138)
                : (completed ? Color.FromArgb(78, 211, 154) : Color.FromArgb(226, 176, 96));
            headerLabel.Text = TrimPercentSuffix(header);
            headerLabel.ForeColor = failed
                ? Color.FromArgb(232, 138, 138)
                : (completed ? Color.FromArgb(78, 211, 154) : Color.FromArgb(242, 246, 250));
            detailLabel.Text = detail ?? "";
            detailLabel.Visible = !string.IsNullOrWhiteSpace(detail);
            hintLabel.Text = hint ?? "";
            hintLabel.Visible = !string.IsNullOrWhiteSpace(hint);
            previousLabel.Text = previous ?? "";
            previousLabel.Visible = !string.IsNullOrWhiteSpace(previous);
            retryButton.Visible = showFailureActions;
            dismissButton.Visible = showFailureActions;
            footerLabel.Visible = !showFailureActions;
            failureHint.Visible = showFailureActions;
            footerLabel.Text = completed
                ? "配置已完成，窗口即将关闭"
                : (paused ? "已暂停，下载进度会保留" : "关闭窗口后任务继续在后台运行");
            pauseButton.Visible = !failed && !completed && pausable;
            cancelButton.Visible = !failed && !completed && pausable;
            pauseButton.Text = paused ? "继续" : "暂停";
            bar.ShowProgress(percent);
            bar.Visible = true;
            bar.FailureTint = failed;
            Visible = true;
            Invalidate();
        }

        internal void SetPausable(bool value)
        {
            pausable = value;
            pauseButton.Visible = value && !failed;
            cancelButton.Visible = value && !failed;
        }

        internal void SetPaused(bool value)
        {
            paused = value;
            pauseButton.Text = value ? "继续" : "暂停";
            if (value)
            {
                titleLabel.Text = "已暂停";
                titleLabel.ForeColor = Color.FromArgb(226, 180, 108);
                footerLabel.Text = "已暂停，下载进度会保留";
            }
            pauseButton.Visible = pausable && !failed;
            cancelButton.Visible = pausable && !failed;
            Invalidate();
        }

        internal void HidePanel()
        {
            Visible = false;
            retryButton.Visible = false;
            dismissButton.Visible = false;
            pauseButton.Visible = false;
            cancelButton.Visible = false;
            failureHint.Visible = false;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            // A slim warm rail instead of an all-round amber ring: it keeps
            // the floating card recognisable without boxing it in yellow.
            Rectangle rail = new Rectangle(2, 18, 3, 26);
            using (GraphicsPath path = Rounded(rail, 1))
            using (var brush = new SolidBrush(Color.FromArgb(214, 158, 78)))
            {
                e.Graphics.FillPath(brush, path);
            }
            using (var highlight = new Pen(Color.FromArgb(30, 235, 240, 246), 1f))
            {
                e.Graphics.DrawLine(highlight, Radius + 8, 2, Width - Radius - 8, 2);
            }
        }

        private static string TrimPercentSuffix(string text)
        {
            if (string.IsNullOrEmpty(text) || !text.EndsWith("%", StringComparison.Ordinal))
            {
                return text ?? "";
            }
            int index = text.LastIndexOf("约 ", StringComparison.Ordinal);
            if (index > 0)
            {
                return text.Substring(0, index).TrimEnd();
            }
            return text;
        }

        private static Label MakeLabel(Control parent, string text, int x, int y, int width,
            int height, float size, bool bold, Color color)
        {
            var label = new Label();
            label.AutoSize = false;
            label.Location = new Point(x, y);
            label.Size = new Size(width, height);
            label.Font = new Font("Microsoft YaHei UI", size,
                bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Point);
            label.ForeColor = color;
            label.BackColor = Color.Transparent;
            label.Text = text;
            label.UseMnemonic = false;
            label.TextAlign = ContentAlignment.MiddleLeft;
            parent.Controls.Add(label);
            return label;
        }

        private FlatButton MakeButton(string text, int x, int y, int width)
        {
            var button = new FlatButton();
            button.Text = text;
            button.Location = new Point(x, y);
            button.Size = new Size(width, 30);
            button.Font = new Font("Microsoft YaHei UI", 8.0F, FontStyle.Regular,
                GraphicsUnit.Point);
            button.NormalBack = Color.FromArgb(29, 37, 46);
            button.HoverBack = Color.FromArgb(42, 53, 65);
            button.PressedBack = Color.FromArgb(23, 30, 38);
            button.BorderColor = Color.FromArgb(44, 55, 68);
            button.ForeColor = Color.FromArgb(190, 200, 211);
            button.Visible = false;
            Controls.Add(button);
            return button;
        }

        private static GraphicsPath Rounded(Rectangle bounds, int radius)
        {
            var path = new GraphicsPath();
            int d = Math.Max(2, radius * 2);
            path.AddArc(bounds.Left, bounds.Top, d, d, 180, 90);
            path.AddArc(bounds.Right - d, bounds.Top, d, d, 270, 90);
            path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
            path.AddArc(bounds.Left, bounds.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
}
