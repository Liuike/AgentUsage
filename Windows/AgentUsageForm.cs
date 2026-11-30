using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace AgentUsage.Windows
{
    internal sealed class AgentUsageForm : Form
    {
        public const string Version = BuildInfo.Version;
        private const int CanvasWidth = 360;
        private static readonly int[] RefreshIntervals = { 5, 15, 30, 60, 300, 900, 1800, 3600 };

        private readonly SettingsStore settings;
        private readonly CodexClient codexClient = new CodexClient();
        private readonly AntigravityClient antigravityClient = new AntigravityClient();
        private readonly Dictionary<AiProvider, ProviderState> states = new Dictionary<AiProvider, ProviderState>();
        private readonly Timer refreshTimer = new Timer();
        private readonly Timer updateTimer = new Timer();
        private Dictionary<AiProvider, NotifyIcon> trays = new Dictionary<AiProvider, NotifyIcon>();
        private bool optionsExpanded;
        private string latestVersion;
        private bool updateCheckInProgress;
        private Point logicalMouse = new Point(-100, -100);
        private string hoverText;
        private float scale = 1;
        private ActivityPeriod? previewPeriod;
        private AiProvider selectedProvider = AiProvider.Codex;
        private DateTime lastDeactivatedAt = DateTime.MinValue;
        private AiProvider lastHiddenProvider = AiProvider.Codex;
        private LayoutState layout = new LayoutState();

        public event EventHandler ExitRequested;
        public event EventHandler TrayAppearanceChanged;

        public AgentUsageForm(SettingsStore settings) : this(settings, true) { }

        public AgentUsageForm(SettingsStore settings, bool autoStart)
        {
            this.settings = settings;
            states[AiProvider.Codex] = new ProviderState(AiProvider.Codex);
            states[AiProvider.Gemini] = new ProviderState(AiProvider.Gemini);
            optionsExpanded = settings.OptionsExpanded;

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            DoubleBuffered = true;
            KeyPreview = true;
            BackColor = Color.FromArgb(246, 246, 242);
            Font = new Font("Segoe UI", 12, FontStyle.Regular, GraphicsUnit.Pixel);
            UpdateScaleAndSize();

            refreshTimer.Tick += delegate { RefreshUsage(); };
            ConfigureRefreshTimer();

            MouseMove += HandleMouseMove;
            MouseWheel += HandleMouseWheel;
            MouseLeave += delegate { logicalMouse = new Point(-100, -100); hoverText = null; Invalidate(); };
            MouseUp += HandleMouseUp;
            Deactivate += delegate
            {
                lastDeactivatedAt = DateTime.UtcNow;
                lastHiddenProvider = selectedProvider;
                Hide();
            };
            Shown += delegate { NativeMethods.ConfigureWindow(Handle); };
            KeyDown += delegate(object sender, KeyEventArgs e) { if (e.KeyCode == Keys.Escape) Hide(); };

            SystemEvents.UserPreferenceChanged += HandleUserPreferenceChanged;
            if (autoStart)
            {
                RefreshUsage();
                CheckForUpdates(false);
                updateTimer.Interval = 60 * 60 * 1000;
                updateTimer.Tick += delegate { CheckForUpdates(false); };
                updateTimer.Start();
            }
        }

        public void AttachTrays(Dictionary<AiProvider, NotifyIcon> value)
        {
            trays = value ?? new Dictionary<AiProvider, NotifyIcon>();
            UpdateTrayAppearance();
        }

        public void SetPreviewData()
        {
            var activity = new CodexActivitySnapshot {
                LifetimeTokens = 27200000000,
                PeakDailyTokens = 1950000000,
                CurrentStreakDays = 20,
                LongestStreakDays = 38,
                LongestRunningTurnSeconds = 5420
            };
            DateTime start = DateTime.Today.AddDays(-167);
            var random = new Random(42);
            for (int i = 0; i < 168; i++)
            {
                double trend = 90000000 + i * 3500000;
                double wave = (Math.Sin(i * .31) + 1) * 110000000;
                long tokens = random.NextDouble() < .18 ? 0 : (long)((trend + wave) * (.35 + random.NextDouble()));
                if (i == 157) tokens = 1950000000;
                activity.DailyUsage.Add(new TokenUsageDay { StartDate = start.AddDays(i).ToString("yyyy-MM-dd"), Tokens = tokens });
            }
            states[AiProvider.Codex].Snapshot = new UsageSnapshot {
                Provider = AiProvider.Codex,
                SourceLabel = "Codex",
                Plan = "pro",
                UpdatedAt = DateTime.Now,
                FiveHour = new RateWindow { UsedPercent = 14, WindowMinutes = 300, ResetsAt = DateTime.Now.AddHours(2.4) },
                SevenDay = new RateWindow { UsedPercent = 4, WindowMinutes = 10080, ResetsAt = DateTime.Now.AddDays(3.2) },
                Credits = new CreditSnapshot { HasCredits = false, Unlimited = false },
                AvailableResets = 4,
                Activity = activity
            };
            states[AiProvider.Codex].Error = null;
            states[AiProvider.Codex].IsInstalled = true;

            states[AiProvider.Gemini].Snapshot = new UsageSnapshot {
                Provider = AiProvider.Gemini,
                SourceLabel = "Antigravity",
                Plan = "Google AI Pro",
                AccountEmail = "developer@example.com",
                UpdatedAt = DateTime.Now,
                FiveHour = new RateWindow { UsedPercent = 8, WindowMinutes = 300, Label = "5h", ResetsAt = DateTime.Now.AddHours(3.6) },
                SevenDay = new RateWindow { UsedPercent = 7, WindowMinutes = 10080, Label = "7d", ResetsAt = DateTime.Now.AddDays(4.5) },
                Credits = new CreditSnapshot { Balance = 4250, MonthlyLimit = 5000, HasCredits = true, Unlimited = false, IsPromptCredits = true }
            };
            states[AiProvider.Gemini].Error = null;
            states[AiProvider.Gemini].IsInstalled = true;
            UpdateScaleAndSize();
        }

        public void RenderPreview(string path, AiProvider provider, ActivityPeriod period, bool expanded)
        {
            selectedProvider = provider;
            previewPeriod = period;
            optionsExpanded = expanded;
            UpdateScaleAndSize();
            CreateControl();
            using (var bitmap = new Bitmap(ClientSize.Width, ClientSize.Height))
            {
                DrawToBitmap(bitmap, new Rectangle(Point.Empty, ClientSize));
                bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            }
        }

        public void RenderTrayPreviews(string directory)
        {
            Theme theme = Theme.Current;
            foreach (AiProvider provider in ProviderInfo.All)
            {
                UsageSnapshot providerSnapshot = states[provider].Snapshot;
                foreach (MenuDisplayMode mode in Enum.GetValues(typeof(MenuDisplayMode)))
                {
                    using (Icon icon = TrayIconRenderer.Render(provider, providerSnapshot, MenuMetric.AllLimits, mode, theme, true))
                    using (Bitmap bitmap = icon.ToBitmap())
                    {
                        string fileName = "tray-" + provider.ToString().ToLowerInvariant() + "-" + mode.ToString().ToLowerInvariant() + ".png";
                        bitmap.Save(Path.Combine(directory, fileName), System.Drawing.Imaging.ImageFormat.Png);
                    }
                }
            }

            // Render side-by-side comparison strip of both active rings on dark and light taskbars.
            using (var strip = new Bitmap(220, 96, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            using (Graphics g = Graphics.FromImage(strip))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.FillRectangle(new SolidBrush(Color.FromArgb(30, 31, 36)), 0, 0, 220, 48);
                g.FillRectangle(new SolidBrush(Color.FromArgb(238, 241, 246)), 0, 48, 220, 48);

                RenderStripRow(g, 8, Theme.Dark(), true);
                RenderStripRow(g, 56, Theme.Light(), false);
                strip.Save(Path.Combine(directory, "tray-multi-rings.png"), System.Drawing.Imaging.ImageFormat.Png);
            }
        }

        private void RenderStripRow(Graphics g, int y, Theme theme, bool darkTaskbar)
        {
            MenuDisplayMode[] modes = { MenuDisplayMode.Ring, MenuDisplayMode.RingAndPercentage, MenuDisplayMode.Percentage };
            int x = 10;
            for (int m = 0; m < modes.Length; m++)
            {
                for (int p = 0; p < ProviderInfo.All.Length; p++)
                {
                    AiProvider provider = ProviderInfo.All[p];
                    using (Icon icon = TrayIconRenderer.Render(provider, states[provider].Snapshot, MenuMetric.AllLimits, modes[m], theme, true, darkTaskbar))
                    using (Bitmap bmp = icon.ToBitmap())
                    {
                        g.DrawImage(bmp, x, y, 28, 28);
                        x += 32;
                    }
                }
                x += 8;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                refreshTimer.Dispose();
                updateTimer.Dispose();
                SystemEvents.UserPreferenceChanged -= HandleUserPreferenceChanged;
            }
            base.Dispose(disposing);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                return;
            }
            base.OnFormClosing(e);
        }

        private void HandleUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
        {
            if (IsDisposed) return;
            BeginInvoke((MethodInvoker)delegate { Invalidate(); UpdateTrayAppearance(); });
        }

        private void UpdateScaleAndSize()
        {
            layout = ComputeLayout();
            using (Graphics graphics = CreateGraphics()) scale = Math.Max(1, graphics.DpiX / 96f);
            ClientSize = new Size(
                (int)Math.Ceiling(CanvasWidth * scale),
                (int)Math.Ceiling(layout.TotalHeight * scale));
        }

        public void ShowDefaultProvider()
        {
            List<AiProvider> active = ProviderInfo.ActiveTrayProviders(settings.Providers, states);
            ShowForProvider(active.Count > 0 ? active[0] : AiProvider.Codex);
        }

        public void ToggleForProvider(AiProvider provider)
        {
            if (Visible)
            {
                if (selectedProvider == provider) { Hide(); return; }
                ShowForProvider(provider);
                return;
            }
            if ((DateTime.UtcNow - lastDeactivatedAt).TotalMilliseconds < 250 && lastHiddenProvider == provider)
            {
                return;
            }
            ShowForProvider(provider);
        }

        public void ShowForProvider(AiProvider provider)
        {
            selectedProvider = provider;
            hoverText = null;
            UpdateScaleAndSize();
            PositionNearTaskbar();
            if (!Visible) Show();
            Activate();
            BringToFront();
            NativeMethods.ConfigureWindow(Handle);
            Invalidate();
        }

        private void PositionNearTaskbar()
        {
            Screen screen = Screen.FromPoint(Cursor.Position);
            Rectangle work = screen.WorkingArea;
            int margin = (int)(8 * scale);
            int x = Math.Max(work.Left + margin, work.Right - Width - margin);
            int y = Math.Max(work.Top + margin, work.Bottom - Height - margin);
            Location = new Point(x, y);
        }

        public void RefreshUsage()
        {
            List<AiProvider> tracked = ProviderInfo.Tracked(settings.Providers);
            for (int i = 0; i < tracked.Count; i++)
            {
                RefreshProvider(tracked[i]);
            }
        }

        public void RefreshProvider(AiProvider provider)
        {
            if (!ProviderInfo.IsTracked(settings.Providers, provider)) return;
            ProviderState state = states[provider];
            if (state.Refreshing) return;
            state.Refreshing = true;
            state.Error = null;
            Invalidate();

            System.Threading.Tasks.Task<UsageSnapshot> fetchTask = provider == AiProvider.Gemini
                ? antigravityClient.FetchAsync()
                : codexClient.FetchAsync();

            fetchTask.ContinueWith(task =>
            {
                if (IsDisposed) return;
                BeginInvoke((MethodInvoker)delegate
                {
                    state.Refreshing = false;
                    if (task.IsFaulted)
                    {
                        Exception issue = task.Exception == null ? null : task.Exception.GetBaseException();
                        state.Error = issue == null
                            ? "Unable to fetch " + ProviderInfo.DisplayName(provider) + " usage."
                            : issue.Message;
                        if (provider == AiProvider.Gemini)
                        {
                            // Clear stale Antigravity snapshot if Antigravity stopped running so the tray reflects active apps accurately.
                            state.Snapshot = null;
                        }
                    }
                    else
                    {
                        state.Snapshot = task.Result;
                        state.Error = null;
                        state.IsInstalled = true;
                    }
                    UpdateScaleAndSize();
                    if (Visible) PositionNearTaskbar();
                    UpdateTrayAppearance();
                    Invalidate();
                });
            });
        }

        private bool AnyRefreshing
        {
            get
            {
                foreach (ProviderState state in states.Values)
                {
                    if (state.Refreshing) return true;
                }
                return false;
            }
        }

        private void ConfigureRefreshTimer()
        {
            refreshTimer.Stop();
            refreshTimer.Interval = Math.Max(1000, settings.RefreshSeconds * 1000);
            refreshTimer.Start();
        }

        private LayoutState ComputeLayout()
        {
            var result = new LayoutState();
            float y = 48; // Header height

            AiProvider provider = selectedProvider;
            var section = new ProviderLayout { Provider = provider, Top = y };
            section.RefreshHit = new RectangleF(322, y + 6, 35, 35);
            ProviderState state = states[provider];
            UsageSnapshot snap = state.Snapshot;

            if (provider == AiProvider.Codex)
            {
                float cursor = y + 60;
                int bars = 0;
                if (snap != null && snap.FiveHour != null) { bars++; cursor += 34; }
                if (snap != null && snap.SevenDay != null) { bars++; cursor += 34; }
                if (bars == 0) cursor += 34;

                cursor += 4;
                section.TokensY = cursor;
                cursor += 20;
                section.ResetsY = cursor;
                section.ResetsHoverRect = new RectangleF(12, cursor - 2, 180, 22);
                cursor += 20;

                if (!string.IsNullOrEmpty(state.Error))
                {
                    section.ErrorY = cursor + 2;
                    cursor += 20;
                }

                section.ShowActivityChart = true;
                cursor += 12;
                section.PeriodRect = new RectangleF(12, cursor, 336, 24);
                cursor += 34;
                section.ChartRect = new RectangleF(12, cursor, 336, 91);
                cursor += 102;
                section.Bottom = cursor;
                y = cursor;
            }
            else
            {
                float cursor = y + 60;
                int bars = 0;
                if (snap != null && snap.FiveHour != null) { bars++; cursor += 34; }
                if (snap != null && snap.SevenDay != null) { bars++; cursor += 34; }
                if (snap != null && snap.ExtraWindows.Count > 0)
                {
                    int extraCount = Math.Min(2, snap.ExtraWindows.Count);
                    bars += extraCount;
                    cursor += extraCount * 34;
                }
                if (bars == 0) cursor += 34;

                if (snap != null && snap.Credits != null && snap.Credits.HasCredits)
                {
                    cursor += 4;
                    section.CreditsY = cursor;
                    cursor += 20;
                }
                if (!string.IsNullOrEmpty(state.Error))
                {
                    section.ErrorY = cursor + 2;
                    cursor += 20;
                }
                cursor += 10;
                section.Bottom = cursor;
                y = cursor;
            }

            result.Providers.Add(section);

            result.OptionsDividerY = y;
            result.OptionsHeaderHit = new RectangleF(0, y + 1, CanvasWidth, 43);

            if (optionsExpanded)
            {
                result.ProvidersSegmentRect = new RectangleF(70, y + 53, 278, 27);
                result.MetricSegmentRect = new RectangleF(70, y + 91, 278, 27);
                result.DisplaySegmentRect = new RectangleF(70, y + 129, 278, 27);
                result.RefreshSliderRect = new RectangleF(80, y + 163, 218, 28);
                result.RefreshSliderHit = new RectangleF(75, y + 160, 230, 34);
                result.StartupHit = new RectangleF(0, y + 197, CanvasWidth, 36);
                result.UpdatesHit = new RectangleF(0, y + 233, CanvasWidth, 32);
                result.QuitHit = new RectangleF(0, y + 265, CanvasWidth, 35);
                result.TotalHeight = (int)Math.Ceiling(y + 302);
            }
            else
            {
                result.TotalHeight = (int)Math.Ceiling(y + 44);
            }
            return result;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            layout = ComputeLayout();
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            g.ScaleTransform(scale, scale);
            Theme theme = Theme.Current;
            g.Clear(theme.Background);

            DrawHeader(g, theme);
            DrawDivider(g, theme, 48);

            for (int i = 0; i < layout.Dividers.Count; i++)
                DrawDivider(g, theme, layout.Dividers[i]);

            for (int i = 0; i < layout.Providers.Count; i++)
            {
                ProviderLayout section = layout.Providers[i];
                if (section.Provider == AiProvider.Codex) DrawCodexSection(g, theme, section);
                else DrawGeminiSection(g, theme, section);
            }

            DrawDivider(g, theme, layout.OptionsDividerY);
            DrawOptions(g, theme);
            DrawBorder(g, theme);
            DrawHover(g, theme);
        }

        private void DrawHeader(Graphics g, Theme theme)
        {
            DrawText(g, "AgentUsage", theme.Text, 12, 13, 105, 22, 14, FontStyle.Bold, StringAlignment.Near);
            DrawText(g, "v" + Version, theme.Secondary, 124, 16, 80, 18, 10, FontStyle.Regular, StringAlignment.Near);
            DrawRefreshGlyph(g, theme, new RectangleF(327, 12, 22, 22), AnyRefreshing);
        }

        private void DrawCodexSection(Graphics g, Theme theme, ProviderLayout section)
        {
            ProviderState state = states[AiProvider.Codex];
            UsageSnapshot snap = state.Snapshot;
            float top = section.Top;

            DrawText(g, "Codex", theme.Text, 12, top + 13, 70, 22, 14, FontStyle.Bold, StringAlignment.Near);
            string plan = snap == null || string.IsNullOrEmpty(snap.Plan) ? "" : FriendlyPlan(snap.Plan);
            DrawText(g, plan, theme.Text, 77, top + 16, 105, 18, 10, FontStyle.Regular, StringAlignment.Near);
            string updated = snap != null ? "Updated " + snap.UpdatedAt.ToString("h:mm tt") : state.Refreshing ? "Refreshing..." : "No data";
            DrawText(g, updated, theme.Secondary, 184, top + 16, 139, 18, 10, FontStyle.Regular, StringAlignment.Far);
            DrawRefreshGlyph(g, theme, new RectangleF(327, top + 11, 22, 22), state.Refreshing);

            string streak = "Current streak --  ·  Longest --";
            if (snap != null && snap.Activity != null)
            {
                streak = "Current streak " + Days(snap.Activity.CurrentStreakDays) + "  ·  Longest " + Days(snap.Activity.LongestStreakDays);
            }
            DrawText(g, streak, theme.Secondary, 12, top + 36, 336, 18, 10, FontStyle.Regular, StringAlignment.Near);

            float y = top + 60;
            if (snap != null && snap.FiveHour != null) { DrawUsageBar(g, theme, snap.FiveHour, y, theme.Accent); y += 34; }
            if (snap != null && snap.SevenDay != null) { DrawUsageBar(g, theme, snap.SevenDay, y, theme.Accent); y += 34; }
            if (snap == null || (snap.FiveHour == null && snap.SevenDay == null))
            {
                DrawEmptyUsageBar(g, theme, y);
            }

            CodexActivitySnapshot activity = snap == null ? null : snap.Activity;
            string tokens = activity == null ? "-- all time  ·  -- peak" : TokenSummary(activity);
            DrawText(g, "Tokens", theme.Secondary, 12, section.TokensY, 60, 18, 10, FontStyle.Regular, StringAlignment.Near);
            DrawText(g, tokens, theme.Text, 70, section.TokensY, 278, 18, 10, FontStyle.Regular, StringAlignment.Far);

            string resets = snap != null && snap.AvailableResets.HasValue
                ? "Resets: " + snap.AvailableResets.Value + " available" : "Resets: --";
            DrawText(g, resets, theme.Text, 12, section.ResetsY, 180, 18, 10, FontStyle.Regular, StringAlignment.Near);
            DrawText(g, "Credits: " + DisplayFormatter.Credits(snap == null ? null : snap.Credits),
                theme.Text, 195, section.ResetsY, 153, 18, 10, FontStyle.Regular, StringAlignment.Far);

            if (!string.IsNullOrEmpty(state.Error))
            {
                string compact = state.Error.Length > 75 ? state.Error.Substring(0, 72) + "..." : state.Error;
                DrawText(g, compact, theme.Error, 12, section.ErrorY, 336, 18, 9, FontStyle.Regular, StringAlignment.Near);
            }

            if (section.ShowActivityChart)
            {
                DrawSegments(g, theme, section.PeriodRect, new[] { "Day", "Week", "Cumulative" }, (int)CurrentPeriod);
                DrawChart(g, theme, section.ChartRect, activity, state.Refreshing);
            }
        }

        private void DrawGeminiSection(Graphics g, Theme theme, ProviderLayout section)
        {
            ProviderState state = states[AiProvider.Gemini];
            UsageSnapshot snap = state.Snapshot;
            float top = section.Top;

            DrawText(g, "Gemini", theme.Text, 12, top + 13, 66, 22, 14, FontStyle.Bold, StringAlignment.Near);
            string plan = snap != null && !string.IsNullOrEmpty(snap.Plan)
                ? FriendlyPlan(snap.Plan)
                : "Antigravity";
            DrawText(g, plan, theme.Text, 78, top + 16, 114, 18, 10, FontStyle.Regular, StringAlignment.Near);
            string updated = snap != null ? "Updated " + snap.UpdatedAt.ToString("h:mm tt") : state.Refreshing ? "Refreshing..." : "Not active";
            DrawText(g, updated, theme.Secondary, 188, top + 16, 135, 18, 10, FontStyle.Regular, StringAlignment.Far);
            DrawRefreshGlyph(g, theme, new RectangleF(327, top + 11, 22, 22), state.Refreshing);

            string subtitle = snap != null && !string.IsNullOrEmpty(snap.AccountEmail)
                ? snap.AccountEmail + "  ·  Antigravity"
                : "Local Antigravity";
            DrawText(g, subtitle, theme.Secondary, 12, top + 36, 336, 18, 10, FontStyle.Regular, StringAlignment.Near);

            float y = top + 60;
            int bars = 0;
            if (snap != null && snap.FiveHour != null) { DrawUsageBar(g, theme, snap.FiveHour, y, theme.GeminiAccent); y += 34; bars++; }
            if (snap != null && snap.SevenDay != null) { DrawUsageBar(g, theme, snap.SevenDay, y, theme.GeminiAccent); y += 34; bars++; }
            if (snap != null && snap.ExtraWindows.Count > 0)
            {
                int extraCount = Math.Min(2, snap.ExtraWindows.Count);
                for (int i = 0; i < extraCount; i++)
                {
                    DrawUsageBar(g, theme, snap.ExtraWindows[i], y, theme.GeminiAccent);
                    y += 34;
                    bars++;
                }
            }
            if (bars == 0)
            {
                DrawEmptyUsageBar(g, theme, y);
            }

            if (snap != null && snap.Credits != null && snap.Credits.HasCredits)
            {
                DrawText(g, "Prompt credits", theme.Secondary, 12, section.CreditsY, 130, 18, 10, FontStyle.Regular, StringAlignment.Near);
                DrawText(g, DisplayFormatter.Credits(snap.Credits), theme.Text, 145, section.CreditsY, 203, 18, 10, FontStyle.Regular, StringAlignment.Far);
            }

            if (!string.IsNullOrEmpty(state.Error))
            {
                string compact = state.Error.Length > 75 ? state.Error.Substring(0, 72) + "..." : state.Error;
                DrawText(g, compact, theme.Error, 12, section.ErrorY, 336, 18, 9, FontStyle.Regular, StringAlignment.Near);
            }
        }

        private void DrawUsageBar(Graphics g, Theme theme, RateWindow window, float y, Color accentColor)
        {
            string reset = window.ResetsAt.HasValue ? "Refreshes " + window.ResetsAt.Value.ToString("hh:mm tt, MMM d") : "Refresh time unavailable";
            DrawText(g, window.DurationLabel, theme.Secondary, 12, y, 36, 15, 10, FontStyle.Regular, StringAlignment.Near);
            DrawText(g, reset, theme.Text, 48, y, 202, 15, 10, FontStyle.Regular, StringAlignment.Near);
            DrawText(g, DisplayFormatter.Percent(window.RemainingPercent) + " remaining", theme.Text, 252, y, 96, 15, 10, FontStyle.Regular, StringAlignment.Far);
            RectangleF track = new RectangleF(12, y + 19, 336, 6);
            using (var brush = new SolidBrush(theme.Track)) g.FillRoundedRectangle(brush, track, 3);
            RectangleF fill = track;
            fill.Width *= (float)(window.RemainingPercent / 100.0);
            if (fill.Width > 0) using (var brush = new SolidBrush(accentColor)) g.FillRoundedRectangle(brush, fill, 3);
        }

        private void DrawEmptyUsageBar(Graphics g, Theme theme, float y)
        {
            DrawText(g, "Limits", theme.Secondary, 12, y, 50, 15, 10, FontStyle.Regular, StringAlignment.Near);
            DrawText(g, "-- remaining", theme.Text, 252, y, 96, 15, 10, FontStyle.Regular, StringAlignment.Far);
            using (var brush = new SolidBrush(theme.Track)) g.FillRoundedRectangle(brush, new RectangleF(12, y + 19, 336, 6), 3);
        }

        private void DrawChart(Graphics g, Theme theme, RectangleF bounds, CodexActivitySnapshot activity, bool isRefreshing)
        {
            if (activity == null || activity.DailyUsage.Count == 0)
            {
                DrawText(g, isRefreshing ? "Loading activity…" : "Activity unavailable", theme.Secondary,
                    bounds.X, bounds.Y + 30, bounds.Width, 20, 10, FontStyle.Regular, StringAlignment.Center);
                return;
            }
            switch (CurrentPeriod)
            {
                case ActivityPeriod.Week: DrawWeeklyChart(g, theme, bounds, activity); break;
                case ActivityPeriod.Cumulative: DrawCumulativeChart(g, theme, bounds, activity); break;
                default: DrawHeatmap(g, theme, bounds, activity); break;
            }
        }

        private void DrawHeatmap(Graphics g, Theme theme, RectangleF bounds, CodexActivitySnapshot activity)
        {
            var byDate = new Dictionary<DateTime, long>();
            long maximum = 1;
            foreach (TokenUsageDay item in activity.DailyUsage)
            {
                if (!item.Date.HasValue) continue;
                byDate[item.Date.Value] = item.Tokens;
                maximum = Math.Max(maximum, item.Tokens);
            }
            DateTime latest = activity.DailyUsage[activity.DailyUsage.Count - 1].Date ?? DateTime.Today;
            DateTime end = latest.AddDays(6 - WeekdayMonday(latest)).AddDays(-7 * settings.ChartOffsetWeeks);
            const int columns = 24;
            DateTime start = end.AddDays(-(columns * 7 - 1));
            float labelWidth = 16;
            float cell = Math.Min(11, (bounds.Width - labelWidth - 4) / columns);
            float left = bounds.X + labelWidth;
            float top = bounds.Y + 1;
            DrawText(g, "M", theme.Secondary, bounds.X, top + cell - 5, 12, 12, 8, FontStyle.Regular, StringAlignment.Near);
            DrawText(g, "W", theme.Secondary, bounds.X, top + cell * 3 - 5, 12, 12, 8, FontStyle.Regular, StringAlignment.Near);
            DrawText(g, "F", theme.Secondary, bounds.X, top + cell * 5 - 5, 12, 12, 8, FontStyle.Regular, StringAlignment.Near);
            for (int column = 0; column < columns; column++)
            {
                for (int row = 0; row < 7; row++)
                {
                    DateTime date = start.AddDays(column * 7 + row);
                    long value;
                    byDate.TryGetValue(date, out value);
                    float intensity = value == 0 ? 0 : (float)(0.18 + 0.82 * Math.Sqrt(value / (double)maximum));
                    Color color = value == 0 ? theme.CellEmpty : Blend(theme.CellEmpty, theme.Accent, intensity);
                    RectangleF cellRect = new RectangleF(left + column * cell + 1, top + row * cell + 1, cell - 2, cell - 2);
                    using (var brush = new SolidBrush(color)) g.FillRoundedRectangle(brush, cellRect, 2);
                    if (cellRect.Contains(logicalMouse)) hoverText = date.ToString("MMM d") + "  ·  " + DisplayFormatter.CompactTokens(value) + " tokens";
                }
            }
            DrawText(g, start.ToString("MMM d"), theme.Secondary, left, bounds.Bottom - 13, 70, 13, 8, FontStyle.Regular, StringAlignment.Near);
            DrawText(g, latest.ToString("MMM d"), theme.Secondary, bounds.Right - 70, bounds.Bottom - 13, 70, 13, 8, FontStyle.Regular, StringAlignment.Far);
        }

        private void DrawWeeklyChart(Graphics g, Theme theme, RectangleF bounds, CodexActivitySnapshot activity)
        {
            var allWeeks = MakeWeeks(activity.DailyUsage, 14);
            int endIndex = Math.Max(0, allWeeks.Count - settings.ChartOffsetWeeks);
            int startIndex = Math.Max(0, endIndex - 14);
            var weeks = allWeeks.GetRange(startIndex, endIndex - startIndex);
            long maximumValue = 1;
            foreach (WeekBucket week in weeks) maximumValue = Math.Max(maximumValue, week.Tokens);
            long axisMaximum = DisplayFormatter.RoundedMaximum(maximumValue);
            RectangleF plot = new RectangleF(bounds.X + 27, bounds.Y + 2, bounds.Width - 28, bounds.Height - 18);
            DrawText(g, DisplayFormatter.CompactAxisTokens(axisMaximum), theme.Secondary, bounds.X, plot.Y - 2, 25, 12, 8, FontStyle.Regular, StringAlignment.Near);
            DrawText(g, "0", theme.Secondary, bounds.X, plot.Bottom - 8, 25, 12, 8, FontStyle.Regular, StringAlignment.Near);
            using (var pen = new Pen(theme.Rule, 1)) g.DrawLine(pen, plot.Left, plot.Top, plot.Left, plot.Bottom);
            float slot = plot.Width / weeks.Count;
            for (int i = 0; i < weeks.Count; i++)
            {
                float height = (float)(plot.Height * weeks[i].Tokens / (double)axisMaximum);
                RectangleF bar = new RectangleF(plot.Left + i * slot + 2, plot.Bottom - height, Math.Max(2, slot - 4), height);
                using (var brush = new SolidBrush(theme.Accent)) g.FillRoundedRectangle(brush, bar, 2);
                RectangleF hit = new RectangleF(plot.Left + i * slot, plot.Top, slot, plot.Height);
                if (hit.Contains(logicalMouse)) hoverText = weeks[i].Start.ToString("MMM d") + "  ·  " + DisplayFormatter.CompactTokens(weeks[i].Tokens) + " tokens";
            }
            DrawText(g, weeks[0].Start.ToString("MMM d"), theme.Secondary, plot.Left, bounds.Bottom - 13, 70, 13, 8, FontStyle.Regular, StringAlignment.Near);
            DrawText(g, weeks[weeks.Count - 1].Start.ToString("MMM d"), theme.Secondary, plot.Right - 70, bounds.Bottom - 13, 70, 13, 8, FontStyle.Regular, StringAlignment.Far);
        }

        private void DrawCumulativeChart(Graphics g, Theme theme, RectangleF bounds, CodexActivitySnapshot activity)
        {
            var points = new List<TokenUsageDay>(activity.DailyUsage);
            long cumulative = 0;
            foreach (TokenUsageDay item in points) cumulative += Math.Max(0, item.Tokens);
            long maximum = DisplayFormatter.RoundedMaximum(cumulative);
            RectangleF plot = new RectangleF(bounds.X + 27, bounds.Y + 2, bounds.Width - 28, bounds.Height - 18);
            DrawText(g, DisplayFormatter.CompactAxisTokens(maximum), theme.Secondary, bounds.X, plot.Y - 2, 25, 12, 8, FontStyle.Regular, StringAlignment.Near);
            DrawText(g, "0", theme.Secondary, bounds.X, plot.Bottom - 8, 25, 12, 8, FontStyle.Regular, StringAlignment.Near);
            using (var pen = new Pen(theme.Rule, 1)) g.DrawLine(pen, plot.Left, plot.Top, plot.Left, plot.Bottom);
            if (points.Count > 1)
            {
                var line = new PointF[points.Count];
                long running = 0;
                for (int i = 0; i < points.Count; i++)
                {
                    running += Math.Max(0, points[i].Tokens);
                    line[i] = new PointF(plot.Left + plot.Width * i / (points.Count - 1f), plot.Bottom - plot.Height * running / maximum);
                    if (Math.Abs(logicalMouse.X - line[i].X) < 4 && logicalMouse.Y >= plot.Top && logicalMouse.Y <= plot.Bottom)
                        hoverText = points[i].StartDate + "  ·  " + DisplayFormatter.CompactTokens(running) + " total";
                }
                using (var pen = new Pen(theme.Accent, 2)) { pen.LineJoin = LineJoin.Round; g.DrawLines(pen, line); }
                DrawText(g, points[0].Date.HasValue ? points[0].Date.Value.ToString("MMM d") : "", theme.Secondary,
                    plot.Left, bounds.Bottom - 13, 70, 13, 8, FontStyle.Regular, StringAlignment.Near);
                TokenUsageDay last = points[points.Count - 1];
                DrawText(g, last.Date.HasValue ? last.Date.Value.ToString("MMM d") : "", theme.Secondary,
                    plot.Right - 70, bounds.Bottom - 13, 70, 13, 8, FontStyle.Regular, StringAlignment.Far);
            }
        }

        private void DrawOptions(Graphics g, Theme theme)
        {
            float top = layout.OptionsDividerY;
            DrawText(g, "Options", theme.Text, 12, top + 13, 90, 20, 13, FontStyle.Bold, StringAlignment.Near);
            using (var pen = new Pen(theme.Secondary, 1.6f))
            {
                PointF[] arrow = optionsExpanded
                    ? new[] { new PointF(330, top + 18), new PointF(336, top + 24), new PointF(342, top + 18) }
                    : new[] { new PointF(333, top + 15), new PointF(339, top + 21), new PointF(333, top + 27) };
                g.DrawLines(pen, arrow);
            }
            if (!optionsExpanded) return;

            DrawOptionLabel(g, theme, "Track", top + 57);
            DrawSegments(g, theme, layout.ProvidersSegmentRect, new[] { "Codex", "Gemini", "Both" }, (int)settings.Providers);

            DrawOptionLabel(g, theme, "Metric", top + 95);
            DrawSegments(g, theme, layout.MetricSegmentRect, new[] { "5h%", "7d%", "All limits", "Billing $" }, (int)settings.Metric);

            DrawOptionLabel(g, theme, "Display", top + 133);
            DrawSegments(g, theme, layout.DisplaySegmentRect, new[] { "Ring", "Percentage", "Ring + Percentage" }, (int)settings.DisplayMode);

            DrawOptionLabel(g, theme, "Refresh", top + 170);
            DrawRefreshSlider(g, theme, layout.RefreshSliderRect);
            DrawText(g, RefreshLabel(settings.RefreshSeconds), theme.Text, 301, top + 168, 47, 18, 11, FontStyle.Regular, StringAlignment.Far);

            DrawText(g, "Open on Startup", theme.Text, 12, top + 207, 180, 20, 11, FontStyle.Bold, StringAlignment.Near);
            DrawSwitch(g, theme, new RectangleF(308, top + 203, 40, 22), SettingsStore.OpenOnStartup);

            string updateTitle = updateCheckInProgress
                ? "Checking for Updates..."
                : latestVersion == null ? "Check for Updates" : "Update v" + latestVersion + " Available - Open";
            DrawText(g, updateTitle, theme.Text, 12, top + 240, 336, 22, 11, FontStyle.Bold, StringAlignment.Near);
            DrawText(g, "Quit AgentUsage", theme.Text, 12, top + 271, 336, 22, 11, FontStyle.Bold, StringAlignment.Near);
        }

        private ActivityPeriod CurrentPeriod { get { return previewPeriod ?? settings.Period; } }

        private void DrawRefreshSlider(Graphics g, Theme theme, RectangleF bounds)
        {
            int index = NearestRefreshIndex(settings.RefreshSeconds);
            float left = bounds.Left + 5;
            float right = bounds.Right - 5;
            float y = bounds.Top + bounds.Height / 2;
            using (var pen = new Pen(theme.Track, 2)) g.DrawLine(pen, left, y, right, y);
            float x = left + (right - left) * index / (RefreshIntervals.Length - 1f);
            using (var pen = new Pen(theme.Accent, 2)) g.DrawLine(pen, left, y, x, y);
            for (int i = 0; i < RefreshIntervals.Length; i++)
            {
                float tick = left + (right - left) * i / (RefreshIntervals.Length - 1f);
                using (var pen = new Pen(i <= index ? theme.Accent : theme.Secondary, 1)) g.DrawLine(pen, tick, y - 3, tick, y + 3);
            }
            using (var brush = new SolidBrush(theme.Accent)) g.FillRoundedRectangle(brush, new RectangleF(x - 4, y - 9, 8, 18), 4);
        }

        private void DrawSegments(Graphics g, Theme theme, RectangleF bounds, string[] labels, int selected)
        {
            using (var brush = new SolidBrush(theme.Control)) g.FillRoundedRectangle(brush, bounds, 7);
            float width = bounds.Width / labels.Length;
            RectangleF selectedRect = new RectangleF(bounds.Left + width * selected, bounds.Top, width, bounds.Height);
            using (var brush = new SolidBrush(theme.Selected)) g.FillRoundedRectangle(brush, selectedRect, 7);
            for (int i = 1; i < labels.Length; i++)
            {
                using (var pen = new Pen(theme.Rule, 1)) g.DrawLine(pen, bounds.Left + width * i, bounds.Top + 5, bounds.Left + width * i, bounds.Bottom - 5);
            }
            float fontSize = 10f;
            for (int i = 0; i < labels.Length; i++)
            {
                if (labels[i].Length > 13) { fontSize = 9f; break; }
            }
            for (int i = 0; i < labels.Length; i++)
            {
                Color color = i == selected ? theme.SelectedText : theme.Text;
                float topOffset = fontSize < 10f ? 5f : 4f;
                DrawText(g, labels[i], color, bounds.Left + width * i, bounds.Top + topOffset, width, bounds.Height - 6,
                    fontSize, i == selected ? FontStyle.Bold : FontStyle.Regular, StringAlignment.Center);
            }
        }

        private void DrawSwitch(Graphics g, Theme theme, RectangleF bounds, bool enabled)
        {
            using (var brush = new SolidBrush(enabled ? theme.Accent : theme.Track)) g.FillRoundedRectangle(brush, bounds, bounds.Height / 2);
            float diameter = bounds.Height - 4;
            float x = enabled ? bounds.Right - diameter - 2 : bounds.Left + 2;
            using (var brush = new SolidBrush(Color.White)) g.FillEllipse(brush, x, bounds.Top + 2, diameter, diameter);
        }

        private void DrawRefreshGlyph(Graphics g, Theme theme, RectangleF bounds, bool active)
        {
            const float phase = 35;
            using (var pen = new Pen(active ? theme.Accent : theme.Secondary, 1.7f))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                g.DrawArc(pen, bounds.X + 4, bounds.Y + 4, bounds.Width - 8, bounds.Height - 8, phase, 285);
                double angle = (phase + 285) * Math.PI / 180;
                float cx = bounds.X + bounds.Width / 2;
                float cy = bounds.Y + bounds.Height / 2;
                float radius = (bounds.Width - 8) / 2;
                PointF tip = new PointF(cx + radius * (float)Math.Cos(angle), cy + radius * (float)Math.Sin(angle));
                g.DrawLine(pen, tip, new PointF(tip.X - 4, tip.Y - 1));
                g.DrawLine(pen, tip, new PointF(tip.X - 1, tip.Y + 4));
            }
            if (active)
            {
                using (var brush = new SolidBrush(theme.Accent))
                    g.FillEllipse(brush, bounds.X + bounds.Width / 2 - 1.5f, bounds.Y + bounds.Height / 2 - 1.5f, 3, 3);
            }
        }

        private void DrawHover(Graphics g, Theme theme)
        {
            ProviderLayout codexLayout = FindProviderLayout(AiProvider.Codex);
            UsageSnapshot codexSnapshot = states[AiProvider.Codex].Snapshot;
            if (codexLayout != null && codexLayout.ResetsHoverRect.Contains(logicalMouse) && codexSnapshot != null)
                hoverText = DisplayFormatter.ResetHelp(codexSnapshot);

            if (string.IsNullOrEmpty(hoverText)) return;
            string[] lines = hoverText.Split(new[] { Environment.NewLine }, StringSplitOptions.None);
            float width = 0;
            using (Font font = PixelFont(10, FontStyle.Regular))
                foreach (string line in lines) width = Math.Max(width, g.MeasureString(line, font).Width);
            width = Math.Min(320, width + 18);
            float height = lines.Length * 16 + 10;
            float x = Math.Max(6, Math.Min(CanvasWidth - width - 6, logicalMouse.X - width / 2));
            float y = logicalMouse.Y - height - 10;
            if (y < 6) y = logicalMouse.Y + 14;
            RectangleF bubble = new RectangleF(x, y, width, height);
            using (var brush = new SolidBrush(theme.Tooltip)) g.FillRoundedRectangle(brush, bubble, 7);
            for (int i = 0; i < lines.Length; i++)
                DrawText(g, lines[i], theme.TooltipText, bubble.X + 9, bubble.Y + 5 + i * 16,
                    bubble.Width - 18, 16, 9, FontStyle.Regular, StringAlignment.Near);
        }

        private ProviderLayout FindProviderLayout(AiProvider provider)
        {
            for (int i = 0; i < layout.Providers.Count; i++)
                if (layout.Providers[i].Provider == provider) return layout.Providers[i];
            return null;
        }

        private void HandleMouseMove(object sender, MouseEventArgs e)
        {
            logicalMouse = new Point((int)(e.X / scale), (int)(e.Y / scale));
            hoverText = null;
            Cursor = HitAction(logicalMouse) != null ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }

        private void HandleMouseWheel(object sender, MouseEventArgs e)
        {
            Point point = new Point((int)(e.X / scale), (int)(e.Y / scale));
            ProviderLayout codexLayout = FindProviderLayout(AiProvider.Codex);
            UsageSnapshot codexSnapshot = states[AiProvider.Codex].Snapshot;
            if (codexLayout == null || !codexLayout.ShowActivityChart || !codexLayout.ChartRect.Contains(point)
                || codexSnapshot == null || codexSnapshot.Activity == null) return;
            int maximum = Math.Max(0, (codexSnapshot.Activity.DailyUsage.Count + 6) / 7 - (CurrentPeriod == ActivityPeriod.Day ? 24 : 14));
            int next = Math.Max(0, Math.Min(maximum, settings.ChartOffsetWeeks + (e.Delta > 0 ? 1 : -1)));
            if (next != settings.ChartOffsetWeeks) { settings.ChartOffsetWeeks = next; Invalidate(); }
        }

        private void HandleMouseUp(object sender, MouseEventArgs e)
        {
            Point point = new Point((int)(e.X / scale), (int)(e.Y / scale));
            string action = HitAction(point);
            if (action == null) return;
            if (action == "refresh:all") RefreshUsage();
            else if (action == "refresh:codex") RefreshProvider(AiProvider.Codex);
            else if (action == "refresh:gemini") RefreshProvider(AiProvider.Gemini);
            else if (action == "options")
            {
                optionsExpanded = !optionsExpanded;
                settings.OptionsExpanded = optionsExpanded;
                UpdateScaleAndSize();
                PositionNearTaskbar();
                NativeMethods.ConfigureWindow(Handle);
                Invalidate();
            }
            else if (action.StartsWith("period:"))
            {
                settings.Period = (ActivityPeriod)int.Parse(action.Substring(7));
                Invalidate();
            }
            else if (action.StartsWith("providers:"))
            {
                TrackedProvidersMode next = (TrackedProvidersMode)int.Parse(action.Substring(10));
                if (next != settings.Providers)
                {
                    settings.Providers = next;
                    if (!ProviderInfo.IsTracked(next, selectedProvider))
                    {
                        List<AiProvider> tracked = ProviderInfo.Tracked(next);
                        if (tracked.Count > 0) selectedProvider = tracked[0];
                    }
                    UpdateScaleAndSize();
                    PositionNearTaskbar();
                    NativeMethods.ConfigureWindow(Handle);
                    RefreshUsage();
                    UpdateTrayAppearance();
                    Invalidate();
                }
            }
            else if (action.StartsWith("metric:"))
            {
                settings.Metric = (MenuMetric)int.Parse(action.Substring(7));
                UpdateTrayAppearance();
                Invalidate();
            }
            else if (action.StartsWith("display:"))
            {
                settings.DisplayMode = (MenuDisplayMode)int.Parse(action.Substring(8));
                UpdateTrayAppearance();
                Invalidate();
            }
            else if (action == "slider")
            {
                float fraction = Math.Max(0, Math.Min(1, (point.X - 85) / 208f));
                int index = (int)Math.Round(fraction * (RefreshIntervals.Length - 1));
                settings.RefreshSeconds = RefreshIntervals[index];
                ConfigureRefreshTimer();
                Invalidate();
            }
            else if (action == "startup") { SettingsStore.OpenOnStartup = !SettingsStore.OpenOnStartup; Invalidate(); }
            else if (action == "updates")
            {
                if (latestVersion != null) Process.Start(ReleaseUpdateChecker.ReleasesPage);
                else CheckForUpdates(true);
            }
            else if (action == "quit" && ExitRequested != null) ExitRequested(this, EventArgs.Empty);
        }

        private string HitAction(Point p)
        {
            if (new Rectangle(322, 5, 35, 39).Contains(p)) return "refresh:all";

            for (int i = 0; i < layout.Providers.Count; i++)
            {
                ProviderLayout section = layout.Providers[i];
                if (section.RefreshHit.Contains(p))
                    return section.Provider == AiProvider.Gemini ? "refresh:gemini" : "refresh:codex";
                if (section.ShowActivityChart && section.PeriodRect.Contains(p))
                    return "period:" + Math.Min(2, Math.Max(0, (int)((p.X - section.PeriodRect.Left) / (section.PeriodRect.Width / 3f))));
            }

            if (layout.OptionsHeaderHit.Contains(p)) return "options";
            if (!optionsExpanded) return null;

            if (layout.ProvidersSegmentRect.Contains(p))
                return "providers:" + Math.Min(2, Math.Max(0, (int)((p.X - layout.ProvidersSegmentRect.Left) * 3 / layout.ProvidersSegmentRect.Width)));
            if (layout.MetricSegmentRect.Contains(p))
                return "metric:" + Math.Min(3, Math.Max(0, (int)((p.X - layout.MetricSegmentRect.Left) * 4 / layout.MetricSegmentRect.Width)));
            if (layout.DisplaySegmentRect.Contains(p))
                return "display:" + Math.Min(2, Math.Max(0, (int)((p.X - layout.DisplaySegmentRect.Left) * 3 / layout.DisplaySegmentRect.Width)));
            if (layout.RefreshSliderHit.Contains(p)) return "slider";
            if (layout.StartupHit.Contains(p)) return "startup";
            if (layout.UpdatesHit.Contains(p)) return "updates";
            if (layout.QuitHit.Contains(p)) return "quit";
            return null;
        }

        private NotifyIcon PrimaryVisibleTray()
        {
            foreach (AiProvider provider in ProviderInfo.All)
            {
                NotifyIcon icon;
                if (trays.TryGetValue(provider, out icon) && icon != null && icon.Visible) return icon;
            }
            foreach (NotifyIcon icon in trays.Values)
            {
                if (icon != null) return icon;
            }
            return null;
        }

        private void CheckForUpdates(bool interactive)
        {
            if (updateCheckInProgress) return;
            updateCheckInProgress = true;
            Invalidate();
            ReleaseUpdateChecker.CheckAsync().ContinueWith(task =>
            {
                if (IsDisposed) return;
                BeginInvoke((MethodInvoker)delegate
                {
                    updateCheckInProgress = false;
                    NotifyIcon targetTray = PrimaryVisibleTray();
                    if (task.IsFaulted)
                    {
                        Exception issue = task.Exception == null ? null : task.Exception.GetBaseException();
                        string detail = issue == null ? "Unknown network error." : issue.Message;
                        if (interactive && targetTray != null) targetTray.ShowBalloonTip(4000, "AgentUsage update check failed", detail, ToolTipIcon.Warning);
                    }
                    else if (IsNewer(task.Result, Version)) latestVersion = task.Result;
                    else if (interactive && targetTray != null) targetTray.ShowBalloonTip(2200, "AgentUsage", "You’re up to date.", ToolTipIcon.Info);
                    Invalidate();
                });
            });
        }

        private void UpdateTrayAppearance()
        {
            if (trays == null || trays.Count == 0) return;

            List<AiProvider> visibleProviders = ProviderInfo.ActiveTrayProviders(settings.Providers, states);
            bool multipleActive = visibleProviders.Count > 1;
            Theme theme = Theme.Current;

            for (int i = 0; i < ProviderInfo.All.Length; i++)
            {
                AiProvider provider = ProviderInfo.All[i];
                NotifyIcon icon;
                if (!trays.TryGetValue(provider, out icon) || icon == null) continue;

                bool show = visibleProviders.Contains(provider);
                if (!show)
                {
                    icon.Visible = false;
                    continue;
                }

                ProviderState state = states[provider];
                Icon previous = icon.Icon;
                icon.Icon = TrayIconRenderer.Render(provider, state.Snapshot, settings.Metric, settings.DisplayMode, theme, multipleActive);
                if (previous != null) previous.Dispose();
                icon.Text = TrayIconRenderer.Tooltip(provider, state, multipleActive);
                icon.Visible = true;
            }

            if (TrayAppearanceChanged != null) TrayAppearanceChanged(this, EventArgs.Empty);
        }

        private static bool IsNewer(string candidate, string current)
        {
            Version a, b;
            return System.Version.TryParse(candidate, out a) && System.Version.TryParse(current, out b) && a > b;
        }

        private static string FriendlyPlan(string plan)
        {
            if (string.IsNullOrEmpty(plan)) return "";
            string cleaned = plan.Replace('_', ' ').Trim();
            if (cleaned.IndexOf("AI ", StringComparison.OrdinalIgnoreCase) >= 0) return cleaned;
            return CultureInfo.CurrentCulture.TextInfo.ToTitleCase(cleaned.ToLowerInvariant());
        }

        private static string Days(long? value) { return value.HasValue ? value.Value + "d" : "--"; }

        private static string TokenSummary(CodexActivitySnapshot activity)
        {
            string text = DisplayFormatter.CompactTokens(activity.LifetimeTokens) + " all time  ·  " + DisplayFormatter.CompactTokens(activity.PeakDailyTokens) + " peak";
            if (activity.PeakDailyTokens.HasValue)
            {
                TokenUsageDay match = activity.DailyUsage.Find(delegate(TokenUsageDay item) { return item.Tokens == activity.PeakDailyTokens.Value; });
                if (match != null && match.Date.HasValue) text += " on " + match.Date.Value.ToString("MMM d");
            }
            return text;
        }

        private static int WeekdayMonday(DateTime date) { return ((int)date.DayOfWeek + 6) % 7; }

        private static List<WeekBucket> MakeWeeks(List<TokenUsageDay> days, int minimum)
        {
            var dated = new Dictionary<DateTime, long>();
            DateTime latest = DateTime.Today;
            foreach (TokenUsageDay day in days) if (day.Date.HasValue) { dated[day.Date.Value] = day.Tokens; if (day.Date.Value > latest) latest = day.Date.Value; }
            DateTime latestMonday = latest.AddDays(-WeekdayMonday(latest));
            DateTime earliest = days.Count > 0 && days[0].Date.HasValue ? days[0].Date.Value : latest;
            DateTime earliestMonday = earliest.AddDays(-WeekdayMonday(earliest));
            int count = Math.Max(minimum, (int)((latestMonday - earliestMonday).TotalDays / 7) + 1);
            var result = new List<WeekBucket>();
            for (int i = 0; i < count; i++)
            {
                DateTime start = latestMonday.AddDays(-7 * (count - 1 - i));
                long tokens = 0;
                for (int day = 0; day < 7; day++) { long value; dated.TryGetValue(start.AddDays(day), out value); tokens += value; }
                result.Add(new WeekBucket { Start = start, Tokens = tokens });
            }
            return result;
        }

        private static int NearestRefreshIndex(int seconds)
        {
            int best = 0;
            for (int i = 1; i < RefreshIntervals.Length; i++)
                if (Math.Abs(RefreshIntervals[i] - seconds) < Math.Abs(RefreshIntervals[best] - seconds)) best = i;
            return best;
        }

        private static string RefreshLabel(int seconds)
        {
            if (seconds < 60) return seconds + "s";
            if (seconds < 3600) return (seconds / 60) + "m";
            return "1h";
        }

        private static Color Blend(Color from, Color to, float amount)
        {
            amount = Math.Max(0, Math.Min(1, amount));
            return Color.FromArgb((int)(from.R + (to.R - from.R) * amount),
                (int)(from.G + (to.G - from.G) * amount), (int)(from.B + (to.B - from.B) * amount));
        }

        private static Font PixelFont(float size, FontStyle style) { return new Font("Segoe UI", size, style, GraphicsUnit.Pixel); }

        private static void DrawText(Graphics g, string text, Color color, float x, float y, float width, float height,
            float size, FontStyle style, StringAlignment alignment)
        {
            if (string.IsNullOrEmpty(text)) return;
            using (Font font = PixelFont(size, style))
            using (var brush = new SolidBrush(color))
            using (var format = new StringFormat { Alignment = alignment, LineAlignment = StringAlignment.Near, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(text, font, brush, new RectangleF(x, y, width, height), format);
        }

        private static void DrawDivider(Graphics g, Theme theme, float y) { using (var pen = new Pen(theme.Rule, 1)) g.DrawLine(pen, 0, y, CanvasWidth, y); }
        private void DrawBorder(Graphics g, Theme theme) { using (var pen = new Pen(theme.Rule, 1)) g.DrawRectangle(pen, .5f, .5f, CanvasWidth - 1, layout.TotalHeight - 1); }
        private static void DrawOptionLabel(Graphics g, Theme theme, string text, float y) { DrawText(g, text, theme.Text, 12, y, 52, 20, 11, FontStyle.Bold, StringAlignment.Near); }

        private sealed class WeekBucket { public DateTime Start; public long Tokens; }

        private sealed class LayoutState
        {
            public readonly List<ProviderLayout> Providers = new List<ProviderLayout>();
            public readonly List<float> Dividers = new List<float>();
            public float OptionsDividerY;
            public RectangleF OptionsHeaderHit;
            public RectangleF ProvidersSegmentRect;
            public RectangleF MetricSegmentRect;
            public RectangleF DisplaySegmentRect;
            public RectangleF RefreshSliderRect;
            public RectangleF RefreshSliderHit;
            public RectangleF StartupHit;
            public RectangleF UpdatesHit;
            public RectangleF QuitHit;
            public int TotalHeight = 418;
        }

        private sealed class ProviderLayout
        {
            public AiProvider Provider;
            public float Top;
            public float Bottom;
            public RectangleF RefreshHit;
            public float TokensY;
            public float ResetsY;
            public RectangleF ResetsHoverRect;
            public float CreditsY;
            public float ErrorY;
            public bool ShowActivityChart;
            public RectangleF PeriodRect;
            public RectangleF ChartRect;
        }
    }

    internal sealed class Theme
    {
        public Color Background, Text, Secondary, Accent, GeminiAccent, Track, Rule, Control, Selected, SelectedText, CellEmpty, Error, Tooltip, TooltipText;

        public static Theme Current
        {
            get
            {
                bool dark = false;
                try
                {
                    object value = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1);
                    dark = Convert.ToInt32(value) == 0;
                }
                catch { }
                return dark ? Dark() : Light();
            }
        }

        public static bool TaskbarIsDark
        {
            get
            {
                try
                {
                    object value = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 0);
                    return Convert.ToInt32(value) == 0;
                }
                catch { return true; }
            }
        }

        public static Theme Light()
        {
            return new Theme {
                Background = Color.FromArgb(246, 246, 242), Text = Color.FromArgb(35, 35, 37), Secondary = Color.FromArgb(91, 91, 96),
                Accent = Color.FromArgb(66, 137, 246), GeminiAccent = Color.FromArgb(123, 97, 255),
                Track = Color.FromArgb(217, 217, 210), Rule = Color.FromArgb(205, 205, 199),
                Control = Color.FromArgb(227, 227, 222), Selected = Color.FromArgb(151, 151, 145), SelectedText = Color.White,
                CellEmpty = Color.FromArgb(226, 228, 224), Error = Color.FromArgb(190, 42, 42), Tooltip = Color.FromArgb(39, 39, 42), TooltipText = Color.White
            };
        }

        public static Theme Dark()
        {
            return new Theme {
                Background = Color.FromArgb(43, 43, 48), Text = Color.FromArgb(241, 241, 243), Secondary = Color.FromArgb(190, 190, 195),
                Accent = Color.FromArgb(79, 143, 247), GeminiAccent = Color.FromArgb(149, 128, 255),
                Track = Color.FromArgb(76, 76, 82), Rule = Color.FromArgb(84, 84, 90),
                Control = Color.FromArgb(67, 67, 73), Selected = Color.FromArgb(112, 108, 120), SelectedText = Color.White,
                CellEmpty = Color.FromArgb(65, 67, 71), Error = Color.FromArgb(255, 120, 112), Tooltip = Color.FromArgb(235, 235, 239), TooltipText = Color.FromArgb(28, 28, 31)
            };
        }
    }

    internal static class TrayIconRenderer
    {
        public static Icon Render(AiProvider provider, UsageSnapshot snapshot, MenuMetric metric, MenuDisplayMode mode, Theme theme, bool multipleActive)
        {
            return Render(provider, snapshot, metric, mode, theme, multipleActive, Theme.TaskbarIsDark);
        }

        public static Icon Render(AiProvider provider, UsageSnapshot snapshot, MenuMetric metric, MenuDisplayMode mode, Theme theme, bool multipleActive, bool darkTaskbar)
        {
            using (var bitmap = new Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            using (Graphics g = Graphics.FromImage(bitmap))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                RateWindow outer = null, inner = null;
                if (snapshot != null)
                {
                    outer = metric == MenuMetric.SevenDay
                        ? (snapshot.SevenDay ?? snapshot.FiveHour)
                        : (snapshot.FiveHour ?? snapshot.SevenDay);
                    if (metric == MenuMetric.AllLimits && snapshot.FiveHour != null && snapshot.SevenDay != null)
                        inner = snapshot.SevenDay;
                }
                string text = "--";
                if (metric == MenuMetric.Billing) text = "$";
                else if (outer != null) text = Math.Round(outer.RemainingPercent).ToString("0");

                Color accent = provider == AiProvider.Gemini ? theme.GeminiAccent : theme.Accent;
                if (metric == MenuMetric.Billing || mode == MenuDisplayMode.Percentage)
                {
                    DrawPercentagePill(g, text, outer, accent, false);
                }
                else if (mode == MenuDisplayMode.RingAndPercentage)
                {
                    DrawPercentagePill(g, text, outer, accent, true);
                }
                else
                {
                    if (provider == AiProvider.Gemini)
                    {
                        Color start = darkTaskbar ? Color.FromArgb(96, 165, 250) : Color.FromArgb(66, 104, 232);
                        Color end = darkTaskbar ? Color.FromArgb(167, 139, 250) : Color.FromArgb(138, 86, 212);
                        Color track = darkTaskbar ? Color.FromArgb(95, 167, 139, 250) : Color.FromArgb(95, 123, 97, 255);
                        DrawGradientRing(g, new RectangleF(2.5f, 2.5f, 27, 27), outer == null ? 0 : outer.RemainingPercent, start, end, track, 3.3f);
                        if (inner != null)
                            DrawGradientRing(g, new RectangleF(8, 8, 16, 16), inner.RemainingPercent, start, end, track, 2.3f);
                    }
                    else
                    {
                        Color ringColor = darkTaskbar ? Color.White : Color.FromArgb(35, 35, 39);
                        DrawRing(g, new RectangleF(2.5f, 2.5f, 27, 27), outer == null ? 0 : outer.RemainingPercent, ringColor, 3.3f);
                        if (inner != null)
                            DrawRing(g, new RectangleF(8, 8, 16, 16), inner.RemainingPercent, ringColor, 2.3f);
                    }
                }
                IntPtr handle = bitmap.GetHicon();
                try { return (Icon)Icon.FromHandle(handle).Clone(); }
                finally { NativeMethods.DestroyIcon(handle); }
            }
        }

        private static void DrawPercentagePill(Graphics g, string text, RateWindow window, Color accent, bool showProgressRing)
        {
            RectangleF pill = new RectangleF(.75f, 5.25f, 30.5f, 21.5f);
            using (var background = new SolidBrush(showProgressRing ? Color.FromArgb(225, 43, 43, 47) : accent))
                g.FillRoundedRectangle(background, pill, 6.5f);

            if (showProgressRing)
            {
                using (var track = new Pen(Color.FromArgb(115, 255, 255, 255), 2f))
                    g.DrawRoundedRectangle(track, new RectangleF(1.75f, 6.25f, 28.5f, 19.5f), 5.5f);
                float remaining = window == null ? 0 : (float)Math.Max(0, Math.Min(100, window.RemainingPercent));
                float progressWidth = 26.5f * remaining / 100f;
                if (progressWidth > 0)
                {
                    using (var progress = new Pen(accent, 2.4f))
                    {
                        progress.StartCap = LineCap.Round;
                        progress.EndCap = LineCap.Round;
                        g.DrawLine(progress, 2.8f, 24.6f, 2.8f + progressWidth, 24.6f);
                    }
                }
            }

            using (var brush = new SolidBrush(Color.White))
            using (var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                if (text == "$" || text == "--")
                {
                    using (var font = new Font("Segoe UI", 13f, FontStyle.Bold, GraphicsUnit.Pixel))
                        g.DrawString(text, font, brush, new RectangleF(1, 5, 30, 21), format);
                    return;
                }

                bool threeDigits = text.Length >= 3;
                float numberSize = threeDigits ? 10.5f : 13.5f;
                RectangleF numberBounds = threeDigits
                    ? new RectangleF(1, 5, 23, 21)
                    : new RectangleF(2, 5, 21, 21);
                RectangleF percentBounds = threeDigits
                    ? new RectangleF(22, 5, 9, 21)
                    : new RectangleF(21, 5, 10, 21);
                using (var numberFont = new Font("Segoe UI", numberSize, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var percentFont = new Font("Segoe UI", 8f, FontStyle.Bold, GraphicsUnit.Pixel))
                {
                    g.DrawString(text, numberFont, brush, numberBounds, format);
                    g.DrawString("%", percentFont, brush, percentBounds, format);
                }
            }
        }

        private static void DrawRing(Graphics g, RectangleF rect, double percent, Color color, float width)
        {
            using (var track = new Pen(Color.FromArgb(90, color), width)) g.DrawEllipse(track, rect);
            float sweep = (float)(360 * Math.Max(0, Math.Min(100, percent)) / 100);
            if (sweep <= 0) return;
            using (var pen = new Pen(color, width))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                g.DrawArc(pen, rect, -90, sweep);
            }
        }

        private static void DrawGradientRing(Graphics g, RectangleF rect, double percent, Color start, Color end, Color trackColor, float width)
        {
            using (var track = new Pen(trackColor, width)) g.DrawEllipse(track, rect);
            float sweep = (float)(360 * Math.Max(0, Math.Min(100, percent)) / 100);
            if (sweep <= 0) return;
            using (var brush = new LinearGradientBrush(rect, start, end, 45f))
            using (var pen = new Pen(brush, width))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                g.DrawArc(pen, rect, -90, sweep);
            }
        }

        public static string Tooltip(AiProvider provider, ProviderState state, bool multipleActive)
        {
            string title = multipleActive ? ProviderInfo.TrayTitle(provider) : "AgentUsage - " + ProviderInfo.DisplayName(provider);
            if (state == null) return TrimTooltip(title);
            if (state.Refreshing && state.Snapshot == null) return TrimTooltip(title + " (Refreshing)");
            if (state.Snapshot == null)
            {
                string status = string.IsNullOrEmpty(state.Error) ? "No data" : "Unavailable";
                return TrimTooltip(title + " - " + status);
            }

            var lines = new List<string> { ProviderInfo.TrayTitle(provider) };
            if (state.Snapshot.FiveHour != null)
                lines.Add(state.Snapshot.FiveHour.DurationLabel + ": " + DisplayFormatter.Percent(state.Snapshot.FiveHour.RemainingPercent) + " left");
            if (state.Snapshot.SevenDay != null)
                lines.Add(state.Snapshot.SevenDay.DurationLabel + ": " + DisplayFormatter.Percent(state.Snapshot.SevenDay.RemainingPercent) + " left");
            return TrimTooltip(string.Join("\n", lines.ToArray()));
        }

        private static string TrimTooltip(string value)
        {
            return value.Length > 63 ? value.Substring(0, 63) : value;
        }
    }

    internal static class GraphicsExtensions
    {
        public static void FillRoundedRectangle(this Graphics graphics, Brush brush, RectangleF bounds, float radius)
        {
            if (bounds.Width <= 0 || bounds.Height <= 0) return;
            float clamped = Math.Min(radius, Math.Min(bounds.Width, bounds.Height) / 2f);
            if (clamped <= 0.05f) { graphics.FillRectangle(brush, bounds); return; }
            float diameter = clamped * 2;
            using (var path = new GraphicsPath())
            {
                path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
                path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
                path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
                path.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
                path.CloseFigure();
                graphics.FillPath(brush, path);
            }
        }

        public static void DrawRoundedRectangle(this Graphics graphics, Pen pen, RectangleF bounds, float radius)
        {
            if (bounds.Width <= 0 || bounds.Height <= 0) return;
            float clamped = Math.Min(radius, Math.Min(bounds.Width, bounds.Height) / 2f);
            if (clamped <= 0.05f) { graphics.DrawRectangle(pen, bounds.X, bounds.Y, bounds.Width, bounds.Height); return; }
            float diameter = clamped * 2;
            using (var path = new GraphicsPath())
            {
                path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
                path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
                path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
                path.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
                path.CloseFigure();
                graphics.DrawPath(pen, path);
            }
        }
    }

    internal static class NativeMethods
    {
        [DllImport("user32.dll", SetLastError = true)] public static extern bool DestroyIcon(IntPtr handle);
        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        public static void ConfigureWindow(IntPtr handle)
        {
            try
            {
                int disableTransitions = 1;
                DwmSetWindowAttribute(handle, 3, ref disableTransitions, sizeof(int));
                int cornerPreference = 2;
                DwmSetWindowAttribute(handle, 33, ref cornerPreference, sizeof(int));
            }
            catch { }
        }
    }
}
