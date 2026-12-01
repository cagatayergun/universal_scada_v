using Google.Apis.Auth.OAuth2;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Caching.Memory;
using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using TekstilScada.Core.Models;
using TekstilScada.Models;
using TekstilScada.WebAPI.Hubs;
using TekstilScada.WebAPI.Repositories;

namespace TekstilScada.WebAPI.Services
{
    public class VertexScadaOrchestrator
    {
        private readonly HttpClient _httpClient;
        private readonly IHubContext<ScadaHub> _hubContext;
        private readonly IMemoryCache _cache;
        private readonly AiRepository _aiRepo;
        private readonly GoogleCredential _credential;
        private readonly string _endpointUrl;

        private static readonly ConcurrentDictionary<int, SemaphoreSlim> _factoryLocks = new();

        public VertexScadaOrchestrator(
            HttpClient httpClient,
            IHubContext<ScadaHub> hubContext,
            IMemoryCache cache,
            AiRepository aiRepo,
            IConfiguration config)
        {
            _httpClient = httpClient;
            _hubContext = hubContext;
            _cache = cache;
            _aiRepo = aiRepo;

            string projectId = config["VertexAI:ProjectId"] ?? "tekstil-scada-ai";
            string location = config["VertexAI:Location"] ?? "europe-west3";
            string modelId = config["VertexAI:ModelId"] ?? "gemini-2.5-flash-lite";

            _endpointUrl = $"https://{location}-aiplatform.googleapis.com/v1/projects/{projectId}/locations/{location}/publishers/google/models/{modelId}:generateContent";

            _credential = GoogleCredential.GetApplicationDefault()
                .CreateScoped("https://www.googleapis.com/auth/cloud-platform");
        }

        public async Task<AiChatResponse> ProcessUserQueryAsync(
            int userId, int companyId, string userLocale, AiChatRequest request)
        {
            var masker = new ScadaPrivacyMasker();

            int convId = request.ConversationId
                ?? await _aiRepo.CreateConversationAsync(userId, companyId, request.FactoryId, request.Message);

            await _aiRepo.SaveMessageAsync(convId, "user", request.Message, null);

            var history = await _aiRepo.GetRecentMessagesAsync(convId, limit: 6);
            var summary = await _aiRepo.GetConversationSummaryAsync(convId);

            var contents = new List<object>();
            foreach (var msg in history)
            {
                contents.Add(new
                {
                    role = msg.Role == "assistant" ? "model" : "user",
                    parts = new[] { new { text = masker.MaskOutgoingText(msg.Content) } }
                });
            }

            var firstResponse = await SendVertexRequestAsync(contents, BuildSystemPrompt(userLocale, summary), GetToolsDeclaration());
            var candidateContent = firstResponse.GetProperty("candidates")[0].GetProperty("content");
            var firstPart = candidateContent.GetProperty("parts")[0];

            if (firstPart.TryGetProperty("functionCall", out var fnCall))
            {
                string fnName = fnCall.GetProperty("name").GetString()!;
                var argsElement = fnCall.TryGetProperty("args", out var a) ? a : default;

                string maskedToolJson = await ExecuteMaskedFactoryToolAsync(request.FactoryId, fnName, argsElement, masker);

                contents.Add(JsonSerializer.Deserialize<object>(candidateContent.GetRawText())!);
                contents.Add(new
                {
                    role = "user",
                    parts = new[]
                    {
                        new
                        {
                            functionResponse = new
                            {
                                name = fnName,
                                response = new { result = maskedToolJson }
                            }
                        }
                    }
                });

                var secondResponse = await SendVertexRequestAsync(contents, BuildSystemPrompt(userLocale, summary), tools: null);
                firstPart = secondResponse.GetProperty("candidates")[0].GetProperty("content").GetProperty("parts")[0];
            }

            string rawReply = firstPart.GetProperty("text").GetString() ?? "";
            string unmaskedReply = masker.UnmaskIncomingText(rawReply);
            var (replyText, widgetSpec) = ParseStructuredResponse(unmaskedReply);

            string? widgetJson = widgetSpec != null ? JsonSerializer.Serialize(widgetSpec) : null;
            await _aiRepo.SaveMessageAsync(convId, "assistant", replyText, widgetJson);

            return new AiChatResponse
            {
                ConversationId = convId,
                ReplyText = replyText,
                Widget = widgetSpec
            };
        }

        private async Task<string> ExecuteMaskedFactoryToolAsync(
            int factoryId, string fnName, JsonElement args, ScadaPrivacyMasker masker)
        {
            string rawArgs = args.ValueKind == JsonValueKind.Undefined ? "{}" : args.GetRawText();
            string cacheKey = $"vtx_tool:{factoryId}:{fnName}:{rawArgs.GetHashCode()}";

            DateTime start = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("startDate", out var s)
                ? DateTime.Parse(s.GetString()!) : DateTime.Today.AddDays(-7);
            DateTime end = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("endDate", out var e)
                ? DateTime.Parse(e.GetString()!) : DateTime.Now;
            int? machineId = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("machineId", out var m) && m.ValueKind == JsonValueKind.Number
                ? m.GetInt32() : null;

            var filters = new ReportFilters { StartTime = start, EndTime = end, MachineId = machineId };
            var semaphore = _factoryLocks.GetOrAdd(factoryId, _ => new SemaphoreSlim(3, 3));

            await semaphore.WaitAsync();
            try
            {
                if (fnName == "get_live_machines")
                {
                    var machines = await _cache.GetOrCreateAsync(cacheKey, async entry =>
                    {
                        entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(30);
                        return await ScadaHub.InvokeOnGatewayFromBackground<List<FullMachineStatus>>(
                            _hubContext, factoryId, "GetAllMachineStatuses") ?? new();
                    });

                    return MaskSerializedList(machines!, masker);
                }

                if (fnName == "get_oee_report")
                {
                    var oeeList = await _cache.GetOrCreateAsync(cacheKey, async entry =>
                    {
                        entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(2);
                        return await ScadaHub.InvokeOnGatewayFromBackground<List<OeeData>>(
                            _hubContext, factoryId, "GetOeeReport", filters) ?? new();
                    });

                    return MaskSerializedList(oeeList!, masker);
                }

                if (fnName == "get_alarm_report")
                {
                    var alarms = await _cache.GetOrCreateAsync(cacheKey, async entry =>
                    {
                        entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(2);
                        return await ScadaHub.InvokeOnGatewayFromBackground<List<AlarmReportItem>>(
                            _hubContext, factoryId, "GetAlarmReport", filters) ?? new();
                    });

                    return MaskSerializedList(alarms!, masker);
                }

                var totals = await ScadaHub.InvokeOnGatewayFromBackground<ConsumptionTotals>(
                    _hubContext, factoryId, "GetConsumptionTotalsForPeriod", filters);
                return JsonSerializer.Serialize(totals ?? new ConsumptionTotals());
            }
            finally
            {
                semaphore.Release();
            }
        }

        private static string MaskSerializedList<T>(List<T> items, ScadaPrivacyMasker masker)
        {
            var rawJson = JsonSerializer.Serialize(items);
            using var doc = JsonDocument.Parse(rawJson);
            var maskedList = new List<Dictionary<string, object?>>();
            int index = 1;

            foreach (var elem in doc.RootElement.EnumerateArray())
            {
                var dict = new Dictionary<string, object?>();
                int mId = index++;
                string? realName = null;

                if (elem.TryGetProperty("MachineId", out var idProp) && idProp.ValueKind == JsonValueKind.Number)
                    mId = idProp.GetInt32();
                if (elem.TryGetProperty("MachineName", out var nameProp) && nameProp.ValueKind == JsonValueKind.String)
                    realName = nameProp.GetString();

                string alias = masker.MaskMachineName(mId, realName);

                foreach (var prop in elem.EnumerateObject())
                {
                    if (prop.NameEquals("MachineName"))
                        dict[prop.Name] = alias;
                    else if (prop.NameEquals("OperatorName") || prop.NameEquals("BatchNo") || prop.NameEquals("PartiNo"))
                        continue; // Kişisel/ticari hassas alanları dışarı çıkarma
                    else
                        dict[prop.Name] = prop.Value.Clone();
                }
                maskedList.Add(dict);
            }
            return JsonSerializer.Serialize(maskedList);
        }

        private async Task<JsonElement> SendVertexRequestAsync(List<object> contents, string sysPrompt, object[]? tools)
        {
            string accessToken = await ((ITokenAccess)_credential).GetAccessTokenForRequestAsync();

            var body = new Dictionary<string, object>
            {
                ["systemInstruction"] = new { parts = new[] { new { text = sysPrompt } } },
                ["contents"] = contents,
                ["generationConfig"] = new { temperature = 0.2, maxOutputTokens = 2048 }
            };
            if (tools != null) body["tools"] = tools;

            using var req = new HttpRequestMessage(HttpMethod.Post, _endpointUrl);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

            using var res = await _httpClient.SendAsync(req);
            res.EnsureSuccessStatusCode();

            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            return doc.RootElement.Clone();
        }

        private string BuildSystemPrompt(string userLocale, string? summary) => $@"
You are an industrial textile SCADA & MES analytics assistant.
Current date/time: {DateTime.Now:yyyy-MM-dd HH:mm}.
Target Language: {userLocale}.
{(string.IsNullOrEmpty(summary) ? "" : $"Previous session summary: {summary}")}
RULES:
1. Always invoke the provided functions to retrieve factory metrics. Never fabricate numbers.
2. Keep machine aliases (like M_1, M_12) exact in your text and JSON so the local server can restore real names.
3. Write all explanations, chart titles, axis labels, and table headers strictly in '{userLocale}'.
4. When visualizing comparisons, rankings, or trends, append a single JSON block at the end wrapped in ```widget_json ... ``` matching:
{{""Title"":""..."",""WidgetType"":""bar|line|pie|table"",""XAxisLabel"":""..."",""YAxisLabel"":""..."",""Series"":[{{""Name"":""..."",""Categories"":[""...""],""Values"":[0]}}],""TableRows"":[{{""Col"":""Val""}}]}}";

        private object[] GetToolsDeclaration() => new object[]
        {
            new
            {
                functionDeclarations = new object[]
                {
                    new { name = "get_live_machines", description = "Get real-time status, temperature, RPM, step and active alarms of machines." },
                    new
                    {
                        name = "get_oee_report",
                        description = "Get Availability, Performance, Quality and OEE percentages per machine.",
                        parameters = new
                        {
                            type = "OBJECT",
                            properties = new
                            {
                                startDate = new { type = "STRING", description = "ISO 8601 start date" },
                                endDate = new { type = "STRING", description = "ISO 8601 end date" },
                                machineId = new { type = "INTEGER", description = "Optional machine ID" }
                            }
                        }
                    },
                    new
                    {
                        name = "get_alarm_report",
                        description = "Get machine alarm frequencies and downtime durations.",
                        parameters = new
                        {
                            type = "OBJECT",
                            properties = new
                            {
                                startDate = new { type = "STRING", description = "ISO 8601 start date" },
                                endDate = new { type = "STRING", description = "ISO 8601 end date" }
                            }
                        }
                    },
                    new
                    {
                        name = "get_consumption_totals",
                        description = "Get total electricity, water and steam consumption for a period.",
                        parameters = new
                        {
                            type = "OBJECT",
                            properties = new
                            {
                                startDate = new { type = "STRING", description = "ISO 8601 start date" },
                                endDate = new { type = "STRING", description = "ISO 8601 end date" }
                            }
                        }
                    }
                }
            }
        };

        private (string Text, AiWidgetSpec? Widget) ParseStructuredResponse(string raw)
        {
            const string marker = "```widget_json";
            int idx = raw.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return (raw.Trim(), null);

            string textPart = raw[..idx].Trim();
            string jsonPart = raw[(idx + marker.Length)..].Replace("```", "").Trim();
            try
            {
                var spec = JsonSerializer.Deserialize<AiWidgetSpec>(jsonPart,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                return (textPart, spec);
            }
            catch { return (textPart, null); }
        }
    }
}