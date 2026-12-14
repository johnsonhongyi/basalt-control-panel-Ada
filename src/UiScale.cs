using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace BasaltLauncher
{
    internal static class UiScale
    {
        internal static float Fit(int dpi, Size design, Size available)
        {
            float requested = dpi / 96f;
            return Math.Min(requested, Math.Min(
                Math.Max(1, available.Width) / (float)design.Width,
                Math.Max(1, available.Height) / (float)design.Height));
        }

        internal static float For(Control control)
        {
            var form = control.FindForm() as ScaledForm;
            return form == null ? 1f : form.EffectiveScale;
        }

        internal static Font FontFor(Control control, Font designFont)
        {
            var form = control.FindForm() as ScaledForm;
            return form == null ? designFont : form.ScaledFont(designFont);
        }

        internal static Font CreateFont(string family, float points, FontStyle style, float scale)
        {
            return new Font(family, points * (96f / 72f) * scale, style, GraphicsUnit.Pixel);
        }

        internal static int Dpi(Control control)
        {
            try
            {
                int dpi = GetDpiForWindow(control.Handle);
                if (dpi > 0)
                {
                    return dpi;
                }
            }
            catch (EntryPointNotFoundException)
            {
            }
            return Math.Max(96, control.DeviceDpi);
        }

        [DllImport("user32.dll")]
        private static extern int GetDpiForWindow(IntPtr hwnd);
    }

    internal abstract class ScaledForm : Form
    {
        private readonly List<ControlLayout> layouts = new List<ControlLayout>();
        private Dictionary<Font, Font> fonts = new Dictionary<Font, Font>();
        private Size designSize;
        private Font designFont;
        private bool refreshQueued;
        private bool fitPositionOnRefresh;
        private bool applyingScale;
        private bool windowShown;
        private int layoutEpoch;
        // Last window position saved on close, restored on the next open.
        // Null when no position has ever been saved, in which case the
        // default centring applies. See WindowPositionKey for the ini key.
        private Point? savedPosition;
        internal float EffectiveScale { get; private set; }

        /// <summary>
        /// The control_prefs.ini key this window's position is stored under.
        /// Defaults to the concrete form type name so every window keeps its
        /// own spot; override only when two forms should share a position.
        /// </summary>
        protected virtual string WindowPositionKey
        {
            get { return GetType().Name; }
        }

        protected ScaledForm()
        {
            EffectiveScale = 1f;
            SetStyle(ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.ResizeRedraw, true);
            DoubleBuffered = true;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                // Compose the whole window instead of letting each child
                // paint directly to the screen. This removes the one-frame
                // tearing, stray old text and overlapping leftovers that show
                // up while scaled layouts and status values are replaced.
                cp.ExStyle |= 0x02000000;
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            UiMotion.DisableWindowTransitions(Handle);
            ApplyDarkTitleBar();
        }

        private void ApplyDarkTitleBar()
        {
            try
            {
                int enabled = 1;
                // Windows 10 20H1+; 19 is the older fallback.
                if (DwmSetWindowAttribute(Handle, 20, ref enabled, sizeof(int)) != 0)
                {
                    DwmSetWindowAttribute(Handle, 19, ref enabled, sizeof(int));
                }

                // Windows 11: match the non-client caption and text to the
                // dark app surface so sub-windows do not flash a white bar.
                int caption = ColorTranslator.ToWin32(Color.FromArgb(12, 16, 22));
                DwmSetWindowAttribute(Handle, 35, ref caption, sizeof(int));
                int captionText = ColorTranslator.ToWin32(Color.FromArgb(235, 239, 244));
                DwmSetWindowAttribute(Handle, 36, ref captionText, sizeof(int));
                int border = ColorTranslator.ToWin32(Color.FromArgb(32, 40, 50));
                DwmSetWindowAttribute(Handle, 34, ref border, sizeof(int));
                // Make sure the dark non-client attributes are committed
                // before the first visible frame reaches the compositor.
                DwmFlush();
            }
            catch
            {
            }
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        [DllImport("dwmapi.dll")]
        private static extern int DwmFlush();

        protected override void OnLoad(EventArgs e)
        {
            if (designFont == null)
            {
                designSize = ClientSize;
                designFont = Font;
                CaptureLayout(this);
                savedPosition = ReadSavedPosition();
                ApplyUiScale(Owner ?? this, true, null, null);
            }
            base.OnLoad(e);
        }

        // Reads this window's last position from control_prefs.ini. Returns
        // null when nothing was saved (first run) or the value is malformed,
        // so the caller falls back to centring.
        private Point? ReadSavedPosition()
        {
            try
            {
                string raw = LauncherStorage.ReadValue(
                    LauncherStorage.PrefsReadPath, "window_pos_" + WindowPositionKey);
                if (string.IsNullOrWhiteSpace(raw))
                {
                    return null;
                }
                string[] parts = raw.Split(',');
                if (parts.Length != 2)
                {
                    return null;
                }
                int x, y;
                if (!int.TryParse(parts[0].Trim(), out x) ||
                    !int.TryParse(parts[1].Trim(), out y))
                {
                    return null;
                }
                return new Point(x, y);
            }
            catch
            {
                return null;
            }
        }

        // Writes the current window position so the next open restores it.
        // Called on close; a failed write is harmless (the next open just
        // centres). Minimized/maximized windows store their restore bounds.
        private void SavePosition()
        {
            try
            {
                Rectangle bounds = WindowState == FormWindowState.Normal
                    ? Bounds : RestoreBounds;
                LauncherStorage.WriteValue(LauncherStorage.PrefsWritePath,
                    "window_pos_" + WindowPositionKey,
                    bounds.X.ToString(CultureInfo.InvariantCulture) + "," +
                    bounds.Y.ToString(CultureInfo.InvariantCulture));
            }
            catch
            {
            }
        }

        protected override void OnShown(EventArgs e)
        {
            // The first layout pass publishes one complete frame. Any queued
            // location/DPI refresh from before the window appeared must not
            // re-run after it is visible, otherwise the window visibly jumps
            // or repaints immediately after opening.
            layoutEpoch++;
            refreshQueued = false;
            fitPositionOnRefresh = false;
            windowShown = true;
            base.OnShown(e);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // Persist the spot the user left the window at so the next open
            // restores it. Saving on close (not on every move) keeps the ini
            // write to one per session and captures the final, settled
            // position rather than an intermediate drag frame.
            SavePosition();
            base.OnFormClosing(e);
        }

        internal Font ScaledFont(Font source)
        {
            if (designFont == null)
            {
                return source;
            }

            Font result;
            if (!fonts.TryGetValue(source, out result))
            {
                result = UiScale.CreateFont(source.Name, source.SizeInPoints, source.Style, EffectiveScale);
                fonts.Add(source, result);
            }
            return result;
        }

        private void CaptureLayout(Control parent)
        {
            foreach (Control child in parent.Controls)
            {
                layouts.Add(new ControlLayout(child, child.Font.Equals(parent.Font) ? null : child.Font));
                if (!(child is SetupInput))
                {
                    CaptureLayout(child);
                }
            }
        }

        internal void RefreshUiScale()
        {
            RefreshUiScale(false);
        }

        private void RefreshUiScale(bool fitPosition)
        {
            if (designFont != null && IsHandleCreated && WindowState != FormWindowState.Minimized)
            {
                ApplyUiScale(this, false, null, fitPosition ? (Point?)Location : null);
            }
        }

        private void ApplyUiScale(Control monitorSource, bool initial, int? newDpi, Point? suggestedLocation)
        {
            Rectangle work = Screen.FromControl(monitorSource).WorkingArea;
            Size chrome = SizeFromClientSize(Size.Empty);
            var available = new Size(work.Width - chrome.Width - 12, work.Height - chrome.Height - 12);
            float scale = UiScale.Fit(newDpi ?? UiScale.Dpi(monitorSource), designSize, available);
            bool sizeChanged = initial || Math.Abs(scale - EffectiveScale) > 0.0001f;
            if (!sizeChanged && !suggestedLocation.HasValue)
            {
                return;
            }

            applyingScale = true;
            try
            {
                // Drop the window's minimum-size floor for the duration of a
                // rescale. A stale MinimumSize (snapshotted at the old scale)
                // would clamp the freshly computed smaller ClientSize right
                // back up — the form could never shrink onto a smaller
                // monitor or a remote-desktop session. The owning form
                // reinstalls a scale-correct floor from its resize handler.
                MinimumSize = Size.Empty;
                if (sizeChanged)
                {
                    RescaleControls(scale);
                }

                if (initial)
                {
                    if (savedPosition.HasValue)
                    {
                        // A previously saved spot wins over centring; the
                        // clamp below still pulls it back on-screen if the
                        // monitor layout changed since it was saved.
                        suggestedLocation = savedPosition;
                    }
                    else if (Owner != null)
                    {
                        CenterToParent();
                    }
                    else
                    {
                        CenterToScreen();
                    }
                    // WinForms would otherwise apply StartPosition once more
                    // when the handle becomes visible, moving the freshly
                    // scaled window a second time. We have just placed it.
                    StartPosition = FormStartPosition.Manual;
                }

                Point origin = suggestedLocation ?? Location;
                Location = new Point(
                    Math.Max(work.Left, Math.Min(origin.X, work.Right - Width)),
                    Math.Max(work.Top, Math.Min(origin.Y, work.Bottom - Height)));
            }
            finally
            {
                applyingScale = false;
            }
        }

        private void RescaleControls(float scale)
        {
            var previousFonts = fonts;
            fonts = new Dictionary<Font, Font>();
            EffectiveScale = scale;
            SuspendLayout();
            foreach (ControlLayout layout in layouts)
            {
                layout.Control.SuspendLayout();
            }
            try
            {
                Font = ScaledFont(designFont);
                ClientSize = new Size(Pixels(designSize.Width, scale), Pixels(designSize.Height, scale));
                foreach (ControlLayout layout in layouts)
                {
                    layout.Apply(this, scale);
                }
            }
            finally
            {
                for (int i = layouts.Count - 1; i >= 0; i--)
                {
                    layouts[i].Control.ResumeLayout(true);
                }
                ResumeLayout(true);
                DisposeFonts(previousFonts);
            }
            // Reinstall the minimum-size floor at the NEW scale: the window
            // may be dragged no smaller than the design size as it is
            // currently rendered. (The old code snapshotted MinimumSize =
            // Size once when the window opened, so after a DPI change,
            // resolution switch or remote-desktop reconnect the stale huge
            // floor clamped the freshly shrunk window — the "huge, unusable
            // window" report.)
            MinimumSize = SizeFromClientSize(designSize);
            Invalidate(true);
            OnUiScaleApplied();
        }

        /// <summary>
        /// Called after every control has its final scaled bounds. Subclasses
        /// that own scroll ranges or dynamic layout must recompute them here;
        /// OnResize fires while the controls are still being resized.
        /// </summary>
        protected virtual void OnUiScaleApplied()
        {
        }

        protected override void OnLocationChanged(EventArgs e)
        {
            base.OnLocationChanged(e);
            QueueScaleRefresh(false);
        }

        private void QueueScaleRefresh(bool fitPosition)
        {
            if (!windowShown || applyingScale || designFont == null ||
                !IsHandleCreated || IsDisposed)
            {
                return;
            }
            fitPositionOnRefresh |= fitPosition;
            if (refreshQueued)
            {
                return;
            }
            refreshQueued = true;
            int epoch = layoutEpoch;
            BeginInvoke(new Action(delegate
            {
                if (epoch != layoutEpoch || !windowShown)
                {
                    return;
                }
                bool fit = fitPositionOnRefresh;
                fitPositionOnRefresh = false;
                refreshQueued = false;
                RefreshUiScale(fit);
            }));
        }

        protected override void WndProc(ref Message message)
        {
            const int dpiChanged = 0x02E0;
            const int displayChanged = 0x007E;
            const int settingChanged = 0x001A;
            if (message.Msg == dpiChanged && designFont != null && !applyingScale &&
                WindowState != FormWindowState.Minimized)
            {
                int dpi = (int)(message.WParam.ToInt64() & 0xffff);
                Point location = new Point(Marshal.ReadInt32(message.LParam), Marshal.ReadInt32(message.LParam, 4));
                ApplyUiScale(this, false, dpi, location);
                QueueScaleRefresh(false);
                message.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref message);
            if (message.Msg == displayChanged || message.Msg == settingChanged)
            {
                QueueScaleRefresh(true);
            }
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                DisposeFonts(fonts);
            }
        }

        private static void DisposeFonts(Dictionary<Font, Font> cachedFonts)
        {
            foreach (Font font in cachedFonts.Values)
            {
                font.Dispose();
            }
            cachedFonts.Clear();
        }

        private static int Pixels(int value, float scale)
        {
            return (int)Math.Round(value * scale);
        }

        private sealed class ControlLayout
        {
            internal readonly Control Control;
            private readonly Rectangle bounds;
            private readonly Padding margin;
            private readonly Font font;
            private readonly int radius;

            internal ControlLayout(Control control, Font font)
            {
                Control = control;
                bounds = control.Bounds;
                margin = control.Margin;
                this.font = font;
                var card = control as CardPanel;
                radius = card == null ? 0 : card.Radius;
            }

            internal void Apply(ScaledForm form, float scale)
            {
                if (font != null)
                {
                    Control.Font = form.ScaledFont(font);
                }
                Control.Margin = new Padding(Pixels(margin.Left, scale), Pixels(margin.Top, scale),
                    Pixels(margin.Right, scale), Pixels(margin.Bottom, scale));
                var card = Control as CardPanel;
                if (card != null)
                {
                    card.Radius = Math.Max(1, Pixels(radius, scale));
                }
                if (Control.Dock == DockStyle.Top || Control.Dock == DockStyle.Bottom)
                {
                    Control.Height = Pixels(bounds.Height, scale);
                }
                else if (Control.Dock == DockStyle.None)
                {
                    Control.SetBounds(Pixels(bounds.Left, scale), Pixels(bounds.Top, scale),
                        Pixels(bounds.Width, scale), Pixels(bounds.Height, scale));
                }
                var input = Control as SetupInput;
                if (input != null)
                {
                    input.RefreshLayout();
                }
            }
        }
    }
}
