using Google.Apis.Auth.OAuth2;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Caching.Memory;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using TekstilScada.Core.Models;
using TekstilScada.Models;
using TekstilScada.Repositories;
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

        private static readonly JsonSerializerOptions _jsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            NumberHandling = JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.AllowNamedFloatingPointLiterals,
            Converters = { new JsonStringEnumConverter() }
        };

        private class RawTrendPoint
        {
            public int MachineId { get; set; }
            public DateTime Timestamp { get; set; }
            public decimal Temperature { get; set; }
            public decimal WaterLevel { get; set; }
            public int Rpm { get; set; }
        }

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
            string location = config["VertexAI:Location"] ?? "global";
            string modelId = config["VertexAI:ModelId"] ?? "gemini-3.1-flash-lite";

            string host = location.Equals("global", StringComparison.OrdinalIgnoreCase)
                ? "aiplatform.googleapis.com"
                : $"{location}-aiplatform.googleapis.com";

            _endpointUrl = $"https://{host}/v1/projects/{projectId}/locations/{location}/publishers/google/models/{modelId}:generateContent";

            _credential = GoogleCredential.GetApplicationDefault()
                .CreateScoped("https://www.googleapis.com/auth/cloud-platform");
        }

        public async Task<AiChatResponse> ProcessUserQueryAsync(
            int userId, int companyId, string userLocale, AiChatRequest request)
        {
            var masker = new ScadaPrivacyMasker();
            var machinesMeta = await PreloadFactoryMachineAliasesAsync(request.FactoryId, masker);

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

            string machineDirectory = string.Join(", ", machinesMeta.Select(m =>
                $"{masker.MaskMachineName(m.Id, m.MachineName)}(machineId={m.Id}, type={m.MachineType}, subType={m.MachineSubType})"));

            string sysPrompt = BuildSystemPrompt(userLocale, summary, machineDirectory);
            var tools = GetToolsDeclaration();

            JsonElement currentResponse = await SendVertexRequestAsync(contents, sysPrompt, tools);
            JsonElement finalParts = default;

            for (int round = 0; round < 3; round++)
            {
                var candidateContent = currentResponse.GetProperty("candidates")[0].GetProperty("content");
                var parts = candidateContent.GetProperty("parts");

                var functionCalls = new List<JsonElement>();
                foreach (var p in parts.EnumerateArray())
                {
                    if (p.TryGetProperty("functionCall", out var fc))
                        functionCalls.Add(fc);
                }

                if (!functionCalls.Any())
                {
                    finalParts = parts;
                    break;
                }

                contents.Add(JsonSerializer.Deserialize<object>(candidateContent.GetRawText())!);

                var functionResponseParts = new List<object>();
                foreach (var fnCall in functionCalls)
                {
                    string fnName = fnCall.GetProperty("name").GetString()!;
                    var argsElement = fnCall.TryGetProperty("args", out var a) ? a : default;

                    string maskedToolJson = await ExecuteMaskedFactoryToolAsync(request.FactoryId, fnName, argsElement, masker);
                    functionResponseParts.Add(new
                    {
                        functionResponse = new
                        {
                            name = fnName,
                            response = new { result = maskedToolJson }
                        }
                    });
                }

                contents.Add(new { role = "user", parts = functionResponseParts });

                bool isLastRound = (round == 2);
                currentResponse = await SendVertexRequestAsync(contents, sysPrompt, isLastRound ? null : tools);
                finalParts = currentResponse.GetProperty("candidates")[0].GetProperty("content").GetProperty("parts");
            }

            var textBuilder = new StringBuilder();
            if (finalParts.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in finalParts.EnumerateArray())
                {
                    if (p.TryGetProperty("text", out var t))
                        textBuilder.AppendLine(t.GetString());
                }
            }

            string rawReply = textBuilder.ToString().Trim();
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

        private async Task<List<Machine>> GetCachedMachinesMetaAsync(int factoryId)
        {
            string cacheKey = $"vtx_machines_meta:{factoryId}";
            return await _cache.GetOrCreateAsync(cacheKey, async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
                return await ScadaHub.InvokeOnGatewayFromBackground<List<Machine>>(
                    _hubContext, factoryId, "GetAllMachines") ?? new();
            }) ?? new();
        }

        private async Task<List<Machine>> PreloadFactoryMachineAliasesAsync(int factoryId, ScadaPrivacyMasker masker)
        {
            try
            {
                var machines = await GetCachedMachinesMetaAsync(factoryId);
                foreach (var m in machines)
                {
                    masker.MaskMachineName(m.Id, m.MachineName);
                }
                return machines;
            }
            catch
            {
                return new List<Machine>();
            }
        }

        /// <summary>
        /// Raporlar.razor -> GetEndOfDay ile %100 aynı tarih aralığı (00:00:00 .. 23:59:59, Unspecified)
        /// </summary>
        private static DateTime ParseDateArg(JsonElement args, string propName, DateTime fallback, bool isEndOfDay)
        {
            DateTime target = fallback;

            if (args.ValueKind == JsonValueKind.Object &&
                args.TryGetProperty(propName, out var el) &&
                el.ValueKind == JsonValueKind.String)
            {
                string? raw = el.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    string datePart = raw.Length >= 10 ? raw[..10] : raw;
                    string[] exactFormats = { "yyyy-MM-dd", "dd.MM.yyyy", "dd/MM/yyyy", "yyyy/MM/dd", "d.M.yyyy", "d/M/yyyy" };

                    if (DateTime.TryParseExact(datePart, exactFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var exactDate))
                    {
                        target = exactDate;
                    }
                    else if (DateTime.TryParse(raw, new CultureInfo("tr-TR"), DateTimeStyles.None, out var trDate))
                    {
                        target = trDate;
                    }
                    else if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var invDate))
                    {
                        target = invDate;
                    }
                }
            }

            var cleanDate = DateTime.SpecifyKind(target.Date, DateTimeKind.Unspecified);
            return isEndOfDay ? cleanDate.AddDays(1).AddSeconds(-1) : cleanDate;
        }

        private static string? GetOptionalString(JsonElement args, string propName)
        {
            if (args.ValueKind == JsonValueKind.Object &&
                args.TryGetProperty(propName, out var el) &&
                el.ValueKind == JsonValueKind.String)
            {
                var val = el.GetString()?.Trim();
                if (string.IsNullOrWhiteSpace(val)) return null;

                string lower = val.ToLowerInvariant();
                if (lower is "all" or "tümü" or "tumu" or "hepsi" or "*" or "none" or "null" or "-")
                    return null;

                return val;
            }
            return null;
        }

        private static int? GetOptionalInt(JsonElement args, string propName)
        {
            if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty(propName, out var el))
            {
                if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v) && v > 0)
                    return v;
                if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), out int sv) && sv > 0)
                    return sv;
            }
            return null;
        }

        private static string FormatSecondsToHms(double seconds)
        {
            TimeSpan t = TimeSpan.FromSeconds(Math.Max(0, seconds));
            int totalHours = (int)Math.Floor(t.TotalHours);
            return $"{totalHours:D2}:{t.Minutes:D2}:{t.Seconds:D2}";
        }

        private async Task<List<(Machine Machine, ManualConsumptionSummary Summary)>> FetchManualSummariesAsync(
            int factoryId, DateTime start, DateTime end, int? machineId)
        {
            var allMachines = await GetCachedMachinesMetaAsync(factoryId);
            var targetMachines = machineId.HasValue && machineId.Value > 0
                ? allMachines.Where(m => m.Id == machineId.Value).ToList()
                : allMachines;

            var results = new ConcurrentBag<(Machine, ManualConsumptionSummary)>();
            using var throttler = new SemaphoreSlim(4, 4);

            var tasks = targetMachines.Select(async m =>
            {
                await throttler.WaitAsync();
                try
                {
                    var mf = new ReportFilters
                    {
                        StartTime = start,
                        EndTime = end,
                        MachineId = m.Id
                    };

                    var summary = await ScadaHub.InvokeOnGatewayFromBackground<ManualConsumptionSummary>(
                        _hubContext, factoryId, "GetManualConsumptionReport", mf);

                    if (summary != null)
                    {
                        if (m.MachineType == "Kurutma Makinesi")
                        {
                            summary.ToplamSuTuketimi_Litre = 0;
                        }
                        results.Add((m, summary));
                    }
                }
                catch { }
                finally
                {
                    throttler.Release();
                }
            });

            await Task.WhenAll(tasks);
            return results.ToList();
        }

        private async Task<string> ExecuteMaskedFactoryToolAsync(
            int factoryId, string fnName, JsonElement args, ScadaPrivacyMasker masker)
        {
            DateTime start = ParseDateArg(args, "startDate", DateTime.Today.AddDays(-7), isEndOfDay: false);
            DateTime end = ParseDateArg(args, "endDate", DateTime.Today, isEndOfDay: true);
            int? machineId = GetOptionalInt(args, "machineId");
            string? subType = GetOptionalString(args, "subType");
            string? recipeName = GetOptionalString(args, "recipeName");

            string rawHash = args.ValueKind == JsonValueKind.Undefined ? "none" : args.GetRawText().GetHashCode().ToString();
            string cacheKey = $"vtx_v3:{factoryId}:{fnName}:{start:yyyyMMdd}:{end:yyyyMMdd}:{machineId ?? 0}:{rawHash}";

            var semaphore = _factoryLocks.GetOrAdd(factoryId, _ => new SemaphoreSlim(3, 3));
            await semaphore.WaitAsync();
            try
            {
                // =========================================================================
                // CANLI MAKİNE DURUMLARI
                // =========================================================================
                if (fnName == "get_live_machines")
                {
                    var liveList = await _cache.GetOrCreateAsync($"vtx_live:{factoryId}", async entry =>
                    {
                        entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(20);
                        return await ScadaHub.InvokeOnGatewayFromBackground<List<FullMachineStatus>>(
                            _hubContext, factoryId, "GetAllMachineStatuses") ?? new();
                    }) ?? new();

                    var dbMachines = await GetCachedMachinesMetaAsync(factoryId);
                    var dbDict = dbMachines.ToDictionary(x => x.Id, x => x);

                    var formatted = liveList.Select(s =>
                    {
                        dbDict.TryGetValue(s.MachineId, out var meta);
                        bool isDryer = meta?.MachineType == "Kurutma Makinesi";
                        double tempC = s.ConnectionState == ConnectionStatus.Connected
                            ? Math.Round(s.AnlikSicaklik / (isDryer ? 100.0 : 10.0), 1)
                            : 0;

                        string state = s.ConnectionState != ConnectionStatus.Connected ? "OFFLINE"
                            : s.HasActiveAlarm ? $"ALARM (#{s.ActiveAlarmNumber}: {s.ActiveAlarmText})"
                            : s.IsPaused ? "PAUSED"
                            : s.IsInRecipeMode ? "RUNNING_AUTO"
                            : s.manuel_status ? "RUNNING_MANUAL"
                            : "IDLE_WAITING";

                        return new
                        {
                            MachineId = s.MachineId,
                            MachineAlias = masker.MaskMachineName(s.MachineId, string.IsNullOrWhiteSpace(s.MachineName) ? meta?.MachineName : s.MachineName),
                            Hall = string.IsNullOrWhiteSpace(meta?.MachineHall) ? "Empty" : meta.MachineHall,
                            MachineType = meta?.MachineType ?? "BYMakinesi",
                            SubType = meta?.MachineSubType ?? "",
                            State = state,
                            TemperatureCelsius = tempC,
                            Rpm = s.AnlikDevirRpm,
                            WaterOrHumidity = s.AnlikSuSeviyesi,
                            ProgressPercent = isDryer ? (int?)null : s.ProsesYuzdesi,
                            RecipeName = s.RecipeName,
                            ActiveStep = s.manuel_status ? "Manuel" : $"{s.AktifAdimNo} - {s.AktifAdimAdi}"
                        };
                    }).ToList();

                    return JsonSerializer.Serialize(new
                    {
                        Timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                        HasRecords = formatted.Count > 0,
                        KpiCounts = new
                        {
                            TotalMachines = formatted.Count,
                            Offline = formatted.Count(x => x.State == "OFFLINE"),
                            RunningAuto = formatted.Count(x => x.State == "RUNNING_AUTO"),
                            Alarm = formatted.Count(x => x.State.StartsWith("ALARM")),
                            ManualMode = formatted.Count(x => x.State == "RUNNING_MANUAL"),
                            IdleWaiting = formatted.Count(x => x.State == "IDLE_WAITING")
                        },
                        Machines = formatted
                    }, _jsonOptions);
                }

                // =========================================================================
                // 1. ÜRETİM RAPORU (ByMonth + ByDay + Makine + Reçete)
                // =========================================================================
                if (fnName == "get_production_report")
                {
                    var prodFilters = new ReportFilters
                    {
                        StartTime = start,
                        EndTime = end,
                        MachineId = machineId,
                        RecipeName = recipeName,
                        BatchNo = GetOptionalString(args, "batchNo"),
                        SiparisNo = GetOptionalString(args, "siparisNo"),
                        MusteriNo = GetOptionalString(args, "musteriNo")
                    };

                    var reportItems = await _cache.GetOrCreateAsync(cacheKey, async entry =>
                    {
                        entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(2);
                        return await ScadaHub.InvokeOnGatewayFromBackground<List<ProductionReportItem>>(
                            _hubContext, factoryId, "GetProductionReport", prodFilters) ?? new();
                    }) ?? new();

                    var byMonth = reportItems
                        .GroupBy(x => new { x.StartTime.Year, x.StartTime.Month })
                        .OrderBy(g => g.Key.Year)
                        .ThenBy(g => g.Key.Month)
                        .Select(g => new
                        {
                            Year = g.Key.Year,
                            Month = g.Key.Month,
                            YearMonth = $"{g.Key.Year:D4}-{g.Key.Month:D2}",
                            BatchCount = g.Count(),
                            CompletedBatchCount = g.Count(x => x.EndTime != DateTime.MinValue),
                            TotalWaterLiters = Math.Round(g.Sum(x => x.TotalWater), 0),
                            TotalWaterCubicMeters = Math.Round(g.Sum(x => x.TotalWater) / 1000.0, 3),
                            TotalElectricityKwh = Math.Round(g.Sum(x => x.TotalElectricity) / 1000.0, 3),
                            TotalSteamKg = Math.Round(g.Sum(x => x.TotalSteam), 0)
                        })
                        .ToList();

                    var byDay = reportItems
                        .GroupBy(x => x.StartTime.Date)
                        .OrderBy(g => g.Key)
                        .Select(g => new
                        {
                            Date = g.Key.ToString("yyyy-MM-dd"),
                            DisplayDate = g.Key.ToString("dd.MM.yyyy"),
                            BatchCount = g.Count(),
                            CompletedBatchCount = g.Count(x => x.EndTime != DateTime.MinValue),
                            TotalWaterLiters = Math.Round(g.Sum(x => x.TotalWater), 0),
                            TotalWaterCubicMeters = Math.Round(g.Sum(x => x.TotalWater) / 1000.0, 3),
                            TotalElectricityKwh = Math.Round(g.Sum(x => x.TotalElectricity) / 1000.0, 3),
                            TotalSteamKg = Math.Round(g.Sum(x => x.TotalSteam), 0)
                        })
                        .ToList();

                    var byMachine = reportItems
                        .GroupBy(x => masker.MaskMachineName(x.MachineId, x.MachineName))
                        .Select(g => new
                        {
                            MachineAlias = g.Key,
                            TotalBatchCount = g.Count(),
                            CompletedBatches = g.Count(x => x.EndTime != DateTime.MinValue),
                            InProgressBatches = g.Count(x => x.EndTime == DateTime.MinValue),
                            TotalWaterLiters = Math.Round(g.Sum(x => x.TotalWater), 0),
                            TotalWaterCubicMeters = Math.Round(g.Sum(x => x.TotalWater) / 1000.0, 3),
                            TotalElectricityKwh = Math.Round(g.Sum(x => x.TotalElectricity) / 1000.0, 3),
                            TotalSteamKg = Math.Round(g.Sum(x => x.TotalSteam), 0)
                        })
                        .OrderByDescending(x => x.TotalBatchCount)
                        .ToList();

                    var byRecipe = reportItems
                        .Where(x => !string.IsNullOrWhiteSpace(x.RecipeName))
                        .GroupBy(x => x.RecipeName)
                        .Select(g => new
                        {
                            RecipeName = g.Key,
                            BatchCount = g.Count(),
                            TotalWaterLiters = Math.Round(g.Sum(x => x.TotalWater), 0),
                            TotalElectricityKwh = Math.Round(g.Sum(x => x.TotalElectricity) / 1000.0, 3),
                            TotalSteamKg = Math.Round(g.Sum(x => x.TotalSteam), 0)
                        })
                        .OrderByDescending(x => x.BatchCount)
                        .Take(15)
                        .ToList();

                    return JsonSerializer.Serialize(new
                    {
                        ReportTab = "Üretim Raporu",
                        Period = $"{start:dd.MM.yyyy HH:mm} - {end:dd.MM.yyyy HH:mm}",
                        HasRecords = reportItems.Count > 0,
                        ExactTotalBatchCount = reportItems.Count,
                        ActiveMonthsCount = byMonth.Count,
                        ActiveMonthsList = byMonth.Select(m => m.YearMonth).ToList(),
                        ActiveDaysCount = byDay.Count,
                        ActiveDaysList = byDay.Select(d => d.Date).ToList(),
                        SummaryTotals = new
                        {
                            TotalBatches = reportItems.Count,
                            TotalWaterLiters = Math.Round(reportItems.Sum(x => x.TotalWater), 0),
                            TotalWaterCubicMeters = Math.Round(reportItems.Sum(x => x.TotalWater) / 1000.0, 3),
                            TotalElectricityKwh = Math.Round(reportItems.Sum(x => x.TotalElectricity) / 1000.0, 3),
                            TotalSteamKg = Math.Round(reportItems.Sum(x => x.TotalSteam), 0)
                        },
                        ByMonth = byMonth,
                        ByDay = byDay,
                        ByMachine = byMachine,
                        TopRecipes = byRecipe
                    }, _jsonOptions);
                }

                // =========================================================================
                // 2. GEÇMİŞ ALARMLAR
                // =========================================================================
                if (fnName == "get_alarm_report")
                {
                    var alarmFilters = new ReportFilters { StartTime = start, EndTime = end, MachineId = machineId };

                    var alarms = await _cache.GetOrCreateAsync(cacheKey, async entry =>
                    {
                        entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(2);
                        return await ScadaHub.InvokeOnGatewayFromBackground<List<AlarmReportItem>>(
                            _hubContext, factoryId, "GetAlarmReport", alarmFilters) ?? new();
                    }) ?? new();

                    double GetFinishedAlarmSeconds(AlarmReportItem a)
                    {
                        if (a.EndTime.HasValue && a.EndTime.Value > a.StartTime)
                            return (a.EndTime.Value - a.StartTime).TotalSeconds;
                        if (!string.IsNullOrWhiteSpace(a.Duration) &&
                            !a.Duration.Equals("Active", StringComparison.OrdinalIgnoreCase) &&
                            !a.Duration.Equals("Aktif", StringComparison.OrdinalIgnoreCase) &&
                            TimeSpan.TryParse(a.Duration, out var ts))
                            return ts.TotalSeconds;
                        return 0;
                    }

                    bool IsActiveAlarm(AlarmReportItem a) =>
                        !a.EndTime.HasValue ||
                        string.Equals(a.Duration, "Active", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(a.Duration, "Aktif", StringComparison.OrdinalIgnoreCase);

                    var byMachine = alarms
                        .GroupBy(a => masker.MaskMachineName(null, a.MachineName))
                        .Select(g =>
                        {
                            double sec = g.Sum(GetFinishedAlarmSeconds);
                            return new
                            {
                                MachineAlias = g.Key,
                                AlarmCount = g.Count(),
                                ActiveAlarmCount = g.Count(IsActiveAlarm),
                                FinishedAlarmDurationFormatted = FormatSecondsToHms(sec),
                                FinishedAlarmDurationMinutes = Math.Round(sec / 60.0, 1)
                            };
                        })
                        .OrderByDescending(x => x.AlarmCount)
                        .ToList();

                    var topAlarms = alarms
                        .GroupBy(a => new { a.AlarmNumber, a.AlarmText })
                        .Select(g =>
                        {
                            double sec = g.Sum(GetFinishedAlarmSeconds);
                            return new
                            {
                                AlarmNo = g.Key.AlarmNumber,
                                AlarmText = g.Key.AlarmText,
                                Count = g.Count(),
                                ActiveCount = g.Count(IsActiveAlarm),
                                FinishedAlarmDurationFormatted = FormatSecondsToHms(sec),
                                FinishedAlarmDurationMinutes = Math.Round(sec / 60.0, 1)
                            };
                        })
                        .OrderByDescending(x => x.Count)
                        .Take(15)
                        .ToList();

                    return JsonSerializer.Serialize(new
                    {
                        ReportTab = "Geçmiş Alarmlar",
                        Period = $"{start:dd.MM.yyyy HH:mm} - {end:dd.MM.yyyy HH:mm}",
                        HasRecords = alarms.Count > 0,
                        TotalAlarmRecords = alarms.Count,
                        ActiveAlarmCount = alarms.Count(IsActiveAlarm),
                        ByMachine = byMachine,
                        TopFrequentAlarms = topAlarms
                    }, _jsonOptions);
                }

                // =========================================================================
                // 3. VERİMLİLİK VE DURUM (Resmi Verimlilik Kaynağı)
                // =========================================================================
                if (fnName == "get_efficiency_report")
                {
                    var effFilters = new EfficiencyReportFilters
                    {
                        StartTime = start,
                        EndTime = end,
                        MachineId = machineId,
                        SubType = subType
                    };

                    var effData = await _cache.GetOrCreateAsync(cacheKey, async entry =>
                    {
                        entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(2);
                        return await ScadaHub.InvokeOnGatewayFromBackground<List<EfficiencyLog>>(
                            _hubContext, factoryId, "GetEfficiencyReport", effFilters) ?? new();
                    }) ?? new();

                    double totalAutoSec = effData.Where(x => x.State?.Trim().ToUpperInvariant() == "AUTO").Sum(x => x.DurationSeconds);
                    double totalWaitSec = effData.Where(x =>
                    {
                        var st = x.State?.Trim().ToUpperInvariant();
                        return st == "WAIT" || st == "IDLE";
                    }).Sum(x => x.DurationSeconds);
                    double totalManualSec = effData.Where(x => x.State?.Trim().ToUpperInvariant() == "MANUAL").Sum(x => x.DurationSeconds);

                    double grandTotalSec = totalAutoSec + totalWaitSec + totalManualSec;
                    double overallEfficiency = grandTotalSec > 0 ? Math.Round((totalAutoSec / grandTotalSec) * 100.0, 1) : 0;

                    var byMachine = effData
                        .GroupBy(x => masker.MaskMachineName(x.MachineId, x.MachineName))
                        .Select(g =>
                        {
                            double mAuto = g.Where(x => x.State?.Trim().ToUpperInvariant() == "AUTO").Sum(x => x.DurationSeconds);
                            double mWait = g.Where(x =>
                            {
                                var st = x.State?.Trim().ToUpperInvariant();
                                return st == "WAIT" || st == "IDLE";
                            }).Sum(x => x.DurationSeconds);
                            double mManual = g.Where(x => x.State?.Trim().ToUpperInvariant() == "MANUAL").Sum(x => x.DurationSeconds);
                            double mTotal = mAuto + mWait + mManual;

                            return new
                            {
                                MachineAlias = g.Key,
                                AutoDuration = FormatSecondsToHms(mAuto),
                                AutoHours = Math.Round(mAuto / 3600.0, 2),
                                IdleStoppageDuration = FormatSecondsToHms(mWait),
                                IdleStoppageHours = Math.Round(mWait / 3600.0, 2),
                                ManualDuration = FormatSecondsToHms(mManual),
                                ManualHours = Math.Round(mManual / 3600.0, 2),
                                EfficiencyPercent = mTotal > 0 ? Math.Round((mAuto / mTotal) * 100.0, 1) : 0
                            };
                        })
                        .OrderByDescending(x => x.EfficiencyPercent)
                        .ToList();

                    var stoppageReasons = effData
                        .Where(x => !string.IsNullOrWhiteSpace(x.Reason1))
                        .GroupBy(x => x.Reason1!)
                        .Select(g =>
                        {
                            double sec = g.Sum(x => x.DurationSeconds);
                            return new
                            {
                                Reason = g.Key,
                                OccurrenceCount = g.Count(),
                                DurationFormatted = FormatSecondsToHms(sec),
                                DurationHours = Math.Round(sec / 3600.0, 2)
                            };
                        })
                        .OrderByDescending(x => x.DurationHours)
                        .Take(15)
                        .ToList();

                    return JsonSerializer.Serialize(new
                    {
                        ReportTab = "Verimlilik ve Durum",
                        Period = $"{start:dd.MM.yyyy HH:mm} - {end:dd.MM.yyyy HH:mm}",
                        HasRecords = effData.Count > 0,
                        TotalRecords = effData.Count,
                        DistinctMachineCount = byMachine.Count,
                        OverallKpiCards = new
                        {
                            CalismaAuto = FormatSecondsToHms(totalAutoSec),
                            CalismaAutoHours = Math.Round(totalAutoSec / 3600.0, 2),
                            DurusIdle = FormatSecondsToHms(totalWaitSec),
                            DurusIdleHours = Math.Round(totalWaitSec / 3600.0, 2),
                            ManuelKontrol = FormatSecondsToHms(totalManualSec),
                            ManuelKontrolHours = Math.Round(totalManualSec / 3600.0, 2),
                            OverallEfficiencyPercent = overallEfficiency
                        },
                        ByMachine = byMachine,
                        StoppageReasons = stoppageReasons
                    }, _jsonOptions);
                }

                // =========================================================================
                // 4. TREND ANALİZİ
                // =========================================================================
                if (fnName == "get_trend_analysis")
                {
                    var dbMachines = await GetCachedMachinesMetaAsync(factoryId);
                    int targetMachineId = machineId ?? dbMachines.FirstOrDefault()?.Id ?? 0;

                    if (targetMachineId <= 0)
                    {
                        return JsonSerializer.Serialize(new { HasRecords = false, Error = "Analiz edilecek makine bulunamadı." }, _jsonOptions);
                    }

                    var targetMachine = dbMachines.FirstOrDefault(m => m.Id == targetMachineId);
                    string alias = masker.MaskMachineName(targetMachineId, targetMachine?.MachineName ?? $"Machine_{targetMachineId}");
                    bool isDry = targetMachine?.MachineType == "Kurutma Makinesi";
                    decimal divisor = isDry ? 1.0m : 10.0m;

                    var trendFilters = new ReportFilters
                    {
                        StartTime = start,
                        EndTime = end,
                        MachineId = targetMachineId
                    };

                    var rawObjList = await _cache.GetOrCreateAsync(cacheKey, async entry =>
                    {
                        entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(2);
                        return await ScadaHub.InvokeOnGatewayFromBackground<List<RawTrendPoint>>(
                            _hubContext, factoryId, "GetTrendData", trendFilters) ?? new();
                    }) ?? new();

                    if (!rawObjList.Any())
                    {
                        return JsonSerializer.Serialize(new
                        {
                            ReportTab = "Trend Analizi",
                            MachineAlias = alias,
                            Period = $"{start:dd.MM.yyyy HH:mm} - {end:dd.MM.yyyy HH:mm}",
                            HasRecords = false,
                            DataPointCount = 0,
                            Message = "Seçilen tarih aralığında trend verisi bulunamadı."
                        }, _jsonOptions);
                    }

                    var processed = rawObjList.Select(p => new
                    {
                        p.Timestamp,
                        TempC = Math.Round(p.Temperature / divisor, 1),
                        p.Rpm,
                        p.WaterLevel
                    }).OrderBy(x => x.Timestamp).ToList();

                    const int targetPoints = 60;
                    int groupSize = Math.Max(1, (int)Math.Ceiling((double)processed.Count / targetPoints));
                    var downsampled = processed
                        .Select((x, i) => new { Index = i, Value = x })
                        .GroupBy(x => x.Index / groupSize)
                        .Select(g => new
                        {
                            Time = g.First().Value.Timestamp.ToString("dd.MM HH:mm"),
                            TempC = Math.Round(g.Average(p => (double)p.Value.TempC), 1),
                            Rpm = (int)Math.Round(g.Average(p => p.Value.Rpm)),
                            WaterLevel = Math.Round(g.Average(p => (double)p.Value.WaterLevel), 1)
                        })
                        .ToList();

                    return JsonSerializer.Serialize(new
                    {
                        ReportTab = "Trend Analizi",
                        MachineAlias = alias,
                        Period = $"{start:dd.MM.yyyy HH:mm} - {end:dd.MM.yyyy HH:mm}",
                        HasRecords = true,
                        RawPointCount = processed.Count,
                        Statistics = new
                        {
                            MinTempCelsius = processed.Min(x => x.TempC),
                            MaxTempCelsius = processed.Max(x => x.TempC),
                            AvgTempCelsius = Math.Round(processed.Average(x => x.TempC), 1),
                            MinRpm = processed.Min(x => x.Rpm),
                            MaxRpm = processed.Max(x => x.Rpm),
                            AvgRpm = Math.Round(processed.Average(x => x.Rpm), 0),
                            MinWaterLevel = processed.Min(x => x.WaterLevel),
                            MaxWaterLevel = processed.Max(x => x.WaterLevel),
                            AvgWaterLevel = Math.Round(processed.Average(x => x.WaterLevel), 0)
                        },
                        ChartPoints = downsampled
                    }, _jsonOptions);
                }

                // =========================================================================
                // 5. MANUEL TÜKETİM
                // =========================================================================
                if (fnName == "get_manual_consumption_report")
                {
                    var manualList = await _cache.GetOrCreateAsync(cacheKey, async entry =>
                    {
                        entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(2);
                        return await FetchManualSummariesAsync(factoryId, start, end, machineId);
                    }) ?? new();

                    var rows = manualList
                        .Select(x =>
                        {
                            decimal waterM3 = Math.Round(x.Summary.ToplamSuTuketimi_Litre / 1000.0m, 3);
                            decimal elecKwh = Math.Round(x.Summary.ToplamElektrikTuketimi_kW / 1000.0m, 3);
                            decimal steamKg = Math.Round(x.Summary.ToplamBuharTuketimi_kg, 0);
                            bool hasActivity = !string.Equals(x.Summary.ToplamManuelSure, "00:00:00", StringComparison.Ordinal) ||
                                               waterM3 > 0 || elecKwh > 0 || steamKg > 0;

                            return new
                            {
                                MachineAlias = masker.MaskMachineName(x.Machine.Id, x.Machine.MachineName),
                                HasManualActivity = hasActivity,
                                RaporAraligi = x.Summary.RaporAraligi,
                                ToplamManuelSure = x.Summary.ToplamManuelSure,
                                SuCubicMeters = waterM3,
                                ElektrikKwh = elecKwh,
                                BuharKg = steamKg
                            };
                        })
                        .OrderByDescending(x => x.ElektrikKwh + x.SuCubicMeters + x.BuharKg)
                        .ToList();

                    decimal totWater = Math.Round(rows.Sum(x => x.SuCubicMeters), 3);
                    decimal totElec = Math.Round(rows.Sum(x => x.ElektrikKwh), 3);
                    decimal totSteam = Math.Round(rows.Sum(x => x.BuharKg), 0);

                    return JsonSerializer.Serialize(new
                    {
                        ReportTab = "Manuel Tüketim",
                        Period = $"{start:dd.MM.yyyy} - {end:dd.MM.yyyy}",
                        HasRecords = rows.Any(r => r.HasManualActivity),
                        ActiveMachinesWithManualActivity = rows.Where(r => r.HasManualActivity).ToList(),
                        Totals = new
                        {
                            TotalManualWaterCubicMeters = totWater,
                            TotalManualElectricityKwh = totElec,
                            TotalManualSteamKg = totSteam
                        },
                        Machines = rows
                    }, _jsonOptions);
                }

                // =========================================================================
                // 6. GENEL TÜKETİM RAPORU (+ MANUEL TÜKETİM)
                // =========================================================================
                if (fnName == "get_general_consumption_report")
                {
                    var allMachines = await GetCachedMachinesMetaAsync(factoryId);
                    var targetMachineIds = machineId.HasValue && machineId.Value > 0
                        ? new List<int> { machineId.Value }
                        : allMachines.Select(m => m.Id).ToList();

                    var genFilters = new GeneralDetailedConsumptionFilters
                    {
                        StartTime = start,
                        EndTime = end,
                        MachineIds = targetMachineIds
                    };

                    var items = await _cache.GetOrCreateAsync(cacheKey, async entry =>
                    {
                        entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(2);
                        return await ScadaHub.InvokeOnGatewayFromBackground<List<ProductionReportItem>>(
                            _hubContext, factoryId, "GetGeneralDetailedConsumptionReport", genFilters) ?? new();
                    }) ?? new();

                    var allProdItems = await _cache.GetOrCreateAsync(
                        $"vtx_prod_all:{factoryId}:{start:yyyyMMdd}:{end:yyyyMMdd}:{machineId ?? 0}",
                        async entry =>
                        {
                            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(2);
                            return await ScadaHub.InvokeOnGatewayFromBackground<List<ProductionReportItem>>(
                                _hubContext, factoryId, "GetProductionReport",
                                new ReportFilters { StartTime = start, EndTime = end, MachineId = machineId }) ?? new();
                        }) ?? new();

                    var manualList = await _cache.GetOrCreateAsync(
                        $"vtx_v3:{factoryId}:get_manual_consumption_report:{start:yyyyMMdd}:{end:yyyyMMdd}:{machineId ?? 0}:auto",
                        async entry =>
                        {
                            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(2);
                            return await FetchManualSummariesAsync(factoryId, start, end, machineId);
                        }) ?? new();

                    var manualDict = manualList.ToDictionary(x => x.Machine.Id, x => x.Summary);

                    var byMachine = allMachines
                        .Where(m => targetMachineIds.Contains(m.Id))
                        .Select(m =>
                        {
                            var mBatches = items.Where(b => b.MachineId == m.Id || string.Equals(b.MachineName, m.MachineName, StringComparison.OrdinalIgnoreCase)).ToList();
                            manualDict.TryGetValue(m.Id, out var man);

                            double batchWaterM3 = Math.Round(mBatches.Sum(x => x.TotalWater) / 1000.0, 3);
                            double batchElecKwh = Math.Round(mBatches.Sum(x => x.TotalElectricity) / 1000.0, 3);
                            double batchSteamKg = Math.Round(mBatches.Sum(x => x.TotalSteam), 0);

                            double manWaterM3 = man != null ? Math.Round((double)(man.ToplamSuTuketimi_Litre / 1000.0m), 3) : 0;
                            double manElecKwh = man != null ? Math.Round((double)(man.ToplamElektrikTuketimi_kW / 1000.0m), 3) : 0;
                            double manSteamKg = man != null ? Math.Round((double)man.ToplamBuharTuketimi_kg, 0) : 0;

                            return new
                            {
                                MachineAlias = masker.MaskMachineName(m.Id, m.MachineName),
                                CompletedBatchCount = mBatches.Count,
                                BatchWaterCubicMeters = batchWaterM3,
                                BatchElectricityKwh = batchElecKwh,
                                BatchSteamKg = batchSteamKg,
                                ManualWaterCubicMeters = manWaterM3,
                                ManualElectricityKwh = manElecKwh,
                                ManualSteamKg = manSteamKg,
                                CombinedTotalWaterCubicMeters = Math.Round(batchWaterM3 + manWaterM3, 3),
                                CombinedTotalElectricityKwh = Math.Round(batchElecKwh + manElecKwh, 3),
                                CombinedTotalSteamKg = Math.Round(batchSteamKg + manSteamKg, 0)
                            };
                        })
                        .Where(x => x.CompletedBatchCount > 0 || x.ManualElectricityKwh > 0 || x.ManualWaterCubicMeters > 0 || x.ManualSteamKg > 0)
                        .OrderByDescending(x => x.CombinedTotalElectricityKwh)
                        .ToList();

                    return JsonSerializer.Serialize(new
                    {
                        ReportTab = "Genel Tüketim Raporu (+ Manuel Tüketim)",
                        Period = $"{start:dd.MM.yyyy HH:mm} - {end:dd.MM.yyyy HH:mm}",
                        HasRecords = byMachine.Count > 0 || allProdItems.Count > 0,
                        ExactTotalBatchCountAllStates = allProdItems.Count,
                        CompletedBatchCountOnly = items.Count,
                        NoteOnBatches = "When reporting total batch/production count, ALWAYS report ExactTotalBatchCountAllStates.",
                        FactoryBatchTotals = new
                        {
                            WaterCubicMeters = Math.Round(byMachine.Sum(x => x.BatchWaterCubicMeters), 3),
                            ElectricityKwh = Math.Round(byMachine.Sum(x => x.BatchElectricityKwh), 3),
                            SteamKg = Math.Round(byMachine.Sum(x => x.BatchSteamKg), 0)
                        },
                        FactoryManualTotals = new
                        {
                            WaterCubicMeters = Math.Round(byMachine.Sum(x => x.ManualWaterCubicMeters), 3),
                            ElectricityKwh = Math.Round(byMachine.Sum(x => x.ManualElectricityKwh), 3),
                            SteamKg = Math.Round(byMachine.Sum(x => x.ManualSteamKg), 0)
                        },
                        FactoryGrandTotals = new
                        {
                            TotalWaterCubicMeters = Math.Round(byMachine.Sum(x => x.CombinedTotalWaterCubicMeters), 3),
                            TotalElectricityKwh = Math.Round(byMachine.Sum(x => x.CombinedTotalElectricityKwh), 3),
                            TotalSteamKg = Math.Round(byMachine.Sum(x => x.CombinedTotalSteamKg), 0)
                        },
                        ByMachine = byMachine
                    }, _jsonOptions);
                }

                // =========================================================================
                // BATCH İÇİ DETAY ANALİZİ
                // =========================================================================
                if (fnName == "get_production_detail")
                {
                    int targetMId = GetOptionalInt(args, "machineId") ?? 0;
                    string? bId = GetOptionalString(args, "batchId");

                    if (targetMId <= 0 || string.IsNullOrWhiteSpace(bId))
                        return JsonSerializer.Serialize(new { HasRecords = false, Error = "machineId ve batchId zorunludur." }, _jsonOptions);

                    var detail = await ScadaHub.InvokeOnGatewayFromBackground<ProductionDetailDto>(
                        _hubContext, factoryId, "GetProductionDetail", targetMId, bId);

                    if (detail == null || detail.Header == null)
                        return JsonSerializer.Serialize(new { HasRecords = false, Error = $"Batch '{bId}' için detay kaydı bulunamadı." }, _jsonOptions);

                    double theoSec = detail.Header.TheoreticalCycleTimeSeconds;
                    double actSec = (detail.Header.EndTime != DateTime.MinValue && detail.Header.EndTime > detail.Header.StartTime)
                        ? (detail.Header.EndTime - detail.Header.StartTime).TotalSeconds
                        : (TimeSpan.TryParse(detail.Header.CycleTime, out var ct) ? ct.TotalSeconds : 0);
                    double delaySec = actSec - theoSec;

                    var stepsAnalysis = detail.Steps.Select(s =>
                    {
                        double wSec = TimeSpan.TryParse(s.WorkingTime, out var wt) ? wt.TotalSeconds : 0;
                        double stSec = TimeSpan.TryParse(s.StopTime, out var st) ? st.TotalSeconds : 0;
                        double tSec = s.TheoreticalDurationSeconds > 0
                            ? s.TheoreticalDurationSeconds
                            : (TimeSpan.TryParse(s.TheoreticalTime, out var tt) ? tt.TotalSeconds : 0);

                        return new
                        {
                            s.StepNumber,
                            s.StepName,
                            TheoreticalDuration = FormatSecondsToHms(tSec),
                            WorkingDuration = s.WorkingTime,
                            StopDuration = s.StopTime,
                            Deflection = s.DeflectionTime,
                            DelaySecondsVsTheoretical = Math.Round(wSec - tSec, 0),
                            StopSeconds = Math.Round(stSec, 0)
                        };
                    }).ToList();

                    var alarmsAnalysis = detail.Alarms.Select(a => new
                    {
                        AlarmTime = a.AlarmTime.ToString("dd.MM.yyyy HH:mm:ss"),
                        a.AlarmNumber,
                        a.AlarmType,
                        a.AlarmDescription,
                        DurationFormatted = a.Duration.ToString(@"hh\:mm\:ss"),
                        DurationSeconds = Math.Round(a.Duration.TotalSeconds, 0)
                    }).ToList();

                    return JsonSerializer.Serialize(new
                    {
                        HasRecords = true,
                        BatchId = detail.Header.BatchId,
                        MachineAlias = masker.MaskMachineName(detail.Header.MachineId, detail.Header.MachineName),
                        RecipeName = detail.Header.RecipeName,
                        SiparisNo = detail.Header.SiparisNo,
                        MusteriNo = detail.Header.MusteriNo,
                        StartTime = detail.Header.StartTime.ToString("dd.MM.yyyy HH:mm:ss"),
                        EndTime = detail.Header.EndTime == DateTime.MinValue ? "Devam Ediyor" : detail.Header.EndTime.ToString("dd.MM.yyyy HH:mm:ss"),
                        TheoreticalDuration = FormatSecondsToHms(theoSec),
                        ActualDuration = FormatSecondsToHms(actSec),
                        DelayOrDiffFormatted = $"{(delaySec >= 0 ? "+" : "-")}{FormatSecondsToHms(Math.Abs(delaySec))}",
                        DelaySeconds = Math.Round(delaySec, 0),
                        MachineAlarmDurationFormatted = FormatSecondsToHms(detail.Header.MachineAlarmDurationSeconds),
                        OperatorPauseDurationFormatted = FormatSecondsToHms(detail.Header.OperatorPauseDurationSeconds),
                        Steps = stepsAnalysis,
                        SlowestStepsByDelay = stepsAnalysis.OrderByDescending(x => x.DelaySecondsVsTheoretical).Take(5).ToList(),
                        Alarms = alarmsAnalysis
                    }, _jsonOptions);
                }

                // =========================================================================
                // GECİKME & REÇETE & DURUŞ KÖK-NEDEN ANALİZİ
                // =========================================================================
                if (fnName == "get_delay_and_recipe_analysis")
                {
                    var prodFilters = new ReportFilters
                    {
                        StartTime = start,
                        EndTime = end,
                        MachineId = machineId,
                        RecipeName = recipeName
                    };

                    var prodList = await ScadaHub.InvokeOnGatewayFromBackground<List<ProductionReportItem>>(
                        _hubContext, factoryId, "GetProductionReport", prodFilters) ?? new();

                    var effFilters = new EfficiencyReportFilters
                    {
                        StartTime = start,
                        EndTime = end,
                        MachineId = machineId,
                        SubType = subType
                    };

                    var effList = await ScadaHub.InvokeOnGatewayFromBackground<List<EfficiencyLog>>(
                        _hubContext, factoryId, "GetEfficiencyReport", effFilters) ?? new();

                    var batchDelays = prodList
                        .Where(b => b.EndTime != DateTime.MinValue && b.EndTime > b.StartTime && b.TheoreticalCycleTimeSeconds > 0)
                        .Select(b =>
                        {
                            double actSec = (b.EndTime - b.StartTime).TotalSeconds;
                            double delaySec = actSec - b.TheoreticalCycleTimeSeconds;
                            return new
                            {
                                b.BatchId,
                                MachineAlias = masker.MaskMachineName(b.MachineId, b.MachineName),
                                b.RecipeName,
                                StartTime = b.StartTime.ToString("dd.MM.yyyy HH:mm"),
                                ActualDuration = FormatSecondsToHms(actSec),
                                TheoreticalDuration = FormatSecondsToHms(b.TheoreticalCycleTimeSeconds),
                                DelayFormatted = $"{(delaySec >= 0 ? "+" : "-")}{FormatSecondsToHms(Math.Abs(delaySec))}",
                                DelaySeconds = Math.Round(delaySec, 0),
                                AlarmSeconds = Math.Round(b.MachineAlarmDurationSeconds, 0),
                                PauseSeconds = Math.Round(b.OperatorPauseDurationSeconds, 0)
                            };
                        })
                        .OrderByDescending(x => x.DelaySeconds)
                        .ToList();

                    var recipeSummary = prodList
                        .Where(b => !string.IsNullOrWhiteSpace(b.RecipeName))
                        .GroupBy(b => b.RecipeName)
                        .Select(g =>
                        {
                            var completedWithTheo = g.Where(b => b.EndTime != DateTime.MinValue && b.EndTime > b.StartTime && b.TheoreticalCycleTimeSeconds > 0).ToList();
                            double avgDelaySec = completedWithTheo.Any()
                                ? completedWithTheo.Average(b => (b.EndTime - b.StartTime).TotalSeconds - b.TheoreticalCycleTimeSeconds)
                                : 0;

                            return new
                            {
                                RecipeName = g.Key,
                                BatchCount = g.Count(),
                                AvgDelaySeconds = Math.Round(avgDelaySec, 0),
                                AvgDelayFormatted = $"{(avgDelaySec >= 0 ? "+" : "-")}{FormatSecondsToHms(Math.Abs(avgDelaySec))}",
                                TotalAlarmMinutes = Math.Round(g.Sum(b => b.MachineAlarmDurationSeconds) / 60.0, 1),
                                TotalPauseMinutes = Math.Round(g.Sum(b => b.OperatorPauseDurationSeconds) / 60.0, 1)
                            };
                        })
                        .OrderByDescending(x => x.AvgDelaySeconds)
                        .Take(15)
                        .ToList();

                    var reasons = effList
                        .SelectMany(e => new[] { e.Reason1, e.Reason2, e.Reason3, e.Reason4, e.Reason5 }
                            .Where(r => !string.IsNullOrWhiteSpace(r))
                            .Select(r => new { Reason = r!.Trim(), e.DurationSeconds }))
                        .GroupBy(x => x.Reason)
                        .Select(g => new
                        {
                            Reason = g.Key,
                            Count = g.Count(),
                            TotalDurationFormatted = FormatSecondsToHms(g.Sum(x => x.DurationSeconds)),
                            TotalHours = Math.Round(g.Sum(x => x.DurationSeconds) / 3600.0, 2)
                        })
                        .OrderByDescending(x => x.TotalHours)
                        .Take(15)
                        .ToList();

                    return JsonSerializer.Serialize(new
                    {
                        Period = $"{start:dd.MM.yyyy} - {end:dd.MM.yyyy}",
                        HasRecords = prodList.Count > 0 || effList.Count > 0,
                        TotalBatchCount = prodList.Count,
                        DelayedBatchCount = batchDelays.Count(x => x.DelaySeconds > 0),
                        TopDelayedBatches = batchDelays.Take(15).ToList(),
                        RecipePerformanceAndDelays = recipeSummary,
                        StoppageReasonsFromEfficiency = reasons
                    }, _jsonOptions);
                }

                // =========================================================================
                // 7. EYLEM KAYITLARI
                // =========================================================================
                if (fnName == "get_action_logs")
                {
                    var logFilters = new ActionLogFilters
                    {
                        StartTime = start,
                        EndTime = end,
                        Username = GetOptionalString(args, "username"),
                        Details = GetOptionalString(args, "details")
                    };

                    var logs = await _cache.GetOrCreateAsync(cacheKey, async entry =>
                    {
                        entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(1);
                        return await ScadaHub.InvokeOnGatewayFromBackground<List<ActionLogEntry>>(
                            _hubContext, factoryId, "GetActionLogs", logFilters) ?? new();
                    }) ?? new();

                    var byActionType = logs
                        .GroupBy(x => x.ActionType ?? "Diğer")
                        .Select(g => new { ActionType = g.Key, Count = g.Count() })
                        .OrderByDescending(x => x.Count)
                        .ToList();

                    var recentLogs = logs
                        .Take(40)
                        .Select(l => new
                        {
                            Time = l.Timestamp.ToString("dd.MM.yyyy HH:mm:ss"),
                            User = l.Username,
                            ActionType = l.ActionType,
                            Details = masker.MaskOutgoingText(l.Details ?? "")
                        })
                        .ToList();

                    return JsonSerializer.Serialize(new
                    {
                        ReportTab = "Eylem Kayıtları",
                        Period = $"{start:dd.MM.yyyy HH:mm} - {end:dd.MM.yyyy HH:mm}",
                        HasRecords = logs.Count > 0,
                        TotalLogCount = logs.Count,
                        ByActionType = byActionType,
                        RecentLogs = recentLogs
                    }, _jsonOptions);
                }

                return JsonSerializer.Serialize(new { HasRecords = false, Error = $"Bilinmeyen rapor aracı: {fnName}" }, _jsonOptions);
            }
            finally
            {
                semaphore.Release();
            }
        }

        private async Task<JsonElement> SendVertexRequestAsync(List<object> contents, string sysPrompt, object[]? tools)
        {
            string accessToken = await ((ITokenAccess)_credential).GetAccessTokenForRequestAsync();

            var body = new Dictionary<string, object>
            {
                ["systemInstruction"] = new { parts = new[] { new { text = sysPrompt } } },
                ["contents"] = contents,
                ["generationConfig"] = new { temperature = 0.1, maxOutputTokens = 3072 }
            };
            if (tools != null) body["tools"] = tools;

            using var req = new HttpRequestMessage(HttpMethod.Post, _endpointUrl);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

            using var res = await _httpClient.SendAsync(req);
            string responseBody = await res.Content.ReadAsStringAsync();

            if (!res.IsSuccessStatusCode)
            {
                throw new Exception($"Vertex AI ({(int)res.StatusCode}): {responseBody}");
            }

            using var doc = JsonDocument.Parse(responseBody);
            return doc.RootElement.Clone();
        }

        private string BuildSystemPrompt(string userLocale, string? summary, string machineDirectory) => $@"
You are an industrial textile SCADA & MES analytics assistant for YILMAK Telemetry.
Current date/time: {DateTime.Now:yyyy-MM-dd HH:mm}.
Target Language: {userLocale}.
Factory Machine Directory: {machineDirectory}
{(string.IsNullOrEmpty(summary) ? "" : $"Previous session summary: {summary}")}

SYSTEM ARCHITECTURE (7 OFFICIAL REPORT TABS + DEEP-DIVE TOOLS):
1. Üretim Raporu (`get_production_report`): Exact batch counts (`ExactTotalBatchCount`), monthly (`ByMonth`) and daily (`ByDay`) breakdowns, recipe usage, batch water (Litre & m³), electricity (kWh), steam (kg).
2. Geçmiş Alarmlar (`get_alarm_report`): Alarm counts, active alarms, alarm durations by machine and top alarm types.
3. Verimlilik ve Durum (`get_efficiency_report`): THE ONLY OFFICIAL EFFICIENCY METRIC! Uses `AUTO` (working), `IDLE`/`WAIT` (stoppage), and `MANUAL` durations. Efficiency % = AUTO / (AUTO + IDLE + MANUAL) * 100. (NOTE: Legacy OEE does NOT exist in this system; if the user asks for OEE, efficiency, or dashboard performance, ALWAYS use `get_efficiency_report`!).
4. Trend Analizi (`get_trend_analysis`): Temperature (°C), RPM, and Water Level/Humidity min/max/avg stats and time-series chart for a specific `machineId`.
5. Manuel Tüketim (`get_manual_consumption_report`): Manual mode working duration and manual water (m³), electricity (kWh), steam (kg) per machine.
6. Genel Tüketim Raporu (`get_general_consumption_report`): Completed batch consumption + manual consumption + combined grand totals per machine.
7. Eylem Kayıtları (`get_action_logs`): User activity audit logs (logins, recipe changes, FTP transfers, page visits).
8. Batch İçi Detay Analizi (`get_production_detail`): Step-by-step durations (theoretical vs actual working time, stop time, deflection), slowest/delayed steps, batch alarms, and theoretical vs actual batch delay for a specific `machineId` and `batchId`.
9. Gecikme & Reçete & Duruş Kök-Neden Analizi (`get_delay_and_recipe_analysis`): Most delayed batches (actual vs theoretical duration), recipe usage & average delay/alarm/pause durations, and efficiency stoppage reasons (`Reason1`..`Reason5`).
+ Canlı İzleme (`get_live_machines`): Real-time machine statuses, temperatures (°C), RPM, active recipes/steps.

TRUTH & STRICT NO-FABRICATION RULES:
1. Always call the matching tool(s) before answering. Every number, month, day, machine, recipe, alarm, or consumption value MUST come strictly from tool outputs. Never fabricate, estimate, or fill missing periods/months/days/machines.
2. If `HasRecords` is false or there are no records for the requested period, month, day, or filter, state clearly that no records exist for that period/criteria; do NOT invent data or distribute counts across empty months/days.
3. For monthly breakdowns or ""which months have records"" questions, use ONLY `ByMonth` / `ActiveMonthsList` from `get_production_report`. For daily breakdowns, use ONLY `ByDay` / `ActiveDaysList`.
4. For alarm, general consumption, and manual consumption reports: do not treat zero/empty records or active/unfinished alarms as completed historical consumption or finished stoppage durations; distinguish completed batch consumption, manual consumption, and active vs finished alarms accurately.
5. For free-form questions about ""which step is slow"", ""why a batch was delayed"", ""stoppage reasons inside a batch"", ""which recipe was used"", or ""where production is delayed"", use `get_production_detail` and/or `get_delay_and_recipe_analysis` / `get_efficiency_report` / `get_alarm_report`.
6. All engineering units (°C, m³, Litre, kWh, kg, HH:mm:ss) are ALREADY converted by C# exactly like the Reports screen. Do NOT divide or multiply them again.
7. Keep machine aliases (M_1, M_2...) EXACTLY as given in text and JSON. When calling a tool for a specific machine (e.g., M_5), pass its numeric `machineId` from the Factory Machine Directory above.
8. Write all text, chart titles, axis labels, series names, and table headers strictly in '{userLocale}'.
9. Whenever presenting comparisons, rankings, distributions, trends, or dashboards based on real tool data, append a single valid ```widget_json ... ``` block at the very end. WidgetType MUST be strictly one of: ""bar"", ""line"", ""pie"", ""table"".

EXACT WIDGET FORMAT:
```widget_json
{{
  ""Title"": ""..."",
  ""WidgetType"": ""bar"",
  ""XAxisLabel"": ""..."",
  ""YAxisLabel"": ""..."",
  ""Series"": [
    {{ ""Name"": ""..."", ""Categories"": [""M_1"", ""M_2""], ""Values"": [82.5, 74.1] }}
  ],
  ""TableRows"": [
    {{ ""Makine"": ""M_1"", ""Verimlilik (%)"": 82.5 }}
  ]
}}
```";

        private object[] GetToolsDeclaration() => new object[]
        {
            new
            {
                functionDeclarations = new object[]
                {
                    new
                    {
                        name = "get_production_detail",
                        description = "Get deep-dive details for a specific batch (BatchId): header, theoretical vs actual duration & delay, step-by-step durations (slow/delayed steps), and batch alarms/stoppages.",
                        parameters = new
                        {
                            type = "OBJECT",
                            properties = new
                            {
                                machineId = new { type = "INTEGER", description = "Machine ID from Factory Machine Directory" },
                                batchId = new { type = "STRING", description = "Exact BatchId / BatchNo string" }
                            },
                            required = new[] { "machineId", "batchId" }
                        }
                    },
                    new
                    {
                        name = "get_delay_and_recipe_analysis",
                        description = "Analyze delayed batches (actual duration vs theoretical cycle time), recipe usage & delay rankings, alarm/pause durations, and efficiency stoppage reasons (Reason1..Reason5) for a period.",
                        parameters = new
                        {
                            type = "OBJECT",
                            properties = new
                            {
                                startDate = new { type = "STRING", description = "Start date YYYY-MM-DD" },
                                endDate = new { type = "STRING", description = "End date YYYY-MM-DD" },
                                machineId = new { type = "INTEGER", description = "Optional machine ID" },
                                recipeName = new { type = "STRING", description = "Optional recipe name filter" }
                            }
                        }
                    },
                    new
                    {
                        name = "get_live_machines",
                        description = "Canlı İzleme: Get real-time status, KPI counts, temperature (°C), RPM, water/humidity, active recipe and step of all machines."
                    },
                    new
                    {
                        name = "get_production_report",
                        description = "1. Üretim Raporu: Get exact batch counts (ExactTotalBatchCount), monthly (ByMonth) and daily (ByDay) breakdowns, completed/in-progress batches, recipe usage, and batch water (Litre & m³), electricity (kWh), steam (kg).",
                        parameters = new
                        {
                            type = "OBJECT",
                            properties = new
                            {
                                startDate = new { type = "STRING", description = "Start date YYYY-MM-DD" },
                                endDate = new { type = "STRING", description = "End date YYYY-MM-DD" },
                                machineId = new { type = "INTEGER", description = "Optional machine ID" },
                                recipeName = new { type = "STRING", description = "Optional recipe name filter" },
                                batchNo = new { type = "STRING", description = "Optional batch number filter" },
                                siparisNo = new { type = "STRING", description = "Optional order number filter" },
                                musteriNo = new { type = "STRING", description = "Optional customer number filter" }
                            }
                        }
                    },
                    new
                    {
                        name = "get_alarm_report",
                        description = "2. Geçmiş Alarmlar: Get alarm history counts, active alarms, and alarm durations grouped by machine and top alarm types.",
                        parameters = new
                        {
                            type = "OBJECT",
                            properties = new
                            {
                                startDate = new { type = "STRING", description = "Start date YYYY-MM-DD" },
                                endDate = new { type = "STRING", description = "End date YYYY-MM-DD" },
                                machineId = new { type = "INTEGER", description = "Optional machine ID" }
                            }
                        }
                    },
                    new
                    {
                        name = "get_efficiency_report",
                        description = "3. Verimlilik ve Durum: Official efficiency report (replaces OEE). Returns AUTO working time, IDLE stoppage time, MANUAL control time, overall & per-machine efficiency %, and stoppage reasons.",
                        parameters = new
                        {
                            type = "OBJECT",
                            properties = new
                            {
                                startDate = new { type = "STRING", description = "Start date YYYY-MM-DD" },
                                endDate = new { type = "STRING", description = "End date YYYY-MM-DD" },
                                machineId = new { type = "INTEGER", description = "Optional machine ID" },
                                subType = new { type = "STRING", description = "Optional machine subType filter" }
                            }
                        }
                    },
                    new
                    {
                        name = "get_trend_analysis",
                        description = "4. Trend Analizi: Get temperature (°C), RPM, and water level/humidity min/max/avg statistics and time-series trend points for a machine.",
                        parameters = new
                        {
                            type = "OBJECT",
                            properties = new
                            {
                                startDate = new { type = "STRING", description = "Start date YYYY-MM-DD" },
                                endDate = new { type = "STRING", description = "End date YYYY-MM-DD" },
                                machineId = new { type = "INTEGER", description = "Target machine ID from directory" }
                            },
                            required = new[] { "machineId" }
                        }
                    },
                    new
                    {
                        name = "get_manual_consumption_report",
                        description = "5. Manuel Tüketim: Get manual mode working duration and manual water (m³), electricity (kWh), steam (kg) per machine.",
                        parameters = new
                        {
                            type = "OBJECT",
                            properties = new
                            {
                                startDate = new { type = "STRING", description = "Start date YYYY-MM-DD" },
                                endDate = new { type = "STRING", description = "End date YYYY-MM-DD" },
                                machineId = new { type = "INTEGER", description = "Optional machine ID" }
                            }
                        }
                    },
                    new
                    {
                        name = "get_general_consumption_report",
                        description = "6. Genel Tüketim Raporu: Get completed batch consumption, manual consumption, and combined grand total water (m³), electricity (kWh), steam (kg) per machine.",
                        parameters = new
                        {
                            type = "OBJECT",
                            properties = new
                            {
                                startDate = new { type = "STRING", description = "Start date YYYY-MM-DD" },
                                endDate = new { type = "STRING", description = "End date YYYY-MM-DD" },
                                machineId = new { type = "INTEGER", description = "Optional machine ID" }
                            }
                        }
                    },
                    new
                    {
                        name = "get_action_logs",
                        description = "7. Eylem Kayıtları: Get user action audit logs (logins, recipe saves, FTP transfers, page visits).",
                        parameters = new
                        {
                            type = "OBJECT",
                            properties = new
                            {
                                startDate = new { type = "STRING", description = "Start date YYYY-MM-DD" },
                                endDate = new { type = "STRING", description = "End date YYYY-MM-DD" },
                                username = new { type = "STRING", description = "Optional username filter" },
                                details = new { type = "STRING", description = "Optional details keyword filter" }
                            }
                        }
                    }
                }
            }
        };

        private (string Text, AiWidgetSpec? Widget) ParseStructuredResponse(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return ("", null);

            var match = Regex.Match(
                raw,
                @"```widget_json\s*(\{[\s\S]*?\})\s*```",
                RegexOptions.IgnoreCase);

            if (!match.Success)
            {
                match = Regex.Match(
                    raw,
                    @"```(?:json)?\s*(\{[\s\S]*?""WidgetType""[\s\S]*?\})\s*```",
                    RegexOptions.IgnoreCase);
            }

            if (!match.Success)
                return (raw.Trim(), null);

            string textPart = raw[..match.Index].Trim();
            string jsonPart = match.Groups[1].Value.Trim();

            try
            {
                var spec = JsonSerializer.Deserialize<AiWidgetSpec>(jsonPart, _jsonOptions);
                if (spec == null)
                    return (textPart, null);

                spec.WidgetType = (spec.WidgetType ?? "table").Trim().ToLowerInvariant() switch
                {
                    "column" or "horizontalbar" or "bar" => "bar",
                    "area" or "spline" or "line" => "line",
                    "donut" or "pie" => "pie",
                    _ => "table"
                };

                spec.Series ??= new();
                spec.TableRows ??= new();

                foreach (var s in spec.Series)
                {
                    s.Categories ??= new();
                    s.Values ??= new();
                    int minLen = Math.Min(s.Categories.Count, s.Values.Count);
                    if (s.Categories.Count != minLen) s.Categories = s.Categories.Take(minLen).ToList();
                    if (s.Values.Count != minLen) s.Values = s.Values.Take(minLen).ToList();
                }

                if (!spec.TableRows.Any() && spec.Series.Any() && spec.Series[0].Categories.Any())
                {
                    string catCol = string.IsNullOrWhiteSpace(spec.XAxisLabel) ? "Kategori" : spec.XAxisLabel;
                    for (int i = 0; i < spec.Series[0].Categories.Count; i++)
                    {
                        var row = new Dictionary<string, object>
                        {
                            [catCol] = spec.Series[0].Categories[i]
                        };
                        foreach (var s in spec.Series)
                        {
                            if (i < s.Values.Count)
                                row[string.IsNullOrWhiteSpace(s.Name) ? "Değer" : s.Name] = s.Values[i];
                        }
                        spec.TableRows.Add(row);
                    }
                }

                return (textPart, spec);
            }
            catch
            {
                return (textPart, null);
            }
        }
    }
}