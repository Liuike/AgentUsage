using System;
using System.Collections.Generic;
using System.Web.Script.Serialization;

namespace AgentUsage.Windows
{
    internal static class ProbeProgram
    {
        public static int Main(string[] args)
        {
            if (Array.IndexOf(args, "--self-test") >= 0) return SelfTest();
            if (Array.IndexOf(args, "--locate") >= 0)
            {
                string codex = CodexClient.FindCodex();
                string antigravity = AntigravityClient.FindAntigravity();
                Console.WriteLine("Codex: " + (codex ?? "not found"));
                Console.WriteLine("Antigravity: " + (antigravity ?? "not found"));
                return (codex != null || antigravity != null) ? 0 : 1;
            }
            if (Array.IndexOf(args, "--check-update") >= 0)
            {
                try { Console.WriteLine(ReleaseUpdateChecker.Check()); return 0; }
                catch (Exception error) { Console.Error.WriteLine(error.Message); return 1; }
            }

            if (Array.IndexOf(args, "--debug-gemini") >= 0) return DebugGemini();

            bool onlyCodex = Array.IndexOf(args, "--probe-codex") >= 0;
            bool onlyGemini = Array.IndexOf(args, "--probe-gemini") >= 0;
            bool probeCodex = onlyCodex || !onlyGemini;
            bool probeGemini = onlyGemini || !onlyCodex;

            int failures = 0;
            if (probeCodex) failures += ProbeCodex();
            if (probeGemini) failures += ProbeGemini();
            return failures == 0 ? 0 : 1;
        }

        private static int ProbeCodex()
        {
            try
            {
                UsageSnapshot snapshot = new CodexClient().FetchAsync().Result;
                Console.WriteLine("Codex probe passed");
                Console.WriteLine("Plan: " + (snapshot.Plan ?? "--"));
                Console.WriteLine("5h remaining: " + (snapshot.FiveHour == null ? "--" : DisplayFormatter.Percent(snapshot.FiveHour.RemainingPercent)));
                Console.WriteLine("7d remaining: " + (snapshot.SevenDay == null ? "--" : DisplayFormatter.Percent(snapshot.SevenDay.RemainingPercent)));
                Console.WriteLine("Activity days: " + (snapshot.Activity == null ? 0 : snapshot.Activity.DailyUsage.Count));
                Console.WriteLine("Available resets: " + (snapshot.AvailableResets.HasValue ? snapshot.AvailableResets.Value.ToString() : "--"));
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("Codex probe failed: " + error.GetBaseException().Message);
                return 1;
            }
        }

        private static int DebugGemini()
        {
            var log = new List<string>();
            try
            {
                UsageSnapshot snapshot = new AntigravityClient().FetchWithDiagnostics(log);
                for (int i = 0; i < log.Count; i++) Console.WriteLine(log[i]);
                Console.WriteLine("SUCCESS Plan=" + (snapshot.Plan ?? "--")
                    + " 5h=" + (snapshot.FiveHour == null ? "--" : DisplayFormatter.Percent(snapshot.FiveHour.RemainingPercent))
                    + " 7d=" + (snapshot.SevenDay == null ? "--" : DisplayFormatter.Percent(snapshot.SevenDay.RemainingPercent)));
                return 0;
            }
            catch (Exception error)
            {
                for (int i = 0; i < log.Count; i++) Console.WriteLine(log[i]);
                Console.Error.WriteLine("FAILED: " + error.GetBaseException().Message);
                return 1;
            }
        }

        private static int ProbeGemini()
        {
            try
            {
                UsageSnapshot snapshot = new AntigravityClient().FetchAsync().Result;
                Console.WriteLine("Gemini (Antigravity) probe passed");
                Console.WriteLine("Plan: " + (snapshot.Plan ?? "--"));
                Console.WriteLine("Account: " + (snapshot.AccountEmail ?? "--"));
                if (snapshot.FiveHour != null)
                    Console.WriteLine(snapshot.FiveHour.DurationLabel + " remaining: " + DisplayFormatter.Percent(snapshot.FiveHour.RemainingPercent));
                if (snapshot.SevenDay != null)
                    Console.WriteLine(snapshot.SevenDay.DurationLabel + " remaining: " + DisplayFormatter.Percent(snapshot.SevenDay.RemainingPercent));
                Console.WriteLine("Prompt credits: " + DisplayFormatter.Credits(snapshot.Credits));
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("Gemini (Antigravity) probe failed: " + error.GetBaseException().Message);
                return 1;
            }
        }

        private static int SelfTest()
        {
            try
            {
                var json = new JavaScriptSerializer();
                TestCodexParsing(json);
                TestAntigravityQuotaSummary(json);
                TestAntigravityClientModelConfigsFallback(json);
                TestAntigravityProcessMatching();
                TestAntigravityDaemonDiscovery(json);
                TestMultiProviderTraySelection();
                Console.WriteLine("Windows self-test passed");
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("Windows self-test failed: " + error.Message);
                return 1;
            }
        }

        private static void TestCodexParsing(JavaScriptSerializer json)
        {
            const string rates = "{\"rateLimits\":{\"primary\":{\"usedPercent\":24,\"windowDurationMins\":300,\"resetsAt\":1788552000},\"secondary\":{\"usedPercent\":8,\"windowDurationMins\":10080,\"resetsAt\":1789000000},\"planType\":\"pro\",\"credits\":{\"balance\":\"12.50\",\"hasCredits\":true,\"unlimited\":false}},\"rateLimitResetCredits\":{\"availableCount\":3}}";
            const string account = "{\"account\":{\"type\":\"chatgpt\",\"email\":\"test@example.com\",\"planType\":\"plus\"},\"requiresOpenaiAuth\":true}";
            const string activity = "{\"summary\":{\"lifetimeTokens\":1234567,\"peakDailyTokens\":45678,\"currentStreakDays\":4,\"longestStreakDays\":9},\"dailyUsageBuckets\":[{\"startDate\":\"2026-09-03\",\"tokens\":45678}]}";
            var snapshot = new CodexClient().ParseSnapshot(
                (IDictionary<string, object>)json.DeserializeObject(rates),
                (IDictionary<string, object>)json.DeserializeObject(account),
                (IDictionary<string, object>)json.DeserializeObject(activity));
            Expect(snapshot.Provider == AiProvider.Codex, "codex provider tag");
            Expect(snapshot.FiveHour != null && snapshot.FiveHour.WindowMinutes == 300, "short window classification");
            Expect(snapshot.SevenDay != null && snapshot.SevenDay.WindowMinutes == 10080, "long window classification");
            Expect(snapshot.Plan == "plus", "account plan precedence");
            Expect(snapshot.AccountEmail == "test@example.com", "current account response shape");
            Expect(snapshot.Credits != null && snapshot.Credits.Balance == 12.5, "string credit balance");
            Expect(snapshot.AvailableResets == 3, "reset credits");
            Expect(snapshot.Activity != null && snapshot.Activity.DailyUsage.Count == 1, "activity buckets");
            Expect(DisplayFormatter.CompactTokens(snapshot.Activity.LifetimeTokens) == "1.23M", "token formatting");
        }

        private static void TestAntigravityQuotaSummary(JavaScriptSerializer json)
        {
            const string summaryJson = "{\"response\":{\"groups\":[{\"displayName\":\"Gemini Models\",\"buckets\":[{\"bucketId\":\"gemini-5h\",\"displayName\":\"Gemini 5-hour\",\"window\":\"session\",\"remainingFraction\":0.91,\"resetTime\":\"2026-11-29T16:00:00Z\",\"disabled\":false},{\"bucketId\":\"gemini-weekly\",\"displayName\":\"Gemini Weekly\",\"window\":\"weekly\",\"remainingFraction\":0.93,\"resetTime\":\"2026-12-04T12:00:00Z\",\"disabled\":false}]},{\"displayName\":\"Claude & GPT models\",\"buckets\":[{\"bucketId\":\"3p-5h\",\"window\":\"session\",\"remainingFraction\":0.5,\"resetTime\":\"2026-11-29T16:00:00Z\",\"disabled\":false}]}]}}";
            const string userStatusJson = "{\"userStatus\":{\"email\":\"gemini@example.com\",\"planStatus\":{\"availablePromptCredits\":4250,\"planInfo\":{\"planDisplayName\":\"Google AI Pro\",\"monthlyPromptCredits\":5000}}}}";

            UsageSnapshot snapshot = new AntigravityClient().ParseQuotaResponses(
                (IDictionary<string, object>)json.DeserializeObject(summaryJson),
                (IDictionary<string, object>)json.DeserializeObject(userStatusJson),
                null);

            Expect(snapshot.Provider == AiProvider.Gemini, "gemini provider tag");
            Expect(snapshot.Plan == "Google AI Pro", "antigravity plan name");
            Expect(snapshot.AccountEmail == "gemini@example.com", "antigravity account email");
            Expect(snapshot.FiveHour != null && Math.Round(snapshot.FiveHour.RemainingPercent) == 91, "gemini 5h remaining");
            Expect(snapshot.SevenDay != null && Math.Round(snapshot.SevenDay.RemainingPercent) == 93, "gemini weekly remaining");
            Expect(snapshot.FiveHour.ResetsAt.HasValue && snapshot.SevenDay.ResetsAt.HasValue, "gemini reset timestamps");
            Expect(snapshot.Credits != null && snapshot.Credits.IsPromptCredits && snapshot.Credits.Balance == 4250 && snapshot.Credits.MonthlyLimit == 5000, "antigravity prompt credits");
            Expect(DisplayFormatter.Credits(snapshot.Credits).Contains("4,250") || DisplayFormatter.Credits(snapshot.Credits).Contains("4250"), "prompt credit formatting");
        }

        private static void TestAntigravityClientModelConfigsFallback(JavaScriptSerializer json)
        {
            const string userStatusJson = "{\"userStatus\":{\"email\":\"dev@example.com\",\"userTier\":{\"name\":\"Google AI Ultra\"},\"cascadeModelConfigData\":{\"clientModelConfigs\":[{\"label\":\"Gemini 3.1 Pro (High)\",\"modelOrAlias\":{\"model\":\"MODEL_GEMINI_PRO\"},\"quotaInfo\":{\"remainingFraction\":0.75,\"resetTime\":\"2026-11-29T18:00:00Z\"}},{\"label\":\"Gemini 3.1 Flash\",\"modelOrAlias\":{\"model\":\"MODEL_GEMINI_FLASH\"},\"quotaInfo\":{\"resetTime\":\"2026-11-29T18:00:00Z\"}}]}}}";

            UsageSnapshot snapshot = new AntigravityClient().ParseQuotaResponses(
                null,
                (IDictionary<string, object>)json.DeserializeObject(userStatusJson),
                null);

            Expect(snapshot.Plan == "Google AI Ultra", "fallback userTier plan");
            Expect(snapshot.FiveHour != null && snapshot.FiveHour.DurationLabel == "Pro" && Math.Round(snapshot.FiveHour.RemainingPercent) == 75, "gemini pro fallback quota");
            Expect(snapshot.SevenDay != null && snapshot.SevenDay.DurationLabel == "Flash" && Math.Round(snapshot.SevenDay.RemainingPercent) == 0, "proto3 omitted zero fraction treated as exhausted");
        }

        private static void TestAntigravityProcessMatching()
        {
            AntigravityClient.ServerProcessInfo valid = AntigravityClient.TryParseServerProcess(
                4242,
                "language_server_windows_x64.exe",
                "\"C:\\Users\\dev\\AppData\\Local\\Programs\\Antigravity\\bin\\language_server_windows_x64.exe\" --enable_lsp --extension_server_port 51234 --csrf_token secret-token-123 --app_data_dir antigravity",
                "C:\\Users\\dev\\AppData\\Local\\Programs\\Antigravity\\bin\\language_server_windows_x64.exe");
            Expect(valid != null && valid.CsrfToken == "secret-token-123" && valid.ExtensionServerPort == 51234, "antigravity process parsing");

            AntigravityClient.ServerProcessInfo windsurf = AntigravityClient.TryParseServerProcess(
                5555,
                "language_server_windows_x64.exe",
                "language_server_windows_x64.exe --csrf_token other-token --app_data_dir windsurf",
                "C:\\Program Files\\Windsurf\\language_server_windows_x64.exe");
            Expect(windsurf == null, "ignore windsurf language server");
        }

        private static void TestAntigravityDaemonDiscovery(JavaScriptSerializer json)
        {
            const string daemonJson = "{\"pid\":37280,\"httpsPort\":54924,\"httpPort\":54925,\"csrfToken\":\"daemon-csrf-token\"}";
            AntigravityClient.ServerProcessInfo info = AntigravityClient.TryParseDaemonDiscovery(
                (IDictionary<string, object>)json.DeserializeObject(daemonJson),
                "ls_1234.json");
            Expect(info != null && info.ProcessId == 37280 && info.HttpsPort == 54924 && info.HttpPort == 54925 && info.CsrfToken == "daemon-csrf-token", "daemon discovery json parsing");
        }

        private static void TestMultiProviderTraySelection()
        {
            var states = new Dictionary<AiProvider, ProviderState>();
            states[AiProvider.Codex] = new ProviderState(AiProvider.Codex);
            states[AiProvider.Gemini] = new ProviderState(AiProvider.Gemini);

            // Neither active -> single fallback icon
            List<AiProvider> noneActive = ProviderInfo.ActiveTrayProviders(TrackedProvidersMode.Both, states);
            Expect(noneActive.Count == 1 && noneActive[0] == AiProvider.Codex, "fallback single tray icon when none active");

            // Only Gemini active -> single Gemini ring
            states[AiProvider.Gemini].Snapshot = new UsageSnapshot { Provider = AiProvider.Gemini };
            List<AiProvider> onlyGemini = ProviderInfo.ActiveTrayProviders(TrackedProvidersMode.Both, states);
            Expect(onlyGemini.Count == 1 && onlyGemini[0] == AiProvider.Gemini, "single gemini ring when only gemini active");

            // Both Codex and Gemini active -> multiple rings (both providers shown on tray)
            states[AiProvider.Codex].Snapshot = new UsageSnapshot { Provider = AiProvider.Codex };
            List<AiProvider> bothActive = ProviderInfo.ActiveTrayProviders(TrackedProvidersMode.Both, states);
            Expect(bothActive.Count == 2 && bothActive[0] == AiProvider.Codex && bothActive[1] == AiProvider.Gemini, "multiple tray rings when both active");

            // Respects user tracking filter
            List<AiProvider> codexOnlySetting = ProviderInfo.ActiveTrayProviders(TrackedProvidersMode.Codex, states);
            Expect(codexOnlySetting.Count == 1 && codexOnlySetting[0] == AiProvider.Codex, "respects codex-only tracking preference");
        }

        private static void Expect(bool condition, string name)
        {
            if (!condition) throw new InvalidOperationException("Failed: " + name);
        }
    }
}
