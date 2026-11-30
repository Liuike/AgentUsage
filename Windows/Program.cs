using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("AgentUsage")]
[assembly: AssemblyProduct("AgentUsage for Windows")]
[assembly: AssemblyDescription("Codex and Gemini (Antigravity) usage in the Windows notification area")]
[assembly: AssemblyCompany("AgentUsage")]
[assembly: AssemblyVersion("0.6.0.0")]
[assembly: AssemblyFileVersion("0.6.0.0")]
[assembly: ComVisible(false)]

namespace AgentUsage.Windows
{
    internal static class Program
    {
        private const string MutexName = @"Local\AgentUsage.Windows";
        private const string ShowEventName = @"Local\AgentUsage.Windows.Show";

        [STAThread]
        public static void Main(string[] args)
        {
            if (Array.IndexOf(args, "--ui-preview") >= 0)
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                string previewSettings = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "preview-settings");
                using (var preview = new AgentUsageForm(new SettingsStore(previewSettings), false))
                {
                    preview.SetPreviewData();
                    AiProvider initial = Array.IndexOf(args, "--gemini") >= 0 ? AiProvider.Gemini : AiProvider.Codex;
                    preview.ToggleForProvider(initial);
                    Application.Run(preview);
                }
                return;
            }
            string previewArgument = Array.Find(args, delegate(string item) { return item.StartsWith("--render-previews=", StringComparison.OrdinalIgnoreCase); });
            if (previewArgument != null)
            {
                string previewRoot = previewArgument.Substring(previewArgument.IndexOf('=') + 1).Trim('"');
                Directory.CreateDirectory(previewRoot);
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                using (var preview = new AgentUsageForm(new SettingsStore(previewRoot), false))
                {
                    preview.SetPreviewData();
                    preview.RenderPreview(Path.Combine(previewRoot, "codex-day.png"), AiProvider.Codex, ActivityPeriod.Day, true);
                    preview.RenderPreview(Path.Combine(previewRoot, "codex-week.png"), AiProvider.Codex, ActivityPeriod.Week, false);
                    preview.RenderPreview(Path.Combine(previewRoot, "gemini.png"), AiProvider.Gemini, ActivityPeriod.Day, false);
                    preview.RenderPreview(Path.Combine(previewRoot, "gemini-expanded.png"), AiProvider.Gemini, ActivityPeriod.Day, true);
                    preview.RenderTrayPreviews(previewRoot);
                }
                return;
            }
            bool created;
            using (var mutex = new Mutex(true, MutexName, out created))
            {
                if (!created)
                {
                    try { using (EventWaitHandle signal = EventWaitHandle.OpenExisting(ShowEventName)) signal.Set(); }
                    catch { }
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                bool show = Array.IndexOf(args, "--show") >= 0;
                using (var signal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName))
                using (var context = new TrayApplicationContext(show, signal)) Application.Run(context);
            }
        }
    }

    internal sealed class TrayApplicationContext : ApplicationContext
    {
        private readonly Dictionary<AiProvider, NotifyIcon> trays = new Dictionary<AiProvider, NotifyIcon>();
        private readonly List<ContextMenuStrip> menus = new List<ContextMenuStrip>();
        private readonly AgentUsageForm form;
        private readonly RegisteredWaitHandle showRegistration;

        public TrayApplicationContext(bool show, EventWaitHandle showSignal)
        {
            var settings = new SettingsStore();
            form = new AgentUsageForm(settings);

            for (int i = 0; i < ProviderInfo.All.Length; i++)
            {
                AiProvider provider = ProviderInfo.All[i];
                var menu = BuildTrayMenu(provider);
                menus.Add(menu);

                var icon = new NotifyIcon();
                icon.Text = ProviderInfo.TrayTitle(provider);
                icon.ContextMenuStrip = menu;
                icon.Visible = false;
                icon.MouseClick += delegate(object sender, MouseEventArgs e)
                {
                    if (e.Button == MouseButtons.Left) form.ToggleForProvider(provider);
                };
                trays[provider] = icon;
            }

            form.ExitRequested += delegate { Exit(); };
            form.AttachTrays(trays);
            IntPtr ignored = form.Handle;
            showRegistration = ThreadPool.RegisterWaitForSingleObject(showSignal, delegate
            {
                if (!form.IsDisposed) form.BeginInvoke((MethodInvoker)delegate { if (!form.Visible) form.ShowDefaultProvider(); });
            }, null, Timeout.Infinite, false);
            if (show) form.ShowDefaultProvider();
        }

        private ContextMenuStrip BuildTrayMenu(AiProvider provider)
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add("Open " + ProviderInfo.DisplayName(provider) + " Usage", null, delegate { form.ShowForProvider(provider); });
            menu.Items.Add("Refresh", null, delegate { form.RefreshUsage(); });
            menu.Items.Add(new ToolStripSeparator());
            var startup = new ToolStripMenuItem("Open on Startup");
            startup.Checked = SettingsStore.OpenOnStartup;
            startup.Click += delegate { SettingsStore.OpenOnStartup = !SettingsStore.OpenOnStartup; startup.Checked = SettingsStore.OpenOnStartup; };
            menu.Items.Add(startup);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Quit AgentUsage", null, delegate { Exit(); });
            menu.Opening += delegate { startup.Checked = SettingsStore.OpenOnStartup; };
            return menu;
        }

        private void Exit()
        {
            foreach (NotifyIcon icon in trays.Values) icon.Visible = false;
            ExitThread();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                foreach (NotifyIcon icon in trays.Values)
                {
                    icon.Visible = false;
                    icon.Dispose();
                }
                for (int i = 0; i < menus.Count; i++) menus[i].Dispose();
                if (showRegistration != null) showRegistration.Unregister(null);
                form.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
