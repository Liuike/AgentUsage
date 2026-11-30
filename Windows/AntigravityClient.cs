using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Management;
using System.Net;
using System.Net.Security;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace AgentUsage.Windows
{
    internal sealed class AntigravityClient
    {
        private const string ServicePrefix = "/exa.language_server_pb.LanguageServerService/";
        private const string QuotaSummaryMethod = "RetrieveUserQuotaSummary";
        private const string UserStatusMethod = "GetUserStatus";
        private const string CommandModelConfigsMethod = "GetCommandModelConfigs";

        private readonly JavaScriptSerializer json = new JavaScriptSerializer();
        private readonly object endpointLock = new object();
        private CachedEndpoint cachedEndpoint;

        public Task<UsageSnapshot> FetchAsync()
        {
            return Task.Factory.StartNew<UsageSnapshot>(delegate { return Fetch(null); }, TaskCreationOptions.LongRunning);
        }

        internal UsageSnapshot FetchWithDiagnostics(List<string> log)
        {
            return Fetch(log);
        }

        private UsageSnapshot Fetch(List<string> log)
        {
            ConfigureTls();

            string customUrl = Environment.GetEnvironmentVariable("AGENTUSAGE_ANTIGRAVITY_URL");
            if (!string.IsNullOrWhiteSpace(customUrl))
            {
                string customCsrf = Environment.GetEnvironmentVariable("AGENTUSAGE_ANTIGRAVITY_CSRF");
                Log(log, "Using AGENTUSAGE_ANTIGRAVITY_URL=" + customUrl.Trim());
                UsageSnapshot customSnapshot = QueryEndpoint(customUrl.Trim().TrimEnd('/'), customCsrf, 5000, log);
                if (customSnapshot != null) return customSnapshot;
                throw new InvalidOperationException("Unable to read Gemini usage from AGENTUSAGE_ANTIGRAVITY_URL.");
            }

            if (log == null)
            {
                CachedEndpoint cached;
                lock (endpointLock) { cached = cachedEndpoint; }
                if (cached != null && IsProcessRunning(cached.ProcessId))
                {
                    try
                    {
                        UsageSnapshot fromCache = QueryEndpoint(cached.BaseUrl, cached.CsrfToken, 4000, null);
                        if (fromCache != null) return fromCache;
                    }
                    catch { }
                    lock (endpointLock) { cachedEndpoint = null; }
                }
            }

            List<ServerProcessInfo> instances = FindAllInstances(log);
            Log(log, "Matched instances: " + instances.Count);
            if (instances.Count == 0)
            {
                if (FindAntigravity() != null)
                    throw new InvalidOperationException("Antigravity is not running. Open Antigravity to view live Gemini usage.");
                throw new InvalidOperationException("Antigravity was not found locally. Install Antigravity or set AGENTUSAGE_ANTIGRAVITY_PATH.");
            }

            Exception lastError = null;
            for (int i = 0; i < instances.Count; i++)
            {
                ServerProcessInfo instance = instances[i];
                List<PortCandidate> ports = CollectCandidatePorts(instance);
                Log(log, "Instance pid=" + instance.ProcessId + " name=" + instance.Name
                    + " hasCsrf=" + (!string.IsNullOrEmpty(instance.CsrfToken))
                    + " httpsPort=" + (instance.HttpsPort.HasValue ? instance.HttpsPort.Value.ToString() : "none")
                    + " httpPort=" + (instance.HttpPort.HasValue ? instance.HttpPort.Value.ToString() : "none")
                    + " candidatePorts=" + ports.Count);
                for (int p = 0; p < ports.Count; p++)
                {
                    PortCandidate candidate = ports[p];
                    string[] schemes = candidate.PreferredScheme != null
                        ? new[] { candidate.PreferredScheme }
                        : new[] { "https", "http" };
                    for (int s = 0; s < schemes.Length; s++)
                    {
                        string baseUrl = schemes[s] + "://" + candidate.Host + ":" + candidate.Port.ToString(CultureInfo.InvariantCulture);
                        try
                        {
                            UsageSnapshot snapshot = QueryEndpoint(baseUrl, instance.CsrfToken, 2500, log);
                            if (snapshot != null)
                            {
                                lock (endpointLock)
                                {
                                    cachedEndpoint = new CachedEndpoint {
                                        ProcessId = instance.ProcessId,
                                        BaseUrl = baseUrl,
                                        CsrfToken = instance.CsrfToken
                                    };
                                }
                                return snapshot;
                            }
                        }
                        catch (Exception ex)
                        {
                            lastError = ex;
                            Log(log, "  " + baseUrl + " exception: " + ex.Message);
                        }
                    }
                }
            }

            if (lastError != null)
                throw new InvalidOperationException("Could not connect to local Antigravity server: " + lastError.Message);
            throw new InvalidOperationException("Antigravity is running, but no local quota endpoint responded.");
        }

        private static void ConfigureTls()
        {
            try
            {
                // Include TLS 1.2 and TLS 1.3 (12288) when supported by the OS/.NET runtime.
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12 | (SecurityProtocolType)12288;
            }
            catch
            {
                try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; }
                catch { }
            }
        }

        private static void Log(List<string> log, string message)
        {
            if (log != null) log.Add(message);
        }

        private UsageSnapshot QueryEndpoint(string baseUrl, string csrfToken, int timeoutMilliseconds, List<string> log)
        {
            IDictionary<string, object> quotaSummary = TryPostRpc(baseUrl, QuotaSummaryMethod,
                "{}", csrfToken, timeoutMilliseconds, log);
            IDictionary<string, object> userStatus = TryPostRpc(baseUrl, UserStatusMethod,
                "{\"metadata\":{\"ideName\":\"antigravity\",\"extensionName\":\"antigravity\",\"locale\":\"en\"}}",
                csrfToken, timeoutMilliseconds, log);
            if (userStatus == null && quotaSummary != null)
            {
                userStatus = TryPostRpc(baseUrl, UserStatusMethod, "{}", csrfToken, timeoutMilliseconds, log);
            }

            if (quotaSummary == null && userStatus == null)
            {
                IDictionary<string, object> commandModels = TryPostRpc(baseUrl, CommandModelConfigsMethod,
                    "{\"metadata\":{\"ideName\":\"antigravity\",\"extensionName\":\"antigravity\",\"locale\":\"en\"}}",
                    csrfToken, timeoutMilliseconds, log);
                if (commandModels == null) return null;
                UsageSnapshot fallbackSnapshot = ParseQuotaResponses(null, null, commandModels);
                return fallbackSnapshot.HasLimits ? fallbackSnapshot : null;
            }

            UsageSnapshot snapshot = ParseQuotaResponses(quotaSummary, userStatus, null);
            if (!snapshot.HasLimits)
            {
                IDictionary<string, object> commandModels = TryPostRpc(baseUrl, CommandModelConfigsMethod,
                    "{\"metadata\":{\"ideName\":\"antigravity\",\"extensionName\":\"antigravity\",\"locale\":\"en\"}}",
                    csrfToken, timeoutMilliseconds, log);
                if (commandModels != null)
                    snapshot = ParseQuotaResponses(quotaSummary, userStatus, commandModels);
            }
            return snapshot.HasLimits || !string.IsNullOrEmpty(snapshot.Plan) || !string.IsNullOrEmpty(snapshot.AccountEmail)
                ? snapshot
                : null;
        }

        private IDictionary<string, object> TryPostRpc(string baseUrl, string method, string bodyJson, string csrfToken, int timeoutMilliseconds, List<string> log)
        {
            try
            {
                var uri = new Uri(baseUrl + ServicePrefix + method);
                var request = (HttpWebRequest)WebRequest.Create(uri);
                request.Method = "POST";
                request.Timeout = timeoutMilliseconds;
                request.ReadWriteTimeout = timeoutMilliseconds;
                request.ContentType = "application/json";
                request.Accept = "application/json";
                request.UserAgent = "AgentUsage-Windows/" + BuildInfo.Version;
                request.Headers["Connect-Protocol-Version"] = "1";
                if (!string.IsNullOrEmpty(csrfToken))
                {
                    request.Headers["X-Codeium-Csrf-Token"] = csrfToken;
                    request.Headers["x-antigravity-csrf-token"] = csrfToken;
                }

                if (uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) && IsLoopbackHost(uri.Host))
                {
                    request.ServerCertificateValidationCallback = delegate { return true; };
                }

                byte[] payload = Encoding.UTF8.GetBytes(bodyJson);
                request.ContentLength = payload.Length;
                using (Stream requestStream = request.GetRequestStream())
                    requestStream.Write(payload, 0, payload.Length);

                using (var response = (HttpWebResponse)request.GetResponse())
                using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                {
                    string content = reader.ReadToEnd();
                    if (string.IsNullOrWhiteSpace(content))
                    {
                        Log(log, "  " + baseUrl + " " + method + " -> HTTP " + (int)response.StatusCode + " (empty)");
                        return null;
                    }
                    var parsed = json.DeserializeObject(content) as IDictionary<string, object>;
                    if (log != null)
                    {
                        string keys = parsed == null ? "non-object" : string.Join(",", new List<string>(parsed.Keys).ToArray());
                        Log(log, "  " + baseUrl + " " + method + " -> HTTP " + (int)response.StatusCode + " keys=[" + keys + "]");
                    }
                    return parsed;
                }
            }
            catch (WebException webEx)
            {
                if (log != null)
                {
                    var httpResponse = webEx.Response as HttpWebResponse;
                    if (httpResponse != null)
                    {
                        string errBody = "";
                        try
                        {
                            using (var errReader = new StreamReader(httpResponse.GetResponseStream(), Encoding.UTF8))
                                errBody = errReader.ReadToEnd();
                        }
                        catch { }
                        if (errBody.Length > 120) errBody = errBody.Substring(0, 120) + "...";
                        Log(log, "  " + baseUrl + " " + method + " -> HTTP " + (int)httpResponse.StatusCode + " " + errBody);
                    }
                    else
                    {
                        Log(log, "  " + baseUrl + " " + method + " -> " + webEx.Status + ": " + webEx.Message);
                    }
                }
                return null;
            }
            catch (Exception ex)
            {
                Log(log, "  " + baseUrl + " " + method + " -> " + ex.GetType().Name + ": " + ex.Message);
                return null;
            }
        }

        private static bool IsLoopbackHost(string host)
        {
            return string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
                || string.Equals(host, "::1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(host, "[::1]", StringComparison.OrdinalIgnoreCase);
        }

        internal UsageSnapshot ParseQuotaResponses(
            IDictionary<string, object> quotaSummaryRoot,
            IDictionary<string, object> userStatusRoot,
            IDictionary<string, object> commandModelsRoot)
        {
            var snapshot = new UsageSnapshot();
            snapshot.Provider = AiProvider.Gemini;
            snapshot.SourceLabel = "Antigravity";
            snapshot.UpdatedAt = DateTime.Now;

            ParseUserStatusMetadata(snapshot, userStatusRoot);
            ParseQuotaSummary(snapshot, quotaSummaryRoot);

            if (!snapshot.HasLimits)
            {
                IDictionary<string, object> userStatus = userStatusRoot == null ? null : (JsonValue.Dict(userStatusRoot, "userStatus") ?? userStatusRoot);
                IDictionary<string, object> cascade = JsonValue.Dict(userStatus, "cascadeModelConfigData");
                ParseClientModelConfigs(snapshot, JsonValue.Array(cascade, "clientModelConfigs"));
            }

            if (!snapshot.HasLimits && commandModelsRoot != null)
            {
                ParseClientModelConfigs(snapshot, JsonValue.Array(commandModelsRoot, "clientModelConfigs"));
            }

            return snapshot;
        }

        private static void ParseUserStatusMetadata(UsageSnapshot snapshot, IDictionary<string, object> root)
        {
            if (root == null) return;
            IDictionary<string, object> userStatus = JsonValue.Dict(root, "userStatus") ?? root;
            snapshot.AccountEmail = JsonValue.String(userStatus, "email");

            IDictionary<string, object> planStatus = JsonValue.Dict(userStatus, "planStatus");
            IDictionary<string, object> planInfo = JsonValue.Dict(planStatus, "planInfo") ?? JsonValue.Dict(userStatus, "planInfo");
            IDictionary<string, object> userTier = JsonValue.Dict(userStatus, "userTier");

            string plan = JsonValue.String(planInfo, "planDisplayName")
                ?? JsonValue.String(planInfo, "planName")
                ?? JsonValue.String(userTier, "name")
                ?? JsonValue.String(planStatus, "planName");
            if (!string.IsNullOrEmpty(plan)) snapshot.Plan = plan;

            double? availablePrompt = JsonValue.Double(planStatus, "availablePromptCredits")
                ?? JsonValue.Double(planInfo, "availablePromptCredits")
                ?? JsonValue.Double(planStatus, "availableFlowCredits");
            double? monthlyPrompt = JsonValue.Double(planInfo, "monthlyPromptCredits")
                ?? JsonValue.Double(planStatus, "monthlyPromptCredits")
                ?? JsonValue.Double(planInfo, "monthlyFlowCredits");
            if (availablePrompt.HasValue)
            {
                snapshot.Credits = new CreditSnapshot {
                    Balance = availablePrompt.Value,
                    MonthlyLimit = monthlyPrompt,
                    HasCredits = true,
                    Unlimited = false,
                    IsPromptCredits = true
                };
            }
        }

        private static void ParseQuotaSummary(UsageSnapshot snapshot, IDictionary<string, object> root)
        {
            if (root == null) return;
            IDictionary<string, object> container = JsonValue.Dict(root, "response")
                ?? JsonValue.Dict(root, "quotaSummary")
                ?? root;

            var geminiBuckets = new List<IDictionary<string, object>>();
            var fallbackBuckets = new List<IDictionary<string, object>>();

            foreach (object groupObj in JsonValue.Array(container, "groups"))
            {
                var group = groupObj as IDictionary<string, object>;
                if (group == null) continue;
                string groupName = JsonValue.String(group, "displayName") ?? "";
                bool isGeminiGroup = groupName.IndexOf("gemini", StringComparison.OrdinalIgnoreCase) >= 0;

                foreach (object bucketObj in JsonValue.Array(group, "buckets"))
                {
                    var bucket = bucketObj as IDictionary<string, object>;
                    if (bucket == null) continue;
                    if (JsonValue.Bool(bucket, "disabled") == true) continue;

                    string bucketId = JsonValue.String(bucket, "bucketId") ?? "";
                    string bucketName = JsonValue.String(bucket, "displayName") ?? "";
                    bool isGeminiBucket = isGeminiGroup
                        || bucketId.IndexOf("gemini", StringComparison.OrdinalIgnoreCase) >= 0
                        || bucketName.IndexOf("gemini", StringComparison.OrdinalIgnoreCase) >= 0;

                    if (isGeminiBucket) geminiBuckets.Add(bucket);
                    else fallbackBuckets.Add(bucket);
                }
            }

            List<IDictionary<string, object>> selected = geminiBuckets.Count > 0 ? geminiBuckets : fallbackBuckets;
            for (int i = 0; i < selected.Count; i++)
            {
                IDictionary<string, object> bucket = selected[i];
                RateWindow window = ParseBucketWindow(bucket);
                if (window == null) continue;

                string scope = (JsonValue.String(bucket, "window") ?? "").ToLowerInvariant();
                string bucketId = (JsonValue.String(bucket, "bucketId") ?? "").ToLowerInvariant();
                string displayName = (JsonValue.String(bucket, "displayName") ?? "").ToLowerInvariant();

                bool isWeekly = scope.Contains("week")
                    || bucketId.Contains("week")
                    || bucketId.Contains("7d")
                    || displayName.Contains("week");
                bool isSession = scope.Contains("session")
                    || scope.Contains("short")
                    || bucketId.Contains("5h")
                    || displayName.Contains("5-hour")
                    || displayName.Contains("5h");

                if (isWeekly)
                {
                    window.WindowMinutes = 10080;
                    window.Label = "7d";
                    if (snapshot.SevenDay == null || window.UsedPercent > snapshot.SevenDay.UsedPercent)
                        snapshot.SevenDay = window;
                }
                else if (isSession || snapshot.FiveHour == null)
                {
                    if (!window.WindowMinutes.HasValue) window.WindowMinutes = 300;
                    if (string.IsNullOrEmpty(window.Label)) window.Label = "5h";
                    if (snapshot.FiveHour == null || window.UsedPercent > snapshot.FiveHour.UsedPercent)
                        snapshot.FiveHour = window;
                }
                else if (snapshot.SevenDay == null)
                {
                    snapshot.SevenDay = window;
                }
                else
                {
                    snapshot.ExtraWindows.Add(window);
                }
            }
        }

        private static RateWindow ParseBucketWindow(IDictionary<string, object> bucket)
        {
            double? remainingFraction = JsonValue.Double(bucket, "remainingFraction");
            double? usedPercent = JsonValue.Double(bucket, "usedPercent");
            DateTime? resetTime = ParseTimestamp(bucket, "resetTime") ?? ParseTimestamp(bucket, "resetsAt");

            double computedUsedPercent;
            if (remainingFraction.HasValue)
            {
                double clamped = Math.Max(0.0, Math.Min(1.0, remainingFraction.Value));
                computedUsedPercent = (1.0 - clamped) * 100.0;
            }
            else if (usedPercent.HasValue)
            {
                computedUsedPercent = Math.Max(0.0, Math.Min(100.0, usedPercent.Value));
            }
            else if (resetTime.HasValue)
            {
                // Proto3 omits 0.0 float values; a bucket with a resetTime and no remainingFraction is exhausted.
                computedUsedPercent = 100.0;
            }
            else
            {
                return null;
            }

            return new RateWindow {
                UsedPercent = computedUsedPercent,
                ResetsAt = resetTime
            };
        }

        private static void ParseClientModelConfigs(UsageSnapshot snapshot, IEnumerable configs)
        {
            if (configs == null) return;
            var geminiModels = new List<ModelQuotaEntry>();
            var allModels = new List<ModelQuotaEntry>();

            foreach (object item in configs)
            {
                var config = item as IDictionary<string, object>;
                if (config == null) continue;
                IDictionary<string, object> quotaInfo = JsonValue.Dict(config, "quotaInfo");
                if (quotaInfo == null) continue;

                RateWindow parsed = ParseBucketWindow(quotaInfo);
                if (parsed == null) continue;

                string label = JsonValue.String(config, "label") ?? "";
                IDictionary<string, object> alias = JsonValue.Dict(config, "modelOrAlias");
                string modelId = JsonValue.String(alias, "model") ?? JsonValue.String(alias, "alias") ?? "";

                var entry = new ModelQuotaEntry {
                    Label = label,
                    ModelId = modelId,
                    Window = parsed
                };
                allModels.Add(entry);
                if (label.IndexOf("gemini", StringComparison.OrdinalIgnoreCase) >= 0
                    || modelId.IndexOf("gemini", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    geminiModels.Add(entry);
                }
            }

            List<ModelQuotaEntry> source = geminiModels.Count > 0 ? geminiModels : allModels;
            if (source.Count == 0) return;

            RateWindow proPool = null;
            RateWindow flashPool = null;
            RateWindow otherPool = null;

            for (int i = 0; i < source.Count; i++)
            {
                ModelQuotaEntry entry = source[i];
                string lower = (entry.Label + " " + entry.ModelId).ToLowerInvariant();
                if (lower.Contains("flash"))
                {
                    if (flashPool == null || entry.Window.UsedPercent > flashPool.UsedPercent)
                    {
                        flashPool = CloneWithLabel(entry.Window, "Flash");
                    }
                }
                else if (lower.Contains("pro") || lower.Contains("ultra") || lower.Contains("neon") || lower.Contains("gemini"))
                {
                    if (proPool == null || entry.Window.UsedPercent > proPool.UsedPercent)
                    {
                        proPool = CloneWithLabel(entry.Window, lower.Contains("pro") ? "Pro" : "Gemini");
                    }
                }
                else if (otherPool == null || entry.Window.UsedPercent > otherPool.UsedPercent)
                {
                    otherPool = CloneWithLabel(entry.Window, ShortModelLabel(entry.Label));
                }
            }

            if (proPool != null) snapshot.FiveHour = proPool;
            if (flashPool != null)
            {
                if (snapshot.FiveHour == null) snapshot.FiveHour = flashPool;
                else snapshot.SevenDay = flashPool;
            }
            if (snapshot.FiveHour == null && otherPool != null) snapshot.FiveHour = otherPool;
        }

        private static RateWindow CloneWithLabel(RateWindow source, string label)
        {
            return new RateWindow {
                UsedPercent = source.UsedPercent,
                WindowMinutes = source.WindowMinutes,
                ResetsAt = source.ResetsAt,
                Label = label
            };
        }

        private static string ShortModelLabel(string label)
        {
            if (string.IsNullOrWhiteSpace(label)) return "Quota";
            string trimmed = label.Trim();
            int space = trimmed.IndexOf(' ');
            string first = space > 0 ? trimmed.Substring(0, space) : trimmed;
            return first.Length > 7 ? first.Substring(0, 7) : first;
        }

        private static DateTime? ParseTimestamp(IDictionary<string, object> dict, string key)
        {
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null) return null;
            object raw = dict[key];
            long? numeric = JsonValue.Long(dict, key);
            if (numeric.HasValue && numeric.Value > 0)
            {
                DateTime epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                long seconds = numeric.Value > 100000000000L ? numeric.Value / 1000L : numeric.Value;
                return epoch.AddSeconds(seconds).ToLocalTime();
            }
            string text = Convert.ToString(raw, CultureInfo.InvariantCulture);
            DateTime parsed;
            if (!string.IsNullOrWhiteSpace(text) && DateTime.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out parsed))
            {
                return parsed.ToLocalTime();
            }
            return null;
        }

        internal static string FindAntigravity()
        {
            var candidates = new List<string>();
            string configured = Environment.GetEnvironmentVariable("AGENTUSAGE_ANTIGRAVITY_PATH");
            if (!string.IsNullOrEmpty(configured)) candidates.Add(configured.Trim('"'));

            AddPathCandidates(candidates, Environment.GetEnvironmentVariable("PATH"));
            try { AddPathCandidates(candidates, Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User)); }
            catch { }
            try { AddPathCandidates(candidates, Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.Machine)); }
            catch { }

            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            candidates.Add(Path.Combine(localAppData, "Programs", "Antigravity", "Antigravity.exe"));
            candidates.Add(Path.Combine(localAppData, "Programs", "Antigravity", "bin", "antigravity.cmd"));
            candidates.Add(Path.Combine(localAppData, "Programs", "Antigravity", "resources", "app", "extensions", "antigravity", "bin", "language_server_windows_x64.exe"));
            candidates.Add(Path.Combine(localAppData, "Antigravity", "Antigravity.exe"));
            candidates.Add(Path.Combine(programFiles, "Antigravity", "Antigravity.exe"));
            candidates.Add(Path.Combine(appData, "npm", "agy.cmd"));
            candidates.Add(Path.Combine(localAppData, "npm", "agy.cmd"));
            candidates.Add(Path.Combine(profile, ".local", "bin", "agy.exe"));

            AddAppPathRegistry(candidates, @"Software\Microsoft\Windows\CurrentVersion\App Paths\Antigravity.exe");
            AddAppPathRegistry(candidates, @"Software\Microsoft\Windows\CurrentVersion\App Paths\agy.exe");

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string candidate in candidates)
            {
                if (string.IsNullOrWhiteSpace(candidate)) continue;
                string normalized;
                try { normalized = Path.GetFullPath(Environment.ExpandEnvironmentVariables(candidate.Trim('"'))); }
                catch { continue; }
                if (seen.Add(normalized) && File.Exists(normalized)) return normalized;
            }

            string[] dataDirectories = {
                Path.Combine(profile, ".gemini", "antigravity"),
                Path.Combine(profile, ".gemini", "antigravity-cli"),
                Path.Combine(localAppData, "Programs", "Antigravity")
            };
            for (int i = 0; i < dataDirectories.Length; i++)
            {
                if (Directory.Exists(dataDirectories[i])) return dataDirectories[i];
            }

            return null;
        }

        private static void AddPathCandidates(List<string> candidates, string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            foreach (string directory in path.Split(Path.PathSeparator))
            {
                string clean = directory.Trim().Trim('"');
                if (clean.Length == 0) continue;
                candidates.Add(Path.Combine(clean, "antigravity.exe"));
                candidates.Add(Path.Combine(clean, "antigravity.cmd"));
                candidates.Add(Path.Combine(clean, "agy.exe"));
                candidates.Add(Path.Combine(clean, "agy.cmd"));
            }
        }

        private static void AddAppPathRegistry(List<string> candidates, string subKey)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(subKey))
                {
                    if (key != null && key.GetValue(null) != null) candidates.Add(Convert.ToString(key.GetValue(null)));
                }
            }
            catch { }
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(subKey))
                {
                    if (key != null && key.GetValue(null) != null) candidates.Add(Convert.ToString(key.GetValue(null)));
                }
            }
            catch { }
        }

        private static bool IsProcessRunning(int pid)
        {
            try
            {
                using (var process = System.Diagnostics.Process.GetProcessById(pid))
                    return !process.HasExited;
            }
            catch
            {
                return false;
            }
        }

        internal List<ServerProcessInfo> FindAllInstances(List<string> log)
        {
            var byPid = new Dictionary<int, ServerProcessInfo>();
            List<ServerProcessInfo> fromDaemon = FindDaemonDiscoveryInstances(log);
            for (int i = 0; i < fromDaemon.Count; i++)
            {
                ServerProcessInfo item = fromDaemon[i];
                if (!byPid.ContainsKey(item.ProcessId) || item.Priority > byPid[item.ProcessId].Priority)
                    byPid[item.ProcessId] = item;
            }

            List<ServerProcessInfo> fromWmi = FindRunningInstances();
            for (int i = 0; i < fromWmi.Count; i++)
            {
                ServerProcessInfo item = fromWmi[i];
                ServerProcessInfo existing;
                if (byPid.TryGetValue(item.ProcessId, out existing))
                {
                    if (string.IsNullOrEmpty(existing.CsrfToken) && !string.IsNullOrEmpty(item.CsrfToken))
                        existing.CsrfToken = item.CsrfToken;
                    if (!existing.ExtensionServerPort.HasValue && item.ExtensionServerPort.HasValue)
                        existing.ExtensionServerPort = item.ExtensionServerPort;
                    if (!existing.ServerPort.HasValue && item.ServerPort.HasValue)
                        existing.ServerPort = item.ServerPort;
                }
                else
                {
                    byPid[item.ProcessId] = item;
                }
            }

            var merged = new List<ServerProcessInfo>(byPid.Values);
            merged.Sort(delegate(ServerProcessInfo a, ServerProcessInfo b)
            {
                int priorityCompare = b.Priority.CompareTo(a.Priority);
                return priorityCompare != 0 ? priorityCompare : b.ProcessId.CompareTo(a.ProcessId);
            });
            return merged;
        }

        private List<ServerProcessInfo> FindDaemonDiscoveryInstances(List<string> log)
        {
            var results = new List<ServerProcessInfo>();
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string[] daemonDirs = {
                Path.Combine(profile, ".gemini", "antigravity", "daemon"),
                Path.Combine(profile, ".gemini", "antigravity-cli", "daemon")
            };

            for (int d = 0; d < daemonDirs.Length; d++)
            {
                string dir = daemonDirs[d];
                if (!Directory.Exists(dir)) continue;
                try
                {
                    var files = new List<FileInfo>(new DirectoryInfo(dir).GetFiles("*.json"));
                    files.Sort(delegate(FileInfo a, FileInfo b) { return b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc); });
                    Log(log, "Daemon dir " + dir + " files=" + files.Count);
                    for (int i = 0; i < files.Count; i++)
                    {
                        try
                        {
                            string raw = File.ReadAllText(files[i].FullName, Encoding.UTF8);
                            var parsed = json.DeserializeObject(raw) as IDictionary<string, object>;
                            ServerProcessInfo info = TryParseDaemonDiscovery(parsed, files[i].Name);
                            if (info != null && (info.ProcessId <= 0 || IsProcessRunning(info.ProcessId)))
                            {
                                results.Add(info);
                            }
                        }
                        catch { }
                    }
                }
                catch { }
            }
            return results;
        }

        internal static ServerProcessInfo TryParseDaemonDiscovery(IDictionary<string, object> dict, string sourceName)
        {
            if (dict == null) return null;
            int? pid = JsonValue.Int(dict, "pid") ?? JsonValue.Int(dict, "processId");
            string csrf = JsonValue.String(dict, "csrfToken")
                ?? JsonValue.String(dict, "csrf_token")
                ?? JsonValue.String(dict, "csrf");
            int? httpsPort = JsonValue.Int(dict, "httpsPort")
                ?? JsonValue.Int(dict, "https_port")
                ?? JsonValue.Int(dict, "httpsServerPort");
            int? httpPort = JsonValue.Int(dict, "httpPort")
                ?? JsonValue.Int(dict, "http_port")
                ?? JsonValue.Int(dict, "httpServerPort");
            int? port = JsonValue.Int(dict, "port")
                ?? JsonValue.Int(dict, "serverPort")
                ?? JsonValue.Int(dict, "extensionServerPort");

            if (!httpsPort.HasValue && !httpPort.HasValue && !port.HasValue && string.IsNullOrEmpty(csrf))
                return null;

            bool isLs = !string.IsNullOrEmpty(sourceName) && sourceName.StartsWith("ls_", StringComparison.OrdinalIgnoreCase);
            return new ServerProcessInfo {
                ProcessId = pid ?? 0,
                Name = "daemon:" + (sourceName ?? "discovery"),
                CsrfToken = csrf,
                HttpsPort = httpsPort,
                HttpPort = httpPort,
                ServerPort = port,
                Priority = (isLs ? 50 : 40) + (!string.IsNullOrEmpty(csrf) ? 20 : 0)
            };
        }

        internal static List<ServerProcessInfo> FindRunningInstances()
        {
            var results = new List<ServerProcessInfo>();
            try
            {
                using (var searcher = new ManagementObjectSearcher(
                    "SELECT ProcessId, Name, CommandLine, ExecutablePath FROM Win32_Process " +
                    "WHERE Name LIKE '%language_server%' OR Name LIKE '%antigravity%' OR Name LIKE '%agy%'"))
                using (ManagementObjectCollection objects = searcher.Get())
                {
                    foreach (ManagementBaseObject obj in objects)
                    {
                        using (obj)
                        {
                            int pid = Convert.ToInt32(obj["ProcessId"]);
                            string name = Convert.ToString(obj["Name"]) ?? "";
                            string commandLine = Convert.ToString(obj["CommandLine"]) ?? "";
                            string executablePath = Convert.ToString(obj["ExecutablePath"]) ?? "";
                            ServerProcessInfo parsed = TryParseServerProcess(pid, name, commandLine, executablePath);
                            if (parsed != null) results.Add(parsed);
                        }
                    }
                }
            }
            catch { }

            results.Sort(delegate(ServerProcessInfo a, ServerProcessInfo b)
            {
                int priorityCompare = b.Priority.CompareTo(a.Priority);
                return priorityCompare != 0 ? priorityCompare : b.ProcessId.CompareTo(a.ProcessId);
            });
            return results;
        }

        internal static ServerProcessInfo TryParseServerProcess(int pid, string name, string commandLine, string executablePath)
        {
            string lowerName = (name ?? "").ToLowerInvariant();
            string lowerCmd = (commandLine ?? "").ToLowerInvariant();
            string lowerPath = (executablePath ?? "").ToLowerInvariant();

            bool isLanguageServer = lowerName.Contains("language_server");
            bool isAgy = lowerName == "agy.exe" || lowerName == "agy";
            if (!isLanguageServer && !isAgy) return null;

            bool mentionsAntigravity = lowerCmd.Contains("antigravity")
                || lowerPath.Contains("antigravity")
                || lowerPath.Contains(".gemini");
            bool mentionsOtherBrand = (lowerCmd.Contains("windsurf") || lowerPath.Contains("windsurf"))
                && !mentionsAntigravity;
            if (mentionsOtherBrand) return null;

            var args = ParseCommandLineFlags(commandLine);
            string csrf = GetFlag(args, "csrf_token", "csrf-token");
            string appDataDir = GetFlag(args, "app_data_dir", "app-data-dir");
            bool isAntigravityDataDir = !string.IsNullOrEmpty(appDataDir)
                && appDataDir.IndexOf("antigravity", StringComparison.OrdinalIgnoreCase) >= 0;

            if (!mentionsAntigravity && !isAntigravityDataDir && !isAgy) return null;

            var info = new ServerProcessInfo();
            info.ProcessId = pid;
            info.Name = name;
            info.CsrfToken = csrf;
            info.ExtensionServerPort = ParsePort(GetFlag(args, "extension_server_port", "extension-server-port"));
            info.ServerPort = ParsePort(GetFlag(args, "https_server_port", "http_server_port", "server_port", "https_port", "http_port", "port"));
            info.Priority = (isLanguageServer ? 20 : 10)
                + (!string.IsNullOrEmpty(csrf) ? 10 : 0)
                + (isAntigravityDataDir ? 5 : 0);
            return info;
        }

        internal static Dictionary<string, string> ParseCommandLineFlags(string commandLine)
        {
            var flags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(commandLine)) return flags;

            List<string> tokens = TokenizeCommandLine(commandLine);
            for (int i = 0; i < tokens.Count; i++)
            {
                string token = tokens[i];
                if (!token.StartsWith("-")) continue;
                string stripped = token.TrimStart('-');
                int equals = stripped.IndexOf('=');
                if (equals > 0)
                {
                    string key = stripped.Substring(0, equals);
                    string value = stripped.Substring(equals + 1);
                    flags[key] = value;
                }
                else if (i + 1 < tokens.Count && !tokens[i + 1].StartsWith("-"))
                {
                    flags[stripped] = tokens[i + 1];
                    i++;
                }
                else
                {
                    flags[stripped] = "true";
                }
            }
            return flags;
        }

        private static List<string> TokenizeCommandLine(string commandLine)
        {
            var tokens = new List<string>();
            var current = new StringBuilder();
            bool inQuotes = false;
            for (int i = 0; i < commandLine.Length; i++)
            {
                char ch = commandLine[i];
                if (ch == '"')
                {
                    inQuotes = !inQuotes;
                }
                else if (char.IsWhiteSpace(ch) && !inQuotes)
                {
                    if (current.Length > 0)
                    {
                        tokens.Add(current.ToString());
                        current.Length = 0;
                    }
                }
                else
                {
                    current.Append(ch);
                }
            }
            if (current.Length > 0) tokens.Add(current.ToString());
            return tokens;
        }

        private static string GetFlag(Dictionary<string, string> flags, params string[] keys)
        {
            for (int i = 0; i < keys.Length; i++)
            {
                string value;
                if (flags.TryGetValue(keys[i], out value) && !string.IsNullOrWhiteSpace(value))
                    return value.Trim();
            }
            return null;
        }

        private static int? ParsePort(string raw)
        {
            int port;
            return !string.IsNullOrWhiteSpace(raw) && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out port)
                && port > 0 && port <= 65535
                ? (int?)port
                : null;
        }

        private static List<PortCandidate> CollectCandidatePorts(ServerProcessInfo instance)
        {
            var ports = new List<PortCandidate>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (instance.HttpsPort.HasValue) AddPortCandidate(ports, seen, "127.0.0.1", instance.HttpsPort.Value, "https");
            if (instance.HttpPort.HasValue) AddPortCandidate(ports, seen, "127.0.0.1", instance.HttpPort.Value, "http");
            if (instance.ServerPort.HasValue) AddPortCandidate(ports, seen, "127.0.0.1", instance.ServerPort.Value, null);
            if (instance.ExtensionServerPort.HasValue) AddPortCandidate(ports, seen, "127.0.0.1", instance.ExtensionServerPort.Value, null);

            if (instance.ProcessId > 0)
            {
                CollectTcpListeners(instance.ProcessId, AfInet, "127.0.0.1", ports, seen);
                CollectTcpListeners(instance.ProcessId, AfInet6, "[::1]", ports, seen);
            }
            return ports;
        }

        private static void AddPortCandidate(List<PortCandidate> ports, HashSet<string> seen, string host, int port, string preferredScheme)
        {
            if (port <= 0 || port > 65535) return;
            string key = (preferredScheme ?? "any") + "://" + host + ":" + port.ToString(CultureInfo.InvariantCulture);
            if (seen.Add(key)) ports.Add(new PortCandidate { Host = host, Port = port, PreferredScheme = preferredScheme });
        }

        private const int AfInet = 2;
        private const int AfInet6 = 23;
        private const int TcpTableOwnerPidListener = 3;

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint GetExtendedTcpTable(
            IntPtr tcpTable,
            ref int bufferLength,
            bool sort,
            int ipVersion,
            int tableClass,
            uint reserved);

        private static void CollectTcpListeners(int pid, int addressFamily, string host, List<PortCandidate> ports, HashSet<string> seen)
        {
            int bufferSize = 0;
            GetExtendedTcpTable(IntPtr.Zero, ref bufferSize, true, addressFamily, TcpTableOwnerPidListener, 0);
            if (bufferSize <= 0) return;

            IntPtr buffer = Marshal.AllocHGlobal(bufferSize);
            try
            {
                uint status = GetExtendedTcpTable(buffer, ref bufferSize, true, addressFamily, TcpTableOwnerPidListener, 0);
                if (status != 0) return;

                int rowCount = Marshal.ReadInt32(buffer);
                int rowOffset = 4;
                int rowSize = addressFamily == AfInet ? 24 : 56;
                int portOffset = addressFamily == AfInet ? 8 : 20;
                int pidOffset = addressFamily == AfInet ? 20 : 52;

                for (int i = 0; i < rowCount; i++)
                {
                    int entryBase = rowOffset + i * rowSize;
                    if (entryBase + rowSize > bufferSize) break;
                    int owningPid = Marshal.ReadInt32(buffer, entryBase + pidOffset);
                    if (owningPid != pid) continue;

                    int rawPort = Marshal.ReadInt32(buffer, entryBase + portOffset);
                    int port = ((rawPort & 0xFF) << 8) | ((rawPort >> 8) & 0xFF);
                    AddPortCandidate(ports, seen, host, port, null);
                }
            }
            catch { }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        private sealed class PortCandidate
        {
            public string Host;
            public int Port;
            public string PreferredScheme;
        }

        internal sealed class ServerProcessInfo
        {
            public int ProcessId;
            public string Name;
            public string CsrfToken;
            public int? HttpsPort;
            public int? HttpPort;
            public int? ExtensionServerPort;
            public int? ServerPort;
            public int Priority;
        }

        private sealed class CachedEndpoint
        {
            public int ProcessId;
            public string BaseUrl;
            public string CsrfToken;
        }

        private sealed class ModelQuotaEntry
        {
            public string Label;
            public string ModelId;
            public RateWindow Window;
        }
    }
}
