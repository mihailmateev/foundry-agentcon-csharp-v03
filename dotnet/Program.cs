using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Identity.Client;

internal static class Program
{
    private static readonly HashSet<string> SeenToolCalls = new(StringComparer.OrdinalIgnoreCase);

    private static string GetEnv(string name) =>
        Environment.GetEnvironmentVariable(name) ?? throw new Exception($"Missing env var: {name}");

    private static string? GetEnvOptional(string name) => Environment.GetEnvironmentVariable(name);

    private static string GetTenant()
    {
        var tid = GetEnvOptional("FOUNDRY_TENANT_ID");
        var tdom = GetEnvOptional("FOUNDRY_TENANT_DOMAIN");

        if (!string.IsNullOrWhiteSpace(tid)) return tid.Trim();
        if (!string.IsNullOrWhiteSpace(tdom)) return tdom.Trim();

        throw new Exception("Set FOUNDRY_TENANT_ID (GUID) OR FOUNDRY_TENANT_DOMAIN (e.g. contoso.onmicrosoft.com).");
    }

    private static string RepoRoot()
    {
        // dotnet run => bin/Debug/net8.0; go up to repo root folder
        var baseDir = AppContext.BaseDirectory;
        return Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", ".."));
    }

    private static string AgentsDir() => Path.Combine(RepoRoot(), "agents");

    private static string ReadTextFile(string fileName)
    {
        var path = Path.Combine(AgentsDir(), fileName);
        if (!File.Exists(path)) throw new Exception($"File not found: {path}");
        return File.ReadAllText(path).Trim();
    }

    private static async Task<string> GetTokenInteractiveAsync()
    {
        var tenant = GetTenant();
        const string clientId = "04b07795-8ddb-461a-bbee-02f9e1bf7b46"; // Azure CLI public client id

        var app = PublicClientApplicationBuilder
            .Create(clientId)
            .WithAuthority($"https://login.microsoftonline.com/{tenant}")
            .WithDefaultRedirectUri()
            .Build();

        var scopes = new[] { "https://ai.azure.com/.default" };

        var result = await app.AcquireTokenInteractive(scopes)
            .WithPrompt(Prompt.SelectAccount)
            .ExecuteAsync();

        return result.AccessToken;
    }

    private static async Task UpdateAgentInstructionsAsync(HttpClient http, string endpoint, string assistantId, string instructions)
    {
        var url = $"{endpoint}/assistants/{assistantId}?api-version=v1";
        var body = new { instructions };

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };

        using var resp = await http.SendAsync(req);
        var txt = await resp.Content.ReadAsStringAsync();

        if (!resp.IsSuccessStatusCode)
            throw new Exception($"UpdateAgent failed ({(int)resp.StatusCode}): {txt}");
    }

    private static string? TryExtractTextDelta(JsonElement root)
    {
        // message delta shape: delta.content[].text.value
        if (root.TryGetProperty("delta", out var delta) &&
            delta.TryGetProperty("content", out var contentArr) &&
            contentArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in contentArr.EnumerateArray())
            {
                if (item.TryGetProperty("text", out var textObj))
                {
                    if (textObj.ValueKind == JsonValueKind.Object &&
                        textObj.TryGetProperty("value", out var v) &&
                        v.ValueKind == JsonValueKind.String)
                        return v.GetString();

                    if (textObj.ValueKind == JsonValueKind.String)
                        return textObj.GetString();
                }
            }
        }
        return null;
    }

    private static void LogConnectedAgentToolCallsIfAny(JsonElement root)
    {
        if (!root.TryGetProperty("step_details", out var stepDetails) || stepDetails.ValueKind != JsonValueKind.Object)
            return;

        if (!stepDetails.TryGetProperty("tool_calls", out var toolCalls) || toolCalls.ValueKind != JsonValueKind.Array)
            return;

        foreach (var tc in toolCalls.EnumerateArray())
        {
            if (!tc.TryGetProperty("type", out var typeEl) || typeEl.ValueKind != JsonValueKind.String)
                continue;

            var type = typeEl.GetString() ?? "";
            if (!type.Contains("connected", StringComparison.OrdinalIgnoreCase))
                continue;

            string? callId = null;
            if (tc.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                callId = idEl.GetString();

            var dedupeKey = callId ?? tc.GetRawText();
            if (!SeenToolCalls.Add(dedupeKey))
                continue;

            string? connectedId = null;
            string? connectedName = null;

            if (tc.TryGetProperty("connected_agent", out var ca) && ca.ValueKind == JsonValueKind.Object)
            {
                if (ca.TryGetProperty("id", out var cid) && cid.ValueKind == JsonValueKind.String)
                    connectedId = cid.GetString();
                if (ca.TryGetProperty("name", out var cn) && cn.ValueKind == JsonValueKind.String)
                    connectedName = cn.GetString();
            }

            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine();
            Console.WriteLine($"[TOOL] connected_agent invoked -> name={connectedName ?? "?"}, agentId={connectedId ?? "?"}, callId={callId ?? "(none)"}");
            Console.ResetColor();
        }
    }

    public static async Task Main(string[] args)
    {
        var endpoint = GetEnv("FOUNDRY_PROJECT_ENDPOINT").TrimEnd('/');

        var agendaAgentId = ReadTextFile("agenda.agent.id.txt");
        var speakerAgentId = ReadTextFile("speaker.agent.id.txt");

        var doUpdateAgents = args.Any(a => a.Equals("--update-agents", StringComparison.OrdinalIgnoreCase));
        var userArgs = args.Where(a => !a.Equals("--update-agents", StringComparison.OrdinalIgnoreCase)).ToArray();

        var userPrompt = userArgs.Length > 0
            ? string.Join(" ", userArgs)
            : "Create a 1-day workshop agenda with defaults and request missing speaker bios via the speaker agent.";

        var token = await GetTokenInteractiveAsync();

        using var http = new HttpClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        if (doUpdateAgents)
        {
            Console.WriteLine("Updating agent instructions from ./agents/*.instructions.txt ...");

            var agendaInstr = ReadTextFile("agenda.instructions.txt");
            var speakerInstr = ReadTextFile("speaker.instructions.txt");

            await UpdateAgentInstructionsAsync(http, endpoint, speakerAgentId, speakerInstr);
            Console.WriteLine(" - Speaker agent updated.");

            await UpdateAgentInstructionsAsync(http, endpoint, agendaAgentId, agendaInstr);
            Console.WriteLine(" - Agenda agent updated.");

            Console.WriteLine("Done updating agents.\n");
        }

        // STREAMING RUN (single request, no double-send)
        http.DefaultRequestHeaders.Accept.Clear();
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        var runUrl = $"{endpoint}/threads/runs?api-version=v1";
        var runBody = new
        {
            assistant_id = agendaAgentId,
            stream = true,
            thread = new
            {
                messages = new object[]
                {
                    new { role = "user", content = userPrompt }
                }
            }
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, runUrl)
        {
            Content = new StringContent(JsonSerializer.Serialize(runBody), Encoding.UTF8, "application/json")
        };

        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        resp.EnsureSuccessStatusCode();

        await using var stream = await resp.Content.ReadAsStreamAsync();
        using var reader = new StreamReader(stream);

        Console.WriteLine("=== STREAMING START ===\n");

        string? currentEvent = null;

        while (!reader.EndOfStream)
        {
            var line = await reader.ReadLineAsync();
            if (line is null) break;

            if (line.StartsWith("event:", StringComparison.OrdinalIgnoreCase))
            {
                currentEvent = line["event:".Length..].Trim();
                continue;
            }

            if (line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var data = line["data:".Length..].Trim();

                if (data == "[DONE]") break;
                if (string.IsNullOrWhiteSpace(data)) continue;

                try
                {
                    using var doc = JsonDocument.Parse(data);
                    var root = doc.RootElement;

                    var isRunStep = (currentEvent?.Contains("run.step", StringComparison.OrdinalIgnoreCase) ?? false) ||
                                    (root.TryGetProperty("object", out var obj) &&
                                     obj.ValueKind == JsonValueKind.String &&
                                     (obj.GetString() ?? "").Contains("run.step", StringComparison.OrdinalIgnoreCase));

                    if (isRunStep)
                        LogConnectedAgentToolCallsIfAny(root);

                    var isMessageDelta = (currentEvent?.Contains("message.delta", StringComparison.OrdinalIgnoreCase) ?? false) ||
                                         (root.TryGetProperty("object", out var obj2) &&
                                          obj2.ValueKind == JsonValueKind.String &&
                                          (obj2.GetString() ?? "").Contains("message.delta", StringComparison.OrdinalIgnoreCase));

                    if (isMessageDelta)
                    {
                        var delta = TryExtractTextDelta(root);
                        if (!string.IsNullOrEmpty(delta))
                            Console.Write(delta);
                    }
                }
                catch (JsonException)
                {
                    // ignore non-json frames
                }

                continue;
            }

            if (line.Length == 0) currentEvent = null;
        }

        Console.WriteLine("\n\n=== STREAMING END ===");
    }
}